using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Trigger;
using Maple2.Server.Game.Trigger.Helpers;
using Maple2.Server.Game.Util;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// Where a player entering the home OX quiz stadium arrives. The map's portals and stage box are the stadium's own
// (portal 1 the stage's centre with a 300 spread, portal 99 the spectator spot outside the stage box 105): the script
// hands out the game records to box 105 at its start and ends the game when no one stands there, so an entrant has
// to arrive inside it. The host and other visitors arrive at the spectator spot.
public class UgcOxEntryTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int StageBoxId = 105;
    private const int Tries = 100;

    private TestGameSession test = null!;
    private FieldManager Field => test.Session.Field!;
    private TriggerBox stage = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(UgcOxRules.StadiumMapId));
        FieldEntryTests.Complete(Field);
        FieldEntryTests.Prepare(test.Session);

        // The portals as the stadium's map data has them (MS2Portal 1 and 99).
        var portals = new Dictionary<int, Portal> {
            [1] = StadiumPortal(1, new Vector3(-300, 150, 1050)),
            [99] = StadiumPortal(99, new Vector3(-300, -1050, 1050)),
        };
        typeof(MapEntityMetadata).GetField("<Portals>k__BackingField", Any)!.SetValue(Field.Entities, portals);
        // The stage box (the map's MS2TriggerBox 105): 2400 by 1200 by 600 around (-300, 150, 1200).
        stage = new TriggerBox(new Ms2TriggerBox(new Vector3(-300, 150, 1200), new Vector3(2400, 1200, 600), StageBoxId, true));
        typeof(TriggerCollection).GetField(nameof(TriggerCollection.Boxes), Any)!.SetValue(Field.TriggerObjects,
            new Dictionary<int, TriggerBox> { [StageBoxId] = stage });
        test.TakeSent();
    }

    private static Portal StadiumPortal(int id, Vector3 position) {
        return new Portal(id, 0, 0, default, default, position, new Vector3(0, 0, 180), new Vector3(200, 200, 250), 0, 300,
            false, false, false, new Vector3(0, 0, 100), "0", "0");
    }

    // Where the field entry puts a player sent to the stadium for this kind of entry (SpawnPlayer's portal spot).
    private Vector3 Arrive(UgcOxEnter enter) {
        return FieldManager.PortalArrival(Field.Entities.Portals[UgcOxRules.EntryPortalId(enter)]);
    }

    [TestCase(UgcOxEnter.New)]
    [TestCase(UgcOxEnter.Rejoin)]
    public void Entrant_ArrivesInsideTheStageBox(UgcOxEnter enter) {
        for (int i = 0; i < Tries; i++) {
            Vector3 spot = Arrive(enter);
            Assert.That(stage.Contains(spot), Is.True, $"{enter} arrived at {spot}");
        }
    }

    [Test]
    public void Host_ArrivesAtTheSpectatorSpot() {
        for (int i = 0; i < Tries; i++) {
            Vector3 spot = Arrive(UgcOxEnter.Host);
            Assert.That(stage.Contains(spot), Is.False, $"the host arrived at {spot}");
            Assert.That(spot.Y, Is.InRange(-1350f, -750f));
        }
    }

    // The script's start_mini_game (box 105): the entrant on the stage gets its record, the host at the spectator spot
    // does not.
    [Test]
    public void StartMiniGame_GivesTheEntrantARecordAndTheHostNone() {
        TestGameSession host = AddVisitor(2, Arrive(UgcOxEnter.Host));
        test.Session.Player.Position = Arrive(UgcOxEnter.New);
        Field.Players[test.Session.Player.ObjectId] = test.Session.Player;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);

        var owner = (FieldTrigger) RuntimeHelpers.GetUninitializedObject(typeof(FieldTrigger));
        GC.SuppressFinalize(owner);
        typeof(FieldEntity<TriggerModel>).GetField("<Field>k__BackingField", Any)!.SetValue(owner, Field);
        typeof(FieldEntity<TriggerModel>).GetField("<Value>k__BackingField", Any)!.SetValue(owner, new TriggerModel(1, "main", Vector3.Zero, Vector3.Zero));
        TriggerContext context = TriggerTestBase.UninitializedContext(owner);

        context.StartMiniGame(StageBoxId, UgcOxRules.MaxRounds, "oxquiz_ugc", true);

        Assert.Multiple(() => {
            Assert.That(test.Session.MiniGameRecord, Is.Not.Null);
            Assert.That(host.Session.MiniGameRecord, Is.Null);
        });
    }

    // A second player in the stadium (a host or visitor): its own session, registered in the field at the position.
    private TestGameSession AddVisitor(int objectId, Vector3 position) {
        var visitor = new TestGameSession(test.Options);
        visitor.Start();
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(visitor.Session.Player, objectId);
        visitor.Session.Field = Field;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(visitor.Session.Player, Field);
        visitor.Session.Player.Position = position;
        Field.Players[objectId] = visitor.Session.Player;
        return visitor;
    }

    // The event as the host sees it: the entrant (the test's own player) and a second entrant in, the host id apart.
    private UgcOxEvent NewEvent(bool start) {
        var ox = new UgcOxEvent(1, 100, "Host", 0, new UgcOxRules.Settings(0, 20, 50));
        ox.Enter(test.Session.CharacterId, _ => true);
        ox.Enter(test.Session.CharacterId + 1000, _ => true);
        if (start) {
            Assert.That(ox.Start(), Is.True);
        }
        return ox;
    }

    private void Place(Vector3 position) {
        Field.Players[test.Session.Player.ObjectId] = test.Session.Player;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        test.Session.Player.Position = position;
    }

    // The host's resurrect (c2s 18): a fallen entrant, in the pit or at the spectator spot, goes back onto the stage.
    [TestCase(false)]
    [TestCase(true)]
    public void Resurrect_PutsAnEntrantOffTheStageBackInsideIt(bool inThePit) {
        Vector3 spectator = Arrive(UgcOxEnter.Host);
        Place(inThePit ? new Vector3(-300, 150, 450) : spectator);
        Assert.That(stage.Contains(test.Session.Player.Position), Is.False);

        HomeActionHandler.ResurrectFallen(Field, NewEvent(start: true));

        Assert.That(stage.Contains(test.Session.Player.Position), Is.True, $"the entrant stands at {test.Session.Player.Position}");
    }

    [Test]
    public void Resurrect_DoesNothingBeforeTheStartOrAfterTheEnd() {
        Vector3 away = Arrive(UgcOxEnter.Host);
        Place(away);
        UgcOxEvent welcome = NewEvent(start: false);
        HomeActionHandler.ResurrectFallen(Field, welcome);
        Assert.That(test.Session.Player.Position, Is.EqualTo(away), "before the start");
        Assert.That(test.Session.MiniGameRecord, Is.Null);

        UgcOxEvent ended = NewEvent(start: true);
        ended.Settle([], refundAll: false);
        Assert.That(ended.Phase, Is.EqualTo(UgcOxPhase.Ended));
        HomeActionHandler.ResurrectFallen(Field, ended);
        Assert.That(test.Session.Player.Position, Is.EqualTo(away), "after the end");
        Assert.That(test.Session.MiniGameRecord, Is.Null);
    }

    [Test]
    public void Resurrect_LeavesAnEntrantOnTheStageWhereItStands() {
        Vector3 onStage = Arrive(UgcOxEnter.New);
        Place(onStage);

        HomeActionHandler.ResurrectFallen(Field, NewEvent(start: true));

        Assert.That(test.Session.Player.Position, Is.EqualTo(onStage));
        Assert.That(test.Session.MiniGameRecord, Is.Null, "an entrant who never fell keeps what it has");
    }

    [Test]
    public void Resurrect_LeavesTheHostAndOtherVisitorsAlone() {
        Vector3 spectator = Arrive(UgcOxEnter.Host);
        Place(Arrive(UgcOxEnter.New));
        TestGameSession host = AddVisitor(2, spectator);
        TestGameSession visitor = AddVisitor(3, spectator);
        var ox = new UgcOxEvent(1, host.Session.CharacterId, "Host", 0, new UgcOxRules.Settings(0, 20, 50));
        ox.Enter(test.Session.CharacterId, _ => true);
        ox.Enter(test.Session.CharacterId + 1000, _ => true);
        Assert.That(ox.Enter(host.Session.CharacterId, _ => true), Is.EqualTo(UgcOxEnter.Host));
        Assert.That(ox.Start(), Is.True);

        HomeActionHandler.ResurrectFallen(Field, ox);

        Assert.Multiple(() => {
            Assert.That(host.Session.Player.Position, Is.EqualTo(spectator));
            Assert.That(visitor.Session.Player.Position, Is.EqualTo(spectator));
            Assert.That(host.Session.MiniGameRecord, Is.Null);
            Assert.That(visitor.Session.MiniGameRecord, Is.Null);
        });
    }

    // The round's end took the losers' records (EndMiniGameRound): a revived entrant counts again for the next result.
    [Test]
    public void Resurrect_GivesTheRevivedEntrantAFreshRecord() {
        Place(Arrive(UgcOxEnter.Host));
        test.Session.MiniGameRecord = null;

        HomeActionHandler.ResurrectFallen(Field, NewEvent(start: true));

        MiniGameUserRecord? record = test.Session.MiniGameRecord;
        Assert.That(record, Is.Not.Null);
        Assert.Multiple(() => {
            Assert.That(record!.CharacterId, Is.EqualTo(test.Session.CharacterId));
            Assert.That(record.TotalRounds, Is.EqualTo(UgcOxRules.MaxRounds));
            Assert.That(record.ShowResult, Is.True);
            Assert.That(record.GameName, Is.EqualTo(UgcOxRules.MiniGameName));
        });
    }

    [Test]
    public void Resurrect_KeepsTheRecordAnEntrantStillHas() {
        Place(Arrive(UgcOxEnter.Host));
        MiniGameUserRecord own = TriggerContext.NewMiniGameRecord(test.Session.CharacterId, UgcOxRules.MaxRounds, UgcOxRules.MiniGameName, true);
        test.Session.MiniGameRecord = own;

        HomeActionHandler.ResurrectFallen(Field, NewEvent(start: true));

        Assert.That(test.Session.MiniGameRecord, Is.SameAs(own));
    }
}
