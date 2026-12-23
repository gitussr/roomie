using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Roomie.Core.Calls;
using Roomie.Network.Calls;

namespace Roomie.App.Views;

/// <summary>
/// One call. WebView2, the browser engine that comes with Windows, handles camera, sound and picture, because it has
/// echo cancellation, hardware video and encryption that Roomie would otherwise need to bring (architecture.md §16).
/// It only ever runs Roomie's own page, from inside the app, and can't go anywhere else.
/// </summary>
public partial class CallWindow : Window
{
    /// <summary>Never looked up: every request is answered from the app. Cameras need an https address.</summary>
    private const string Origin = "https://call.roomie.invalid/";

    private const string BrowserArguments =
        // The other person must be heard without a click first.
        "--autoplay-policy=no-user-gesture-required "
        // Otherwise a computer with no microphone or camera sends a made-up name that other computers can't find.
        + "--disable-features=WebRtcHideLocalIpsWithMdns";

    private static readonly TimeSpan EndMessageTime = TimeSpan.FromSeconds(3);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly CallService _calls;
    private readonly Func<IReadOnlyList<CallPerson>> _findPeople;
    private readonly string _dataFolder;
    private readonly ILogger _logger;
    private readonly List<string> _waiting = [];
    private CallInfo _call;
    private bool _isReady;
    private bool _isClosed;

    /// <param name="calls">Where what happens in the window goes.</param>
    /// <param name="call">The call as it is now.</param>
    /// <param name="title">Who or which group the call is with.</param>
    /// <param name="findPeople">Who could be added to the call now.</param>
    /// <param name="dataFolder">For the browser's own files.</param>
    /// <param name="logger">Records what the page reports.</param>
    public CallWindow(CallService calls, CallInfo call, string title, Func<IReadOnlyList<CallPerson>> findPeople, string dataFolder, ILogger logger)
    {
        InitializeComponent();
        _calls = calls;
        _call = call;
        _findPeople = findPeople;
        _dataFolder = dataFolder;
        _logger = logger;
        Title = $"{title} - Roomie call";
        Post(new { type = "start", video = call.Video });
        PostCall();
        if (call.Unreachable.Count > 0)
        {
            Post(new { type = "call", stage = call.Stage.ToString(), members = MembersOf(call), notice = $"You can't see or hear {string.Join(", ", call.Unreachable)}. You need to be paired with them, and both online." });
        }

        Loaded += async (_, _) => await StartBrowserAsync();
    }

    public Guid CallId => _call.CallId;

    /// <returns>Why this computer can't make calls, or null.</returns>
    public static string? FindProblem()
    {
        try
        {
            _ = CoreWebView2Environment.GetAvailableBrowserVersionString();
            return null;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            return "Calls need the Microsoft Edge WebView2 Runtime, which isn't on this computer. Install it from Microsoft, then try again.";
        }
    }

