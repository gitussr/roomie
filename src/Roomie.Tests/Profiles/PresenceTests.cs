using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Roomie.Core.Connections;
using Roomie.Core.Discovery;
using Roomie.Core.Profiles;
using Roomie.Core.Protocol;
using Roomie.Core.Trust;
using Roomie.Infrastructure.Identity;
using Roomie.Network.Connections;
using Roomie.Network.Discovery;
using Roomie.Network.Profiles;

namespace Roomie.Tests.Profiles;

public sealed class PresenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "roomie-tests", Guid.NewGuid().ToString("N"));

    public PresenceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData(false, false, 0, PresenceStatus.Available)]
    [InlineData(false, false, 299, PresenceStatus.Available)]
    [InlineData(false, false, 300, PresenceStatus.Away)]
    [InlineData(false, true, 0, PresenceStatus.Away)]
    [InlineData(true, false, 0, PresenceStatus.Busy)]
    [InlineData(true, true, 9000, PresenceStatus.Busy)]
    public void Status_ComesFromTheChoice_TheLockAndTheIdleTime(bool busy, bool locked, int idleSeconds, PresenceStatus expected) =>
        Assert.Equal(expected, PresenceProtocol.Decide(busy, locked, TimeSpan.FromSeconds(idleSeconds)));

    [Theory]
    [InlineData(PresenceStatus.Available, "available")]
    [InlineData(PresenceStatus.Away, "away")]
    [InlineData(PresenceStatus.Busy, "busy")]
    public void EveryStatus_SurvivesTheWire(PresenceStatus status, string word)
    {
        var payload = SessionPayloads.ToElement(PresenceProtocol.ToPayload(status));

        Assert.Equal($"{{\"status\":\"{word}\"}}", payload.GetRawText());
        Assert.True(PresenceProtocol.TryRead(payload, out var read));
        Assert.Equal(status, read);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"status":null}""")]
    [InlineData("""{"status":"Busy"}""")]
    [InlineData("""{"status":2}""")]
    [InlineData("""{"status":"busy","note":"x"}""")]
    [InlineData("[]")]
    public void AnythingElse_IsMalformed(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(RmpPayloadCheck.Malformed, PresenceProtocol.Check(document.RootElement));
    }

    [Fact]
    public void AStatus_NeedsAPairedDevice_AndTheCapability()
    {
        var payload = SessionPayloads.ToElement(PresenceProtocol.ToPayload(PresenceStatus.Busy));
        var capable = new HashSet<string> { RmpCapabilities.Presence };

        Assert.Equal(RmpErrorCodes.PeerNotTrusted, RmpMessagePolicy.Check(RmpMessageTypes.Presence, payload, isTrusted: false, capable)?.Code);
        Assert.Equal(RmpErrorCodes.UnsupportedMessage, RmpMessagePolicy.Check(RmpMessageTypes.Presence, payload, isTrusted: true, new HashSet<string>())?.Code);
        Assert.Null(RmpMessagePolicy.Check(RmpMessageTypes.Presence, payload, isTrusted: true, capable));
    }

    [Fact]
    public async Task AStatus_ReachesAPairedDevice_WhenItConnects_AndChangesFollow()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        Pair(alice, bob);
        alice.Presence.SetOwn(PresenceStatus.Busy);

        await ConnectAsync(alice, bob);
        await WaitUntil(() => bob.Presence.Of(alice.Id) == PresenceStatus.Busy);
        Assert.Equal(PresenceStatus.Available, alice.Presence.Of(bob.Id));

        alice.Presence.SetOwn(PresenceStatus.Away);
        await WaitUntil(() => bob.Presence.Of(alice.Id) == PresenceStatus.Away);
        alice.Presence.SetOwn(PresenceStatus.Available);
        await WaitUntil(() => bob.Presence.Of(alice.Id) == PresenceStatus.Available);
    }

    [Fact]
    public async Task ManyQuickChanges_EndOnTheLastOne()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        Pair(alice, bob);
        await ConnectAsync(alice, bob);

        for (var i = 0; i < 100; i++)
        {
            alice.Presence.SetOwn(i % 2 == 0 ? PresenceStatus.Away : PresenceStatus.Available);
        }

        alice.Presence.SetOwn(PresenceStatus.Busy);
        await WaitUntil(() => bob.Presence.Of(alice.Id) == PresenceStatus.Busy);

        // Nothing sent earlier may arrive afterwards and undo it.
        await Task.Delay(300);
        Assert.Equal(PresenceStatus.Busy, bob.Presence.Of(alice.Id));
    }

    [Fact]
    public async Task AStatus_EndsWithItsSession()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        Pair(alice, bob);
        alice.Presence.SetOwn(PresenceStatus.Busy);
        await ConnectAsync(alice, bob);
        await WaitUntil(() => bob.Presence.Of(alice.Id) == PresenceStatus.Busy);

        await bob.Connections.DisconnectAsync(alice.Id);
        Assert.Equal(PresenceStatus.Available, bob.Presence.Of(alice.Id));

        await WaitUntil(() => !alice.Connections.GetInfo(bob.Id).IsConnected);
        alice.Presence.SetOwn(PresenceStatus.Away);
        await ConnectAsync(alice, bob);
        await WaitUntil(() => bob.Presence.Of(alice.Id) == PresenceStatus.Away);
    }

    [Fact]
    public async Task AnUnpairedDevice_IsToldNothing_UntilPairingFinishes()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        alice.Presence.SetOwn(PresenceStatus.Busy);
        await ConnectAsync(alice, bob, PeerConnectionState.ConnectedUntrusted);
        await Task.Delay(300);
        Assert.Equal(PresenceStatus.Available, bob.Presence.Of(alice.Id));

        Pair(alice, bob);
        Assert.True(bob.Connections.TryGetSession(alice.Id, out var bobSide));
        bob.Connections.MarkTrusted(bobSide);
        Assert.True(alice.Connections.TryGetSession(bob.Id, out var aliceSide));
        alice.Connections.MarkTrusted(aliceSide);

        await WaitUntil(() => bob.Presence.Of(alice.Id) == PresenceStatus.Busy);
    }

    [Fact]
    public async Task AnOlderDevice_IsSentNothing_AndCountsAsAvailable()
    {
        await using var alice = await StartAsync("Alice");
        await using var old = await StartAsync("Old", [RmpCapabilities.Text]);
        Pair(alice, old);
        await ConnectAsync(alice, old);

        alice.Presence.SetOwn(PresenceStatus.Busy);
        old.Presence.SetOwn(PresenceStatus.Busy);
        await Task.Delay(300);

        Assert.Equal(PresenceStatus.Available, old.Presence.Of(alice.Id));
        Assert.Equal(PresenceStatus.Available, alice.Presence.Of(old.Id));
        Assert.Equal(PeerConnectionState.ConnectedTrusted, alice.Connections.GetInfo(old.Id).State);
    }

    private static void Pair(Node a, Node b)
    {
        a.Trust.Trust(new TrustedPeer(b.Id, "B", b.Identity.Identity.CertificateFingerprint, DateTimeOffset.UtcNow));
        b.Trust.Trust(new TrustedPeer(a.Id, "A", a.Identity.Identity.CertificateFingerprint, DateTimeOffset.UtcNow));
    }

    private static async Task ConnectAsync(Node a, Node b, PeerConnectionState expected = PeerConnectionState.ConnectedTrusted)
    {
        a.Sees(b);
        b.Sees(a);
        // Only the smaller device ID, which also dials by itself, so there is one connection. With two, the spare one can
        // outlive a test that disconnects on purpose.
        var (dialer, other) = string.CompareOrdinal(a.Id.ToString("D"), b.Id.ToString("D")) < 0 ? (a, b) : (b, a);
        await dialer.Connections.ConnectAsync(other.Id);
        await WaitUntil(() => a.Connections.GetInfo(b.Id).State == expected && b.Connections.GetInfo(a.Id).State == expected);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(20))
            {
                Assert.Fail("Timed out waiting for the condition.");
            }

            await Task.Delay(20);
        }
    }

    private async Task<Node> StartAsync(string name, IReadOnlyList<string>? capabilities = null)
    {
        var identity = new DeviceIdentityStore(Path.Combine(_root, Guid.NewGuid().ToString("N"), "identity"));
        identity.LoadOrCreate(name);
        var registry = new PeerRegistry(TimeSpan.FromMinutes(1));
        var trust = new InMemoryTrustStore();
        var connections = new ConnectionManager(identity, identity, new StaticInterfaces(), registry, trust,
            new ConnectionOptions
            {
                Port = 0,
                AppVersion = "0.16.0",
                Capabilities = capabilities ?? [RmpCapabilities.Text, RmpCapabilities.Presence],
                MaintenanceInterval = TimeSpan.FromMilliseconds(20),
                ReconnectDelays = [TimeSpan.FromHours(1)],
                LargerIdDialDelay = TimeSpan.FromHours(1),
            },
            TimeProvider.System, NullLogger<ConnectionManager>.Instance);
        var presence = new PresenceService(connections, NullLogger<PresenceService>.Instance);
        await connections.StartAsync(CancellationToken.None);
        await WaitUntil(() => connections.ListeningEndPoints.Count == 1);
        return new Node(identity, registry, trust, connections, presence);
    }

    private sealed class StaticInterfaces : ILanInterfaceProvider
    {
        public event EventHandler? InterfacesChanged
        {
            add { }
            remove { }
        }

        public IReadOnlyList<LanInterface> GetEligibleInterfaces() => [new LanInterface("lo", "Loopback", new Ipv4Subnet(IPAddress.Loopback, 8))];
    }

    private sealed class Node(DeviceIdentityStore identity, PeerRegistry registry, InMemoryTrustStore trust, ConnectionManager connections, PresenceService presence) : IAsyncDisposable
    {
        public DeviceIdentityStore Identity { get; } = identity;

        public InMemoryTrustStore Trust { get; } = trust;

        public ConnectionManager Connections { get; } = connections;

        public PresenceService Presence { get; } = presence;

        public Guid Id => Identity.Identity.DeviceId;

        public void Sees(Node other) => registry.Observe(
            new DiscoveryPacket(DiscoveryPacketType.Announce, other.Id, other.Identity.Identity.Username, other.Connections.ListeningEndPoints[0].Port, "0.16.0"),
            IPAddress.Loopback,
            DateTimeOffset.UtcNow);

        public async ValueTask DisposeAsync()
        {
            Presence.Dispose();
            await Connections.StopAsync(CancellationToken.None);
            Connections.Dispose();
            Identity.Dispose();
        }
    }
}
