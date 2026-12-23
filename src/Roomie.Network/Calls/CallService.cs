using Microsoft.Extensions.Logging;
using Roomie.Core.Calls;
using Roomie.Core.Protocol;
using Roomie.Network.Connections;

namespace Roomie.Network.Calls;

public enum CallStage
{
    /// <summary>Waiting for the person called to answer.</summary>
    Ringing,

    /// <summary>Answered. Sound and picture are being set up.</summary>
    Connecting,

    Connected,

    Ended,
}

/// <param name="Video">This person wants their camera on. The other person's choice is separate.</param>
/// <param name="EndText">Why it ended, for the user, once it has.</param>
/// <param name="IsMissed">Someone called and this person never answered.</param>
public sealed record CallInfo(Guid CallId, Guid PeerId, bool IsIncoming, bool Video, CallStage Stage, string? EndText, bool IsMissed)
{
    public bool IsActive => Stage != CallStage.Ended;
}

public sealed record CallSignal(Guid CallId, string Kind, string Sdp);

public sealed class CallOptions
{
    public TimeSpan RingTime { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>From answering to hearing each other, which includes starting a slow camera.</summary>
    public TimeSpan ConnectTime { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>Calls from one address that may ring within <see cref="InviteWindow"/>.</summary>
    public int MaxInvites { get; init; } = 10;

    public TimeSpan InviteWindow { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// Starts, answers and ends calls between two paired devices (architecture.md §16). It carries only the agreement, over
/// the trusted session: sound and picture go straight between the devices. One call at a time.
/// </summary>
public sealed partial class CallService : IDisposable
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);

    private readonly ConnectionManager _connections;
    private readonly CallOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<CallService> _logger;
    private readonly IDisposable _registration;
    private readonly SlidingWindowRateLimiter _invites;
    private readonly Lock _gate = new();
    private Call? _current;
    private Task _raising = Task.CompletedTask;

    public CallService(ConnectionManager connections, CallOptions options, TimeProvider time, ILogger<CallService> logger)
    {
        _connections = connections;
        _options = options;
        _time = time;
        _logger = logger;
        _invites = new SlidingWindowRateLimiter(time, options.MaxInvites, options.InviteWindow);
        _registration = connections.Dispatcher.Register(
            [RmpMessageTypes.CallInvite, RmpMessageTypes.CallAccept, RmpMessageTypes.CallSignal, RmpMessageTypes.CallEnd],
            HandleMessageAsync);
    }

    /// <summary>A call started, moved on or ended. Raised on a background thread, one at a time and in order.</summary>
    public event EventHandler<CallInfo>? Changed;

    /// <summary>The other device's half of the media agreement arrived. Raised like <see cref="Changed"/>, and in order with it.</summary>
    public event EventHandler<CallSignal>? SignalReceived;

    /// <summary>The call in progress, or the last one.</summary>
    public CallInfo? Current
    {
        get
        {
            lock (_gate)
            {
                return _current?.ToInfo();
            }
        }
    }

    public bool CanCall(Guid peerId) =>
        _connections.TryGetSession(peerId, out var session) && session.IsTrusted && session.Supports(RmpCapabilities.Calls);

    /// <returns>Why it couldn't start, or null.</returns>
    public string? Start(Guid peerId, bool video)
    {
        if (!_connections.TryGetSession(peerId, out var session) || !session.IsTrusted)
        {
            return "This device is offline, so you can't call it.";
        }

        if (!session.Supports(RmpCapabilities.Calls))
        {
            return "The other device needs a newer version of Roomie for calls.";
        }

        Call call;
        lock (_gate)
        {
            if (_current is { Stage: not CallStage.Ended })
            {
                return "You're already in a call.";
            }

            call = Begin(Guid.NewGuid(), session, isIncoming: false, video, CallStage.Ringing);
            Send(call, RmpMessageTypes.CallInvite, new CallInvitePayload(call.Id, video));
            Raise(call);
        }

        LogStarted(_logger, call.Id, peerId);
        return null;
    }

    public void Accept(Guid callId, bool video)
    {
        lock (_gate)
        {
            var call = Find(callId);
            if (call is not { IsIncoming: true, Stage: CallStage.Ringing })
            {
                return;
            }

            call.Video = video;
            MoveToConnecting(call);
            Send(call, RmpMessageTypes.CallAccept, new CallAcceptPayload(call.Id));
            Raise(call);
        }
    }

    /// <summary>Declines, cancels or hangs up, depending on how far the call got.</summary>
    public void HangUp(Guid callId)
    {
        lock (_gate)
        {
            if (Find(callId) is not { } call)
            {
                return;
            }

            var (reason, text) = call.Stage != CallStage.Ringing ? (CallEndReasons.HungUp, "Call ended")
                : call.IsIncoming ? (CallEndReasons.Declined, "You declined the call")
                : (CallEndReasons.Canceled, "Call canceled");
            Finish(call, text, reason);
        }
    }

    /// <summary>Something on this device stopped the call, such as the sound and picture not getting through.</summary>
    public void Fail(Guid callId, string text)
    {
        lock (_gate)
        {
            if (Find(callId) is { } call)
            {
                Finish(call, text, CallEndReasons.Failed);
            }
        }
    }

    public void SendSignal(Guid callId, string kind, string sdp)
    {
        lock (_gate)
        {
            if (Find(callId) is { Stage: not CallStage.Ringing } call && CallProtocol.IsSignal(kind, sdp))
            {
                Send(call, RmpMessageTypes.CallSignal, new CallSignalPayload(callId, kind, sdp));
            }
        }
    }

    /// <summary>Sound and picture are getting through.</summary>
    public void MarkConnected(Guid callId)
    {
        lock (_gate)
        {
            var call = Find(callId);
            if (call is not { Stage: CallStage.Connecting })
            {
                return;
            }

            call.Stage = CallStage.Connected;
            call.StopTimer();
            Raise(call);
        }
    }

    public void Dispose()
    {
        _registration.Dispose();
        lock (_gate)
        {
            _current?.StopTimer();
        }
    }

    private ValueTask HandleMessageAsync(PeerSession session, RmpEnvelope message, CancellationToken cancellationToken)
    {
        // The policy has already checked each payload's shape.
        switch (message.Type)
        {
            case RmpMessageTypes.CallInvite:
                OnInvite(session, SessionPayloads.TryDeserialize<CallInvitePayload>(message.Payload)!);
                break;
            case RmpMessageTypes.CallAccept:
                OnAccept(session, SessionPayloads.TryDeserialize<CallAcceptPayload>(message.Payload)!);
                break;
            case RmpMessageTypes.CallSignal:
                OnSignal(session, SessionPayloads.TryDeserialize<CallSignalPayload>(message.Payload)!);
                break;
            case RmpMessageTypes.CallEnd:
                OnEnd(session, SessionPayloads.TryDeserialize<CallEndPayload>(message.Payload)!);
                break;
        }

        return ValueTask.CompletedTask;
    }

    private void OnInvite(PeerSession session, CallInvitePayload invite)
    {
        Call? call = null;
        lock (_gate)
        {
            if (_current is { Stage: not CallStage.Ended } current)
            {
                if (current is { IsIncoming: false, Stage: CallStage.Ringing } && current.PeerId == session.RemoteDeviceId)
                {
                    // Both called each other at once. Both sides keep the call from the smaller device ID, and since both
                    // people want to talk, nobody has to answer.
                    if (ConnectionManager.CompareIds(session.RemoteDeviceId, session.LocalDeviceId) > 0)
                    {
                        return;
                    }

                    current.StopTimer();
                    current.Stage = CallStage.Ended;
                    call = Begin(invite.CallId, session, isIncoming: true, current.Video, CallStage.Ringing);
                    MoveToConnecting(call);
                    Send(call, RmpMessageTypes.CallAccept, new CallAcceptPayload(call.Id));
                }
            }
            else if (_invites.TryAcquire(session.RemoteEndPoint.Address))
            {
                call = Begin(invite.CallId, session, isIncoming: true, invite.Video, CallStage.Ringing);
            }

            if (call is not null)
            {
                Raise(call);
            }
        }

        if (call is null)
        {
            _ = SendAsync(session, RmpMessageTypes.CallEnd, new CallEndPayload(invite.CallId, CallEndReasons.Busy));
            return;
        }

        LogIncoming(_logger, call.Id, call.PeerId);
    }

    private void OnAccept(PeerSession session, CallAcceptPayload accept)
    {
        lock (_gate)
        {
            var call = Find(accept.CallId, session);
            if (call is not { IsIncoming: false, Stage: CallStage.Ringing })
            {
                return;
            }

            MoveToConnecting(call);
            Raise(call);
        }
    }

    private void OnSignal(PeerSession session, CallSignalPayload signal)
    {
        lock (_gate)
        {
            // The caller offers and the other side answers, once each.
            var expected = Find(signal.CallId, session) is { IsIncoming: true } ? CallSignalKinds.Offer : CallSignalKinds.Answer;
            if (Find(signal.CallId, session) is not { Stage: CallStage.Connecting, HasRemoteSignal: false } call || signal.Kind != expected)
            {
                return;
            }

            call.HasRemoteSignal = true;
            RaiseInOrder(() => SignalReceived?.Invoke(this, new CallSignal(signal.CallId, signal.Kind, signal.Sdp)));
        }
    }

    private void OnEnd(PeerSession session, CallEndPayload end)
    {
        lock (_gate)
        {
            if (Find(end.CallId, session) is not { } call)
            {
                return;
            }

            var text = end.Reason switch
            {
                CallEndReasons.Declined => "Call declined",
                CallEndReasons.Busy => "They're in another call",
                CallEndReasons.NoAnswer or CallEndReasons.Canceled => call.IsIncoming ? "Missed call" : "No answer",
                CallEndReasons.Failed => "The call couldn't continue on the other computer",
                _ => "Call ended",
            };
            Finish(call, text, reason: null);
        }
    }

    // Everything below that takes a call and changes it runs inside the lock.
    private Call Begin(Guid id, PeerSession session, bool isIncoming, bool video, CallStage stage)
    {
        var call = new Call(id, session, isIncoming) { Video = video, Stage = stage };
        _current = call;
        call.StartTimer(_time, _options.RingTime, () => OnTimeout(call, CallStage.Ringing));
        _ = WatchSessionAsync(call);
        return call;
    }

    private void MoveToConnecting(Call call)
    {
        call.Stage = CallStage.Connecting;
        call.StartTimer(_time, _options.ConnectTime, () => OnTimeout(call, CallStage.Connecting));
    }

    private void OnTimeout(Call call, CallStage stage)
    {
        lock (_gate)
        {
            // The call may have moved on just as the timer fired.
            if (call.Stage != stage)
            {
                return;
            }

            if (stage == CallStage.Ringing)
            {
                Finish(call, call.IsIncoming ? "Missed call" : "No answer", CallEndReasons.NoAnswer);
            }
            else
            {
                Finish(call, "The call couldn't connect. A firewall may be blocking it.", CallEndReasons.Failed);
            }
        }
    }

    private async Task WatchSessionAsync(Call call)
    {
        await Task.Yield();
        await call.Session.Completion.ConfigureAwait(false);
        lock (_gate)
        {
            if (call.Stage != CallStage.Ended)
            {
                Finish(call, "The connection to the other computer was lost", reason: null);
            }
        }
    }

    private void Finish(Call call, string text, string? reason)
    {
        call.IsMissed = call.IsIncoming && call.Stage == CallStage.Ringing && reason != CallEndReasons.Declined;
        call.Stage = CallStage.Ended;
        call.EndText = text;
        call.StopTimer();
        if (reason is not null)
        {
            Send(call, RmpMessageTypes.CallEnd, new CallEndPayload(call.Id, reason));
        }

        LogEnded(_logger, call.Id, text);
        Raise(call);
    }

    private Call? Find(Guid callId, PeerSession? session = null) =>
        _current is { Stage: not CallStage.Ended } call && call.Id == callId && (session is null || ReferenceEquals(call.Session, session)) ? call : null;

    private void Raise(Call call)
    {
        var info = call.ToInfo();
        RaiseInOrder(() => Changed?.Invoke(this, info));
    }

    private void RaiseInOrder(Action raise) =>
        _raising = _raising.ContinueWith(_ => raise(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    /// <summary>One after another, so canceling can't overtake the call it cancels.</summary>
    private void Send<T>(Call call, string type, T payload) =>
        call.Sending = SendAfterAsync(call.Sending, call.Session, type, payload);

    private async Task SendAfterAsync<T>(Task previous, PeerSession session, string type, T payload)
    {
        await previous.ConfigureAwait(false);
        await SendAsync(session, type, payload).ConfigureAwait(false);
    }

    private async Task SendAsync<T>(PeerSession session, string type, T payload)
    {
        // Off the caller's thread, which may hold the lock.
        await Task.Yield();
        try
        {
            using var timeout = new CancellationTokenSource(SendTimeout);
            await session.SendAsync(type, SessionPayloads.ToElement(payload), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
            // If the session is gone the call ends with it; otherwise the timers end it.
            LogSendFailed(_logger, type, session.RemoteDeviceId, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Call {CallId}: calling {DeviceId}")]
    private static partial void LogStarted(ILogger logger, Guid callId, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Call {CallId}: call from {DeviceId}")]
    private static partial void LogIncoming(ILogger logger, Guid callId, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Call {CallId}: ended. {Reason}")]
    private static partial void LogEnded(ILogger logger, Guid callId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Couldn't send {Type} to {DeviceId}: {Reason}")]
    private static partial void LogSendFailed(ILogger logger, string type, Guid deviceId, string reason);

    private sealed class Call(Guid id, PeerSession session, bool isIncoming)
    {
        private ITimer? _timer;

        public Guid Id { get; } = id;

        public PeerSession Session { get; } = session;

        public Guid PeerId => Session.RemoteDeviceId;

        public bool IsIncoming { get; } = isIncoming;

        public bool Video { get; set; }

        public CallStage Stage { get; set; }

        public string? EndText { get; set; }

        public bool IsMissed { get; set; }

        public bool HasRemoteSignal { get; set; }

        public Task Sending { get; set; } = Task.CompletedTask;

        public void StartTimer(TimeProvider time, TimeSpan after, Action elapsed)
        {
            StopTimer();
            _timer = time.CreateTimer(_ => elapsed(), null, after, Timeout.InfiniteTimeSpan);
        }

        public void StopTimer()
        {
            _timer?.Dispose();
            _timer = null;
        }

        public CallInfo ToInfo() => new(Id, PeerId, IsIncoming, Video, Stage, EndText, IsMissed);
    }
}
