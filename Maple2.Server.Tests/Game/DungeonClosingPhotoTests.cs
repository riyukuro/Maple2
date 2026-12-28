using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Tests.Core;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game;

// The closing photo of a room's result (RoomDungeon 10, UIDungeonClosingPhotoDialog::OnClosingPhotoPacket,
// uidungeonclosingphotodialog.cpp:377): u8 result, i32 n, n x (i64 character, i32 rank, i32 record type, i32 value).
// Each player of the room in the field has one entry with one of its run's records (DungeonPhotoRules) and the rank
// of its run's score. The room ids and the rank table are made up.
public class DungeonClosingPhotoTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Room = 90000500;
    private const int RankTable = 1;

    // C 100, B 200, A 300, S 400, S+ 500 (DungeonConfig.xml MissionRank rows have this shape).
    private static readonly DungeonMissionRankMetadata Ranks = new(RankTable, string.Empty, 500, [
        new(DungeonMissionRank.C, 100), new(DungeonMissionRank.B, 200), new(DungeonMissionRank.A, 300),
        new(DungeonMissionRank.S, 400), new(DungeonMissionRank.SPlus, 500),
    ]);

    private readonly record struct Entry(long CharacterId, int Rank, int Type, int Value);

    private static (int Result, Entry[] Entries)? Photo(IEnumerable<byte[]> sent) {
        byte[]? packet = sent.SingleOrDefault(packet => TestGameSession.Op(packet) == SendOp.RoomDungeon && packet[2] == WireModes.RoomDungeon(10));
        if (packet == null) {
            return null;
        }
        int count = BitConverter.ToInt32(packet, 4);
        Assert.That(packet.Length, Is.EqualTo(8 + count * 20), "nothing after the entries");
        var entries = new Entry[count];
        for (int i = 0; i < count; i++) {
            int at = 8 + i * 20;
            entries[i] = new Entry(BitConverter.ToInt64(packet, at), BitConverter.ToInt32(packet, at + 8),
                BitConverter.ToInt32(packet, at + 12), BitConverter.ToInt32(packet, at + 16));
        }
        return (packet[3], entries);
    }

    // A penalty mission starts at its full score (DungeonMission.ScoreOf): the run's score.
    private static void Score(DungeonUserRecord record, short score) {
        record.Missions[1] = new DungeonMission(new DungeonMissionMetadata(1, DungeonMissionType.DamageBySkill, [91000001], 5, score, 0, true), true);
    }

    // Every photo type has its own value, so a value tells which type it is and that it is the run's own.
    private static void Fill(DungeonUserRecord record, long baseValue) {
        record.AddDamage(baseValue + 1);
        record.AddHealing(baseValue + 2);
        record.AddHits([(DamageType.Critical, baseValue + 3)]);
        for (int i = 0; i < 3; i++) {
            record.AddBossFinalBlow();
        }
        record.AddHitsTaken([(DamageType.Normal, 1), (DamageType.Normal, 1), (DamageType.Normal, 1), (DamageType.Normal, 1)]);
    }

    private static long Expected(DungeonUserRecord record, int type) => record.Accumulation((DungeonAccumulationRecordType) type);

    private sealed class TwoPlayers {
        public readonly TestGameSession A = new();
        public readonly TestGameSession B;
        public readonly DungeonRoomRecord Record;
        public readonly DungeonFieldManager Field;

        public TwoPlayers(bool withRankTable, DungeonGroupType group = DungeonGroupType.normal) {
            B = new TestGameSession(A.Options);
            DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 90000501) with { GroupType = group };
            foreach (TestGameSession test in new[] { A, B }) {
                test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
                test.SetTable(new DungeonConfigTable(new Dictionary<int, int>(), withRankTable
                    ? new Dictionary<int, DungeonMissionRankMetadata> { [RankTable] = Ranks }
                    : new Dictionary<int, DungeonMissionRankMetadata>()));
                test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
                test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
                    new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
                test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
                test.Start();
            }
            Record = A.EnterDungeon(room);
            Field = (DungeonFieldManager) A.Session.Field!;
            typeof(DungeonFieldManager).GetField("resultLogger", Any)!.SetValue(Field, Serilog.Log.Logger);
            B.Session.Field = Field;
            Field.Players[B.Session.Player.ObjectId + 1000] = B.Session.Player;
            typeof(DungeonManager).GetField("<Lobby>k__BackingField", Any)!.SetValue(B.Session.Dungeon, Field);
            B.Session.Dungeon.Metadata = room;
            B.Session.Dungeon.UserRecord = new DungeonUserRecord(room.Id, B.CharacterId);
            Record.UserResults[A.CharacterId] = A.Session.Dungeon.UserRecord!;
            Record.UserResults[B.CharacterId] = B.Session.Dungeon.UserRecord;
            A.TakeSent();
            B.TakeSent();
        }

        public DungeonUserRecord RecordA => A.Session.Dungeon.UserRecord!;
        public DungeonUserRecord RecordB => B.Session.Dungeon.UserRecord!;

        // B leaves the room's field (a portal out, the system menu's leave): no longer one of its players.
        public void BLeaves() {
            Field.Players.TryRemove(B.Session.Player.ObjectId + 1000, out _);
            B.Session.Field = null;
        }
    }

    // A two-player clear: each player's entry has the value of its own run for the type it shows (not one more),
    // the two types differ, and each rank is the rank of that player's score (B 250, F 50). Before, every value was
    // 0 + 1 and every rank -1 (hidden).
    [Test]
    public void Clear_EachPlayerHasItsOwnValueAndRank() {
        var room = new TwoPlayers(withRankTable: true);
        Fill(room.RecordA, 1000);
        Fill(room.RecordB, 5000);
        Score(room.RecordA, 250);
        Score(room.RecordB, 50);

        room.Field.ChangeState(DungeonState.Clear);

        (int result, Entry[] entries) = Photo(room.A.TakeSent())!.Value;
        Assert.Multiple(() => {
            Assert.That(result, Is.EqualTo((int) DungeonState.Clear));
            Assert.That(entries.Select(entry => entry.CharacterId), Is.EquivalentTo(new[] { room.A.CharacterId, room.B.CharacterId }));
            Entry a = entries.Single(entry => entry.CharacterId == room.A.CharacterId);
            Entry b = entries.Single(entry => entry.CharacterId == room.B.CharacterId);
            Assert.That((a.Rank, b.Rank), Is.EqualTo(((int) DungeonMissionRank.B, (int) DungeonMissionRank.F)));
            Assert.That(a.Value, Is.EqualTo(Expected(room.RecordA, a.Type)).And.GreaterThan(0));
            Assert.That(b.Value, Is.EqualTo(Expected(room.RecordB, b.Type)).And.GreaterThan(0));
            Assert.That(a.Type, Is.Not.EqualTo(b.Type));
            Assert.That(DungeonPhotoRules.PhotoTypes.Select(type => (int) type), Does.Contain(a.Type).And.Contain(b.Type));
            // B, in the field, sees the same photo.
            Assert.That(Photo(room.B.TakeSent())!.Value.Entries, Is.EquivalentTo(entries));
        });
    }

    // Players with no record yet (no hit, no heal): each value is 0, which the photo shows as no text, and the
    // ranks are still the runs' (A 400 S, B 100 C). Before, each value was 1 and each rank -1.
    [Test]
    public void Clear_NoRecordYet_SendsZeroAndTheRank() {
        var room = new TwoPlayers(withRankTable: true);
        Score(room.A.Session.Dungeon.UserRecord!, 400);
        Score(room.B.Session.Dungeon.UserRecord!, 100);

        room.Field.ChangeState(DungeonState.Clear);

        Entry[] entries = Photo(room.A.TakeSent())!.Value.Entries;
        Assert.That(entries.OrderBy(entry => entry.CharacterId == room.A.CharacterId ? 0 : 1).Select(entry => (entry.Rank, entry.Value)),
            Is.EqualTo(new[] { ((int) DungeonMissionRank.S, 0), ((int) DungeonMissionRank.C, 0) }));
    }

    // A fail shows the run's rank too (GMS2 retail evidence: ranks 0, 1 and 2 on fails). A room without a rank table
    // sends -1: the photo hides its rank clip.
    [TestCase(true, (int) DungeonMissionRank.A)]
    [TestCase(false, (int) DungeonMissionRank.None)]
    public void Fail_SendsTheRunsRank(bool withRankTable, int rank) {
        var room = new TwoPlayers(withRankTable);
        Score(room.RecordA, 300);
        Score(room.RecordB, 300);

        room.Field.ChangeState(DungeonState.Fail);

        (int result, Entry[] entries) = Photo(room.A.TakeSent())!.Value;
        Assert.That(result, Is.EqualTo((int) DungeonState.Fail));
        Assert.That(entries.Select(entry => entry.Rank), Is.EqualTo(new[] { rank, rank }));
    }

    // A room whose runs have no missions (every KR normal room) has no score, though its group type gives it a rank
    // table: -1, the photo hides the rank clip, as with no score in the GMS2 retail evidence. Ranking the 0 showed a
    // rank on every normal room's photo.
    [Test]
    public void Clear_RunWithoutMissions_SendsNoRank() {
        var room = new TwoPlayers(withRankTable: true);
        Fill(room.RecordA, 1000);
        Fill(room.RecordB, 5000);

        room.Field.ChangeState(DungeonState.Clear);

        Assert.That(Photo(room.A.TakeSent())!.Value.Entries.Select(entry => entry.Rank),
            Is.EqualTo(new[] { (int) DungeonMissionRank.None, (int) DungeonMissionRank.None }));
    }

    // A player who left the room's field before the clear: the one still there gets the photo (with only itself)
    // and the result; the one who left gets neither, and its record stays with the room.
    [Test]
    public void MemberLeftBeforeTheClear_GetsNothingAndIsNotInThePhoto() {
        var room = new TwoPlayers(withRankTable: true);
        Fill(room.RecordA, 1000);
        Fill(room.RecordB, 5000);
        room.BLeaves();

        room.Field.ChangeState(DungeonState.Clear);
        room.Field.SendDueResults(long.MaxValue);

        List<byte[]> sentA = room.A.TakeSent();
        List<byte[]> sentB = room.B.TakeSent();
        Assert.Multiple(() => {
            Assert.That(Photo(sentA)?.Entries.Select(entry => entry.CharacterId), Is.EqualTo(new[] { room.A.CharacterId }));
            Assert.That(sentA.Count(IsResult), Is.EqualTo(1));
            Assert.That(sentB.Select(TestGameSession.Op), Has.None.EqualTo(SendOp.RoomDungeon).And.None.EqualTo(SendOp.DungeonReward));
            Assert.That(room.Record.UserResults.Keys, Is.EquivalentTo(new[] { room.A.CharacterId, room.B.CharacterId }));
            Assert.That(room.A.Errors.Concat(room.B.Errors), Is.Empty);
        });
    }

    private static bool IsResult(byte[] packet) => TestGameSession.Op(packet) == SendOp.DungeonReward && packet[2] == 0;

    // Korean mode: the result's packet follows when the photo has closed, for each player once; what it names is given
    // at the result already. Global mode: with the photo, as recorded. Before, the photo lay behind the result.
    [TestCase(DungeonState.Clear)]
    [TestCase(DungeonState.Fail)]
    public void TheResultFollowsThePhoto(DungeonState state) {
        var room = new TwoPlayers(withRankTable: true);
        int atOnce = ClientVersion.IsGms2 ? 1 : 0;
        long before = Environment.TickCount64;

        room.Field.ChangeState(state);

        List<byte[]> sentA = room.A.TakeSent();
        Assert.That(Photo(sentA), Is.Not.Null);
        Assert.That((sentA.Count(IsResult), room.B.TakeSent().Count(IsResult)), Is.EqualTo((atOnce, atOnce)));
        Assert.That(room.A.Session.Quest.DungeonResultMarked, Is.True);
        Assert.That(room.RecordA.IsDungeonSuccess, Is.EqualTo(state == DungeonState.Clear));

        room.Field.SendDueResults(before + 6999);
        Assert.That(room.A.TakeSent().Count(IsResult), Is.Zero, "the photo still shows");
        room.Field.SendDueResults(Environment.TickCount64 + 7000);
        Assert.That((room.A.TakeSent().Count(IsResult), room.B.TakeSent().Count(IsResult)), Is.EqualTo((1 - atOnce, 1 - atOnce)));
        room.Field.SendDueResults(long.MaxValue);
        Assert.That(room.A.TakeSent().Count(IsResult), Is.Zero, "once");
    }

    // One of the party leaves while the photo shows: its result goes with it and the other one's still waits.
    [Test]
    public void APlayerWhoLeavesDuringThePhotoTakesOnlyItsOwnResult() {
        var room = new TwoPlayers(withRankTable: true);
        room.Field.ChangeState(DungeonState.Clear);
        int atOnce = ClientVersion.IsGms2 ? 1 : 0;
        Assert.That(room.A.TakeSent().Count(IsResult), Is.EqualTo(atOnce));
        room.B.TakeSent();

        room.B.Session.Dungeon.SendHeldResult(); // what every way out of the field calls (DungeonOwedResultTests)
        room.BLeaves();

        Assert.That((room.A.TakeSent().Count(IsResult), room.B.TakeSent().Count(IsResult)), Is.EqualTo((0, 1 - atOnce)));
        room.Field.SendDueResults(long.MaxValue);
        Assert.That((room.A.TakeSent().Count(IsResult), room.B.TakeSent().Count(IsResult)), Is.EqualTo((1 - atOnce, 0)));
    }

    // A room that takes results again (the Colosseum): the waiting one goes out before the next one's photo, as it was.
    [Test]
    public void ANextResultSendsTheWaitingOneBeforeItsPhoto() {
        var room = new TwoPlayers(withRankTable: true, DungeonGroupType.colosseum);
        room.Field.ChangeState(DungeonState.Clear);
        byte[]? first = room.A.TakeSent().SingleOrDefault(IsResult);
        Assert.That(first == null, Is.EqualTo(!ClientVersion.IsGms2));

        room.Field.ChangeState(DungeonState.Fail);

        List<byte[]> sent = room.A.TakeSent();
        if (first == null) {
            int result = sent.FindIndex(IsResult);
            Assert.That(result, Is.GreaterThanOrEqualTo(0));
            Assert.That(result, Is.LessThan(sent.FindIndex(packet => TestGameSession.Op(packet) == SendOp.RoomDungeon && packet[2] == WireModes.RoomDungeon(10))));
            Assert.That(sent[result][3], Is.EqualTo(1), "the clear's own packet");
            room.Field.SendDueResults(long.MaxValue);
            sent = room.A.TakeSent();
        }
        Assert.That(sent.Single(IsResult)[3], Is.Zero, "the fail");
    }

    // A player alone in a room it entered alone: no photo (KMS2 retail evidence: 17 solo clears, none with one).
    [Test]
    public void SoloRoom_SendsNoPhoto() {
        var room = new TwoPlayers(withRankTable: true);
        room.BLeaves();
        room.Record.UserResults.TryRemove(room.B.CharacterId, out _);

        room.Field.ChangeState(DungeonState.Clear);

        Assert.That(Photo(room.A.TakeSent()), Is.Null);
    }

    // The records the combat path adds: landed hits count (normal and critical, not a miss or a block), a critical
    // hit adds its damage to the critical total and raises the largest one; the hits a player takes count the same.
    [Test]
    public void Records_AddUpTheCombatValues() {
        var record = new DungeonUserRecord(Room, 1);
        record.AddHits([(DamageType.Normal, 100), (DamageType.Critical, 300), (DamageType.Miss, 0), (DamageType.Block, 0), (DamageType.Critical, 500)]);
        record.AddHits([(DamageType.Critical, 200)]);
        record.AddHitsTaken([(DamageType.Normal, 5), (DamageType.Miss, 0), (DamageType.Critical, 7), (DamageType.Block, 0)]);
        record.AddDamage(1100);
        record.AddDamage(200);
        record.AddHealing(40);
        record.AddBossFinalBlow();

        Assert.That(DungeonPhotoRules.PhotoTypes.Select(type => record.Accumulation(type)),
            Is.EqualTo(new long[] { 1300, 40, 4, 1, 1000, 500, 2 }));
    }

    // The types go to the players in turn while types are left, then start again; a value past int's range is sent
    // as int's largest.
    [Test]
    public void Entries_TakeEachTypeOnceThenAgain() {
        DungeonUserRecord[] players = Enumerable.Range(1, 9).Select(id => new DungeonUserRecord(Room, id)).ToArray();
        players[0].AddDamage(long.MaxValue / 2);

        List<DungeonUserResult> entries = DungeonPhotoRules.Entries(players, null, _ => 0);

        Assert.That(entries.Select(entry => entry.RecordType), Is.EqualTo(DungeonPhotoRules.PhotoTypes.Concat(DungeonPhotoRules.PhotoTypes.Take(2))));
        Assert.That(entries.Select(entry => entry.MissionRank), Has.All.EqualTo(DungeonMissionRank.None));
        Assert.That(entries[0].Value, Is.EqualTo(int.MaxValue));
    }

    // The slots are added from the session's packet thread (the player's own hits) and the field's update thread (dots,
    // pet damage, heal ticks) at once: no add is lost and the largest critical hit is the largest one sent.
    [Test]
    public void Records_TwoThreadsAddingAtOnce_LoseNothing() {
        const int Adds = 200_000;
        var record = new DungeonUserRecord(Room, 1);
        using var start = new System.Threading.Barrier(2);
        void Add(long critical) {
            start.SignalAndWait();
            for (int i = 0; i < Adds; i++) {
                record.AddDamage(1);
                record.AddHits([(DamageType.Critical, critical + i % 3)]);
            }
        }
        var other = new System.Threading.Thread(() => Add(1_000));
        other.Start();
        Add(2_000);
        other.Join();

        Assert.Multiple(() => {
            Assert.That(record.Accumulation(DungeonAccumulationRecordType.TotalDamage), Is.EqualTo(2L * Adds));
            Assert.That(record.Accumulation(DungeonAccumulationRecordType.TotalHitCount), Is.EqualTo(2L * Adds));
            Assert.That(record.Accumulation(DungeonAccumulationRecordType.MaximumCriticalDamage), Is.EqualTo(2_002));
        });
    }
}
