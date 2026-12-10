using System;
using System.Collections.Generic;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;

namespace Maple2.Server.Tests.Game.Pvp;

// The way out of a Maple Survival field. The client leaves on its own: the result window's exit (survivalgameresultdialog.cpp:
// 157, 201-212) and the observer window's leave timer (survivalobserverdialog.cpp:94-105, 10 s after the game's
// finish) send RequestMoveField 1. The survival map is a type 15 map with no return field of its own, so the leave takes
// the player back to the field it came from, and is served only to a character that no longer plays: one that fell, or
// any character once the game ended. A character still playing, or one in the field before the game starts, has no leave.
public class SurvivalLeaveTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private const int ReturnMap = 2000001;

    // The saved return map, a known map: ReturnMapId reads its limits.
    private static MapMetadata ReturnMapData() =>
        TestGameSession.Map(ReturnMap) with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true) };

    private static MapMetadata SurvivalMap() {
        MapMetadata map = TestGameSession.Map(82000000);
        return map with { Property = map.Property with { Type = MapType.SurvivalSolo } };
    }

    // Three players in one survival field; the game is started when asked.
    private static (TestGameSession[] Players, FieldManager Field) Field(bool start) {
        MapMetadata map = SurvivalMap();
        var a = new TestGameSession();
        a.AddMap(map);
        a.Start();
        a.EnterMap(map);
        a.Session.Player.Value.Character.ReturnMaps.Push(ReturnMap);
        FieldManager field = a.Session.Field!;
        // The map the players came from: the saved return map the leave goes to.
        a.AddMap(ReturnMapData());
        typeof(FieldManager).GetField(nameof(FieldManager.Widgets))!.SetValue(field, new Dictionary<string, Maple2.Server.Game.Model.Widget.Widget>());
        var players = new List<TestGameSession> { a };
        for (int i = 1; i < 3; i++) {
            var other = new TestGameSession(a.Options);
            other.AddMap(map, ReturnMapData());
            other.Start();
            other.Session.Player.Value.Character.ReturnMaps.Push(ReturnMap);
            typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(other.Session.Player, i + 1);
            field.Players[i + 1] = other.Session.Player;
            other.Session.Field = field;
            players.Add(other);
        }
        if (start) {
            field.StartSurvival();
        }
        return (players.ToArray(), field);
    }

    // The map the leave moves the player to, or null when it is refused.
    private static int? Leave(TestGameSession player) {
        player.TakeSent();
        int before = player.World.Moves.Count;
        // The test host has no field factory: on the instanced Game server the move to the return field goes to the World
        // (GameSession.PrepareFieldInternal), which the test host records.
        FieldInfo instanced = typeof(GameServer).GetField("_instancedContent", BindingFlags.Static | BindingFlags.NonPublic)!;
        object? was = instanced.GetValue(null);
        instanced.SetValue(null, true);
        try {
            new MoveFieldHandler().Handle(player.Session, TestGameSession.Packet(writer => writer.WriteByte(1)));
        } finally {
            instanced.SetValue(null, was);
        }
        return player.World.Moves.Count == before ? null : player.World.Moves[^1].MapId;
    }

    [Test]
    public void AFallenParticipant_CanLeaveWhileTheGameRuns() {
        (TestGameSession[] players, FieldManager field) = Field(start: true);
        field.Survival!.Death(players[1].Session.Player);
        Assert.Multiple(() => {
            Assert.That(field.Survival.Ended, Is.False);
            Assert.That(Leave(players[1]), Is.EqualTo(ReturnMap), "the result window's exit of a fallen participant");
            Assert.That(Leave(players[0]), Is.Null, "a participant still playing has no leave");
        });
    }

    [Test]
    public void AfterTheGameEnded_EveryCharacterCanLeave() {
        (TestGameSession[] players, FieldManager field) = Field(start: true);
        field.Survival!.Death(players[1].Session.Player);
        field.Survival.Death(players[2].Session.Player);
        Assert.Multiple(() => {
            Assert.That(field.Survival.Ended, Is.True);
            Assert.That(Leave(players[0]), Is.EqualTo(ReturnMap), "the winner");
            Assert.That(Leave(players[2]), Is.EqualTo(ReturnMap), "a watcher: the leave timer after the finish");
        });
    }

    // Before the game starts the field has no game (the lobby): the survival map type offers no leave elsewhere either.
    [Test]
    public void BeforeTheGameStarts_NoOneCanLeave() {
        (TestGameSession[] players, FieldManager field) = Field(start: false);
        Assert.Multiple(() => {
            Assert.That(field.Survival, Is.Null);
            Assert.That(Leave(players[0]), Is.Null);
            Assert.That(Leave(players[1]), Is.Null);
        });
    }
}
