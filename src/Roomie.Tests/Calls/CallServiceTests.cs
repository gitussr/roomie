using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Roomie.Core.Calls;
using Roomie.Core.Connections;
using Roomie.Core.Discovery;
using Roomie.Core.Protocol;
using Roomie.Core.Trust;
using Roomie.Infrastructure.Identity;
using Roomie.Network.Calls;
using Roomie.Network.Connections;
using Roomie.Network.Discovery;

namespace Roomie.Tests.Calls;

public sealed class CallServiceTests : IDisposable
{
    private const string Sdp = "v=0\r\no=- 1 2 IN IP4 127.0.0.1\r\n";
    private static readonly string[] CallCapabilities = [RmpCapabilities.Text, RmpCapabilities.Calls];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "roomie-tests", Guid.NewGuid().ToString("N"));

    public CallServiceTests() => Directory.CreateDirectory(_root);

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
    [InlineData(RmpMessageTypes.CallInvite, """{"callId":"6f0c1f0e-7a55-4a58-9a3e-0d6d3f0b9f10","video":true}""", true)]
    [InlineData(RmpMessageTypes.CallInvite, """{"callId":"00000000-0000-0000-0000-000000000000","video":true}""", false)]
    [InlineData(RmpMessageTypes.CallInvite, """{"callId":"6f0c1f0e-7a55-4a58-9a3e-0d6d3f0b9f10"}""", false)]
    [InlineData(RmpMessageTypes.CallEnd, """{"callId":"6f0c1f0e-7a55-4a58-9a3e-0d6d3f0b9f10","reason":"busy"}""", true)]
    [InlineData(RmpMessageTypes.CallEnd, """{"callId":"6f0c1f0e-7a55-4a58-9a3e-0d6d3f0b9f10","reason":"whatever"}""", false)]
    [InlineData(RmpMessageTypes.CallSignal, """{"callId":"6f0c1f0e-7a55-4a58-9a3e-0d6d3f0b9f10","kind":"offer","sdp":"v=0 x"}""", true)]
    [InlineData(RmpMessageTypes.CallSignal, """{"callId":"6f0c1f0e-7a55-4a58-9a3e-0d6d3f0b9f10","kind":"other","sdp":"v=0 x"}""", false)]
    [InlineData(RmpMessageTypes.CallSignal, """{"callId":"6f0c1f0e-7a55-4a58-9a3e-0d6d3f0b9f10","kind":"offer","sdp":"<b>"}""", false)]
    public void Messages_MustHaveTheRightShape(string type, string json, bool valid)
    {
        using var document = JsonDocument.Parse(json);
        var refusal = RmpMessagePolicy.Check(type, document.RootElement, isTrusted: true, CallCapabilities.ToHashSet());
        Assert.Equal(valid ? null : RmpErrorCodes.InvalidFrame, refusal?.Code);
        Assert.Equal(RmpErrorCodes.PeerNotTrusted, RmpMessagePolicy.Check(type, document.RootElement, isTrusted: false, CallCapabilities.ToHashSet())?.Code);
    }

    [Fact]
    public void ADescriptionThatIsTooLong_IsRefused() =>
        Assert.Equal(RmpPayloadCheck.TooLarge, CallProtocol.CheckSignal(SessionPayloads.ToElement(
            new CallSignalPayload(Guid.NewGuid(), CallSignalKinds.Offer, "v=0" + new string('a', CallProtocol.MaxSdpLength)))));

    [Fact]
    public async Task ACall_RingsIsAnsweredExchangesSignals_AndEndsOnBothSides()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await ConnectAsync(alice, bob);

        Assert.Null(alice.Calls.Start(bob.Id, video: true));
        var incoming = await StageAsync(bob, CallStage.Ringing);
        Assert.True(incoming is { IsIncoming: true, Video: true });
        Assert.Equal(alice.Id, incoming.PeerId);

        // Nothing about sound or picture may leave before it's answered.
        bob.Calls.SendSignal(incoming.CallId, CallSignalKinds.Answer, Sdp);
        alice.Calls.SendSignal(incoming.CallId, CallSignalKinds.Offer, Sdp);

        bob.Calls.Accept(incoming.CallId, video: false);
        await StageAsync(alice, CallStage.Connecting);
        Assert.False(bob.Calls.Current!.Video);
        Assert.Empty(alice.Signals);
        Assert.Empty(bob.Signals);

        alice.Calls.SendSignal(incoming.CallId, CallSignalKinds.Offer, Sdp);
        alice.Calls.SendSignal(incoming.CallId, CallSignalKinds.Offer, Sdp + "again");
        await WaitUntil(() => bob.Signals.Count == 1);
        bob.Calls.SendSignal(incoming.CallId, CallSignalKinds.Answer, Sdp);
        await WaitUntil(() => alice.Signals.Count == 1);
        Assert.Equal(new CallSignal(incoming.CallId, CallSignalKinds.Offer, Sdp), bob.Signals.Single());

        alice.Calls.MarkConnected(incoming.CallId);
        bob.Calls.MarkConnected(incoming.CallId);
        bob.Calls.HangUp(incoming.CallId);
        var ended = await StageAsync(alice, CallStage.Ended);
        Assert.Equal("Call ended", ended.EndText);
        Assert.False(ended.IsMissed);
        await WaitUntil(() => alice.Seen.Count == 4 && bob.Seen.Count == 4);
        CallStage[] order = [CallStage.Ringing, CallStage.Connecting, CallStage.Connected, CallStage.Ended];
        Assert.Equal(order, alice.Seen.Select(c => c.Stage));
        Assert.Equal(order, bob.Seen.Select(c => c.Stage));
        Assert.Single(bob.Signals);

        // And the next one works.
        Assert.Null(bob.Calls.Start(alice.Id, video: false));
        await StageAsync(alice, CallStage.Ringing);
    }

    [Fact]
    public async Task Declining_IsToldToTheCaller_AndIsntAMissedCall()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await ConnectAsync(alice, bob);
        alice.Calls.Start(bob.Id, video: true);

        bob.Calls.HangUp((await StageAsync(bob, CallStage.Ringing)).CallId);

        Assert.Equal("Call declined", (await StageAsync(alice, CallStage.Ended)).EndText);
        Assert.False(bob.Calls.Current!.IsMissed);
    }

    [Fact]
    public async Task CancelingAtOnce_NeverLeavesTheOtherSideRinging()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await ConnectAsync(alice, bob);

        for (var i = 0; i < 5; i++)
        {
            Assert.Null(alice.Calls.Start(bob.Id, video: true));
            var id = alice.Calls.Current!.CallId;
            alice.Calls.HangUp(id);
            await WaitUntil(() => bob.Calls.Current is { Stage: CallStage.Ended } call && call.CallId == id);
            Assert.True(bob.Calls.Current!.IsMissed);
        }
    }

    [Fact]
    public async Task AnUnansweredCall_StopsByItself_AndIsMissed()
    {
        var options = new CallOptions { RingTime = TimeSpan.FromMilliseconds(400) };
        await using var alice = await StartAsync("Alice", options: options);
        await using var bob = await StartAsync("Bob");
        await ConnectAsync(alice, bob);
        alice.Calls.Start(bob.Id, video: true);

        Assert.Equal("No answer", (await StageAsync(alice, CallStage.Ended)).EndText);
        Assert.True((await StageAsync(bob, CallStage.Ended)).IsMissed);
    }

    [Fact]
    public async Task ACallThatNeverConnects_EndsOnBothSides()
    {
        await using var alice = await StartAsync("Alice", options: new CallOptions { ConnectTime = TimeSpan.FromMilliseconds(400) });
        await using var bob = await StartAsync("Bob");
        await ConnectAsync(alice, bob);
        alice.Calls.Start(bob.Id, video: true);
        bob.Calls.Accept((await StageAsync(bob, CallStage.Ringing)).CallId, video: true);

        Assert.Contains("couldn't connect", (await StageAsync(alice, CallStage.Ended)).EndText, StringComparison.Ordinal);
        await StageAsync(bob, CallStage.Ended);
    }

    [Fact]
    public async Task SomeoneInACall_IsBusyToEveryoneElse()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await using var carol = await StartAsync("Carol");
        await ConnectAsync(alice, bob);
        await ConnectAsync(carol, bob);
        alice.Calls.Start(bob.Id, video: true);
        var first = await StageAsync(bob, CallStage.Ringing);
        bob.Calls.Accept(first.CallId, video: true);

        carol.Calls.Start(bob.Id, video: true);

        Assert.Equal("They're in another call", (await StageAsync(carol, CallStage.Ended)).EndText);
        Assert.Equal(first.CallId, bob.Calls.Current!.CallId);
        Assert.True(bob.Calls.Current.IsActive);
        Assert.Equal("You're already in a call.", bob.Calls.Start(carol.Id, video: true));

        // Knowing the call's ID isn't enough to end it.
        Assert.True(carol.Connections.TryGetSession(bob.Id, out var session));
        await session.SendAsync(RmpMessageTypes.CallEnd, SessionPayloads.ToElement(new CallEndPayload(first.CallId, CallEndReasons.HungUp)));
        await Task.Delay(300);
        Assert.True(bob.Calls.Current.IsActive);
    }

    [Fact]
    public async Task CallingEachOtherAtOnce_BecomesOneCall()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await ConnectAsync(alice, bob);

        for (var i = 0; i < 5; i++)
        {
            await Task.WhenAll(Task.Run(() => alice.Calls.Start(bob.Id, video: true)), Task.Run(() => bob.Calls.Start(alice.Id, video: true)));

            // If one was quick enough to ring, the other's start was refused, and someone has to answer as usual.
            await WaitUntil(() => alice.Calls.Current?.CallId == bob.Calls.Current?.CallId);
            foreach (var node in new[] { alice, bob })
            {
                if (node.Calls.Current is { IsIncoming: true, Stage: CallStage.Ringing } ringing)
                {
                    node.Calls.Accept(ringing.CallId, video: true);
                }
            }

            await WaitUntil(() => alice.Calls.Current!.Stage == CallStage.Connecting && bob.Calls.Current!.Stage == CallStage.Connecting);
            Assert.NotEqual(alice.Calls.Current!.IsIncoming, bob.Calls.Current!.IsIncoming);
            alice.Calls.HangUp(alice.Calls.Current.CallId);
            await StageAsync(bob, CallStage.Ended);
        }
    }

    [Fact]
    public async Task LosingTheConnection_EndsTheCall()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await ConnectAsync(alice, bob);
        alice.Calls.Start(bob.Id, video: true);
        await StageAsync(bob, CallStage.Ringing);

        await alice.Connections.DisconnectAsync(bob.Id);

        await StageAsync(alice, CallStage.Ended);
        Assert.True((await StageAsync(bob, CallStage.Ended)).IsMissed);
        Assert.Equal("This device is offline, so you can't call it.", alice.Calls.Start(bob.Id, video: true));
    }

    [Fact]
    public async Task RingingAgainAndAgain_IsLimited()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob", options: new CallOptions { MaxInvites = 2 });
        await ConnectAsync(alice, bob);
        for (var i = 0; i < 2; i++)
        {
            alice.Calls.Start(bob.Id, video: true);
            await StageAsync(bob, CallStage.Ringing);
            alice.Calls.HangUp(alice.Calls.Current!.CallId);
            await StageAsync(bob, CallStage.Ended);
        }

        var last = bob.Calls.Current!.CallId;
        alice.Calls.Start(bob.Id, video: true);
        Assert.Equal("They're in another call", (await StageAsync(alice, CallStage.Ended)).EndText);
        Assert.Equal(last, bob.Calls.Current.CallId);
    }

    [Fact]
    public async Task AnOlderDevice_CantBeCalled()
    {
        await using var alice = await StartAsync("Alice");
        await using var old = await StartAsync("Old", [RmpCapabilities.Text]);
        await ConnectAsync(alice, old);

        Assert.False(alice.Calls.CanCall(old.Id));
        Assert.Contains("newer version", alice.Calls.Start(old.Id, video: true), StringComparison.Ordinal);
        Assert.Null(alice.Calls.Current);
    }

    private static async Task<CallInfo> StageAsync(Node node, CallStage stage)
    {
        await WaitUntil(() => node.Calls.Current?.Stage == stage, () => $"wanted {stage}, saw {string.Join(" | ", node.Seen)}");
        return node.Calls.Current!;
    }

    private static async Task ConnectAsync(Node a, Node b)
    {
        a.Trust.Trust(new TrustedPeer(b.Id, "B", b.Identity.Identity.CertificateFingerprint, DateTimeOffset.UtcNow));
        b.Trust.Trust(new TrustedPeer(a.Id, "A", a.Identity.Identity.CertificateFingerprint, DateTimeOffset.UtcNow));
        a.Sees(b);
        b.Sees(a);

        // The smaller device ID dials by itself. Dialing here too would sometimes make two connections, and dropping the
        // spare one moments later ends a call started on it.
        await WaitUntil(() => a.Connections.GetInfo(b.Id).State == PeerConnectionState.ConnectedTrusted && b.Connections.GetInfo(a.Id).State == PeerConnectionState.ConnectedTrusted);
    }

    private static async Task WaitUntil(Func<bool> condition, Func<string>? describe = null)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(20))
            {
                Assert.Fail($"Timed out waiting for the condition: {describe?.Invoke()}");
            }

            await Task.Delay(20);
        }
    }

    private async Task<Node> StartAsync(string name, IReadOnlyList<string>? capabilities = null, CallOptions? options = null)
    {
        var identity = new DeviceIdentityStore(Path.Combine(_root, Guid.NewGuid().ToString("N"), "identity"));
        identity.LoadOrCreate(name);
        var registry = new PeerRegistry(TimeSpan.FromMinutes(1));
        var trust = new InMemoryTrustStore();
        var connections = new ConnectionManager(identity, identity, new StaticInterfaces(), registry, trust,
            new ConnectionOptions
            {
                Port = 0,
                AppVersion = "0.17.0",
                Capabilities = capabilities ?? CallCapabilities,
                MaintenanceInterval = TimeSpan.FromMilliseconds(20),
                ReconnectDelays = [TimeSpan.FromHours(1)],
                LargerIdDialDelay = TimeSpan.FromHours(1),
            },
            TimeProvider.System, NullLogger<ConnectionManager>.Instance);
        var calls = new CallService(connections, options ?? new CallOptions(), TimeProvider.System, NullLogger<CallService>.Instance);
        await connections.StartAsync(CancellationToken.None);
        await WaitUntil(() => connections.ListeningEndPoints.Count == 1);
        return new Node(identity, registry, trust, connections, calls);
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

    private sealed class Node : IAsyncDisposable
    {
        private readonly PeerRegistry _registry;

        public Node(DeviceIdentityStore identity, PeerRegistry registry, InMemoryTrustStore trust, ConnectionManager connections, CallService calls)
        {
            Identity = identity;
            _registry = registry;
            Trust = trust;
            Connections = connections;
            Calls = calls;
            calls.Changed += (_, call) => Seen.Enqueue(call);
            calls.SignalReceived += (_, signal) => Signals.Enqueue(signal);
        }

        public DeviceIdentityStore Identity { get; }

        public InMemoryTrustStore Trust { get; }

        public ConnectionManager Connections { get; }

        public CallService Calls { get; }

        public ConcurrentQueue<CallInfo> Seen { get; } = [];

        public ConcurrentQueue<CallSignal> Signals { get; } = [];

        public Guid Id => Identity.Identity.DeviceId;

        public void Sees(Node other) => _registry.Observe(
            new DiscoveryPacket(DiscoveryPacketType.Announce, other.Id, other.Identity.Identity.Username, other.Connections.ListeningEndPoints[0].Port, "0.17.0"),
            IPAddress.Loopback,
            DateTimeOffset.UtcNow);

        public async ValueTask DisposeAsync()
        {
            Calls.Dispose();
            await Connections.StopAsync(CancellationToken.None);
            Connections.Dispose();
            Identity.Dispose();
        }
    }
}
