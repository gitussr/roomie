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

    private const string Id = "6f0c1f0e-7a55-4a58-9a3e-0d6d3f0b9f10";
    private const string Two = """[{"id":"6f0c1f0e-7a55-4a58-9a3e-0d6d3f0b9f11","name":"A"},{"id":"6f0c1f0e-7a55-4a58-9a3e-0d6d3f0b9f12","name":"B"}]""";

    public static TheoryData<string, string, bool> Payloads() => new()
    {
        { RmpMessageTypes.CallInvite, $$"""{"callId":"{{Id}}","video":true,"isOngoing":false,"people":{{Two}}}""", true },
        { RmpMessageTypes.CallInvite, $$"""{"callId":"{{Id}}","video":true,"isOngoing":false,"people":{{Two}},"groupId":"g"}""", true },
        { RmpMessageTypes.CallInvite, $$"""{"callId":"{{Guid.Empty}}","video":true,"isOngoing":false,"people":{{Two}}}""", false },
        { RmpMessageTypes.CallInvite, $$"""{"callId":"{{Id}}","video":true,"isOngoing":false,"people":[]}""", false },
        { RmpMessageTypes.CallInvite, $$"""{"callId":"{{Id}}","video":true,"isOngoing":false,"people":[null,null]}""", false },
        { RmpMessageTypes.CallInvite, $$"""{"callId":"{{Id}}","video":true,"isOngoing":false,"people":[{"id":"{{Id}}","name":"A"},{"id":"{{Id}}","name":"A"}]}""", false },
        { RmpMessageTypes.CallAdd, $$"""{"callId":"{{Id}}","people":{{Two}}}""", true },
        { RmpMessageTypes.CallAdd, $$"""{"callId":"{{Id}}","people":[{"id":"{{Id}}","name":" not normal "}]}""", false },
        { RmpMessageTypes.CallJoin, $$"""{"callId":"{{Id}}"}""", true },
        { RmpMessageTypes.CallJoin, "{}", false },
        { RmpMessageTypes.CallEnd, $$"""{"callId":"{{Id}}","reason":"busy"}""", true },
        { RmpMessageTypes.CallEnd, $$"""{"callId":"{{Id}}","reason":"whatever"}""", false },
        { RmpMessageTypes.CallSignal, $$"""{"callId":"{{Id}}","kind":"offer","sdp":"v=0 x"}""", true },
        { RmpMessageTypes.CallSignal, $$"""{"callId":"{{Id}}","kind":"other","sdp":"v=0 x"}""", false },
        { RmpMessageTypes.CallSignal, $$"""{"callId":"{{Id}}","kind":"offer","sdp":"<b>"}""", false },
    };

    [Theory]
    [MemberData(nameof(Payloads))]
    public void Messages_MustHaveTheRightShape(string type, string json, bool valid)
    {
        using var document = JsonDocument.Parse(json);
        var refusal = RmpMessagePolicy.Check(type, document.RootElement, isTrusted: true, CallCapabilities.ToHashSet());
        Assert.Equal(valid ? null : RmpErrorCodes.InvalidFrame, refusal?.Code);
        Assert.Equal(RmpErrorCodes.PeerNotTrusted, RmpMessagePolicy.Check(type, document.RootElement, isTrusted: false, CallCapabilities.ToHashSet())?.Code);
    }

    [Fact]
    public void LimitsHold_AndAFullInviteFits()
    {
        Assert.Equal(RmpPayloadCheck.TooLarge, CallProtocol.CheckSignal(SessionPayloads.ToElement(
            new CallSignalPayload(Guid.NewGuid(), CallSignalKinds.Offer, "v=0" + new string('a', CallProtocol.MaxSdpLength)))));

        JsonElement Invite(int people) => SessionPayloads.ToElement(new CallInvitePayload(
            Guid.NewGuid(), true, true, Enumerable.Range(0, people).Select(_ => new CallPerson(Guid.NewGuid(), new string('\u0928', 32))).ToList(), new string('g', 64)));
        Assert.Null(RmpMessagePolicy.Check(RmpMessageTypes.CallInvite, Invite(CallProtocol.MaxPeople), true, CallCapabilities.ToHashSet()));
        Assert.NotNull(RmpMessagePolicy.Check(RmpMessageTypes.CallInvite, Invite(CallProtocol.MaxPeople + 1), true, CallCapabilities.ToHashSet()));
    }

    [Fact]
    public async Task ACallBetweenTwo_IsAnsweredExchangesSignals_AndEndsOnBothSides()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await ConnectAsync(alice, bob);

        Assert.Null(alice.Calls.Start([bob.Id], null, video: true));
        var incoming = await StageAsync(bob, CallStage.Ringing);
        Assert.True(incoming.IsIncoming && incoming.Video);
        Assert.Equal(alice.Id, incoming.InviterId);

        // Nothing about sound or picture may leave before it's answered.
        bob.Calls.SendSignal(incoming.CallId, alice.Id, CallSignalKinds.Answer, Sdp);
        alice.Calls.SendSignal(incoming.CallId, bob.Id, CallSignalKinds.Offer, Sdp);

        bob.Calls.Answer(incoming.CallId, video: false);
        await LinkedAsync(alice, bob);
        Assert.Empty(alice.Signals);
        Assert.Empty(bob.Signals);
        Assert.False(bob.Calls.Current!.Video);

        // Exactly one of the two offers, and only the first offer counts.
        var (offerer, answerer) = alice.Calls.Current!.Members[0].Offers ? (alice, bob) : (bob, alice);
        Assert.False(answerer.Calls.Current!.Members[0].Offers);
        offerer.Calls.SendSignal(incoming.CallId, answerer.Id, CallSignalKinds.Offer, Sdp);
        offerer.Calls.SendSignal(incoming.CallId, answerer.Id, CallSignalKinds.Offer, Sdp + "again");
        await WaitUntil(() => !answerer.Signals.IsEmpty);
        answerer.Calls.SendSignal(incoming.CallId, offerer.Id, CallSignalKinds.Answer, Sdp);
        await WaitUntil(() => !offerer.Signals.IsEmpty);
        Assert.Equal(new CallSignal(incoming.CallId, offerer.Id, CallSignalKinds.Offer, Sdp), Assert.Single(answerer.Signals));

        alice.Calls.MarkConnected(incoming.CallId, bob.Id);
        bob.Calls.MarkConnected(incoming.CallId, alice.Id);
        Assert.Equal(CallStage.Connected, bob.Calls.Current.Stage);
        bob.Calls.HangUp(incoming.CallId);
        Assert.Equal("Call ended", (await StageAsync(alice, CallStage.Ended)).EndText);
        Assert.False(alice.Calls.Current.IsMissed);

        // And the next one works.
        Assert.Null(bob.Calls.Start([alice.Id], null, video: false));
        await StageAsync(alice, CallStage.Ringing);
    }

    [Fact]
    public async Task AGroupCall_ConnectsEveryPair_AndGoesOnWhenTheCallerLeaves()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await using var carol = await StartAsync("Carol");
        await using var dave = await StartAsync("Dave");
        Node[] all = [alice, bob, carol, dave];
        await ConnectAsync(all);

        Assert.Null(alice.Calls.Start(all.Select(n => n.Id).ToList(), "group", video: true));
        foreach (var node in all.Skip(1))
        {
            var ringing = await StageAsync(node, CallStage.Ringing);
            Assert.Equal("group", ringing.GroupId);
            Assert.Equal(3, ringing.Members.Count);
        }

        // All at once, which is when joins cross on the way.
        await Task.WhenAll(all.Skip(1).Select(n => Task.Run(() => n.Calls.Answer(n.Calls.Current!.CallId, video: true))));
        await LinkedAsync(all);
        foreach (var a in all)
        {
            foreach (var b in all.Where(n => n != a))
            {
                Assert.NotEqual(OffersTo(a, b), OffersTo(b, a));
            }
        }

        alice.Calls.HangUp(alice.Calls.Current!.CallId);
        await LinkedAsync(bob, carol, dave);
        await WaitUntil(() => bob.Seen.Any(c => c.Notice == "Alice left"));
        bob.Calls.HangUp(bob.Calls.Current!.CallId);
        await LinkedAsync(carol, dave);
        carol.Calls.HangUp(carol.Calls.Current!.CallId);
        Assert.Equal("Everyone else has left the call", (await StageAsync(dave, CallStage.Ended)).EndText);
    }

    [Fact]
    public async Task SomeoneAdded_ReachesEveryone_AndCanComeBackAfterLeaving()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await using var carol = await StartAsync("Carol");
        await ConnectAsync(alice, bob, carol);
        alice.Calls.Start([bob.Id], null, video: true);
        bob.Calls.Answer((await StageAsync(bob, CallStage.Ringing)).CallId, video: true);
        await LinkedAsync(alice, bob);

        for (var i = 0; i < 3; i++)
        {
            bob.Calls.Add(bob.Calls.Current!.CallId, [carol.Id]);
            await StageAsync(carol, CallStage.Ringing);
            carol.Calls.Answer(carol.Calls.Current!.CallId, video: true);
            await LinkedAsync(alice, bob, carol);
            carol.Calls.HangUp(carol.Calls.Current.CallId);
            await LinkedAsync(alice, bob);
        }
    }

    [Fact]
    public async Task OneDecliningOrBusy_LeavesTheOthersCalling()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await using var carol = await StartAsync("Carol");
        await using var dave = await StartAsync("Dave");
        await using var erin = await StartAsync("Erin");
        await ConnectAsync(alice, bob, carol, dave, erin);
        dave.Calls.Start([erin.Id], null, video: false);
        await StageAsync(erin, CallStage.Ringing);

        alice.Calls.Start([bob.Id, carol.Id, dave.Id], null, video: true);
        await StageAsync(carol, CallStage.Ringing);
        bob.Calls.Answer((await StageAsync(bob, CallStage.Ringing)).CallId, video: true);
        carol.Calls.HangUp(carol.Calls.Current!.CallId);

        // Nobody is left waiting for Carol or Dave, on either computer.
        await LinkedAsync(alice, bob);
        await WaitUntil(() => alice.Seen.Any(c => c.Notice == "Carol declined") && alice.Seen.Any(c => c.Notice == "Dave is in another call"));
        Assert.False(carol.Calls.Current.IsMissed);
        Assert.True(dave.Calls.Current!.IsActive);
        Assert.Equal("You're already in a call.", bob.Calls.Start([carol.Id], null, video: true));
    }

    [Fact]
    public async Task PeopleNotPairedWithEachOther_AreNamed_AndTheRestConnects()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await using var carol = await StartAsync("Carol");
        await ConnectAsync(alice, bob);
        await ConnectAsync(alice, carol);
        alice.Calls.Start([bob.Id, carol.Id], null, video: true);
        await StageAsync(carol, CallStage.Ringing);
        bob.Calls.Answer((await StageAsync(bob, CallStage.Ringing)).CallId, video: true);
        carol.Calls.Answer(carol.Calls.Current!.CallId, video: true);

        await WaitUntil(() => alice.Calls.Current!.Members is { Count: 2 } members && members.All(m => m.Stage == CallStage.Connecting));
        Assert.Equal(["Carol"], bob.Calls.Current!.Unreachable);
        Assert.Equal(alice.Id, Assert.Single(bob.Calls.Current.Members).Id);
    }

    [Fact]
    public async Task CallingAGroupAlreadyInACall_JoinsIt()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await using var carol = await StartAsync("Carol");
        await ConnectAsync(alice, bob, carol);
        alice.Calls.Start([bob.Id, carol.Id], "group", video: true);
        await StageAsync(carol, CallStage.Ringing);
        bob.Calls.Answer((await StageAsync(bob, CallStage.Ringing)).CallId, video: true);
        carol.Calls.HangUp(carol.Calls.Current!.CallId);
        await LinkedAsync(alice, bob);
        var id = alice.Calls.Current!.CallId;

        Assert.Null(carol.Calls.Start([alice.Id, bob.Id], "group", video: false));

        await LinkedAsync(alice, bob, carol);
        Assert.Equal(id, carol.Calls.Current!.CallId);
        Assert.False(carol.Calls.Current.Video);
    }

    [Fact]
    public async Task SomeoneNotInTheGroup_CantJoinItsCallByClaimingToCallIt()
    {
        var options = new CallOptions { IsGroupMember = (_, _) => false };
        await using var alice = await StartAsync("Alice", options: options);
        await using var bob = await StartAsync("Bob", options: options);
        await using var mallory = await StartAsync("Mallory");
        await ConnectAsync(alice, bob, mallory);
        alice.Calls.Start([bob.Id], "group", video: true);
        bob.Calls.Answer((await StageAsync(bob, CallStage.Ringing)).CallId, video: true);
        await LinkedAsync(alice, bob);

        mallory.Calls.Start([alice.Id, bob.Id], "group", video: true);

        Assert.Equal("Everyone else has left the call", (await StageAsync(mallory, CallStage.Ended)).EndText);
        Assert.True(AreLinked(alice, bob));
    }

    [Fact]
    public async Task CallingAtOnce_BecomesOneCall()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await using var carol = await StartAsync("Carol");
        Node[] all = [alice, bob, carol];
        await ConnectAsync(all);

        for (var i = 0; i < 6; i++)
        {
            var group = i % 2 == 0 ? "group" : null;
            Node[] nodes = group is null ? [alice, bob] : all;
            await Task.WhenAll(nodes.Take(2).Select(n => Task.Run(() => n.Calls.Start(nodes.Where(o => o != n).Select(o => o.Id).ToList(), group, video: true))));

            // Whoever didn't call answers as usual. So does one of the callers, if the other was quick enough to ring first.
            await WaitUntil(() =>
            {
                foreach (var node in nodes)
                {
                    if (node.Calls.Current is { IsIncoming: true, Stage: CallStage.Ringing } ringing && nodes.All(n => n.Calls.Current?.CallId == ringing.CallId))
                    {
                        node.Calls.Answer(ringing.CallId, video: true);
                    }
                }

                return AreLinked(nodes);
            }, () => Describe(nodes));

            foreach (var node in nodes)
            {
                node.Calls.HangUp(node.Calls.Current!.CallId);
            }

            foreach (var node in nodes)
            {
                await StageAsync(node, CallStage.Ended);
            }
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("group")]
    public async Task CallingAtOnce_AsksFirst_IfSomeoneThisPersonDidntCallIsThere(string? groupId)
    {
        await using var bob = await StartAsync("Bob");
        await using var carol = await StartAsync("Carol");
        await using var alice = await StartAsync("Alice", options: new CallOptions { IsGroupMember = (_, id) => id == bob.Id });
        await ConnectAsync(alice, bob, carol);
        alice.Calls.Start([bob.Id], groupId, video: true);
        var own = alice.Calls.Current!.CallId;
        await StageAsync(bob, CallStage.Ringing);

        // Bob answers Alice's call with one of his own that has Carol in it. Alice's microphone mustn't open to Carol by itself.
        var id = Guid.NewGuid();
        Assert.True(bob.Connections.TryGetSession(alice.Id, out var session));
        await session.SendAsync(RmpMessageTypes.CallInvite, SessionPayloads.ToElement(new CallInvitePayload(
            id, true, true, [new CallPerson(bob.Id, "Bob"), new CallPerson(alice.Id, "Alice"), new CallPerson(carol.Id, "Carol")], groupId)));

        await WaitUntil(() => alice.Calls.Current!.CallId == id);
        Assert.True(alice.Calls.Current is { IsIncoming: true, Stage: CallStage.Ringing });

        // The window of the call it replaced has to hear that it ended, or it would stay open with the microphone on.
        await WaitUntil(() => alice.Seen.Any(c => c.CallId == own && c.Stage == CallStage.Ended));
    }

    [Fact]
    public async Task PeopleWhoCantBeReached_AreLimited()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await ConnectAsync(alice, bob);
        alice.Calls.Start([bob.Id], null, video: true);
        var id = (await StageAsync(bob, CallStage.Ringing)).CallId;
        bob.Calls.Answer(id, video: true);
        await LinkedAsync(alice, bob);

        Assert.True(bob.Connections.TryGetSession(alice.Id, out var session));
        for (var i = 0; i < 5; i++)
        {
            var strangers = Enumerable.Range(0, CallProtocol.MaxPeople).Select(_ => new CallPerson(Guid.NewGuid(), "Stranger")).ToList();
            await session.SendAsync(RmpMessageTypes.CallAdd, SessionPayloads.ToElement(new CallAddPayload(id, strangers)));
        }

        // Handled in order, so once this shows, so have the others.
        bob.Calls.HangUp(id);
        await StageAsync(alice, CallStage.Ended);
        Assert.Equal(CallProtocol.MaxPeople, alice.Calls.Current!.Unreachable.Count);
    }

    [Fact]
    public async Task CancelingAtOnce_NeverLeavesAnyoneRinging()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await using var carol = await StartAsync("Carol");
        await ConnectAsync(alice, bob, carol);

        for (var i = 0; i < 5; i++)
        {
            Assert.Null(alice.Calls.Start([bob.Id, carol.Id], null, video: true));
            var id = alice.Calls.Current!.CallId;
            alice.Calls.HangUp(id);
            foreach (var node in new[] { bob, carol })
            {
                await WaitUntil(() => node.Calls.Current is { Stage: CallStage.Ended } call && call.CallId == id);
                Assert.True(node.Calls.Current!.IsMissed);
            }
        }
    }

    [Fact]
    public async Task AnUnansweredCall_StopsByItself_AndIsMissed()
    {
        await using var alice = await StartAsync("Alice", options: new CallOptions { RingTime = TimeSpan.FromMilliseconds(400) });
        await using var bob = await StartAsync("Bob");
        await ConnectAsync(alice, bob);
        alice.Calls.Start([bob.Id], null, video: true);

        Assert.Equal("No answer", (await StageAsync(alice, CallStage.Ended)).EndText);
        Assert.True((await StageAsync(bob, CallStage.Ended)).IsMissed);
    }

    [Fact]
    public async Task OnePairThatNeverConnects_DoesntEndTheCallForOthers()
    {
        await using var alice = await StartAsync("Alice", options: new CallOptions { ConnectTime = TimeSpan.FromMilliseconds(700) });
        await using var bob = await StartAsync("Bob");
        await using var carol = await StartAsync("Carol");
        await ConnectAsync(alice, bob, carol);
        alice.Calls.Start([bob.Id, carol.Id], null, video: true);
        await StageAsync(carol, CallStage.Ringing);
        var id = (await StageAsync(bob, CallStage.Ringing)).CallId;
        bob.Calls.Answer(id, video: true);
        carol.Calls.Answer(id, video: true);
        await WaitUntil(() =>
        {
            alice.Calls.MarkConnected(id, bob.Id);
            return alice.Calls.Current!.Stage == CallStage.Connected;
        });

        await WaitUntil(() => alice.Calls.Current!.Members.Count == 1 && carol.Calls.Current!.Members.Count == 1);
        Assert.Equal(bob.Id, alice.Calls.Current!.Members[0].Id);
        Assert.Equal(bob.Id, carol.Calls.Current!.Members[0].Id);
        Assert.Equal(2, bob.Calls.Current!.Members.Count);
    }

    [Fact]
    public async Task OutsidersCantJoinEndOrAdd()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await using var carol = await StartAsync("Carol");
        await ConnectAsync(alice, bob, carol);
        alice.Calls.Start([bob.Id], null, video: true);
        var id = (await StageAsync(bob, CallStage.Ringing)).CallId;
        bob.Calls.Answer(id, video: true);
        await LinkedAsync(alice, bob);

        // Knowing the call's ID isn't enough.
        Assert.True(carol.Connections.TryGetSession(bob.Id, out var session));
        await session.SendAsync(RmpMessageTypes.CallJoin, SessionPayloads.ToElement(new CallJoinPayload(id)));
        await session.SendAsync(RmpMessageTypes.CallAdd, SessionPayloads.ToElement(new CallAddPayload(id, [new CallPerson(carol.Id, "Carol")])));
        await session.SendAsync(RmpMessageTypes.CallEnd, SessionPayloads.ToElement(new CallEndPayload(id, CallEndReasons.HungUp)));
        await Task.Delay(300);
        Assert.True(AreLinked(alice, bob));
    }

    [Fact]
    public async Task LosingTheConnection_EndsTheCall()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob");
        await ConnectAsync(alice, bob);
        alice.Calls.Start([bob.Id], null, video: true);
        await StageAsync(bob, CallStage.Ringing);

        await alice.Connections.DisconnectAsync(bob.Id);

        await StageAsync(alice, CallStage.Ended);
        Assert.True((await StageAsync(bob, CallStage.Ended)).IsMissed);
        Assert.Contains("can't be called", alice.Calls.Start([bob.Id], null, video: true), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RingingAgainAndAgain_IsLimited()
    {
        await using var alice = await StartAsync("Alice");
        await using var bob = await StartAsync("Bob", options: new CallOptions { MaxInvites = 2 });
        await ConnectAsync(alice, bob);
        for (var i = 0; i < 2; i++)
        {
            alice.Calls.Start([bob.Id], null, video: true);
            await StageAsync(bob, CallStage.Ringing);
            alice.Calls.HangUp(alice.Calls.Current!.CallId);
            await StageAsync(bob, CallStage.Ended);
        }

        var last = bob.Calls.Current!.CallId;
        alice.Calls.Start([bob.Id], null, video: true);
        Assert.Equal("They're in another call", (await StageAsync(alice, CallStage.Ended)).EndText);
        Assert.Equal(last, bob.Calls.Current.CallId);
    }

    [Fact]
    public async Task ADeviceWithTheFirstVersionOfCalls_CantBeCalled()
    {
        await using var alice = await StartAsync("Alice");
        await using var old = await StartAsync("Old", [RmpCapabilities.Text, "calls"]);
        await ConnectAsync(alice, old);

        Assert.False(alice.Calls.CanCall(old.Id));
        Assert.Contains("0.18.0", alice.Calls.Start([old.Id], null, video: true), StringComparison.Ordinal);
        Assert.Null(alice.Calls.Current);
    }

    private static bool OffersTo(Node from, Node to) => from.Calls.Current!.Members.Single(m => m.Id == to.Id).Offers;

    /// <summary>All are in the same call, with nobody else in it, and every pair has found each other.</summary>
    private static bool AreLinked(params Node[] nodes) => nodes.All(n =>
        n.Calls.Current is { IsActive: true } call
        && call.CallId == nodes[0].Calls.Current!.CallId
        && call.Members.Count == nodes.Length - 1
        && call.Members.All(m => m.Stage is CallStage.Connecting or CallStage.Connected));

    private static Task LinkedAsync(params Node[] nodes) => WaitUntil(() => AreLinked(nodes), () => Describe(nodes));

    private static string Describe(Node[] nodes) => string.Join("\n", nodes.Select(n =>
        $"{n.Identity.Identity.Username}: {n.Calls.Current?.CallId} {n.Calls.Current?.Stage} [{string.Join(", ", n.Calls.Current?.Members.Select(m => $"{m.Name} {m.Stage}") ?? [])}] {n.Calls.Current?.EndText}"));

    private static async Task<CallInfo> StageAsync(Node node, CallStage stage)
    {
        await WaitUntil(() => node.Calls.Current?.Stage == stage, () => $"wanted {stage}, saw {string.Join(" | ", node.Seen)}");
        return node.Calls.Current!;
    }

    private static async Task ConnectAsync(params Node[] nodes)
    {
        foreach (var a in nodes)
        {
            foreach (var b in nodes.Where(n => n != a))
            {
                a.Trust.Trust(new TrustedPeer(b.Id, b.Identity.Identity.Username, b.Identity.Identity.CertificateFingerprint, DateTimeOffset.UtcNow));
            }
        }

        // The smaller device ID dials by itself. Dialing here too would sometimes make two connections, and dropping the
        // spare one moments later ends a call started on it.
        foreach (var a in nodes)
        {
            foreach (var b in nodes.Where(n => n != a))
            {
                a.Sees(b);
            }
        }

        await WaitUntil(() => nodes.All(a => nodes.All(b => a == b || a.Connections.GetInfo(b.Id).State == PeerConnectionState.ConnectedTrusted)));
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
                AppVersion = "0.18.0",
                Capabilities = capabilities ?? CallCapabilities,
                MaintenanceInterval = TimeSpan.FromMilliseconds(20),
                ReconnectDelays = [TimeSpan.FromHours(1)],
                LargerIdDialDelay = TimeSpan.FromHours(1),
            },
            TimeProvider.System, NullLogger<ConnectionManager>.Instance);
        var calls = new CallService(connections, identity, trust, options ?? new CallOptions { IsGroupMember = (_, _) => true }, TimeProvider.System, NullLogger<CallService>.Instance);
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
            new DiscoveryPacket(DiscoveryPacketType.Announce, other.Id, other.Identity.Identity.Username, other.Connections.ListeningEndPoints[0].Port, "0.18.0"),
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