    public void Update(CallInfo call)
    {
        _call = call;
        PostCall();
        if (!call.IsActive)
        {
            var timer = new DispatcherTimer { Interval = EndMessageTime };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!_isClosed)
                {
                    Close();
                }
            };
            timer.Start();
        }
    }

    public void ReceiveSignal(CallSignal signal) => Post(new { type = "signal", peer = signal.PeerId, kind = signal.Kind, sdp = signal.Sdp });

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        _isClosed = true;
        if (_call.IsActive)
        {
            _calls.HangUp(CallId);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);

        // Turns the camera and microphone off, along with the browser.
        Browser.Dispose();
    }

    private async Task StartBrowserAsync()
    {
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(null, _dataFolder, new CoreWebView2EnvironmentOptions(BrowserArguments));
            if (_isClosed)
            {
                return;
            }

            await Browser.EnsureCoreWebView2Async(environment);
            if (_isClosed)
            {
                return;
            }

            var core = Browser.CoreWebView2;
            var settings = core.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.AreDefaultScriptDialogsEnabled = false;
            settings.AreHostObjectsAllowed = false;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;

            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) => e.Response = Serve(environment, e.Request.Uri);
            core.NavigationStarting += (_, e) => e.Cancel = e.Uri != Origin;
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.PermissionRequested += (_, e) =>
            {
                // The person agreed to this by calling or answering. Windows' own privacy settings still apply.
                e.State = e.Uri == Origin && e.PermissionKind is CoreWebView2PermissionKind.Camera or CoreWebView2PermissionKind.Microphone
                    ? CoreWebView2PermissionState.Allow
                    : CoreWebView2PermissionState.Deny;
                e.SavesInProfile = false;
            };
            core.ContainsFullScreenElementChanged += (_, _) => SetFullScreen(core.ContainsFullScreenElement);
            core.ProcessFailed += (_, e) =>
            {
                LogBrowserFailed(_logger, e.ProcessFailedKind.ToString());
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                {
                    _calls.Fail(CallId, "The call stopped working on this computer");
                }
            };
            core.WebMessageReceived += OnPageMessage;
            core.Navigate(Origin);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException or UnauthorizedAccessException or DllNotFoundException or WebView2RuntimeNotFoundException)
        {
            LogBrowserFailed(_logger, ex.Message);
            _calls.Fail(CallId, "This computer couldn't start the call");
        }
    }

    private static CoreWebView2WebResourceResponse Serve(CoreWebView2Environment environment, string address)
    {
        var (file, type) = address switch
        {
            Origin => ("call.html", "text/html"),
            Origin + "call.css" => ("call.css", "text/css"),
            Origin + "call.js" => ("call.js", "text/javascript"),
            _ => (null, null),
        };
        if (file is null || Application.GetResourceStream(new Uri($"/Assets/Call/{file}", UriKind.Relative)) is not { } resource)
        {
            return environment.CreateWebResourceResponse(null, 404, "Not Found", string.Empty);
        }

        return environment.CreateWebResourceResponse(resource.Stream, 200, "OK", $"Content-Type: {type}; charset=utf-8\nCache-Control: no-store");
    }

    private void OnPageMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (e.Source != Origin || JsonSerializer.Deserialize<PageMessage>(e.WebMessageAsJson, Json) is not { } message)
        {
            return;
        }

        switch (message.Type)
        {
            case "ready":
                _isReady = true;
                foreach (var waiting in _waiting)
                {
                    Browser.CoreWebView2.PostWebMessageAsJson(waiting);
                }

                _waiting.Clear();
                break;
            case "signal" when message is { Peer: { } peer, Kind: { } kind, Sdp: { } sdp }:
                _calls.SendSignal(CallId, peer, kind, sdp);
                break;
            case "connected" when message.Peer is { } peer:
                _calls.MarkConnected(CallId, peer);
                break;
            case "failed" when message.Peer is { } peer:
                LogMediaFailed(_logger, CallId, message.Detail ?? string.Empty);
                _calls.FailMember(CallId, peer);
                break;
            case "problem":
                LogMediaFailed(_logger, CallId, message.Detail ?? string.Empty);
                break;
            case "people":
                Post(new { type = "people", people = _findPeople(), room = _call.Members.Count < CallProtocol.MaxPeople - 1 });
                break;
            case "add" when message.Peer is { } peer:
                _calls.Add(CallId, [peer]);
                break;
            case "hangup":
                if (_call.IsActive)
                {
                    _calls.HangUp(CallId);
                }
                else
                {
                    Close();
                }

                break;
        }
    }

    private void PostCall() =>
        Post(new { type = "call", stage = _call.Stage.ToString(), members = MembersOf(_call), notice = _call.Notice, text = _call.EndText });

    private static List<PageMember> MembersOf(CallInfo call) =>
        call.Members.Select(m => new PageMember(m.Id, m.Name, m.Stage.ToString(), m.Offers)).ToList();

    private void Post(object message)
    {
        var json = JsonSerializer.Serialize(message, Json);
        if (_isReady && !_isClosed)
        {
            Browser.CoreWebView2.PostWebMessageAsJson(json);
        }
        else
        {
            _waiting.Add(json);
        }
    }

    private void SetFullScreen(bool isFullScreen)
    {
        // Out of maximized first, or Windows leaves room for the taskbar.
        WindowState = WindowState.Normal;
        WindowStyle = isFullScreen ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        ResizeMode = isFullScreen ? ResizeMode.NoResize : ResizeMode.CanResize;
        if (isFullScreen)
        {
            WindowState = WindowState.Maximized;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The call window's browser failed: {Reason}")]
    private static partial void LogBrowserFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Call {CallId}: sound or picture problem: {Detail}")]
    private static partial void LogMediaFailed(ILogger logger, Guid callId, string detail);

    private sealed record PageMember(Guid Id, string Name, string Stage, bool Offers);

    private sealed record PageMessage(string? Type, Guid? Peer, string? Kind, string? Sdp, string? Detail);
}
