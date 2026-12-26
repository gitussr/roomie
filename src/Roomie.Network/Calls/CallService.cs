using Microsoft.Extensions.Logging;
using Roomie.Core.Calls;
using Roomie.Core.Identity;
using Roomie.Core.Protocol;
using Roomie.Core.Trust;
using Roomie.Network.Connections;

namespace Roomie.Network.Calls;

public enum CallStage
{
    /// <summary>Waiting for someone to answer: this person, or everyone they called.</summary>
    Ringing,

    /// <summary>Answered. Sound and picture are being set up.</summary>
    Connecting,

    /// <summary>At least one other person has been heard or seen.</summary>
    Connected,

    Ended,
}

/// <summary>Someone else in the call, or being rung.</summary>
/// <param name="Offers">This device makes the offer to them. The other one of the pair answers it.</param>
public sealed record CallMember(Guid Id, string Name, CallStage Stage, bool Offers);

/// <param name="InviterId">Who rang this device, or null if this device made the call.</param>
/// <param name="Video">This person wants their camera on. Everyone chooses for themselves.</param>
/// <param name="Members">The others still in the call or being rung.</param>
/// <param name="Unreachable">People in the call this device can't connect to, because it isn't paired with them or they are offline to it.</param>
/// <param name="Notice">What just changed, for the user, such as who left.</param>
/// <param name="EndText">Why it ended, for the user, once it has.</param>
/// <param name="IsMissed">Someone called and this person never answered.</param>
public sealed record CallInfo(
    Guid CallId,
    Guid? InviterId,
    string? GroupId,
    bool Video,
    CallStage Stage,
    IReadOnlyList<CallMember> Members,
    IReadOnlyList<string> Unreachable,
    string? Notice,
    string? EndText,
    bool IsMissed)
{
    public bool IsIncoming => InviterId is not null;

    public bool IsActive => Stage != CallStage.Ended;
}

public sealed record CallSignal(Guid CallId, Guid PeerId, string Kind, string Sdp);

