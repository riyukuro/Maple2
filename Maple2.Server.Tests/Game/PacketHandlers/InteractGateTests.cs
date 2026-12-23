using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The gates of an interact object's row other than its item, which the client tests before it starts the object
// (CInteractObject::vfunc_4): the home privilege, the arena team, the buff condition, the quest mask, then the item
// and the mastery. The server refuses an end the same way, first gate first, before anything is taken or given:
// result 5 for the privilege, 6 (no notice) for the team and the buff, 2 for the quest, 4 for the item, 13 for the
// mastery. The quest and buff rows are those of KR and NA (10001220, 10000051, 10002112); the others are made up.
public class InteractGateTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Key = 30000076;
    private const int PlotMap = 2000062;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private FieldInteract interact = null!;

    private static InteractObjectMetadata Row(int id, InteractObjectMetadataGates? gates = null, int itemId = 0, int consume = 0,
                                              InteractObjectMetadataEffect.ConditionEffect[]? buffs = null) {
        return new InteractObjectMetadata(id, InteractType.Mesh, Collection: 0, ReactCount: 1, TargetPortalId: 0, GuildPosterId: 0, WeaponItemId: 0,
            new InteractObjectMetadataItem(itemId, consume, 0, 0, 0), new InteractObjectMetadataTime(3000000, 2000, 0),
            new InteractObjectMetadataDrop(0, [], [], 0, 0), new InteractObjectMetadataEffect(buffs ?? [], [], 0, 0), [], Gates: gates);
    }

    private static InteractObjectMetadataGates Gates(bool home = false, int team = 0, QuestMaskNpcTable.Mask? quest = null,
                                                     MasteryType mastery = MasteryType.Unknown, int grade = 0) {
        return new InteractObjectMetadataGates(home, team, quest, mastery, grade, 0);
    }

    // <quest maskQuestID="a,b|..." maskQuestState="c,d|..."> as the ingest reads it.
    private static QuestMaskNpcTable.Mask Mask(params (int Start, int StartState, int End, int EndState)[] ranges) {
        return new QuestMaskNpcTable.Mask(true, ranges.Select(range => new QuestMaskNpcTable.Range(range.Start, range.StartState, range.End, range.EndState)).ToList());
    }

    // A session next to the object "ab" of the row, in the given field (the default one when null), holding the given
    // stacks of the key. setup runs before the object is placed.
    private void Start(InteractObjectMetadata row, MapMetadata? map = null, Action? setup = null, params int[] keys) {
        test = new TestGameSession();
        ItemMetadata key = TestGameSession.Metadata(Key, slotMax: 100);
        test.Register(key);
        foreach (int amount in keys) {
            test.Store(key, amount);
        }
        test.SetServerTable(new BonusGameTable(new Dictionary<int, BonusGameTable.Game>(), new Dictionary<int, BonusGameTable.Drop>()));
        test.SetTable(new MasteryRewardTable(new Dictionary<MasteryType, IReadOnlyDictionary<int, MasteryRewardTable.Entry>> {
            [MasteryType.Mining] = new Dictionary<int, MasteryRewardTable.Entry> {
                [1] = new(0, 0, 0, 0),
                [2] = new(500, 0, 0, 0),
                [3] = new(1000, 0, 0, 0),
            },
        }));
        test.Start();
        if (map != null) {
            test.EnterMap(map);
        }
        setup?.Invoke();
        interact = test.AddInteract(row, new InteractMeshObject("ab", new Ms2InteractMesh(row.Id, Vector3.Zero, Vector3.Zero)));
        session.Player.Position = Vector3.Zero;
        test.TakeSent();
    }

    // The result codes (13) the end of "ab" sends.
    private List<byte> End() {
        session.InteractStartTick = session.Field!.FieldTick - 2000; // the row's cast is over
        new InteractObjectHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteInt(1);
            writer.WriteString("ab");
        }));
        var results = new List<byte>();
        foreach (byte[] packet in test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.InteractObject)) {
            var reader = new ByteReader(packet, 2);
            if (reader.ReadByte() == 13) {
                results.Add(reader.ReadByte());
            }
        }
        return results;
    }

    private static byte[] Result(InteractResult result) => [(byte) result];
    private int Held() => session.Item.Inventory.Find(Key).Sum(item => item.Amount);

    // A quest the player holds: started with its one condition met or not, or completed.
    private void Hold(int questId, QuestState state, bool met = false) {
        QuestMetadata metadata = TestGameSession.QuestData(questId) with {
            Conditions = [new ConditionMetadata(ConditionType.trigger, 1, new ConditionMetadata.Parameters(Strings: ["gate"]), null)],
        };
        var quest = new Quest(metadata) { State = state };
        quest.Conditions[0] = new Quest.Condition(metadata.Conditions[0]) { Counter = met ? 1 : 0 };
        var held = (Dictionary<int, Quest>) typeof(Maple2.Server.Game.Manager.QuestManager).GetField("accountValues", Any)!.GetValue(session.Quest)!;
        held[questId] = quest;
    }

    // 10001220 <quest maskQuestID="10003078,10003078" maskQuestState="1,1">: usable only while quest 10003078 runs
    // with its conditions not yet met.
    [Test]
    public void Quest10001220_OnlyWhileItsQuestRuns() {
        InteractObjectMetadata row = Row(10001220, Gates(quest: Mask((10003078, 1, 10003078, 1))));
        Start(row);
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_quest)));
            Assert.That(interact.State, Is.EqualTo(InteractState.Reactable));
        });

        Start(row, setup: () => Hold(10003078, QuestState.Started, met: true));
        Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_quest)));

        Start(row, setup: () => Hold(10003078, QuestState.Completed));
        Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_quest)));

        Start(row, setup: () => Hold(10003078, QuestState.Started));
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(Result(InteractResult.none)));
            Assert.That(interact.State, Is.EqualTo(InteractState.Normal));
        });
    }

    // 10000051: two ranges ("10002180,10002180|50001700,50001700", "1,1|1,1"), either quest running opens it, and it
    // also takes key 30000076. Refused by its quest, the key stays; with the quest it takes one.
    [Test]
    public void Quest10000051_EitherRange_ThenTheKey() {
        InteractObjectMetadata row = Row(10000051, Gates(quest: Mask((10002180, 1, 10002180, 1), (50001700, 1, 50001700, 1))), Key, consume: 1);
        Start(row, keys: 2);
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_quest)));
            Assert.That(Held(), Is.EqualTo(2));
        });

        Start(row, setup: () => Hold(50001700, QuestState.Started), keys: 2);
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(Result(InteractResult.none)));
            Assert.That(Held(), Is.EqualTo(1));
        });

        // The quest passes and the key is missing: the item's refusal.
        Start(row, setup: () => Hold(10002180, QuestState.Started));
        Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_item)));
    }

    // 10002112 <conditionAdditionalEffect id="70002109" level="1"> (map 27000001): usable only with that buff on at
    // level 1; refused without a notice otherwise.
    [Test]
    public void Buff10002112_NeedsItsBuffAtItsLevel() {
        InteractObjectMetadata row = Row(10002112, buffs: [new InteractObjectMetadataEffect.ConditionEffect(70002109, 1)]);
        Start(row, TestGameSession.Map(27000001), () => KnowEffects(70002109));
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_silent)));
            Assert.That((byte) InteractResult.s_interact_result_silent, Is.EqualTo(6));
            Assert.That(interact.State, Is.EqualTo(InteractState.Reactable));
        });

        Start(row, TestGameSession.Map(27000001), () => {
            KnowEffects(70002109);
            session.Player.Buffs.AddBuff(session.Player, session.Player, 70002109, 2, session.Field!.FieldTick);
        });
        Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_silent)));

        Start(row, TestGameSession.Map(27000001), () => {
            KnowEffects(70002109);
            session.Player.Buffs.AddBuff(session.Player, session.Player, 70002109, 1, session.Field!.FieldTick);
        });
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(Result(InteractResult.none)));
            Assert.That(interact.State, Is.EqualTo(InteractState.Normal));
        });
    }

    // The field knows the effect at levels 1 and 2 (as BuffAttributeTests sets its effects up).
    private void KnowEffects(int id) {
        FieldManager field = session.Field!;
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        foreach (short level in new short[] { 1, 2 }) {
            AdditionalEffectMetadata effect = BuffAttributeTests.Effect(id, DisabledBuffTests.Property with { DurationTick = 10000 }) with { Level = level };
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(id, level), effect]);
        }
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(field, skills);
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!.SetValue(field, new FieldActor(field, 99, field.Metadata, null!));
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(session.Player, field);
    }

    // <arena canInteractTeamId="201">: only a player whose PvP point is that team.
    [Test]
    public void ArenaTeam_OnlyThatTeam() {
        InteractObjectMetadata row = Row(10000700, Gates(team: 201));
        Start(row);
        Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_silent)));

        Start(row, setup: () => SetZone(202));
        Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_silent)));

        Start(row, setup: () => SetZone(201));
        Assert.That(End(), Is.EqualTo(Result(InteractResult.none)));
    }

    private void SetZone(int point) {
        typeof(FieldManager).GetField("<PvpZone>k__BackingField", Any)!.SetValue(session.Field, new Zone(point));
    }

    private sealed class Zone(int point) : IPvpZoneField {
        public int BoxId => 1;
        public bool Ended => false;
        public bool Hostile(FieldPlayer caster, FieldPlayer target) => false;
        public bool IsParticipant(FieldPlayer player) => true;
        public void Update(long tick) { }
        public void Damage(FieldPlayer attacker, FieldPlayer victim, long amount) { }
        public void Death(FieldPlayer victim) { }
        public void Enter(FieldPlayer player) { }
        public void Leave(FieldPlayer player) { }
        public int Point(FieldPlayer player) => point;
    }

    // <homePrivilege check="1">: only the owner of a plot, in the plot's field, whose UGC group lists the row.
    [Test]
    public void HomePrivilege_OwnPlotWhoseGroupListsTheRow() {
        InteractObjectMetadataGates gates = Gates(home: true);
        Start(Row(10000700, gates), TestGameSession.Map(PlotMap));
        Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_privilege)));

        // The plot is elsewhere.
        Start(Row(10000700, gates), TestGameSession.Map(2000001), () => OwnPlot([10000700]));
        Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_privilege)));

        // The group does not list the row.
        Start(Row(10000700, gates), TestGameSession.Map(PlotMap), () => OwnPlot([10000701]));
        Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_privilege)));

        Start(Row(10000700, gates), TestGameSession.Map(PlotMap), () => OwnPlot([10000700]));
        Assert.That(End(), Is.EqualTo(Result(InteractResult.none)));
    }

    // The player owns plot 3 of PlotMap, whose group lists the given rows.
    private void OwnPlot(int[] privilegeInteract) {
        var cost = new UgcMapGroup.Cost(0, 0, 0);
        var group = new UgcMapGroup(3, 0, 0, cost, cost, new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0), privilegeInteract);
        object cache = typeof(MapMetadataStorage).GetField("UgcCache", Any)!.GetValue(test.MapMetadata)!;
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [PlotMap, new UgcMapMetadata(PlotMap, new Dictionary<int, UgcMapGroup> { [3] = group })]);
        session.Player.Value.Home.Outdoor = new PlotInfo(group) { MapId = PlotMap, Number = 3 };
    }

    // <mastery type value>: the life skill's grade must reach the value. Tested after the item, refused before it is
    // taken: the key stays.
    [Test]
    public void Mastery_NeedsTheGrade_AndKeepsTheKey() {
        InteractObjectMetadata row = Row(10000700, Gates(mastery: MasteryType.Mining, grade: 3), Key, consume: 1);
        Start(row, setup: () => session.Player.Value.Character.Mastery.Mining = 999, keys: 2);
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_mastery)));
            Assert.That(Held(), Is.EqualTo(2));
            Assert.That(interact.State, Is.EqualTo(InteractState.Reactable));
        });

        Start(row, setup: () => session.Player.Value.Character.Mastery.Mining = 1000, keys: 2);
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(Result(InteractResult.none)));
            Assert.That(Held(), Is.EqualTo(1));
        });
    }

    // The client's order: the home privilege comes first, then the team, the buff, the quest, the item, the mastery.
    [Test]
    public void FirstFailingGate_Answers() {
        var all = Gates(home: true, team: 201, quest: Mask((10003078, 1, 10003078, 1)), mastery: MasteryType.Mining, grade: 3);
        Start(Row(10000700, all, Key, 1, [new InteractObjectMetadataEffect.ConditionEffect(70002109, 1)]));
        Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_privilege)));

        Start(Row(10000700, all with { HomePrivilege = false }, Key, 1, [new InteractObjectMetadataEffect.ConditionEffect(70002109, 1)]));
        Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_silent)));

        Start(Row(10000700, all with { HomePrivilege = false, ArenaTeam = 0 }, Key, 1));
        Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_quest)));

        Start(Row(10000700, all with { HomePrivilege = false, ArenaTeam = 0, Quest = null }, Key, 1));
        Assert.That(End(), Is.EqualTo(Result(InteractResult.s_interact_result_item)));
    }
}
