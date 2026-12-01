using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Error;
using Maple2.Model.Enum;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.World.Service;

namespace Maple2.Server.Tests.Game;

// The run of a party's room gets its result (a clear or a fail): the channel tells World, which clears the party's
// room flag when the party still has this room set (World PartyManager.EndDungeonRoom). A room entered without a
// party asks nothing. The room ids are made up.
public class DungeonPartyRoomEndTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Room = 90000310;
    private const int PartyId = 41;
    private const int LobbyRoomId = 7001;

    private TestGameSession test = null!;
    private readonly List<PartyRequest> requests = [];

    private DungeonFieldManager Enter(int partyId) {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 90000311) with { GroupType = DungeonGroupType.normal };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.Start();
        DungeonRoomRecord record = test.EnterDungeon(room);
        record.UserResults[test.CharacterId] = test.Session.Dungeon.UserRecord!;
        var field = (DungeonFieldManager) test.Session.Field!;
        typeof(DungeonFieldManager).GetField("<PartyId>k__BackingField", Any)!.SetValue(field, partyId);
        typeof(FieldManager).GetField("<RoomId>k__BackingField", Any)!.SetValue(field, LobbyRoomId);
        requests.Clear();
        test.World.PartyWorld = request => {
            requests.Add(request.Clone());
            return new PartyResponse();
        };
        test.TakeSent();
        return field;
    }

    private PartyRequest.Types.DungeonRoomEnded[] Ended() =>
        requests.Where(request => request.DungeonRoomEnded != null).Select(request => request.DungeonRoomEnded).ToArray();

    [TestCase(DungeonState.Clear)]
    [TestCase(DungeonState.Fail)]
    public void TheResultOfAPartyRoomEndsTheRoomInWorld(DungeonState state) {
        DungeonFieldManager field = Enter(PartyId);

        field.ChangeState(state);

        PartyRequest.Types.DungeonRoomEnded[] ended = Ended();
        Assert.That(ended, Has.Length.EqualTo(1));
        Assert.That((ended[0].PartyId, ended[0].DungeonRoomId), Is.EqualTo((PartyId, LobbyRoomId)));
    }

    // A stage field of the room tells the lobby's room id, the id World set on the party.
    [Test]
    public void AStageFieldTellsTheLobbyRoom() {
        Enter(PartyId);
        DungeonFieldManager stage = test.AddRoomField(90000312);
        typeof(DungeonFieldManager).GetField("<PartyId>k__BackingField", Any)!.SetValue(stage, PartyId);
        typeof(FieldManager).GetField("<RoomId>k__BackingField", Any)!.SetValue(stage, LobbyRoomId + 1);
        stage.Players[test.Session.Player.ObjectId] = test.Session.Player;
        test.Session.Field = stage;

        stage.ChangeState(DungeonState.Clear);

        Assert.That(Ended().Select(ended => ended.DungeonRoomId), Is.EqualTo(new[] { LobbyRoomId }));
    }

    // A second result is ignored (TakesResult), and asks nothing again.
    [Test]
    public void ALaterResultAsksNothing() {
        DungeonFieldManager field = Enter(PartyId);
        typeof(DungeonFieldManager).GetField("resultLogger", Any)!.SetValue(field, Serilog.Log.Logger);
        field.ChangeState(DungeonState.Clear);
        requests.Clear();

        field.ChangeState(DungeonState.Fail);

        Assert.That(Ended(), Is.Empty);
    }

    // Another field of the room is taking the result at the same moment (its own thread): this field's result is
    // ignored, so the room's players are paid once. Before, both fields passed the check and both paid every player.
    [Test]
    public void AResultWhileAnotherFieldTakesOneIsIgnored() {
        DungeonFieldManager field = Enter(PartyId);
        typeof(DungeonFieldManager).GetField("resultLogger", Any)!.SetValue(field, Serilog.Log.Logger);
        Assert.That(field.DungeonRoomRecord.TryBeginResult(), Is.True);

        field.ChangeState(DungeonState.Clear);

        Assert.That((field.DungeonRoomRecord.State, Ended().Length), Is.EqualTo((DungeonState.None, 0)));
        Assert.That(test.TakeSentOps().Count(op => op == SendOp.DungeonReward), Is.Zero);

        // Once the other field is done, the room takes a result again.
        field.DungeonRoomRecord.EndResult();
        field.ChangeState(DungeonState.Clear);
        Assert.That((field.DungeonRoomRecord.State, Ended().Length), Is.EqualTo((DungeonState.Clear, 1)));
    }

    // The channel's field factory with the room's lobby (no dispose thread runs).
    private FieldManager.Factory Factory(DungeonFieldManager lobby) {
        var factory = (FieldManager.Factory) RuntimeHelpers.GetUninitializedObject(typeof(FieldManager.Factory));
        void Set(string name, object value) => typeof(FieldManager.Factory).GetField(name, Any)!.SetValue(factory, value);
        Set("logger", Serilog.Log.Logger);
        Set("dungeons", new ConcurrentDictionary<int, DungeonFieldManager> { [lobby.RoomId] = lobby });
        Set("subDungeonFields", new ConcurrentDictionary<int, DungeonFieldManager>());
        Set("<World>k__BackingField", test.World);
        if (lobby.RoomFields == null) {
            typeof(DungeonFieldManager).GetField(nameof(DungeonFieldManager.RoomFields), Any)!.SetValue(lobby, new ConcurrentDictionary<int, DungeonFieldManager>());
        }
        return factory;
    }

    // A room closed after its empty time with no result (everyone went out, or its time ran out) ends the party's
    // room too. Before, World kept it and the party's search was refused with error 43.
    [Test]
    public void AnEmptyRoomClosedWithoutAResultEndsTheRoomInWorld() {
        DungeonFieldManager field = Enter(PartyId);
        field.Players.Clear();
        // The test field has no thread to stop: as a lobby its time running out already closed (LobbyExpires).
        typeof(FieldManager).GetField("<Disposed>k__BackingField", Any)!.SetValue(field, true);

        Assert.That(Factory(field).DisposeEmptyDungeon(field), Is.EqualTo(MigrationError.ok));

        PartyRequest.Types.DungeonRoomEnded[] ended = Ended();
        Assert.That(ended, Has.Length.EqualTo(1));
        Assert.That((ended[0].PartyId, ended[0].DungeonRoomId), Is.EqualTo((PartyId, LobbyRoomId)));
    }

    // A room with a player inside stays, and its party keeps the room.
    [Test]
    public void ARoomWithAPlayerInsideIsNotClosed() {
        DungeonFieldManager field = Enter(PartyId);

        Assert.That(Factory(field).DisposeEmptyDungeon(field), Is.EqualTo(MigrationError.s_move_err_InsideDungeonUser));
        Assert.That(Ended(), Is.Empty);
    }

    [Test]
    public void ARoomWithoutAPartyAsksNothing() {
        DungeonFieldManager field = Enter(0);

        field.ChangeState(DungeonState.Clear);

        Assert.That(Ended(), Is.Empty);
    }
}