public sealed class CallOptions
{
    public TimeSpan RingTime { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>From answering to hearing each other, which includes starting a slow camera.</summary>
    public TimeSpan ConnectTime { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>Calls from one address that may ring within <see cref="InviteWindow"/>.</summary>
    public int MaxInvites { get; init; } = 10;

    public TimeSpan InviteWindow { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether a device is in a group, by this device's own copy of it. Two calls to one group merge without asking, so
    /// someone who isn't in it must not be able to claim they're calling it.
    /// </summary>
    public Func<string, Guid, bool> IsGroupMember { get; init; } = (_, _) => false;
}

/// <summary>
/// Starts, answers and ends calls between paired devices (architecture.md §16). It carries only the agreement, over the
/// trusted sessions: sound and picture go straight between each two devices. There is no host. Everyone keeps their own
/// list of who is in the call, and each pair connects once both have said <c>CALL_JOIN</c>. One call at a time.
/// </summary>
public sealed partial class CallService : IDisposable
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);

    private readonly ConnectionManager _connections;
    private readonly ILocalIdentityProvider _identity;
    private readonly ITrustStore _trust;
    private readonly CallOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<CallService> _logger;
    private readonly IDisposable _registration;
    private readonly SlidingWindowRateLimiter _invites;
    private readonly Lock _gate = new();
    private Call? _current;
    private Task _raising = Task.CompletedTask;

    public CallService(ConnectionManager connections, ILocalIdentityProvider identity, ITrustStore trust, CallOptions options, TimeProvider time, ILogger<CallService> logger)
    {
        _connections = connections;
        _identity = identity;
        _trust = trust;
        _options = options;
        _time = time;
        _logger = logger;
        _invites = new SlidingWindowRateLimiter(time, options.MaxInvites, options.InviteWindow);
        _registration = connections.Dispatcher.Register(
            [RmpMessageTypes.CallInvite, RmpMessageTypes.CallJoin, RmpMessageTypes.CallAdd, RmpMessageTypes.CallSignal, RmpMessageTypes.CallEnd],
            HandleMessageAsync);
    }

    /// <summary>A call started, changed or ended. Raised on a background thread, one at a time and in order.</summary>
    public event EventHandler<CallInfo>? Changed;

    /// <summary>Another device's half of a media agreement arrived. Raised like <see cref="Changed"/>, and in order with it.</summary>
    public event EventHandler<CallSignal>? SignalReceived;

    /// <summary>The call in progress, or the last one.</summary>
    public CallInfo? Current
    {
        get
        {
            lock (_gate)
            {
                return _current?.ToInfo(Offers);
            }
        }
    }

    private Guid Self => _identity.Identity.DeviceId;

    public bool CanCall(Guid peerId) => FindSession(peerId) is not null;

    /// <summary>Rings everyone given who can be called now.</summary>
    /// <returns>Why it couldn't start, or null.</returns>
    public string? Start(IReadOnlyCollection<Guid> peers, string? groupId, bool video)
    {
        ArgumentNullException.ThrowIfNull(peers);
        var reachable = peers.Where(p => p != Self).Distinct().Where(CanCall).ToList();
        if (reachable.Count == 0)
        {
            return peers.Count == 1
                ? "This device can't be called now. It must be online, with Roomie 0.18.0 or later."
                : "Nobody here can be called now. They must be paired with this computer and online, with Roomie 0.18.0 or later.";
        }

        if (reachable.Count >= CallProtocol.MaxPeople)
        {
            return $"A call can have up to {CallProtocol.MaxPeople} people. Call one of them, then add others from the call.";
        }

        lock (_gate)
        {
            if (_current is { IsOver: false })
            {
                return "You're already in a call.";
            }

            var call = _current = new Call(Guid.NewGuid(), null, groupId) { Video = video, IsIn = true };
            Ring(call, reachable, isOngoing: false);
            if (call.Members.Count == 0)
            {
                call.IsOver = true;
                return "The connection was lost. Try again.";
            }

            LogStarted(_logger, call.Id, call.Members.Count);
            Raise(call);
        }

        return null;
    }

    public void Answer(Guid callId, bool video)
    {
        lock (_gate)
        {
            if (Find(callId) is { IsIn: false } call)
            {
                call.Video = video;
                Join(call);
            }
        }
    }

    /// <summary>Rings more people into a call this person is in.</summary>
    public void Add(Guid callId, IReadOnlyCollection<Guid> peers)
    {
        ArgumentNullException.ThrowIfNull(peers);
        lock (_gate)
        {
            if (Find(callId) is { IsIn: true } call)
            {
                AddAndTell(call, peers);
            }
        }
    }

    /// <summary>Declines, cancels or leaves, depending on how far the call got. The others carry on.</summary>
    public void HangUp(Guid callId)
    {
        lock (_gate)
        {
            if (Find(callId) is { } call)
            {
                var (reason, text) = !call.IsIn ? (CallEndReasons.Declined, "You declined the call")
                    : call.Stage == CallStage.Ringing ? (CallEndReasons.Canceled, "Call canceled")
                    : (CallEndReasons.HungUp, "Call ended");
                Finish(call, text, reason);
            }
        }
    }

    /// <summary>Something on this device stopped the whole call.</summary>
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

    /// <summary>Sound and picture aren't getting through to one person. The rest of the call goes on.</summary>
    public void FailMember(Guid callId, Guid peerId)
    {
        lock (_gate)
        {
            if (Find(callId) is { IsIn: true } call && call.Find(peerId) is { } member)
            {
                RemoveUnconnected(call, member);
            }
        }
    }

    public void SendSignal(Guid callId, Guid peerId, string kind, string sdp)
    {
        lock (_gate)
        {
            if (Find(callId)?.Find(peerId) is { Stage: not CallStage.Ringing } member && CallProtocol.IsSignal(kind, sdp))
            {
                Send(member, RmpMessageTypes.CallSignal, new CallSignalPayload(callId, kind, sdp));
            }
        }
    }

    /// <summary>Sound and picture are getting through to this person.</summary>
    public void MarkConnected(Guid callId, Guid peerId)
    {
        lock (_gate)
        {
            if (Find(callId) is { } call && call.Find(peerId) is { Stage: CallStage.Connecting } member)
            {
                member.Stage = CallStage.Connected;
                member.StopTimer();
                call.HasConnected = true;
                Raise(call);
            }
        }
    }

    public void Dispose()
    {
        _registration.Dispose();
        lock (_gate)
        {
            _current?.StopTimers();
        }
    }

    private ValueTask HandleMessageAsync(PeerSession session, RmpEnvelope message, CancellationToken cancellationToken)
    {
        // The policy has already checked each payload's shape.
        lock (_gate)
        {
            switch (message.Type)
            {
                case RmpMessageTypes.CallInvite:
                    OnInvite(session, SessionPayloads.TryDeserialize<CallInvitePayload>(message.Payload)!);
                    break;
                case RmpMessageTypes.CallJoin:
                    OnJoin(session, SessionPayloads.TryDeserialize<CallJoinPayload>(message.Payload)!);
                    break;
                case RmpMessageTypes.CallAdd:
                    OnAdd(session, SessionPayloads.TryDeserialize<CallAddPayload>(message.Payload)!);
                    break;
                case RmpMessageTypes.CallSignal:
                    OnSignal(session, SessionPayloads.TryDeserialize<CallSignalPayload>(message.Payload)!);
                    break;
                case RmpMessageTypes.CallEnd:
                    OnEnd(session, SessionPayloads.TryDeserialize<CallEndPayload>(message.Payload)!);
                    break;
            }
        }

        return ValueTask.CompletedTask;
    }

    // Everything from here on runs inside the lock.
    private void OnInvite(PeerSession session, CallInvitePayload invite)
    {
        var inviter = session.RemoteDeviceId;
        if (!invite.People.Any(p => p.Id == inviter) || !invite.People.Any(p => p.Id == Self))
        {
            return;
        }

        var groupId = invite.GroupId is { } claimed && _options.IsGroupMember(claimed, inviter) ? claimed : null;
        var joinAtOnce = false;
        var video = invite.Video;
        if (_current is { IsOver: false } current)
        {
            if (current.Id == invite.CallId)
            {
                // Two people in the call added this one.
                return;
            }

            var isSameGroup = groupId is not null && groupId == current.GroupId;
            var isOurs = current.InviterId is null && current.Stage == CallStage.Ringing;
            var isRival = isSameGroup || (groupId is null && current.GroupId is null && isOurs && current.Find(inviter) is not null);
            if (isRival && isOurs)
            {
                // Both called at once, or this call is already going on. The call that's going on wins, then the one from
                // the smaller device ID. This person wants to talk, so there's nothing to answer, unless it would let
                // someone they didn't call hear them.
                if (!invite.IsOngoing && ConnectionManager.CompareIds(inviter, Self) > 0)
                {
                    return;
                }

                joinAtOnce = invite.People.All(p => p.Id == Self || current.Find(p.Id) is not null || FindSession(p.Id) is null
                    || (isSameGroup && _options.IsGroupMember(groupId!, p.Id)));
                if (joinAtOnce)
                {
                    video = current.Video;
                    Drop(current, CallEndReasons.Canceled);
                }
                else
                {
                    // Its window has to close, and the microphone with it, while this person decides.
                    Finish(current, "They're calling you", CallEndReasons.Canceled);
                }
            }
            else if (isRival && !current.IsIn)
            {
                // Two people called this group at once, and one of them is about to give way.
                if (!invite.IsOngoing && ConnectionManager.CompareIds(inviter, current.InviterId!.Value) > 0)
                {
                    return;
                }

                Drop(current, reason: null);
            }
            else if (isRival)
            {
                // They want this call without knowing it's going on.
                AddAndTell(current, [inviter]);
                return;
            }
            else
            {
                Refuse(invite);
                return;
            }
        }
        else if (!_invites.TryAcquire(session.RemoteEndPoint.Address))
        {
            Refuse(invite);
            return;
        }

        var call = _current = new Call(invite.CallId, inviter, groupId) { Video = video };
        AddPeople(call, invite.People);
        if (call.Find(inviter) is null)
        {
            // The connection went as the call arrived.
            call.IsOver = true;
            return;
        }

        LogIncoming(_logger, call.Id, inviter, call.Members.Count);
        if (joinAtOnce)
        {
            Join(call);
        }
        else
        {
            Raise(call);
        }
    }

    private void OnJoin(PeerSession session, CallJoinPayload join)
    {
        // While this device still rings there's nothing to connect: it says so itself once answered.
        if (Find(join.CallId) is { IsIn: true } call && call.Find(session) is { Stage: CallStage.Ringing } member)
        {
            member.Stage = CallStage.Connecting;
            member.StartTimer(_time, _options.ConnectTime, () => OnTimeout(call, member, CallStage.Connecting));

            // They may have joined before this device did. If they already know, they ignore it.
            Send(member, RmpMessageTypes.CallJoin, new CallJoinPayload(call.Id));
            Raise(call);
        }
    }

    private void OnAdd(PeerSession session, CallAddPayload add)
    {
        if (Find(add.CallId) is not { } call || call.Find(session) is null)
        {
            return;
        }

        var added = AddPeople(call, add.People);
        if (call.IsIn)
        {
            // In case they answered before this news arrived, when their join meant nothing here.
            foreach (var member in added)
            {
                Send(member, RmpMessageTypes.CallJoin, new CallJoinPayload(call.Id));
            }
        }

        Raise(call);
    }

    private void OnSignal(PeerSession session, CallSignalPayload signal)
    {
        if (Find(signal.CallId)?.Find(session) is not { Stage: CallStage.Connecting, HasRemoteSignal: false } member
            || signal.Kind != (Offers(member) ? CallSignalKinds.Answer : CallSignalKinds.Offer))
        {
            return;
        }

        // Each pair makes one agreement: one offer, one answer.
        member.HasRemoteSignal = true;
        RaiseInOrder(() => SignalReceived?.Invoke(this, new CallSignal(signal.CallId, session.RemoteDeviceId, signal.Kind, signal.Sdp)));
    }

    private void OnEnd(PeerSession session, CallEndPayload end)
    {
        if (Find(end.CallId) is not { } call || call.Find(session) is not { } member)
        {
            return;
        }

        if (!call.IsIn && member.Id == call.InviterId)
        {
            Finish(call, "Missed call", CallEndReasons.NoAnswer);
            return;
        }

        var (alone, inGroup) = end.Reason switch
        {
            CallEndReasons.Declined => ("Call declined", $"{member.Name} declined"),
            CallEndReasons.Busy => ("They're in another call", $"{member.Name} is in another call"),
            CallEndReasons.NoAnswer or CallEndReasons.Canceled => ("No answer", $"{member.Name} didn't answer"),
            CallEndReasons.Failed => ("The call couldn't continue on the other computer", $"{member.Name} lost the call"),
            _ => ("Call ended", $"{member.Name} left"),
        };
        Remove(call, member, alone, inGroup);
    }

    private void OnTimeout(Call call, Member member, CallStage stage)
    {
        lock (_gate)
        {
            // Things may have moved on just as the timer fired.
            if (call.IsOver || member.Stage != stage || !call.Members.Contains(member))
            {
                return;
            }

            if (!call.IsIn)
            {
                // Ringing here. Only the caller's own timer matters: the others are merely listed.
                if (member.Id == call.InviterId)
                {
                    Finish(call, "Missed call", CallEndReasons.NoAnswer);
                }
            }
            else if (stage == CallStage.Ringing)
            {
                Send(member, RmpMessageTypes.CallEnd, new CallEndPayload(call.Id, CallEndReasons.NoAnswer));
                Remove(call, member, "No answer", $"{member.Name} didn't answer");
            }
            else
            {
                RemoveUnconnected(call, member);
            }
        }
    }

    private async Task WatchSessionAsync(Call call, Member member)
    {
        await Task.Yield();
        await member.Session.Completion.ConfigureAwait(false);
        lock (_gate)
        {
            if (call.IsOver || !call.Members.Contains(member))
            {
                return;
            }

            if (!call.IsIn && member.Id == call.InviterId)
            {
                Finish(call, "Missed call", CallEndReasons.NoAnswer);
            }
            else
            {
                Remove(call, member, "The connection to the other computer was lost", $"The connection to {member.Name} was lost");
            }
        }
    }

    private void Join(Call call)
    {
        call.IsIn = true;
        foreach (var member in call.Members)
        {
            member.StartTimer(_time, _options.RingTime, () => OnTimeout(call, member, CallStage.Ringing));
            Send(member, RmpMessageTypes.CallJoin, new CallJoinPayload(call.Id));
        }

        Raise(call);
    }

    private void AddAndTell(Call call, IReadOnlyCollection<Guid> peers)
    {
        var others = call.Members.ToList();
        var added = Ring(call, peers, isOngoing: true);
        if (added.Count == 0)
        {
            return;
        }

        var people = added.Select(m => new CallPerson(m.Id, m.Name)).ToList();
        foreach (var other in others)
        {
            Send(other, RmpMessageTypes.CallAdd, new CallAddPayload(call.Id, people));
        }

        Raise(call);
    }

    /// <summary>Puts people on the list, then rings them with the whole list.</summary>
    private List<Member> Ring(Call call, IEnumerable<Guid> peers, bool isOngoing)
    {
        var added = AddPeople(call, peers.Where(CanCall).Select(id => new CallPerson(id, NameOf(id, null))));
        var people = call.Members.Select(m => new CallPerson(m.Id, m.Name)).Prepend(new CallPerson(Self, _identity.Identity.Username)).ToList();
        foreach (var member in added)
        {
            Send(member, RmpMessageTypes.CallInvite, new CallInvitePayload(call.Id, call.Video, isOngoing, people, call.GroupId));
        }

        return added;
    }

    /// <returns>Those who were new and can be reached.</returns>
    private List<Member> AddPeople(Call call, IEnumerable<CallPerson> people)
    {
        var added = new List<Member>();
        foreach (var person in people)
        {
            if (person.Id == Self || call.Find(person.Id) is not null || call.Members.Count >= CallProtocol.MaxPeople - 1)
            {
                continue;
            }

            var name = NameOf(person.Id, person.Name);
            if (FindSession(person.Id) is not { } session)
            {
                // Anyone in the call can name people, so the list needs a limit of its own.
                if (call.Unreachable.Count < CallProtocol.MaxPeople)
                {
                    call.Unreachable[person.Id] = name;
                }

                continue;
            }

            call.Unreachable.Remove(person.Id);
            var member = new Member(session, name);
            call.Members.Add(member);
            call.MostMembers = Math.Max(call.MostMembers, call.Members.Count);
            member.StartTimer(_time, _options.RingTime, () => OnTimeout(call, member, CallStage.Ringing));
            _ = WatchSessionAsync(call, member);
            added.Add(member);
        }

        return added;
    }

    private void RemoveUnconnected(Call call, Member member)
    {
        Send(member, RmpMessageTypes.CallEnd, new CallEndPayload(call.Id, CallEndReasons.Failed));
        Remove(call, member, "The call couldn't get through. A firewall may be blocking it.", $"Couldn't connect to {member.Name}. A firewall may be blocking it.");
    }

    /// <summary>Takes one person off the list. Nobody left means the call is over.</summary>
    private void Remove(Call call, Member member, string alone, string inGroup)
    {
        member.StopTimer();
        call.Members.Remove(member);
        LogRemoved(_logger, call.Id, member.Id, inGroup);
        if (call.Members.Count == 0)
        {
            Finish(call, call.MostMembers == 1 ? alone : "Everyone else has left the call", reason: null);
        }
        else
        {
            Raise(call, call.IsIn ? inGroup : null);
        }
    }

    private void Finish(Call call, string text, string? reason)
    {
        call.IsMissed = !call.IsIn && reason == CallEndReasons.NoAnswer;
        call.EndText = text;
        Drop(call, reason);
        LogEnded(_logger, call.Id, text);
        Raise(call);
    }

    private void Drop(Call call, string? reason)
    {
        call.StopTimers();
        if (reason is not null)
        {
            foreach (var member in call.Members)
            {
                Send(member, RmpMessageTypes.CallEnd, new CallEndPayload(call.Id, reason));
            }
        }

        call.Members.Clear();
        call.IsOver = true;
    }

    /// <summary>Tells everyone invited, so nobody goes on waiting for this person.</summary>
    private void Refuse(CallInvitePayload invite)
    {
        foreach (var person in invite.People)
        {
            if (person.Id != Self && FindSession(person.Id) is { } session)
            {
                _ = SendAsync(session, RmpMessageTypes.CallEnd, new CallEndPayload(invite.CallId, CallEndReasons.Busy));
            }
        }
    }

    private Call? Find(Guid callId) => _current is { IsOver: false } call && call.Id == callId ? call : null;

    private bool Offers(Member member) => ConnectionManager.CompareIds(Self, member.Id) < 0;

    private PeerSession? FindSession(Guid peerId) =>
        _connections.TryGetSession(peerId, out var session) && session.IsTrusted && session.Supports(RmpCapabilities.Calls) ? session : null;

    private string NameOf(Guid id, string? claimed) => _trust.FindTrusted(id)?.Username ?? claimed ?? DeviceIdFormat.ToDisplayId(id);

    private void Raise(Call call, string? notice = null)
    {
        var info = call.ToInfo(Offers, notice);
        RaiseInOrder(() => Changed?.Invoke(this, info));
    }

    private void RaiseInOrder(Action raise) =>
        _raising = _raising.ContinueWith(_ => raise(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    /// <summary>One after another, so canceling can't overtake the call it cancels.</summary>
    private void Send<T>(Member member, string type, T payload) =>
        member.Sending = SendAfterAsync(member.Sending, member.Session, type, payload);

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
            // If the session is gone the person goes with it; otherwise the timers settle it.
            LogSendFailed(_logger, type, session.RemoteDeviceId, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Call {CallId}: ringing {Count} devices")]
    private static partial void LogStarted(ILogger logger, Guid callId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Call {CallId}: call from {DeviceId}, {Count} others")]
    private static partial void LogIncoming(ILogger logger, Guid callId, Guid deviceId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Call {CallId}: {DeviceId} is out. {Reason}")]
    private static partial void LogRemoved(ILogger logger, Guid callId, Guid deviceId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Call {CallId}: ended. {Reason}")]
    private static partial void LogEnded(ILogger logger, Guid callId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Couldn't send {Type} to {DeviceId}: {Reason}")]
    private static partial void LogSendFailed(ILogger logger, string type, Guid deviceId, string reason);

    private sealed class Member(PeerSession session, string name)
    {
        private ITimer? _timer;

        public Guid Id => Session.RemoteDeviceId;

        public PeerSession Session { get; } = session;

        public string Name { get; } = name;

        public CallStage Stage { get; set; } = CallStage.Ringing;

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
    }

    private sealed class Call(Guid id, Guid? inviterId, string? groupId)
    {
        public Guid Id { get; } = id;

        public Guid? InviterId { get; } = inviterId;

        public string? GroupId { get; } = groupId;

        public bool Video { get; set; }

        /// <summary>This person made the call or answered it.</summary>
        public bool IsIn { get; set; }

        public bool HasConnected { get; set; }

        public bool IsOver { get; set; }

        public string? EndText { get; set; }

        public bool IsMissed { get; set; }

        /// <summary>One means it was only ever a call between two, and is worded that way.</summary>
        public int MostMembers { get; set; }

        public List<Member> Members { get; } = [];

        public Dictionary<Guid, string> Unreachable { get; } = [];

        public CallStage Stage =>
            IsOver ? CallStage.Ended
            : HasConnected ? CallStage.Connected
            : IsIn && (InviterId is not null || Members.Any(m => m.Stage != CallStage.Ringing)) ? CallStage.Connecting
            : CallStage.Ringing;

        public Member? Find(Guid id) => Members.Find(m => m.Id == id);

        /// <summary>Only on the session the person was reached on.</summary>
        public Member? Find(PeerSession session) => Members.Find(m => ReferenceEquals(m.Session, session));

        public void StopTimers() => Members.ForEach(m => m.StopTimer());

        public CallInfo ToInfo(Func<Member, bool> offers, string? notice = null) => new(
            Id,
            InviterId,
            GroupId,
            Video,
            Stage,
            [.. Members.Select(m => new CallMember(m.Id, m.Name, m.Stage, offers(m)))],
            [.. Unreachable.Values],
            notice,
            EndText,
            IsMissed);
    }
}
