using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Rates;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Group = Maple2.Model.Metadata.GlobalDropItemBoxTable.Group;

namespace Maple2.Server.Tests.Game;

// Every kind of reward the server's rates touch, as a player gets it: the kill's exp, mesos and items, the quest's exp,
// mesos and items. Never set and set to 1x give exactly the amounts of the tables; each rate raises its own and no other.
public class RateRewardsTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private const int Mesos = 90000001;
    // One item for each box, so that each is seen alone.
    private const int GlobalGear = 20000011, IndividualGear = 20000012, EventGear = 20000013, HitGear = 20000014, HitGlobalGear = 20000015,
        CorpseGear = 20000016, QuestGear = 20000017;
    private const int Common = 21000001, Custom = 21000002, FieldBoss = 21000003;
    private const int QuestId = 90000001;

    private GameServer server = null!;

    private static NpcMetadata Npc(int id, int npcClass, int customExp) {
        NpcMetadata npc = QuestConditionWiringTests.Npc(id);
        return npc with {
            Basic = npc.Basic with { Class = npcClass, Level = 50, CustomExp = customExp },
            DropInfo = new NpcMetadataDropInfo(0, 0, [1], [3], [11], [2], [12]),
        };
    }

    private static Group Always(int id) => new(id, 0, 0, [new Group.DropCount(1, 100)], false, (MapType) 0, (Continent) 0);

    private static Dictionary<int, IList<Group>> Box(int id) => new() { [id] = [Always(id)] };

    private static GlobalDropItemBoxTable.Item Row(int itemId) => new(itemId, 1, 99, new GlobalDropItemBoxTable.Range<int>(1, 1), 1, 1, [], false);

    // A field with the monsters, their boxes and the exp tables; the player stands on it.
    private void Play() {
        Start();
        Field(nameof(FieldManager.MapId), 2000173);
        Field(nameof(FieldManager.Navigation), TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, base.Field);
        Field("Mobs", new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(base.Field, new ConcurrentDictionary<string, FieldBreakable>());
        Field(nameof(FieldManager.FieldInstance), new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        Field(nameof(FieldManager.NpcMetadata), QuestConditionWiringTests.NpcTable(Npc(Common, 1, -1), Npc(Custom, 1, 1234), Npc(FieldBoss, 4, -1)));
        foreach (int id in new[] { Mesos, GlobalGear, IndividualGear, EventGear, HitGear, HitGlobalGear, CorpseGear, QuestGear }) {
            test.Register(TestGameSession.Metadata(id));
        }
        // A spawned npc's movement makes its debug markers (MovementState.InitDebugMarker) from these items.
        foreach (int id in new[] { 30000071, 50300014, 30000084 }) {
            test.Register(TestGameSession.Metadata(id));
        }
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        test.SetServerTable(new GlobalDropItemBoxTable(
            new Dictionary<int, Dictionary<int, IList<Group>>> { [1] = Box(1), [2] = Box(2), [3] = Box(3) },
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>> { [1] = [Row(GlobalGear)], [2] = [Row(HitGlobalGear)], [3] = [Row(CorpseGear)] }));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>> {
            [11] = TestGameSession.DropBox([(IndividualGear, 3)], [(Mesos, 1001)]),
            [12] = TestGameSession.DropBox([(HitGear, 1)]),
            [13] = TestGameSession.DropBox([(EventGear, 1)]),
        }));
        test.SetServerTable(new GameEventTable(new Dictionary<int, GameEventMetadata> {
            [280001] = new(280001, GameEventType.NpcEventDrop, new DateTime(2016, 1, 1), new DateTime(2099, 12, 31), TimeSpan.Zero, TimeSpan.Zero, [],
                new NpcEventDrop(0, 0, 0, 0, [Common, Custom, FieldBoss], true, [13], 0), "", "", "", ""),
        }));
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry>()));
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>> {
            [1] = Enumerable.Range(1, 99).ToDictionary(level => level, level => level * 10L),
        }, Enumerable.Range(1, 99).ToDictionary(level => level, _ => 1_000_000L)));
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        test.SetTable(new QuestMaskNpcTable(new Dictionary<int, IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>>()));
        test.SetServerTable(new MonsterExpTable(new Dictionary<int, MonsterExpMetadata> { [50] = new(1001, 200, 300, 400, 501) }));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long> { [ExpType.monster] = 250 }));
        test.Session.Player.Value.Character.Level = 50;

        server = (GameServer) typeof(GameSession).GetField("server", Any)!.GetValue(test.Session)!;
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, new ConcurrentDictionary<long, GameSession> { [test.Session.CharacterId] = test.Session });
        typeof(GameServer).GetField("mutex", Any)!.SetValue(server, new object());
        typeof(GameServer).GetField("connectingSessions", Any)!.SetValue(server, new HashSet<GameSession>());
        test.TakeSent();
    }

    private void Field(string property, object value) => typeof(FieldManager).GetField($"<{property}>k__BackingField", Any)!.SetValue(base.Field, value);

    private void Set(RateSet rates) {
        server.SetRates(RatesWire.State(new RatePlan(rates, null), DateTimeOffset.UtcNow));
        test.TakeSent();
    }

    // Every ExpUp's gain, in order.
    private List<long> Exp() => test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.ExpUp).Select(packet => BitConverter.ToInt64(packet, 3)).ToList();

    private string Ground() {
        var items = (ConcurrentDictionary<int, FieldItem>) typeof(FieldManager).GetField("fieldItems", Any)!.GetValue(base.Field)!;
        // The mesos lie in several heaps: their sum.
        int mesos = items.Values.Where(item => item.Value.Id == Mesos).Sum(item => item.Value.Amount);
        IEnumerable<string> gear = items.Values.Where(item => item.Value.Id != Mesos).Select(item => $"{item.Value.Id}x{item.Value.Amount}").OrderBy(text => text, StringComparer.Ordinal);
        string found = string.Join(" ", mesos > 0 ? gear.Append($"{Mesos}x{mesos}") : gear);
        items.Clear();
        return found;
    }

    // What one monster gives: its exp gains and what lies on the ground.
    private (string Exp, string Ground) Kill(int npcId) {
        Assert.That(base.Field.NpcMetadata.TryGet(npcId, out NpcMetadata? metadata), Is.True);
        FieldNpc npc = base.Field.SpawnNpc(metadata!, new Vector3(100, 0, 0), Vector3.Zero)!;
        var dealers = (ConcurrentDictionary<int, DamageRecordTarget>) typeof(Actor<Npc>).GetField("DamageDealers", Any)!.GetValue(npc)!;
        dealers[test.Session.Player.ObjectId] = new DamageRecordTarget(test.Session.Player);
        Ground();
        test.TakeSent();
        typeof(FieldNpc).GetMethod("HandleDamageDealers", Any)!.Invoke(npc, null);
        return (string.Join(" ", Exp()), Ground());
    }

    private (long Exp, long Meso, int Items) Quest() {
        GameSession session = test.Session;
        QuestMetadata data = TestGameSession.QuestData(QuestId);
        Quest quest = test.StartQuest(data with {
            RemoteComplete = new QuestRemoteComplete(QuestRemoteType.Popup, 0, false),
            CompleteReward = data.CompleteReward with { Meso = 333, Exp = 777, EssentialItem = [new QuestMetadataReward.Item(QuestGear, 1, 2)] },
            Conditions = [new ConditionMetadata(ConditionType.jump, 1, null, null)],
        });
        quest.Conditions[0].Counter = 1;
        long meso = session.Currency.Meso;
        int held = Held();
        test.TakeSent();
        new QuestHandler { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(4);
            writer.WriteInt(QuestId);
            writer.WriteInt(0);
            writer.WriteInt(0);
        }));
        Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
        return (Exp().Single(), session.Currency.Meso - meso, Held() - held);

        int Held() => session.Item.Inventory.Find(QuestGear).Sum(item => item.Amount);
    }

    private static string Drops(int boxes = 1, int mesos = 1001) => string.Join(" ",
        Enumerable.Repeat($"{GlobalGear}x1", boxes).Concat(Enumerable.Repeat($"{IndividualGear}x3", boxes)).Concat(Enumerable.Repeat($"{EventGear}x1", boxes)).Append($"{Mesos}x{mesos}"));

    // Nobody set a rate, 1x was set, and 1x was set after another one: the amounts of the tables in each.
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void AtOne_EveryRewardIsTheTablesAmount(int way) {
        Play();
        if (way == 2) {
            Set(new RateSet(300, 300, 300, 300));
        }
        if (way >= 1) {
            Set(RateSet.One);
        }

        Assert.Multiple(() => {
            Assert.That(Kill(Common), Is.EqualTo(("1001", Drops())), "a monster");
            Assert.That(Kill(Custom), Is.EqualTo(("1234", Drops())), "a monster with an exp of its own");
            Assert.That(Kill(FieldBoss), Is.EqualTo(("300 90", Drops())), "a field boss and its assist bonus");
            Assert.That(Quest(), Is.EqualTo((777L, 333L, 2)), "a quest");
            Assert.That(test.Errors, Is.Empty);
        });
    }

    [Test]
    public void TheMonstersExp_RaisesItAlone() {
        Play();
        Set(new RateSet(200, 100, 100, 100));

        Assert.Multiple(() => {
            Assert.That(Kill(Common), Is.EqualTo(("2002", Drops())));
            Assert.That(Kill(Custom), Is.EqualTo(("2468", Drops())));
            Assert.That(Kill(FieldBoss), Is.EqualTo(("600 180", Drops())));
            Assert.That(Quest(), Is.EqualTo((777L, 333L, 2)));
        });
    }

    // The smallest gains at the lowest rate: one is left of each, the boss's assist bonus too.
    [Test]
    public void ASmallExp_IsNeverLostToALowRate() {
        Play();
        test.SetServerTable(new MonsterExpTable(new Dictionary<int, MonsterExpMetadata> { [50] = new(5, 5, 5, 5, 5) }));
        Set(new RateSet(RateSet.MIN, 100, 100, 100));

        Assert.Multiple(() => {
            Assert.That(Kill(Common).Exp, Is.EqualTo("1"));
            Assert.That(Kill(Custom).Exp, Is.EqualTo("123"));
            Assert.That(Kill(FieldBoss).Exp, Is.EqualTo("1 1"));
        });
    }

    // Whole percents of a hundred: as a factor in floating point 29 of them came to 28.
    [Test]
    public void AKillsExp_IsTheWholePercent() {
        Play();
        test.SetServerTable(new MonsterExpTable(new Dictionary<int, MonsterExpMetadata> { [50] = new(100, 100, 100, 100, 100) }));

        Assert.Multiple(() => {
            foreach (int percent in new[] { 29, 57, 58, 113, 115 }) {
                Set(new RateSet(percent, 100, 100, 100));
                Assert.That(Kill(Common).Exp, Is.EqualTo($"{percent}"));
            }
        });
    }

    [Test]
    public void TheQuestsExp_RaisesItAlone() {
        Play();
        Set(new RateSet(100, 250, 100, 100));

        Assert.Multiple(() => {
            Assert.That(Kill(Common), Is.EqualTo(("1001", Drops())));
            Assert.That(Quest(), Is.EqualTo((1942L, 333L, 2)));
        });
    }

    [Test]
    public void TheMesos_AreThoseOfMonstersAndQuests() {
        Play();
        Set(new RateSet(100, 100, 150, 100));

        Assert.Multiple(() => {
            Assert.That(Kill(Common), Is.EqualTo(("1001", Drops(mesos: 1501))));
            Assert.That(Quest(), Is.EqualTo((777L, 499L, 2)));
        });
    }

    // Three rolls of each box; its mesos lie there once.
    [Test]
    public void TheDrops_AreTheMonstersItems_AndNoMesos() {
        Play();
        Set(new RateSet(100, 100, 100, 300));

        Assert.Multiple(() => {
            Assert.That(Kill(Common), Is.EqualTo(("1001", Drops(boxes: 3))));
            Assert.That(Quest(), Is.EqualTo((777L, 333L, 2)));
        });
    }

    // What a hit and what a corpse gives has no rate: at ten times it is the table's.
    [Test]
    public void AHitsAndACorpsesLoot_StayAsTheyAre() {
        Play();
        Set(new RateSet(1000, 1000, 1000, 1000));
        Assert.That(base.Field.NpcMetadata.TryGet(Common, out NpcMetadata? metadata), Is.True);
        FieldNpc npc = base.Field.SpawnNpc(metadata!, new Vector3(100, 0, 0), Vector3.Zero)!;
        Ground();

        typeof(FieldNpc).GetMethod("DropHitLoot", Any)!.Invoke(npc, [test.Session.Player]);
        Assert.That(Ground(), Is.EqualTo($"{HitGear}x1 {HitGlobalGear}x1"));
        npc.DropCorpseLoot(test.Session.Player);
        Assert.That(Ground(), Is.EqualTo($"{CorpseGear}x1"));
    }
}
