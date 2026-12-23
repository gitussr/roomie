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
    private readonly string _peerName;
    private readonly string _dataFolder;
    private readonly ILogger _logger;
    private readonly List<string> _waiting = [];
    private CallInfo _call;
    private bool _isReady;
    private bool _isClosed;

    public CallWindow(CallService calls, CallInfo call, string peerName, string dataFolder, ILogger logger)
    {
        InitializeComponent();
        _calls = calls;
        _call = call;
        _peerName = peerName;
        _dataFolder = dataFolder;
        _logger = logger;
        Title = $"{peerName} - Roomie call";
        Post(new { type = "start", caller = !call.IsIncoming, video = call.Video, name = peerName });
        Post(new { type = "stage", stage = call.Stage.ToString() });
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
        Post(new { type = "stage", stage = call.Stage.ToString(), text = call.EndText });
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

    public void ReceiveSignal(CallSignal signal) => Post(new { type = "signal", kind = signal.Kind, sdp = signal.Sdp });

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
            case "signal" when message is { Kind: { } kind, Sdp: { } sdp } && CallProtocol.IsSignal(kind, sdp):
                _calls.SendSignal(CallId, kind, sdp);
                break;
            case "connected":
                _calls.MarkConnected(CallId);
                break;
            case "failed":
                LogMediaFailed(_logger, CallId, message.Detail ?? string.Empty);
                _calls.Fail(CallId, "The call couldn't get through. A firewall may be blocking it.");
                break;
            case "problem":
                LogMediaFailed(_logger, CallId, message.Detail ?? string.Empty);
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

    private sealed record PageMessage(string? Type, string? Kind, string? Sdp, string? Detail);
}
