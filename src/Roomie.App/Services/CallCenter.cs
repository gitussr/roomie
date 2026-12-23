using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Roomie.App.Views;
using Roomie.Core.Identity;
using Roomie.Core.Sounds;
using Roomie.Core.Trust;
using Roomie.Infrastructure.Storage;
using Roomie.Network.Calls;

namespace Roomie.App.Services;

/// <summary>Shows calls: the prompt and ringing for one coming in, and the call's own window. Create on the UI thread.</summary>
public sealed class CallCenter
{
    private static readonly TimeSpan RingInterval = TimeSpan.FromSeconds(2.5);

    private readonly CallService _calls;
    private readonly ITrustStore _trust;
    private readonly AvatarCatalog _avatars;
    private readonly ActivityWatcher _activity;
    private readonly SoundService _sounds;
    private readonly AppPaths _paths;
    private readonly ILogger<CallCenter> _logger;
    private readonly DispatcherTimer _ring;
    private IncomingCallWindow? _prompt;
    private CallWindow? _window;

    public CallCenter(CallService calls, ITrustStore trust, AvatarCatalog avatars, ActivityWatcher activity, SoundService sounds, AppPaths paths, ILogger<CallCenter> logger)
    {
        _calls = calls;
        _trust = trust;
        _avatars = avatars;
        _activity = activity;
        _sounds = sounds;
        _paths = paths;
        _logger = logger;
        _ring = new DispatcherTimer { Interval = RingInterval };
        _ring.Tick += (_, _) => _sounds.Play(SoundEffect.IncomingCall);

        var dispatcher = Dispatcher.CurrentDispatcher;
        calls.Changed += (_, call) => dispatcher.BeginInvoke(() => OnChanged(call));
        calls.SignalReceived += (_, signal) => dispatcher.BeginInvoke(() =>
        {
            if (_window?.CallId == signal.CallId)
            {
                _window.ReceiveSignal(signal);
            }
        });
    }

    /// <summary>Someone called and nobody answered. Raised on the UI thread.</summary>
    public event EventHandler<Guid>? Missed;

    /// <summary>Roomie is exiting.</summary>
    public void Close()
    {
        if (_calls.Current is { IsActive: true } call)
        {
            _calls.HangUp(call.CallId);
        }

        ClosePrompt();
        _window?.Close();
    }

    private void OnChanged(CallInfo call)
    {
        _activity.IsInCall = call.Stage is CallStage.Connecting or CallStage.Connected;
        if (call is { IsIncoming: true, Stage: CallStage.Ringing })
        {
            Prompt(call);
            return;
        }

        ClosePrompt();
        if (call.IsMissed)
        {
            Missed?.Invoke(this, call.PeerId);
        }

        if (_window?.CallId == call.CallId)
        {
            _window.Update(call);
        }
        else if (call.IsActive)
        {
            // Also replaces a window still saying how the last call ended.
            _window?.Close();
            var window = new CallWindow(_calls, call, NameOf(call.PeerId), _paths.WebView, _logger);
            window.Closed += (_, _) =>
            {
                if (_window == window)
                {
                    _window = null;
                }
            };
            _window = window;
            window.Show();
        }
    }

    private void Prompt(CallInfo call)
    {
        ClosePrompt();
        var name = NameOf(call.PeerId);
        var prompt = new IncomingCallWindow(name, _avatars.For(call.PeerId, name), call.Video);
        prompt.Answered += (_, video) =>
        {
            if (CallWindow.FindProblem() is { } problem)
            {
                _calls.Fail(call.CallId, problem);
                System.Windows.MessageBox.Show(problem, "Roomie", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            _calls.Accept(call.CallId, video);
        };
        prompt.Declined += (_, _) => _calls.HangUp(call.CallId);
        _prompt = prompt;
        prompt.Show();
        _sounds.Play(SoundEffect.IncomingCall);
        _ring.Start();
    }

    private void ClosePrompt()
    {
        _ring.Stop();
        var prompt = _prompt;
        _prompt = null;
        prompt?.Dismiss();
    }

    private string NameOf(Guid peerId) => _trust.FindTrusted(peerId)?.Username ?? DeviceIdFormat.ToDisplayId(peerId);
}
