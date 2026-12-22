using System.Collections.Generic;
using System.Linq;
using Grpc.Core;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;

namespace Maple2.Server.Tests.Game.Manager;

// A World server that was just restarted, or is busy, fails single calls. A party this session could not read then is
// asked for again, until it is there, the World says there is none, or the tries are used up.
public class PartyReloadTests {
    private const int PartyId = 5;
    private const byte Joined = 2;
    private const byte Load = 9;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private long leaderId;
    private long otherId;
    private PartyInfo? held;
    private bool partyFails;
    private readonly HashSet<long> unread = [];

    [SetUp]
    public void Login() {
        test = new TestGameSession();
        test.Start();
        leaderId = session.CharacterId + 100;
        otherId = session.CharacterId + 200;
        unread.Clear();
        partyFails = false;
        test.World.AddPlayer(session.AccountId, session.CharacterId, session.PlayerName);
        test.World.AddPlayer(session.AccountId + 100, leaderId, "leader");
        test.World.AddPlayer(session.AccountId + 200, otherId, "other");
        test.World.OnPlayerInfo = id => {
            if (unread.Contains(id)) {
                throw Down();
            }
        };
        held = new PartyInfo {
            Id = PartyId,
            LeaderCharacterId = leaderId,
            LeaderName = "leader",
            CreationTime = 1000,
        };
        foreach (long id in new[] { leaderId, session.CharacterId, otherId }) {
            held.Members.Add(new PartyInfo.Types.Member { CharacterId = id, JoinTime = 1000 });
        }
        test.World.PartyInfoWorld = _ => partyFails ? throw Down() : new PartyInfoResponse { Party = held };
        test.TakeSent();
    }

    private static RpcException Down() => new(new Status(StatusCode.Unavailable, "down"));

    private byte[] SentParty() => test.TakeSent()
        .Where(packet => TestGameSession.Op(packet) == SendOp.Party)
        .Select(packet => packet[2]).ToArray();

    private void AssertWhole() {
        Assert.That(session.Party.Party, Is.Not.Null);
        Assert.That(session.Party.Party!.Members.Keys, Is.EquivalentTo(new[] { leaderId, session.CharacterId, otherId }));
        Assert.That(session.Party.ReloadPending, Is.False);
    }

    [Test]
    public void Login_LeaderNotRead_LoadsThePartyLater() {
        unread.Add(leaderId);
        session.Party = new PartyManager(test.World, session);
        Assert.That(session.Party.Party, Is.Null);
        Assert.That(test.TakeSent(), Is.Empty, "a login says nothing while the party is still asked for");
        Assert.That(session.Scheduler.Count, Is.EqualTo(1));

        unread.Clear();
        session.Party.RunPendingReload();

        AssertWhole();
        Assert.That(SentParty(), Is.EqualTo(new[] { Load }));
    }

    [Test]
    public void Login_PartyNotAnswered_LogsInAndLoadsThePartyLater() {
        partyFails = true;
        Assert.DoesNotThrow(() => session.Party = new PartyManager(test.World, session));
        session.Party.RunPendingReload(); // still down
        Assert.That(session.Party.Party, Is.Null);
        Assert.That(session.Party.ReloadPending, Is.True);

        partyFails = false;
        session.Party.RunPendingReload();

        AssertWhole();
        Assert.That(SentParty(), Is.EqualTo(new[] { Load }));
    }

    [Test]
    public void Login_MemberNotRead_JoinsOnceRead() {
        unread.Add(otherId);
        session.Party = new PartyManager(test.World, session);
        Assert.That(session.Party.Party!.Members.Keys, Is.EquivalentTo(new[] { leaderId, session.CharacterId }));
        session.Party.RunPendingReload(); // still not read
        Assert.That(SentParty(), Is.EqualTo(new[] { Load }));

        unread.Clear();
        session.Party.RunPendingReload();

        AssertWhole();
        Assert.That(SentParty(), Is.EqualTo(new[] { Joined }));
    }

    [Test]
    public void Moved_PartyNotAnswered_LoadsThePartyLater() {
        session.Party = new PartyManager(test.World, session);
        test.TakeSent();
        partyFails = true;
        session.Party.LoadMoved(PartyId);
        Assert.That(session.Party.Party, Is.Null);

        partyFails = false;
        session.Party.RunPendingReload();

        AssertWhole();
        Assert.That(SentParty(), Is.EqualTo(new[] { Load }));
    }

    // Parties are not stored: the restarted World has none, and the player is told nothing.
    [Test]
    public void Reload_WorldHasNoParty_Ends() {
        partyFails = true;
        session.Party = new PartyManager(test.World, session);
        partyFails = false;
        held = null;

        session.Party.RunPendingReload();

        Assert.That(session.Party.Party, Is.Null);
        Assert.That(session.Party.ReloadPending, Is.False);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void Reload_WorldStaysDown_EndsWithServerNotFound() {
        partyFails = true;
        session.Party = new PartyManager(test.World, session);
        int tries = 0;
        while (session.Party.ReloadPending && tries < 100) {
            session.Party.RunPendingReload();
            tries++;
        }

        Assert.That(tries, Is.EqualTo(5));
        Assert.That(test.TakeSent().Select(System.Convert.ToHexString),
            Is.EqualTo(new[] { System.Convert.ToHexString(PartyManager.WorldDown().ToArray()) }));
    }

    // A party left before the reload is not filled up by it, and the reload does not run any more.
    [Test]
    public void Reload_PartyLeftBefore_IsDropped() {
        unread.Add(otherId);
        session.Party = new PartyManager(test.World, session);
        Assert.That(session.Party.ReloadPending, Is.True);

        session.Party.RemoveParty();

        Assert.That(session.Party.ReloadPending, Is.False);
    }
}
