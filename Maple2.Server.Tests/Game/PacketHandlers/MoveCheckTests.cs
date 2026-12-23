using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;
using Maple2.Tools.VectorMath;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The position checks as a session runs them (MoveCheck): what is refused by default, on foot and on a mount, and that a
// refused player is put back with one move.
public class MoveCheckTests {
    private static readonly RideMetadataSpeed Speed = new(5.25f, 8f, 10f, 3.5f);

    private static int Moves(TestGameSession test) => test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.UserMoveByPortal);

    [Test]
    public void AMountBeyondItsSpeed_IsPutBack() {
        TestGameSession test = RideSpeedTests.Start(Speed);
        RideSpeedTests.Sync(test, 0, 1000);
        RideSpeedTests.Sync(test, 2600, 1500);
        Assert.That(test.Session.Player.Position.X, Is.EqualTo(2600).Within(0.1f), "a fast ride's own way");
        Assert.That(Moves(test), Is.Zero);

        RideSpeedTests.Sync(test, 9000, 1600);
        Assert.That(test.Session.Player.Position.X, Is.LessThan(2700), "not passed on");
        Assert.That(Moves(test), Is.EqualTo(1));
    }

    [Test]
    public void APlayerOnFootBeyondTheBound_IsPutBack() {
        TestGameSession test = SyncNumberTests.Start();
        SyncNumberTests.UserSync(test, 0, 100);
        test.TakeSent();
        SyncNumberTests.UserSync(test, 0, 5000);
        Assert.That(test.Session.Player.Position.X, Is.EqualTo(100).Within(0.1f));
        Assert.That(Moves(test), Is.EqualTo(1));
    }

    [Test]
    public void APlaceFarOutsideTheMap_IsRefusedAtOnce() {
        TestGameSession test = SyncNumberTests.Start();
        typeof(MapEntityMetadata).GetField("<BoundingBox>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(test.Session.Field.Entities, new Prism(new BoundingBox(new Vector2(-3000, -3000), new Vector2(3000, 3000)), -1000, 5000));
        FieldManager field = test.Session.Field;
        Assert.Multiple(() => {
            Assert.That(field.FarOutside(Vector3.Zero), Is.False);
            Assert.That(field.FarOutside(new Vector3(12_900, 0, 0)), Is.False, "a waiting room beside the map");
            Assert.That(field.FarOutside(new Vector3(0, 0, -30_000)), Is.False, "a fall is another rule's");
            Assert.That(field.FarOutside(new Vector3(0, -13_100, 0)), Is.True);
            Assert.That(field.FarOutside(new Vector3(0, 0, 14_100)), Is.True);
            Assert.That(field.FarOutside(new Vector3(float.NaN, 0, 0)), Is.True);
        });

        // Even within the grace time of a move by the server.
        test.Session.Player.Moves.ServerMoved(Environment.TickCount64);
        test.TakeSent();
        SyncNumberTests.UserSync(test, 0, 20_000);
        Assert.That(test.Session.Player.Position.X, Is.EqualTo(0).Within(0.1f));
        Assert.That(Moves(test), Is.EqualTo(1));
    }

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // A field without its constructor: the tables the check looks in.
    private static TestGameSession StartWithNpcs(params (int Id, Vector3 Position)[] mobs) {
        TestGameSession test = SyncNumberTests.Start();
        FieldManager field = test.Session.Field!;
        var table = new ConcurrentDictionary<int, FieldNpc>();
        foreach ((int id, Vector3 position) in mobs) {
            var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
            typeof(Actor<Npc>).GetField("<Transform>k__BackingField", Any)!.SetValue(npc, new Transform { Position = position });
            typeof(Actor<Npc>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(npc, id);
            table[id] = npc;
        }
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(field, table);
        typeof(FieldManager).GetField("<Npcs>k__BackingField", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(field, new ConcurrentDictionary<string, FieldBreakable>());
        return test;
    }

    private static bool Takes(TestGameSession test, int tick, float x, ActorState state = ActorState.Walk, int holds = 0, string? mapObject = null) {
        var sync = new StateSync { State = state, Position = new Vector3(x, 0, 0) };
        if (holds != 0) {
            sync.Flags |= StateSync.Flag.Flag6;
            sync.Flag6Unknown1 = holds;
        }
        if (mapObject != null) {
            sync.Flags |= StateSync.Flag.Flag5;
            sync.Flag5Unknown2 = mapObject;
        }
        return MoveCheck.Takes(test.Session, [sync], [tick], Log.Logger);
    }

    // The first place on an npc is measured like any other: naming one is no way across the map.
    [Test]
    public void AHoldOnAFarNpc_IsPutBack() {
        TestGameSession test = StartWithNpcs((71, new Vector3(9000, 0, 0)), (72, new Vector3(200, 0, 0)));
        Assert.That(Takes(test, 1000, 0), Is.True);
        Assert.That(Takes(test, 1100, 9000, ActorState.Hold, 71), Is.False);
        Assert.That(Moves(test), Is.EqualTo(1));
        Assert.That(Takes(test, 1200, 200, ActorState.Hold, 72), Is.True);
        Assert.That(Takes(test, 1300, 2900, ActorState.Hold, 72), Is.True, "carried by it as fast as it goes");
        Assert.That(Takes(test, 1400, 6500, ActorState.Hold, 71), Is.False, "from one npc to the next");
    }

    // The server has the player follow its npc along a path: the client puts it at the npc.
    [Test]
    public void APlayerTheServerLeads_GoesWithItsNpc() {
        TestGameSession test = StartWithNpcs((73, new Vector3(5000, 0, 0)));
        Assert.That(Takes(test, 1000, 0), Is.True);
        Assert.That(Takes(test, 1100, 5000, ActorState.TriggerFollowNpc), Is.False, "nobody leads it");
        test.Session.Player.ServerLeads(test.Session.Field!.Mobs[73]);
        Assert.That(Takes(test, 1200, 5000, ActorState.TriggerFollowNpc), Is.True);
        Assert.That(Takes(test, 1300, 5100), Is.True, "and walks on from there");
    }

    // A boss's push of 1,800 units a second on top of the player's walk, with no hit to say so.
    [TestCase(true)]
    [TestCase(false)]
    public void ASkillThatPushesThePlayer_IsKnown(bool pushes) {
        TestGameSession test = StartWithNpcs((74, Vector3.Zero));
        var motion = new SkillMetadataMotionProperty("", 1, 0, false, PushSpeed: 1800, PushReach: 3000);
        if (pushes) test.Session.Field!.ForceZones.Add(test.Session.Field.Mobs[74], motion, Environment.TickCount64);
        bool taken = true;
        for (int i = 0; i <= 10; i++) {
            taken &= Takes(test, 1000 + i * 100, i * 215);
        }
        Assert.That(taken, Is.EqualTo(pushes));
    }

    [Test]
    public void APush_EndsWithItsSkill_AndReachesNoFarther() {
        TestGameSession test = StartWithNpcs((75, Vector3.Zero));
        ForceZones zones = test.Session.Field!.ForceZones;
        var motion = new SkillMetadataMotionProperty("", 1, 0, false, PushSpeed: 700, PushReach: 1000);
        zones.Add(test.Session.Field.Mobs[75], motion, 1000);
        zones.Add(test.Session.Field.Mobs[75], motion, 2000); // its next motion
        Assert.That(zones.SpeedAt(new Vector3(900, 0, 0), 2100), Is.EqualTo(700));
        Assert.That(zones.SpeedAt(new Vector3(5000, 0, 0), 2100), Is.Zero);
        zones.End(75, 3000);
        Assert.That(zones.SpeedAt(new Vector3(900, 0, 0), 5000), Is.EqualTo(700), "its positions are on their way");
        Assert.That(zones.SpeedAt(new Vector3(900, 0, 0), 6000), Is.Zero);
        Assert.That(zones.SpeedAt(new Vector3(900, 0, 0), 5000 - 2000), Is.EqualTo(700), "a line that stood still");
    }

    // The client's word that it stands on a map object counts for one the map has there, at the object's speed.
    [Test]
    public void OnlyAMovingObjectOfTheMap_CarriesThePlayer() {
        TestGameSession test = StartWithNpcs();
        FieldManager field = test.Session.Field!;
        var actor = new BreakableActor(true, 0, 0, 0, 0, Vector3.Zero, Vector3.Zero, MoveDistance: 6000, MoveDuration: 2);
        var table = (ConcurrentDictionary<string, FieldBreakable>) typeof(FieldManager).GetField("fieldBreakables", Any)!.GetValue(field)!;
        table["tram"] = new FieldBreakable(field, 1, "tram", actor);
        StateSync On(string name, float x) => new() { Flags = StateSync.Flag.Flag5, Flag5Unknown2 = name, Position = new Vector3(x, 0, 0) };
        Assert.Multiple(() => {
            Assert.That(field.ObjectSpeed(On("tram", 3000)), Is.EqualTo(3000));
            Assert.That(field.ObjectSpeed(On("tram", 20_000)), Is.Zero);
            Assert.That(field.ObjectSpeed(On("none", 0)), Is.Zero);
        });
        for (int i = 0; i <= 20; i++) {
            Assert.That(Takes(test, 1000 + i * 100, i * 300, mapObject: "tram"), Is.True, $"at {i}");
        }
    }

    // A line for the log: the character's id, the map, the state and the distance, and no name.
    [Test]
    public void TheLogLine_NamesTheIdNotTheName() {
        TestGameSession test = StartWithNpcs();
        var sink = new Lines();
        using Logger logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        test.Session.Player.Value.Character.Name = "SomeName";
        MoveCheck.Takes(test.Session, [new StateSync { State = ActorState.Walk }], [1000], logger);
        MoveCheck.Takes(test.Session, [new StateSync { State = ActorState.Walk, Position = new Vector3(5000, 0, 0) }], [1100], logger);
        LogEvent line = sink.Events.Single();
        Assert.That(line.Properties.Keys, Is.SupersetOf(new[] { "Finding", "Answer", "MapId", "CharacterId", "State", "Distance", "Count" }));
        Assert.That(line.Properties.Keys.Any(key => key.Contains("Player") || key.Contains("Account")), Is.False);
        Assert.That(line.Properties["CharacterId"].ToString(), Is.EqualTo(test.Session.CharacterId.ToString()));
        Assert.That(line.Properties["Distance"].ToString(), Is.EqualTo("5000"));
        Assert.That(line.RenderMessage(), Does.Not.Contain("SomeName"));
    }

    private sealed class Lines : ILogEventSink {
        public readonly List<LogEvent> Events = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    // Each position of each player on foot asks all of this: nothing is made for it.
    [Test]
    public void APositionOnFoot_AllocatesNothing() {
        TestGameSession test = StartWithNpcs((76, Vector3.Zero));
        test.Session.Field!.ForceZones.Add(test.Session.Field.Mobs[76], new SkillMetadataMotionProperty("", 1, 0, false, PushSpeed: 500, PushReach: 1000), 0);
        StateSync[] syncs = [new StateSync { State = ActorState.Walk }];
        int[] ticks = [0];
        void Go(int from, int count) {
            for (int i = from; i < from + count; i++) {
                ticks[0] = i * 16;
                MoveCheck.Takes(test.Session, syncs, ticks, Log.Logger);
            }
        }
        Go(0, 20_000); // the lists have their full length
        long before = GC.GetAllocatedBytesForCurrentThread();
        var clock = Stopwatch.StartNew();
        Go(20_000, 5000);
        TestContext.Out.WriteLine($"{clock.Elapsed.TotalMicroseconds / 5000:F2} us, {(GC.GetAllocatedBytesForCurrentThread() - before) / 5000f:F1} bytes a position");
        Assert.That((GC.GetAllocatedBytesForCurrentThread() - before) / 5000, Is.LessThan(8));
    }
}
