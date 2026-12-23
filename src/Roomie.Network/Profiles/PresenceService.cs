using Microsoft.Extensions.Logging;
using Roomie.Core.Profiles;
using Roomie.Core.Protocol;
using Roomie.Network.Connections;

namespace Roomie.Network.Profiles;

/// <summary>
/// Tells paired devices whether this person is available, away or busy, and remembers what they say (architecture.md
/// §15). A status belongs to the session it came on and is never saved, so a lost connection can't leave an old one behind.
/// </summary>
public sealed partial class PresenceService : IDisposable
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

    private readonly ConnectionManager _connections;
    private readonly ILogger<PresenceService> _logger;
    private readonly IDisposable _registration;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, (PeerSession Session, PresenceStatus Status)> _peers = [];
    private PresenceStatus _own;

    public PresenceService(ConnectionManager connections, ILogger<PresenceService> logger)
    {
        _connections = connections;
        _logger = logger;
        _registration = connections.Dispatcher.Register([RmpMessageTypes.Presence], HandleMessageAsync);
        connections.SessionOpened += OnSessionReady;
        connections.SessionTrusted += OnSessionReady;
    }

    /// <summary>This device's status or a paired one's changed. Raised on any thread.</summary>
    public event EventHandler? Changed;

    public PresenceStatus Own
    {
        get
        {
            lock (_gate)
            {
                return _own;
            }
        }
    }

    /// <summary>Sets this device's status and tells the devices connected now. Does nothing if it's the same.</summary>
    public void SetOwn(PresenceStatus status)
    {
        lock (_gate)
        {
            if (_own == status)
            {
                return;
            }

            _own = status;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        foreach (var info in _connections.Snapshot().Where(c => c.IsConnected))
        {
            if (_connections.TryGetSession(info.DeviceId, out var session))
            {
                _ = SendOwnAsync(session);
            }
        }
    }

    /// <summary>What a connected device last said. One that hasn't said, such as an older version, counts as available.</summary>
    public PresenceStatus Of(Guid deviceId)
    {
        if (!_connections.TryGetSession(deviceId, out var session))
        {
            return PresenceStatus.Available;
        }

        lock (_gate)
        {
            return _peers.TryGetValue(deviceId, out var known) && ReferenceEquals(known.Session, session)
                ? known.Status
                : PresenceStatus.Available;
        }
    }

    public void Dispose()
    {
        _registration.Dispose();
        _connections.SessionOpened -= OnSessionReady;
        _connections.SessionTrusted -= OnSessionReady;
    }

    private void OnSessionReady(object? sender, PeerSession session) => _ = SendOwnAsync(session);

    private async Task SendOwnAsync(PeerSession session)
    {
        if (!session.IsTrusted || !session.Supports(RmpCapabilities.Presence))
        {
            return;
        }

        try
        {
            // Two sends can overtake each other, so the one that finishes last checks that what it sent still holds.
            PresenceStatus sent;
            do
            {
                sent = Own;
                using var timeout = new CancellationTokenSource(SendTimeout);
                await session.SendAsync(RmpMessageTypes.Presence, SessionPayloads.ToElement(PresenceProtocol.ToPayload(sent)), timeout.Token).ConfigureAwait(false);
            }
            while (sent != Own);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
            // The next session sends it again.
            LogSendFailed(_logger, session.RemoteDeviceId, ex.Message);
        }
    }

    private ValueTask HandleMessageAsync(PeerSession session, RmpEnvelope message, CancellationToken cancellationToken)
    {
        if (!PresenceProtocol.TryRead(message.Payload, out var status))
        {
            return ValueTask.CompletedTask;
        }

        lock (_gate)
        {
            if (_peers.TryGetValue(session.RemoteDeviceId, out var known) && ReferenceEquals(known.Session, session) && known.Status == status)
            {
                return ValueTask.CompletedTask;
            }

            _peers[session.RemoteDeviceId] = (session, status);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Couldn't send this device's status to {DeviceId}: {Reason}")]
    private static partial void LogSendFailed(ILogger logger, Guid deviceId, string reason);
}
