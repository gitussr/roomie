using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Roomie.App.Views;
using Roomie.Core.Calls;
using Roomie.Core.Identity;
using Roomie.Core.Messaging;
using Roomie.Core.Sounds;
using Roomie.Core.Trust;
using Roomie.Infrastructure.Storage;
using Roomie.Network.Calls;
using Roomie.Network.Groups;

namespace Roomie.App.Services;

/// <summary>Shows calls: the prompt and ringing for one coming in, and the call's own window. Create on the UI thread.</summary>
public sealed class CallCenter
{
    private static readonly TimeSpan RingInterval = TimeSpan.FromSeconds(2.5);

    private readonly CallService _calls;
    private readonly GroupService _groups;
    private readonly ITrustStore _trust;
    private readonly AvatarCatalog _avatars;
    private readonly ActivityWatcher _activity;
    private readonly SoundService _sounds;
    private readonly AppPaths _paths;
    private readonly ILogger<CallCenter> _logger;
    private readonly DispatcherTimer _ring;
    private IncomingCallWindow? _prompt;
    private Guid? _promptCallId;
    private CallWindow? _window;

    public CallCenter(CallService calls, GroupService groups, ITrustStore trust, AvatarCatalog avatars, ActivityWatcher activity, SoundService sounds, AppPaths paths, ILogger<CallCenter> logger)
    {
        _calls = calls;
        _groups = groups;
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
    public event EventHandler<CallInfo>? Missed;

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
        if (call.IsActive && _calls.Current?.CallId != call.CallId)
        {
            // Already replaced by another call.
            return;
        }

        _activity.IsInCall = call.Stage is CallStage.Connecting or CallStage.Connected;
        if (call is { IsIncoming: true, Stage: CallStage.Ringing })
        {
            // Raised again when others in a group call join or leave, which needn't start the ringing over. Who would
            // hear this person has to stay right, though.
            if (_promptCallId != call.CallId)
            {
                Prompt(call);
            }
            else
            {
                _prompt?.ShowOthers(OthersIn(call));
            }

            return;
        }

        ClosePrompt();
        if (call.IsMissed)
        {
            Missed?.Invoke(this, call);
        }

        if (_window?.CallId == call.CallId)
        {
            _window.Update(call);
        }
        else if (call.IsActive)
        {
            // Also replaces a window still saying how the last call ended.
            _window?.Close();
            var window = new CallWindow(_calls, call, TitleOf(call), FindPeople, _paths.WebView, _logger);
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
        var inviter = call.InviterId!.Value;
        var name = NameOf(inviter);
        var prompt = new IncomingCallWindow(name, _avatars.For(inviter, name), call.Video, GroupNameOf(call), OthersIn(call));
        prompt.Answered += (_, video) =>
        {
            if (CallWindow.FindProblem() is { } problem)
            {
                _calls.Fail(call.CallId, problem);
                System.Windows.MessageBox.Show(problem, "Roomie", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            _calls.Answer(call.CallId, video);
        };
        prompt.Declined += (_, _) => _calls.HangUp(call.CallId);
        _prompt = prompt;
        _promptCallId = call.CallId;
        prompt.Show();
        _sounds.Play(SoundEffect.IncomingCall);
        _ring.Start();
    }

    private static List<string> OthersIn(CallInfo call) =>
        call.Members.Where(m => m.Id != call.InviterId).Select(m => m.Name).Concat(call.Unreachable).ToList();

    private void ClosePrompt()
    {
        _ring.Stop();
        var prompt = _prompt;
        _prompt = null;
        _promptCallId = null;
        prompt?.Dismiss();
    }

    /// <summary>Paired devices that could be called into the current call.</summary>
    private List<CallPerson> FindPeople()
    {
        var inCall = _calls.Current?.Members.Select(m => m.Id).ToHashSet() ?? [];
        return _trust.TrustedPeers
            .Where(p => !inCall.Contains(p.DeviceId) && _calls.CanCall(p.DeviceId))
            .OrderBy(p => p.Username, StringComparer.CurrentCultureIgnoreCase)
            .Select(p => new CallPerson(p.DeviceId, p.Username))
            .ToList();
    }

    private string TitleOf(CallInfo call) =>
        GroupNameOf(call) ?? (call.Members.Count > 0 ? string.Join(", ", call.Members.Select(m => m.Name)) : "Call");

    /// <summary>From this device's own copy of the group, so a caller can't make up a name.</summary>
    private string? GroupNameOf(CallInfo call)
    {
        try
        {
            return call.GroupId is { } groupId ? _groups.GetGroup(groupId)?.State.Name : null;
        }
        catch (MessageStoreException)
        {
            return null;
        }
    }

    private string NameOf(Guid peerId) => _trust.FindTrusted(peerId)?.Username ?? DeviceIdFormat.ToDisplayId(peerId);
}
