using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Caching;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using Microsoft.EntityFrameworkCore;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;
using static Maple2.Model.Metadata.AiMetadata;

namespace Maple2.Server.Tests.Game;

// The npc AI (AiState) run on a field npc whose AI file is built from KR AI rows, as the ingest maps them
// (AiMapper); the npc fights the test player.
public class AiStateTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string AiPath = "AI_StateTest.xml";
    private const int NpcId = 21000001;
    private const float Sight = 3000;

    private FieldNpc npc = null!;

    private FieldNpc Spawn(Entry[] battle, Condition[]? reserved = null, Vector3? position = null, string[]? sequences = null,
            NpcMetadataSkill? skill = null, Entry[]? battleEnd = null, bool onlyDead = false, AiPresetDefinition[]? presets = null,
            string startAni = "", string endAni = "", int[]? summonNpcIds = null, System.Func<NpcMetadata, NpcMetadata>? edit = null) {
        Start();
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        if (skill != null) {
            typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(Field, new SkillMetadataStorage(
                new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(System.Guid.NewGuid().ToString()).Options)));
        }
        NpcMetadata spawned = summonNpcIds == null ? Npc(NpcId, skill)
            : Npc(NpcId, skill) with { Basic = Npc(NpcId, skill).Basic with { SummonNpcIds = summonNpcIds } };
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, NpcTable(sequences ?? [], edit?.Invoke(spawned) ?? spawned));
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field,
            AiTable(new AiMetadata(AiPath, reserved ?? [], battle, battleEnd ?? [], presets ?? [], onlyDead, startAni, endAni)));
        SetTick(1_000_000);

        Assert.That(Field.NpcMetadata.TryGet(NpcId, out NpcMetadata? metadata), Is.True);
        npc = Field.SpawnNpc(metadata!, position ?? new Vector3(1000, 0, 0), Vector3.Zero)!;
        test.Session.Player.Position = Vector3.Zero;
        npc.BattleState.ForceTarget(test.Session.Player);
        test.TakeSent();
        return npc;
    }

    private void SetTick(long tick) => typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);

    private NpcTask? CurrentTask => (NpcTask?) typeof(AiState).GetField("currentTask", Any)!.GetValue(npc.AiState);

    internal static NpcMetadata Npc(int id, NpcMetadataSkill? skill = null) {
        var basic = new NpcMetadataBasic(0, 0, 0, 0, 0, 0, 0, 1, 1, false, 0, 0, 0, 0, [], [], 0);
        var stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100 }, [], [], [], []);
        return new NpcMetadata(id, "npc", AiPath, new NpcMetadataModel("test_model", 1, 1), stat, basic,
            new NpcMetadataDistance(0, Sight, 300, 300, Sight, 300, 300), skill ?? new NpcMetadataSkill([], 0),
            new NpcMetadataProperty([], new NpcMetadataCapsule(10, 100), null),
            new NpcMetadataDropInfo(0, 0, [], [], [], [], []), new NpcMetadataAction(0, 100, 100, [], 0, ""),
            new NpcMetadataDead(0, 0, 0, 0, 0), null, new NpcMetadataLookAtTarget("", false, false));
    }

    internal static NpcMetadataStorage NpcTable(string[] sequences, params NpcMetadata[] npcs) {
        var storage = (NpcMetadataStorage) RuntimeHelpers.GetUninitializedObject(typeof(NpcMetadataStorage));
        var cache = new LRUCache<int, NpcMetadata>(100, 5);
        foreach (NpcMetadata metadata in npcs) {
            cache.AddReplace(metadata.Id, metadata);
        }
        typeof(MetadataStorage<int, NpcMetadata>).GetField("Cache", Any)!.SetValue(storage, cache);
        var animations = new LRUCache<string, AnimationMetadata>(10, 1);
        animations.AddReplace("test_model", new AnimationMetadata("test_model",
            sequences.Select((name, i) => new AnimationSequenceMetadata(name, (short) (i + 1), 1, [])).ToDictionary(sequence => sequence.Name)));
        typeof(NpcMetadataStorage).GetField("AniCache", Any)!.SetValue(storage, animations);
        typeof(NpcMetadataStorage).GetField("tagLookup", Any)!.SetValue(storage, new Dictionary<string, HashSet<int>>());
        typeof(NpcMetadataStorage).GetField("subTagLookup", Any)!.SetValue(storage, new Dictionary<string, HashSet<int>>());
        return storage;
    }

    internal static AiMetadataStorage AiTable(params AiMetadata[] ais) {
        var storage = (AiMetadataStorage) RuntimeHelpers.GetUninitializedObject(typeof(AiMetadataStorage));
        var cache = new LRUCache<string, AiMetadata>(100, 5);
        foreach (AiMetadata ai in ais) {
            cache.AddReplace(ai.Name, ai);
        }
        typeof(MetadataStorage<string, AiMetadata>).GetField("Cache", Any)!.SetValue(storage, cache);
        return storage;
    }

    // Another player in the npc's field, x away from the npc.
    private FieldPlayer AddPlayer(int objectId, float x) {
        var other = new TestGameSession(test.Options);
        other.Start();
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(other.Session.Player, objectId);
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", Any)!.SetValue(other.Session.Player, Field);
        other.Session.Field = Field;
        other.Session.Player.Position = npc.Position + new Vector3(x, 0, 0);
        Field.Players[objectId] = other.Session.Player;
        return other.Session.Player;
    }

    private static TargetNode Target(NodeTargetType type, int from, int to) =>
        new("target", [], type, 0, 0, 0, 0, from, to, Vector3.Zero, NodeAiTarget.DefaultTarget, false, 0, 0, false);

    private static TraceNode Trace(int limit, int till = 0, int skillIdx = 0, long cooltime = 0) =>
        new("trace", [], limit, skillIdx, "", 0, till, 0, cooltime, false);

    private static StandbyNode Standby(int limit, int faceTarget = 1, bool keepBattle = false) =>
        new("standby", [], limit, 0, "", Vector3.Zero, faceTarget, 0, 0, keepBattle);

    private static StandbyNode Standby(int limit, string animation, Vector3 facePos, int faceTarget) =>
        new("standby", [], limit, 0, animation, facePos, faceTarget, 0, 0, true);

    private static readonly string[] ParadeCar = ["Idle_A", "Attack_Idle_A", "Parking_01"];

    // An AI walks the npc when a trace, move or runaway node is anywhere in it: a tree (reserved, battle, battleEnd),
    // a node's entries, a condition or a preset. One of skills, targets and teleports only (Devorak's dash-only AI)
    // does not.
    [Test]
    public void WalksNpc_FindsAWalkNodeAnywhereInTheAi() {
        var skill = new SkillNode("skill", [], 1, 1, 0, false, Vector3.Zero, 1, 0, 0, 0, 0, false);
        var trace = new TraceNode("trace", [], 4000, 0, "", 0, 80, 0, 0, false);
        var move = new MoveNode("move", [], Vector3.Zero, 100, "", 0, 0, 0, 0, 0, false);
        var conditions = new ConditionsNode("conditions", [skill], [new Condition("condition", [move])], 0, 0, false);

        Assert.Multiple(() => {
            Assert.That(AiState.WalksNpc(new AiMetadata("ai", [], [skill, new Node("select", [skill])], [], [])), Is.False);
            Assert.That(AiState.WalksNpc(new AiMetadata("ai", [], [new Node("select", [skill, trace])], [], [])), Is.True, "trace in a node");
            Assert.That(AiState.WalksNpc(new AiMetadata("ai", [], [conditions], [], [])), Is.True, "move in a condition");
            Assert.That(AiState.WalksNpc(new AiMetadata("ai", [], [skill, new AiPreset("walk")], [],
                [new AiPresetDefinition("walk", [trace])])), Is.True, "trace in a preset");
            Assert.That(AiState.WalksNpc(new AiMetadata("ai", [], [], [trace], [])), Is.True, "trace in battleEnd");
            Assert.That(AiState.WalksNpc(new AiMetadata("ai", [new Condition("condition", [trace])], [skill], [], [])), Is.True,
                "trace in reserved");
            Assert.That(AiState.WalksNpc(new AiMetadata("ai", [], [new RunawayNode("runaway", [], "", 0, 400, 2000, Vector3.Zero, 0, 0)],
                [], [])), Is.True, "runaway");
        });
    }

    // KR AI_CarParadeBlackbeanBroken.Normal.xml: <node name="standby" limit="1200" facePos="5400, -4800, 1510"
    // faceTarget="0" animation="Parking_01" isKeepBattle="true" />. The car stands in its Parking_01 sequence (1711
    // standby rows name an animation) turned to the spot (614 rows have a facePos), not to its target.
    [Test]
    public void Standby_AnimationAndFacePos() {
        Spawn([Standby(1200, "Parking_01", new Vector3(5400, -4800, 1510), 0)], sequences: ParadeCar);
        npc.AiState.Update(Field.FieldTick);
        npc.TaskState.Update(Field.FieldTick);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(npc.Animation.PlayingSequence?.Name, Is.EqualTo("Parking_01"));
        Vector3 expected = Vector3.Normalize(new Vector3(5400 - 1000, -4800, 0));
        Vector3 front = npc.Transform.FrontAxis;
        Assert.That(Vector3.Normalize(new Vector3(front.X, front.Y, 0)).X, Is.EqualTo(expected.X).Within(1e-3));
        Assert.That(Vector3.Normalize(new Vector3(front.X, front.Y, 0)).Y, Is.EqualTo(expected.Y).Within(1e-3));
    }

    // KR AI_HalloweenCarriage.xml: <node name="standby" limit="5000" faceTarget="1" facePos="-3600,-3750,750" />.
    // With both set the spot wins, as on the skill node (its cast turns to facePos before its target).
    [Test]
    public void Standby_FacePosWinsOverFaceTarget() {
        Spawn([Standby(5000, "", new Vector3(-3600, -3750, 750), 1)], sequences: ParadeCar);
        npc.AiState.Update(Field.FieldTick);
        npc.TaskState.Update(Field.FieldTick);

        Vector3 expected = Vector3.Normalize(new Vector3(-3600 - 1000, -3750, 0));
        Vector3 front = npc.Transform.FrontAxis;
        Assert.That(Vector3.Normalize(new Vector3(front.X, front.Y, 0)).Y, Is.EqualTo(expected.Y).Within(1e-3));
    }

    // KR AI_None_StatueAnimal02.xml: <node name="standby" limit="300" faceTarget="1" animation="Attack_Idle_B" ... />
    // (328 standby rows name Attack_Idle_B). An AI file can serve several models: one without the sequence stands in
    // its default idle, here the battle idle, instead of nothing.
    [Test]
    public void Standby_AnimationTheModelLacks_PlaysTheDefaultIdle() {
        Spawn([Standby(1000, "Attack_Idle_B", Vector3.Zero, 1)], sequences: ParadeCar);
        npc.AiState.Update(Field.FieldTick);
        npc.TaskState.Update(Field.FieldTick);

        Assert.That(npc.Animation.PlayingSequence?.Name, Is.EqualTo(npc.BattleState.InBattle ? "Attack_Idle_A" : "Idle_A"));
    }

    private static SetValueNode SetValue(string key, int value, bool isModify = false, bool keepBattle = false) =>
        new("SetValue", [], key, value, 0, 0, isModify, keepBattle);

    // The harness runs the tree: a standby (the most used node, 28127 rows) takes the npc's AI task.
    [Test]
    public void Standby_IsTheNpcsTask() {
        Spawn([Standby(1000)]);
        npc.AiState.Update(Field.FieldTick);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(CurrentTask, Is.InstanceOf<MovementState.NpcStandbyTask>());
    }

    // KR AI_SkyFortress_Mason.xml: <node name="trace" till="430" limit="410" cooltime="15000" /> under a select
    // (BossDungeon/Balrog/AI_Balrog_Chaos.xml comments its till 430 traces: trace up to distance 430). The npc walks at
    // its target until it is 430 away, not onto it.
    [Test]
    public void Trace_TillIsTheStopDistance() {
        Spawn([Trace(410, till: 430, cooltime: 15000)]);
        npc.AiState.Update(Field.FieldTick);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(CurrentTask, Is.InstanceOf<MovementState.NpcMoveTargetDistanceTask>());
        Assert.That(((MovementState.NpcMoveTargetDistanceTask) CurrentTask!).Distance, Is.EqualTo(430));
    }

    // KR BossDungeon/Balrog/AI_Balrog_Chaos.xml: a till 430 trace (trace up to distance 430) with the player 200 away.
    // The npc does not walk away from it: it takes no walk at all.
    [Test]
    public void Trace_TargetWithinTill_DoesNotBackAway() {
        Spawn([Trace(410, till: 430)], position: new Vector3(200, 0, 0));
        Vector3 start = npc.Position;
        npc.AiState.Update(Field.FieldTick);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(CurrentTask, Is.Not.InstanceOf<MovementState.NpcMoveTargetDistanceTask>());
        Assert.That(npc.MovementState.State, Is.Not.EqualTo(ActorState.Walk));
        Assert.That(npc.Position, Is.EqualTo(start));
    }

    // KR BossDungeon/Archeon/Boss/AI_Archeon.xml: the phase standby runs <MinimumHp hpPercent="84" /> (health that
    // does not fall below 84%); a later branch runs a bare <MinimumHp /> and then hpPercent="59". The node sets the
    // floor without healing, and the bare node clears it.
    [Test]
    public void MinimumHp_SetsTheDamageFloorAndBareClearsIt() {
        Spawn([new MinimumHpNode("MinimumHp", [], 84)]);
        long total = npc.Stats.Values[BasicAttribute.Health].Total;
        npc.Stats.Values[BasicAttribute.Health].Current = total / 2;
        npc.AiState.Update(Field.FieldTick);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(npc.MinimumHealth, Is.EqualTo(total * 84 / 100));
        Assert.That(npc.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(total / 2));
        // The floor follows the full health: a doubled total doubles it.
        npc.Stats.Values[BasicAttribute.Health].AddTotal(total);
        Assert.That(npc.MinimumHealth, Is.EqualTo(total * 2 * 84 / 100));

        Spawn([new MinimumHpNode("MinimumHp", [], 84), new MinimumHpNode("MinimumHp", [], 0)]);
        npc.AiState.Update(Field.FieldTick);
        npc.AiState.Update(Field.FieldTick);
        Assert.That(npc.MinimumHealth, Is.EqualTo(0));
    }

    // The floor holds on the damage paths: a skill hit (Actor.ApplyDamage) and a dot tick (Buff.ApplyDotDamage) of
    // 5000 on 100 health stop at the 84% floor. A new AI file (an AI swap) starts without the old file's floor.
    [Test]
    public void MinimumHp_HoldsHitsAndDotTicksUntilTheAiChanges() {
        Spawn([new MinimumHpNode("MinimumHp", [], 84)]);
        npc.AiState.Update(Field.FieldTick);
        Stat health = npc.Stats.Values[BasicAttribute.Health];
        Assert.That(npc.MinimumHealth, Is.EqualTo(84));

        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var skill = new SkillMetadata(1, 1, null, property, null!, null!);
        var attack = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            CompulsionTypes = [],
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: true, Value: 5000,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        npc.ApplyDamage(test.Session.Player, new DamageRecord(skill, attack), attack);
        Assert.That(health.Current, Is.EqualTo(84));

        health.Current = 90;
        AdditionalEffectMetadata poison = DisabledBuffTests.Effect(1) with {
            Dot = new AdditionalEffectMetadataDot(new AdditionalEffectMetadataDot.DotDamage(AttackType.None, Element.None, UseGrade: false,
                Rate: 0, HpValue: 5000, SpValue: 0, EpValue: 0, DamageByTargetMaxHp: 0, RecoverHpByDamage: 0, IsConstDamage: true, NotKill: false), null),
        };
        Buff tick = DisabledBuffTests.Held(poison, true);
        typeof(Buff).GetField("<Caster>k__BackingField", Any)!.SetValue(tick, test.Session.Player);
        typeof(Buff).GetField("<Owner>k__BackingField", Any)!.SetValue(tick, npc);
        typeof(Buff).GetMethod("ApplyDotDamage", Any)!.Invoke(tick, null);
        Assert.That(health.Current, Is.EqualTo(84));

        // The hit's reaction is not under test (the test field has no map property): it leaves the queue first.
        var hits = (NpcControlRules.PendingHits) typeof(MovementState).GetField("pendingHits", Any)!.GetValue(npc.MovementState)!;
        hits.Apply((_, _) => true);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field,
            AiTable(new AiMetadata(AiPath, [], [new MinimumHpNode("MinimumHp", [], 84)], [], []), new AiMetadata("AI_StateTest2.xml", [], [], [], [])));
        npc.RequestAiFile("AI_StateTest2.xml");
        // The npc's first update ends its spawn state; the swap runs on the next.
        npc.Update(Field.FieldTick + 1);
        npc.Update(Field.FieldTick + 2);
        Assert.That(npc.PendingAiFile, Is.Null);
        Assert.That(test.Errors, Is.Empty);
        Assert.That(npc.MinimumHpPercent, Is.EqualTo(0));
        Assert.That(npc.MinimumHealth, Is.EqualTo(0));
    }

    // A GM AI swap (RequestAiFile) starts the new AI file without the old one's target node: an npc swapped mid-battle
    // to an AI with no battle tree never ends a battle under its new AI, so the old node's window would hold its
    // target search for good.
    [Test]
    public void RequestAiFile_DropsTheOldTargetNode() {
        Spawn([Target(NodeTargetType.Near, 10, 300)], position: Vector3.Zero);
        Run();
        Assert.That(npc.BattleState.TargetNode, Is.Not.Null);

        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field,
            AiTable(new AiMetadata(AiPath, [], [Target(NodeTargetType.Near, 10, 300)], [], []), new AiMetadata("AI_StateTest2.xml", [], [], [], [])));
        npc.RequestAiFile("AI_StateTest2.xml");
        npc.Update(Field.FieldTick + 1);
        npc.Update(Field.FieldTick + 2);
        Assert.That(npc.PendingAiFile, Is.Null);
        Assert.That(npc.BattleState.TargetNode, Is.Null);
        Assert.That(test.Errors, Is.Empty);
    }

    // A linkHP member (AiSummon.SharedHealth) that runs a Suicide node leaves the link and goes to 0 health: the
    // link's damage floor (here the owner's MinimumHp floor of 50) holds the others, not the member that ended itself.
    [Test]
    public void Suicide_OfALinkedMemberLeavesTheLink() {
        Spawn([new SuicideNode("suicide", [])]);
        Assert.That(Field.NpcMetadata.TryGet(NpcId, out NpcMetadata? metadata), Is.True);
        FieldNpc owner = Field.SpawnNpc(metadata!, new Vector3(1200, 0, 0), Vector3.Zero)!;
        owner.MinimumHpPercent = 50;
        var link = new HealthLink(owner);
        link.Add(npc);
        PropertyInfo linkProperty = typeof(FieldNpc).GetProperty(nameof(FieldNpc.HealthLink))!;
        linkProperty.SetValue(owner, link);
        linkProperty.SetValue(npc, link);
        Assert.That(link.Count, Is.EqualTo(2));

        npc.AiState.Update(Field.FieldTick);
        link.Share();

        Assert.That(test.Errors, Is.Empty);
        Assert.That(link.Count, Is.EqualTo(1));
        Assert.That(npc.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(0));
        Assert.That(owner.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(100));
    }

    // The share on the field (HealthLink.Share, run before each member's update): a hit on one no_die member passes
    // to the other, and the link's floor of 1 holds both; a broadcast of the new health goes out for each.
    [Test]
    public void Share_PassesAHitOnAndHoldsTheFloor() {
        Spawn([]);
        Assert.That(Field.NpcMetadata.TryGet(NpcId, out NpcMetadata? metadata), Is.True);
        FieldNpc owner = Field.SpawnNpc(metadata!, new Vector3(1200, 0, 0), Vector3.Zero)!;
        owner.KeepAlive = true;
        npc.KeepAlive = true;
        var link = new HealthLink(owner);
        link.Add(npc);

        npc.Stats.Values[BasicAttribute.Health].Current = 70;
        link.Share();
        Assert.That(owner.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(70));
        Assert.That(npc.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(70));

        owner.Stats.Values[BasicAttribute.Health].Current = 1;
        npc.Stats.Values[BasicAttribute.Health].Current = 1;
        link.Share();
        Assert.That(owner.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(1));
        Assert.That(npc.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(1));
        Assert.That(test.Errors, Is.Empty);
    }

    // KR AI_Witch2CerberosTrainer_PaterA.xml: <node name="teleport" pos="-2700, -1800, 2750" isKeepBattle="true"> (its
    // children then target a far player, 300 to 1300 away). The node holds the battle; one without the flag does not.
    [Test]
    public void Teleport_IsKeepBattle_HoldsTheBattle() {
        Spawn([new TeleportNode("teleport", [Standby(1000)], new Vector3(-2700, -1800, 2750), 0, Vector3.Zero, 0, 0, 0, true)]);
        npc.AiState.Update(Field.FieldTick);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(npc.Position, Is.EqualTo(new Vector3(-2700, -1800, 2750)));
        Assert.That(npc.BattleState.KeepBattle, Is.True);

        Spawn([new TeleportNode("teleport", [Standby(1000)], new Vector3(-2700, -1800, 2750), 0, Vector3.Zero, 0, 0, 0, false)]);
        npc.AiState.Update(Field.FieldTick);
        Assert.That(npc.BattleState.KeepBattle, Is.False);
    }

    // KR AI_Witch2CerberosTrainer_PaterB.xml: a teleport with isKeepBattle whose children retarget, trace, cast and
    // stand by. The hold lasts while the node's children run (here its standby, 1000 ms), with no target; when the AI
    // steps on past the node the hold ends: the npc leaves the battle without starting the node's next sibling (the
    // 5000 ms standby) and runs battleEnd.
    [Test]
    public void KeepBattle_EndsWhenItsNodeHasRun() {
        Spawn([new TeleportNode("teleport", [Standby(1000)], new Vector3(100, 0, 0), 0, Vector3.Zero, 0, 0, 0, true), Standby(5000)],
            battleEnd: [SetValue("Ended", 1)]);
        Run();
        NpcTask? held = CurrentTask;
        typeof(BattleState).GetProperty(nameof(BattleState.Target))!.SetValue(npc.BattleState, null);
        Run(5);
        Assert.That(npc.BattleState.InBattle, Is.True, "held while the node's standby runs");
        Assert.That(CurrentTask, Is.SameAs(held));

        Run(6);
        Assert.That(npc.BattleState.KeepBattle, Is.False);
        Assert.That(npc.BattleState.InBattle, Is.False);
        Assert.That(npc.AiExtraData.GetValueOrDefault("Ended"), Is.EqualTo(1), "battleEnd ran");
        Assert.That(test.Errors, Is.Empty);
    }

    // KR BossDungeon/EyeOfLapenta/AI_YuperiaRbladerDark.xml: <condition name="extraData" isKeepBattle="true"
    // key="SpecialPattern" value="2"> in a conditions node, its branch setting SpecialPattern 3 (the standby before it
    // left out). The passing condition holds the battle while its branch runs (here a standby).
    [Test]
    public void ExtraDataCondition_IsKeepBattle_HoldsTheBattle() {
        var condition = new ExtraDataCondition("extraData", [SetValue("SpecialPattern", 3), Standby(5000)], "SpecialPattern", 2, AiConditionOp.Equal, true);
        Spawn([new ConditionsNode("conditions", [], [condition], 0, 0, false)]);
        npc.AiExtraData["SpecialPattern"] = 2;
        for (int i = 0; i < 3; i++) {
            npc.AiState.Update(Field.FieldTick);
        }

        Assert.That(test.Errors, Is.Empty);
        Assert.That(npc.AiExtraData["SpecialPattern"], Is.EqualTo(3), "the branch ran");
        Assert.That(npc.BattleState.KeepBattle, Is.True);
    }

    private void Run(int updates = 1) {
        for (int i = 0; i < updates; i++) {
            SetTick(Field.FieldTick + 100);
            npc.AiState.Update(Field.FieldTick);
        }
    }

    // KR AI_Balrog_Chaos.xml: a select of 3 ShowVibrate nodes, each with cooltime="82000". The ingest dropped the
    // cooltime, so a group showed on every pass. Within its cooltime the node is not picked; the select's other child
    // runs instead.
    [Test]
    public void ShowVibrate_Cooltime_HoldsTheNodeInASelect() {
        Spawn([new SelectNode("select", [new ShowVibrateNode("ShowVibrate", [SetValue("Shown", 1, isModify: true)], 1, 82000),
            SetValue("Fallback", 1, isModify: true)], [9999, 0], false)]);
        typeof(FieldManager).GetField("<Vibrate>k__BackingField", Any)!.SetValue(Field, new AiVibrate([]));
        Run(3);
        Assert.That(npc.AiExtraData.GetValueOrDefault("Shown"), Is.EqualTo(1));
        Assert.That(npc.AiExtraData.GetValueOrDefault("Fallback"), Is.EqualTo(2));
        Assert.That(test.Errors, Is.Empty);
    }

    // KR AI_Default.xml and 69 more: <battle startAni="Up_A" endAni="Down_A">. As the battle starts the npc plays Up_A
    // before its battle tree runs; as the battle ends with the npc alive it plays Down_A before battleEnd runs.
    [Test]
    public void Battle_StartAniThenTheTree_EndAniThenBattleEnd() {
        Spawn([SetValue("Fought", 1, isModify: true), Standby(100)], sequences: ["Idle_A", "Up_A", "Down_A"],
            battleEnd: [SetValue("Ended", 1)], startAni: "Up_A", endAni: "Down_A");
        Run();
        Assert.That(CurrentTask, Is.InstanceOf<MovementState.NpcEmoteTask>());
        Assert.That(((MovementState.NpcEmoteTask) CurrentTask!).Sequence, Is.EqualTo("Up_A"));
        Assert.That(npc.AiExtraData.ContainsKey("Fought"), Is.False, "the tree waits for startAni");

        CurrentTask!.Cancel();
        Run();
        Assert.That(npc.AiExtraData.GetValueOrDefault("Fought"), Is.EqualTo(1));

        typeof(BattleState).GetProperty(nameof(BattleState.Target))!.SetValue(npc.BattleState, null);
        CurrentTask?.Cancel();
        Run();
        Assert.That(((MovementState.NpcEmoteTask) CurrentTask!).Sequence, Is.EqualTo("Down_A"));
        Assert.That(npc.AiExtraData.ContainsKey("Ended"), Is.False, "battleEnd waits for endAni");
        CurrentTask!.Cancel();
        Run();
        Assert.That(npc.AiExtraData.GetValueOrDefault("Ended"), Is.EqualTo(1));
        Assert.That(test.Errors, Is.Empty);
    }

    private void SetHealthPercent(long percent) {
        Stat health = npc.Stats.Values[BasicAttribute.Health];
        health.Add(health.Total * percent / 100 - health.Current);
    }

    // KR AI_SkyFortress_Mason.xml: <node name="SetValue" key="BattleEnd" value="1" isModify="1" /> adds 1 at each run
    // (the comment: each standby adds 1 until the value reaches 30); <node name="SetValue" key="MoveGo" value="0" />
    // sets. A modify of a key not set yet sets it.
    [Test]
    public void SetValue_IsModifyAdds_ElseSets() {
        Spawn([SetValue("BattleEnd", 1, isModify: true)]);
        Run();
        Assert.That(npc.AiExtraData["BattleEnd"], Is.EqualTo(1));
        npc.AiExtraData["BattleEnd"] = 28;
        Run();
        Assert.That(npc.AiExtraData["BattleEnd"], Is.EqualTo(29));

        Spawn([SetValue("MoveGo", 0)]);
        npc.AiExtraData["MoveGo"] = 1;
        Run();
        Assert.That(npc.AiExtraData["MoveGo"], Is.EqualTo(0));
        Assert.That(test.Errors, Is.Empty);
    }

    // KR AI_SkyFortress_Mason.xml: a conditions node whose first condition is extraData BattleEnd greaterEqual 30 and
    // whose last is true. The first condition that passes runs, and only it.
    [Test]
    public void Conditions_TheFirstThatPassesRuns() {
        Entry[] Battle() => [new ConditionsNode("conditions", [], [
            new ExtraDataCondition("extraData", [SetValue("Ran", 1)], "BattleEnd", 30, AiConditionOp.GreaterEqual, false),
            new TrueCondition("true", [SetValue("Ran", 2)]),
        ], 0, 0, false)];

        Spawn(Battle());
        npc.AiExtraData["BattleEnd"] = 30;
        Run();
        Assert.That(npc.AiExtraData["Ran"], Is.EqualTo(1));

        Spawn(Battle());
        npc.AiExtraData["BattleEnd"] = 29;
        Run();
        Assert.That(npc.AiExtraData["Ran"], Is.EqualTo(2));
        Assert.That(test.Errors, Is.Empty);
    }

    // KR AI_Alex_AnchorLizard.xml: <node name="select" prob="9999,1000,0"> whose first child has cooltime="999999999"
    // (its comment: first time only) and whose last has weight 0 (KR AI_SkyFortress_Mason.xml: prob="99999,0"). The
    // first child runs once; with it on its cooltime the select falls back to the child of weight 0.
    [Test]
    public void Select_CooltimeOnce_ThenTheZeroWeightChild() {
        var once = new SetValueNode("SetValue", [], "Once", 1, 0, 999999999, true, false);
        Spawn([new SelectNode("select", [once, SetValue("Fallback", 1, isModify: true)], [9999, 0], false)]);
        Run();
        Assert.That(npc.AiExtraData["Once"], Is.EqualTo(1));
        Assert.That(npc.AiExtraData.ContainsKey("Fallback"), Is.False);

        Run(3);
        Assert.That(npc.AiExtraData["Once"], Is.EqualTo(1), "the first child is on its cooltime");
        Assert.That(npc.AiExtraData["Fallback"], Is.EqualTo(3));
        Assert.That(test.Errors, Is.Empty);
    }

    // KR AI_GigantikaHead.xml: <node name="select" prob="1,1,1,1,1,1"> of six summon spots, then <node name="RemoveMe" />.
    // One child of the select runs, once, and then the node after the select.
    [Test]
    public void Select_OneChildOnce_ThenTheNextSibling() {
        Spawn([
            new SelectNode("select", [SetValue("Summon", 1, isModify: true), SetValue("Summon", 1, isModify: true)], [1, 1], false),
            SetValue("After", 1),
        ]);
        Run();
        Assert.That(npc.AiExtraData["Summon"], Is.EqualTo(1));
        Assert.That(npc.AiExtraData.GetValueOrDefault("After"), Is.EqualTo(1));
        Assert.That(test.Errors, Is.Empty);
    }

    // KR AI_Alex_AnchorLizard.xml: <node name="target" type="near" from="10" to="500" /> after a skill. The npc turns
    // to the nearest player in 10 to 500 when the node runs, from a target it had 400 away.
    [Test]
    public void Target_Near_TakesTheNearestInItsWindow() {
        Spawn([Target(NodeTargetType.Near, 10, 500)], position: Vector3.Zero);
        FieldPlayer far = AddPlayer(2, 400);
        FieldPlayer near = AddPlayer(3, 100);
        AddPlayer(4, 5);
        npc.BattleState.ForceTarget(far);
        Run();
        Assert.That(npc.BattleState.Target, Is.SameAs(near));
        Assert.That(test.Errors, Is.Empty);
    }

    // KR AI_Witch2CerberosTrainer_PaterB.xml: a teleport whose first child is a far target node, 300 to 1300 (1092 far
    // nodes in KR). The farthest player in the window is the target; one past the window is not. A far node with no
    // window (4 in KR) takes the farthest in sight.
    [Test]
    public void Target_Far_TakesTheFarthestInItsWindow() {
        Spawn([Target(NodeTargetType.Far, 300, 1300)], position: Vector3.Zero);
        FieldPlayer near = AddPlayer(2, 400);
        FieldPlayer far = AddPlayer(3, 1200);
        AddPlayer(4, 1500);
        AddPlayer(5, 100);
        npc.BattleState.ForceTarget(near);
        Run();
        Assert.That(npc.BattleState.Target, Is.SameAs(far));

        Spawn([Target(NodeTargetType.Far, 0, 0)], position: Vector3.Zero);
        AddPlayer(2, 400);
        FieldPlayer farthest = AddPlayer(3, 2500);
        npc.BattleState.ForceTarget(test.Session.Player);
        Run();
        Assert.That(npc.BattleState.Target, Is.SameAs(farthest));
        Assert.That(test.Errors, Is.Empty);
    }

    // KR: 687 near target nodes name only a center (an arena's middle), no from or to. The player nearest the center
    // is the target.
    [Test]
    public void Target_NearCenterWithoutWindow_TakesTheNearestToTheCenter() {
        var node = new TargetNode("target", [], NodeTargetType.Near, 0, 0, 0, 0, 0, 0, new Vector3(1000, 0, 0), NodeAiTarget.DefaultTarget, false, 0, 0, false);
        Spawn([node], position: Vector3.Zero);
        AddPlayer(2, 300);
        FieldPlayer byCenter = AddPlayer(3, 900);
        npc.BattleState.ForceTarget(test.Session.Player);
        Run();
        Assert.That(npc.BattleState.Target, Is.SameAs(byCenter));
        Assert.That(test.Errors, Is.Empty);
    }

    // KR AI_Alex_AnchorLizard.xml: a standby with cooltime="10000" (its comment: the periodic target switch) whose child is
    // <node name="target" type="rand" from="10" to="1500" />. Each run picks one of the players in the window at
    // random; with none in it the npc keeps its target.
    [Test]
    public void Target_Rand_PicksAtRandomInItsWindow() {
        Spawn([Target(NodeTargetType.Rand, 10, 1500)], position: Vector3.Zero);
        FieldPlayer first = AddPlayer(2, 400);
        FieldPlayer second = AddPlayer(3, 800);
        FieldPlayer outside = AddPlayer(4, 2000);
        var picked = new HashSet<IActor>();
        for (int i = 0; i < 60; i++) {
            npc.BattleState.ForceTarget(outside);
            Run();
            picked.Add(npc.BattleState.Target!);
        }
        Assert.That(picked, Is.EquivalentTo(new IActor[] { first, second }));

        Spawn([Target(NodeTargetType.Rand, 10, 300)], position: Vector3.Zero);
        FieldPlayer kept = AddPlayer(2, 400);
        npc.BattleState.ForceTarget(kept);
        Run();
        Assert.That(npc.BattleState.Target, Is.SameAs(kept));
        Assert.That(test.Errors, Is.Empty);
    }

    // KR: 17 rand, 15 randAssociated and 9 random target nodes have no from or to. Each run picks among every player in
    // sight, at random.
    [Test]
    public void Target_RandWithoutWindow_PicksAnyoneInSight() {
        Spawn([Target(NodeTargetType.Rand, 0, 0)], position: Vector3.Zero);
        FieldPlayer first = AddPlayer(2, 400);
        FieldPlayer second = AddPlayer(3, 2500);
        AddPlayer(4, 3500);
        var picked = new HashSet<IActor>();
        for (int i = 0; i < 60; i++) {
            npc.BattleState.ForceTarget(first);
            Run();
            picked.Add(npc.BattleState.Target!);
        }
        Assert.That(picked, Is.EquivalentTo(new IActor[] { test.Session.Player, first, second }));
        Assert.That(test.Errors, Is.Empty);
    }

    // KR: 15 randAssociated nodes carry the comment "a random target among the players who attacked it"; 116
    // nearAssociated nodes. The nearest player who dealt the npc damage is the target, though another stands nearer;
    // with no dealer the node picks as plain near.
    [Test]
    public void Target_NearAssociated_TakesTheNearestDealer() {
        Spawn([Target(NodeTargetType.NearAssociated, 10, 1500)], position: Vector3.Zero);
        FieldPlayer near = AddPlayer(2, 200);
        FieldPlayer dealer = AddPlayer(3, 900);
        npc.BattleState.ForceTarget(dealer);
        Run();
        Assert.That(npc.BattleState.Target, Is.SameAs(near), "no dealer yet");

        npc.RecordDamage(dealer, 10);
        npc.BattleState.ForceTarget(near);
        Run();
        Assert.That(npc.BattleState.Target, Is.SameAs(dealer));
        Assert.That(test.Errors, Is.Empty);
    }

    // The target a node kept with no actor in its window (rand 10 to 300, target 400 away) stays through the npc's own
    // updates, which check it against the npc's sight (3000), not the node's window; out of sight it is let go of. Found
    // again by the npc's own search (200 away, in the window), it is held by the window again.
    [Test]
    public void Target_KeptPastTheWindow_StaysUntilOutOfSight() {
        Spawn([Target(NodeTargetType.Rand, 10, 300)], position: Vector3.Zero);
        FieldPlayer kept = AddPlayer(2, 400);
        npc.BattleState.ForceTarget(kept);
        Run();
        for (int i = 0; i < 10; i++) {
            SetTick(Field.FieldTick + 100);
            npc.BattleState.Update(Field.FieldTick);
        }
        Assert.That(npc.BattleState.Target, Is.SameAs(kept));

        kept.Position = new Vector3(3500, 0, 0);
        SetTick(Field.FieldTick + 1000);
        npc.BattleState.Update(Field.FieldTick);
        Assert.That(npc.BattleState.Target, Is.Null);

        kept.Position = new Vector3(200, 0, 0);
        SetTick(Field.FieldTick + 1000);
        npc.BattleState.Update(Field.FieldTick);
        Assert.That(npc.BattleState.Target, Is.SameAs(kept));
        kept.Position = new Vector3(400, 0, 0);
        SetTick(Field.FieldTick + 100);
        npc.BattleState.Update(Field.FieldTick);
        Assert.That(npc.BattleState.Target, Is.Null);
        Assert.That(test.Errors, Is.Empty);
    }

    // KR AI_Default.xml (every AI_DefaultNew monster): a nearAssociated node, 10 to 1200, in the battle tree; the npcs
    // have a sight of up to 6000. Once the battle ends the node's window is gone: the npc's next search is its own
    // sight, so a player 2000 away (in sight 3000, out of the window 10 to 300) is taken. Near nodes alike.
    [TestCase(NodeTargetType.Near)]
    [TestCase(NodeTargetType.NearAssociated)]
    public void Target_BattleEnd_SearchesTheSightNotTheNodeWindow(NodeTargetType type) {
        Spawn([Target(type, 10, 300)], position: Vector3.Zero);
        Run();
        Assert.That(npc.BattleState.TargetNode, Is.Not.Null);

        test.Session.Player.Position = new Vector3(5000, 0, 0);
        SetTick(Field.FieldTick + 1000);
        npc.BattleState.Update(Field.FieldTick);
        Assert.That(npc.BattleState.Target, Is.Null, "out of sight");
        Run();
        Assert.That(npc.BattleState.InBattle, Is.False);

        FieldPlayer far = AddPlayer(2, 2000);
        SetTick(Field.FieldTick + 1000);
        npc.BattleState.Update(Field.FieldTick);
        Assert.That(npc.BattleState.Target, Is.SameAs(far));
        Assert.That(test.Errors, Is.Empty);
    }

    // KR: 55 hasAdditional target nodes; their comments say the boss targets the player its effect marked, and goes on
    // to its next target node when no one is marked. The marked player is the target though others stand nearer;
    // with no one marked the npc keeps its target.
    [Test]
    public void Target_HasAdditional_TakesOnlyTheMarked() {
        var node = new TargetNode("target", [], NodeTargetType.HasAdditional, 0, 0, 70000001, 1, 0, 0, Vector3.Zero, NodeAiTarget.Hostile, false, 0, 0, false);
        Spawn([node], position: Vector3.Zero, skill: new NpcMetadataSkill([], 0));
        KnowEffect(70000001);
        FieldPlayer near = AddPlayer(2, 200);
        FieldPlayer marked = AddPlayer(3, 800);
        npc.BattleState.ForceTarget(near);
        Run();
        Assert.That(npc.BattleState.Target, Is.SameAs(near), "no one marked");

        marked.Buffs.AddBuff(npc, marked, 70000001, 1, Field.FieldTick);
        Run();
        Assert.That(npc.BattleState.Target, Is.SameAs(marked));
        Assert.That(test.Errors, Is.Empty);
    }

    // A hasAdditional node with noChangeWhenNoTarget takes no target when the npc has none, as the npc's own update
    // does not search under it. The npc is held in battle (isKeepBattle) with no target, so its battle tree runs the
    // node; the test player is a hostile npc's target type and stands in sight.
    [Test]
    public void Target_HasAdditionalNoChangeWhenNoTarget_TakesNoneWithoutATarget() {
        Spawn([new TargetNode("target", [], NodeTargetType.HasAdditional, 0, 0, 0, 0, 0, 0, Vector3.Zero, NodeAiTarget.Hostile, true, 0, 0, false)],
            position: Vector3.Zero);
        typeof(BattleState).GetProperty(nameof(BattleState.Target))!.SetValue(npc.BattleState, null);
        npc.BattleState.KeepBattle = true;
        Run();
        Assert.That(npc.BattleState.Target, Is.Null);
        Assert.That(test.Errors, Is.Empty);
    }

    // KR AI_Alex_AnchorLizard.xml: <condition name="hpOver" value="40"> then <condition name="true"> (its comment: 40%
    // and below). At 40% health hpOver 40 still passes; at 39% the true branch runs.
    [Test]
    public void HpOver_PassesAtTheValueAndAbove() {
        Entry[] Battle() => [new ConditionsNode("conditions", [], [
            new HpOverCondition("hpOver", [SetValue("Ran", 1)], 40),
            new TrueCondition("true", [SetValue("Ran", 2)]),
        ], 0, 0, false)];

        Spawn(Battle());
        SetHealthPercent(40);
        Run();
        Assert.That(npc.AiExtraData["Ran"], Is.EqualTo(1));

        Spawn(Battle());
        SetHealthPercent(39);
        Run();
        Assert.That(npc.AiExtraData["Ran"], Is.EqualTo(2));
        Assert.That(test.Errors, Is.Empty);
    }

    // KR AI_SkyFortress_Mason.xml: <reserved><condition name="hpLess" value="100"><node name="SetValue" key="BattleEnd"
    // value="0" /></condition></reserved>. The reserved branch runs once when it passes (at full health, as hpLess 100
    // passes at 100%), before the battle tree; the battle's modify then counts from 0.
    [Test]
    public void Reserved_HpLess_RunsOnceBeforeTheBattle() {
        Spawn([SetValue("BattleEnd", 1, isModify: true)], [new HpLessCondition("hpLess", [SetValue("BattleEnd", 0)], 100)]);
        npc.AiExtraData["BattleEnd"] = 25;
        Run(3);

        Assert.That(npc.AiExtraData["BattleEnd"], Is.EqualTo(2), "reset to 0 once, then 1 added twice");
        Assert.That(test.Errors, Is.Empty);
    }

    private static HpLessCondition Phase(int health, string key) =>
        new("hpLess", [Standby(1000), SetValue(key, 1, isModify: true), Standby(1000)], health);

    private int Ran(string key) => npc.AiExtraData.GetValueOrDefault(key);

    // The updates until the npc's phases and battle have run for a while; each update ends the stand before it.
    private void RunFor(int ms) => Run(ms / 100);

    // One hit past two thresholds: both phases run whole, one after the other, and the battle tree waits. Before, only
    // the last one ran.
    [Test]
    public void TwoPhasesPassedByOneHit_RunOneAfterTheOther() {
        Spawn([SetValue("Battle", 1, isModify: true), Standby(100)], [Phase(75, "First"), Phase(38, "Second")]);
        SetHealthPercent(30);

        RunFor(1500);
        Assert.That((Ran("First"), Ran("Second"), Ran("Battle")), Is.EqualTo((1, 0, 0)));
        RunFor(2000);
        Assert.That((Ran("First"), Ran("Second"), Ran("Battle")), Is.EqualTo((1, 1, 0)));
        RunFor(6000);
        Assert.That((Ran("First"), Ran("Second")), Is.EqualTo((1, 1)), "each phase runs once");
        Assert.That(Ran("Battle"), Is.GreaterThan(1));
        Assert.That(test.Errors, Is.Empty);
    }

    // Varrekant 29000203's fights: the second threshold is passed while the first phase stands. Before, the rest of the
    // first phase was dropped.
    [Test]
    public void APhasePassedDuringAnother_WaitsForItsEnd() {
        Spawn([SetValue("Battle", 1, isModify: true), Standby(100)], [Phase(75, "First"), Phase(38, "Second")]);
        RunFor(500);
        int battle = Ran("Battle");
        Assert.That(battle, Is.GreaterThan(0));
        SetHealthPercent(70);
        RunFor(500);
        SetHealthPercent(30);

        // Still in the last stand of the second phase.
        RunFor(3400);

        Assert.That((Ran("First"), Ran("Second")), Is.EqualTo((1, 1)));
        Assert.That(Ran("Battle"), Is.EqualTo(battle), "no battle node between the phases");
        Assert.That(test.Errors, Is.Empty);
    }

    // The boss dies with a phase waiting: it does not come after the death.
    [Test]
    public void APhaseThatWaits_DoesNotRunAfterTheDeath() {
        Spawn([Standby(100)], [Phase(75, "First"), Phase(38, "Second")]);
        SetHealthPercent(30);
        RunFor(500);

        npc.AiState.RunDeathBattleEnd();
        RunFor(6000);

        Assert.That((Ran("First"), Ran("Second")), Is.EqualTo((0, 0)));
        Assert.That(test.Errors, Is.Empty);
    }

    // The battle ends with a phase waiting and the boss heals: the next battle starts without it, and it comes when its
    // health is passed again. The one that had started does not come twice.
    [Test]
    public void APhaseThatWaitedAtTheBattlesEnd_ComesAtItsHealthInTheNextBattle() {
        Spawn([Standby(100)], [Phase(75, "First"), Phase(38, "Second"), Phase(10, "Third")]);
        SetHealthPercent(30);
        RunFor(1500);
        Assert.That((Ran("First"), Ran("Second")), Is.EqualTo((1, 0)));

        EndBattle();
        RunFor(500);
        SetHealthPercent(100);
        npc.BattleState.ForceTarget(test.Session.Player);
        RunFor(4000);
        Assert.That((Ran("First"), Ran("Second")), Is.EqualTo((1, 0)), "healed past it");

        SetHealthPercent(5);
        RunFor(6000);
        Assert.That((Ran("First"), Ran("Second"), Ran("Third")), Is.EqualTo((1, 1, 1)));
        Assert.That(test.Errors, Is.Empty);
    }

    private static SkillNode SkillAt(int idx) =>
        new("skill", [], idx, 0, 0, false, Vector3.Zero, 1, 0, 0, 0, 0, false);

    private void SpawnWithSkill(Entry[] battle) {
        Spawn(battle, skill: new NpcMetadataSkill([new NpcMetadataSkill.Entry(1, 1)], 0));
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        npc.Skills[0] = new SkillMetadata(1, 1, null, property, null!, null!);
    }

    // KR: 485 skill nodes name a level (a boss casts its idx 11 at level 2 in one phase). The node's level is cast; a
    // level the skill data lacks, or none, casts the npc's own.
    [TestCase((short) 2, (short) 2)]
    [TestCase((short) 0, (short) 1)]
    [TestCase((short) 3, (short) 1)]
    public void SkillNode_Level_IsTheLevelCast(short nodeLevel, short cast) {
        SpawnWithSkill([new SkillNode("skill", [], 1, nodeLevel, 0, false, Vector3.Zero, 1, 0, 0, 0, 0, false)]);
        var skills = (SkillMetadataStorage) typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.GetValue(Field)!;
        object cache = typeof(MetadataStorage<(int, short), SkillMetadata>).GetField("Cache", Any)!.GetValue(skills)!;
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(1, (short) 2), npc.Skills[0]! with { Level = 2 }]);
        Run();
        Assert.That(CurrentTask, Is.InstanceOf<MovementState.NpcSkillCastTask>());
        Assert.That(((MovementState.NpcSkillCastTask) CurrentTask!).SkillLevel, Is.EqualTo(cast));
    }

    private void EndBattle() => typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, null);

    // A battle that ends with the npc alive runs the battleEnd tree (KR AI files' <battleEnd>), once.
    [Test]
    public void BattleEnd_RunsWhenTheBattleEndsAlive() {
        Spawn([Standby(1200)], battleEnd: [SetValue("Ended", 1, isModify: true)]);
        npc.AiState.Update(Field.FieldTick);
        Assert.That(npc.AiExtraData.ContainsKey("Ended"), Is.False);

        EndBattle();
        SetTick(2_000_000); // the standby's limit has passed
        npc.AiState.Update(Field.FieldTick);
        npc.AiState.Update(Field.FieldTick);

        Assert.That(npc.AiExtraData["Ended"], Is.EqualTo(1));
    }

    // Field time moves on in 100 ms updates up to until (the field tick and the npc's update tick are one clock).
    private void RunTo(long until, FieldNpc? mob = null) {
        mob ??= npc;
        for (long tick = Field.FieldTick + 100; tick <= until; tick += 100) {
            SetTick(tick);
            mob.Update(tick);
        }
    }

    // A monster of one of the field's spawn regions (FieldNpc.Owner): it gives up on its target (FieldNpc.Leashes).
    private void FromRegion() => typeof(FieldNpc).GetField("<Owner>k__BackingField", Any)!
        .SetValue(npc, RuntimeHelpers.GetUninitializedObject(typeof(FieldMobSpawn)));

    // A damaged npc in battle, then out of it with no player in sight: returns the tick its battle ended.
    private long EndBattleDamaged(long health) {
        RunTo(Field.FieldTick + 500);
        Assert.That(npc.BattleState.InBattle, Is.True);
        npc.Stats.Values[BasicAttribute.Health].Current = health;
        EndBattle();
        test.Session.Player.Position = new Vector3(-20000, 0, 0);
        RunTo(Field.FieldTick + 100);
        Assert.That(npc.BattleState.InBattle, Is.False);
        test.TakeSent();
        return Field.FieldTick;
    }

    private int StatPackets() => test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.Stat);

    // Retail: a mob out of battle regains 1.6666% of its full health every second from 3 s after the battle ended, and
    // every step goes to the field; no snap to full health.
    [Test]
    public void Regen_StartsThreeSecondsAfterTheBattleAndStepsEverySecond() {
        Spawn([Standby(1200)]);
        Stat health = npc.Stats.Values[BasicAttribute.Health];
        long end = EndBattleDamaged(50);

        RunTo(end + 2900);
        Assert.That(health.Current, Is.EqualTo(50), "before the start time");
        Assert.That(StatPackets(), Is.Zero);
        RunTo(end + 3000);
        Assert.That(health.Current, Is.EqualTo(51));
        RunTo(end + 3900);
        Assert.That(health.Current, Is.EqualTo(51));
        RunTo(end + 5000);
        Assert.That(health.Current, Is.EqualTo(53));
        Assert.That(StatPackets(), Is.EqualTo(3));
        Assert.That(test.Errors, Is.Empty);
    }

    // The step is the percent of the full health, at least 1.
    [Test]
    public void Regen_StepIsThePercentOfTheFullHealth() {
        Spawn([Standby(1200)], edit: metadata => metadata with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 60000 }, [], [], [], []),
        });
        Stat health = npc.Stats.Values[BasicAttribute.Health];
        Assert.That(health.Total, Is.EqualTo(60000));
        long end = EndBattleDamaged(1000);

        RunTo(end + 3000);
        Assert.That(health.Current, Is.EqualTo(1999));
    }

    // A hit taken out of battle puts the next step back to 3 s after it; a battle taken up again stops the regen.
    [Test]
    public void Regen_WaitsAfterAHitAndStopsInBattle() {
        Spawn([Standby(1200)]);
        Stat health = npc.Stats.Values[BasicAttribute.Health];
        FieldPlayer dealer = AddPlayer(9001, 5000);
        dealer.InvisibleFromNpc = true;
        long end = EndBattleDamaged(50);

        RunTo(end + 2000);
        npc.RecordDamage(dealer, 1);
        RunTo(end + 4900);
        Assert.That(health.Current, Is.EqualTo(50), "the hit put the start back");
        RunTo(end + 5000);
        Assert.That(health.Current, Is.EqualTo(51));

        test.Session.Player.Position = Vector3.Zero;
        npc.BattleState.ForceTarget(test.Session.Player);
        RunTo(end + 10000);
        Assert.That(npc.BattleState.InBattle, Is.True);
        Assert.That(health.Current, Is.EqualTo(51), "in battle again");
    }

    // A hit taken out of battle from a player the monster does not see (out of its sight, or hidden from it) starts no
    // battle; the health it took comes back as after a battle, from 3 s after the hit, and the dealers clear at full.
    [Test]
    public void Regen_AfterAHitTakenOutOfBattle() {
        Spawn([Standby(1200)]);
        Stat health = npc.Stats.Values[BasicAttribute.Health];
        FieldPlayer dealer = AddPlayer(9001, 5000);
        dealer.InvisibleFromNpc = true;
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, null);
        test.Session.Player.Position = new Vector3(-20000, 0, 0);
        RunTo(Field.FieldTick + 500);
        Assert.That(npc.BattleState.InBattle, Is.False);

        npc.RecordDamage(dealer, 20);
        health.Current = 80;
        long hit = Field.FieldTick;
        RunTo(hit + 2900);
        Assert.That(npc.BattleState.InBattle, Is.False, "no battle");
        Assert.That(health.Current, Is.EqualTo(80));
        RunTo(hit + 3000);
        Assert.That(health.Current, Is.EqualTo(81));
        RunTo(hit + 23000);
        Assert.Multiple(() => {
            Assert.That(health.Current, Is.EqualTo(100));
            Assert.That(npc.DamageByDealer.Any(), Is.False);
        });
    }

    // At full health the fight is over: the earlier damage no longer counts for the kill, and the regen stops.
    [Test]
    public void Regen_ClearsTheDealersAtFullHealth() {
        Spawn([Standby(1200)]);
        Stat health = npc.Stats.Values[BasicAttribute.Health];
        FieldPlayer dealer = AddPlayer(9001, 5000);
        dealer.InvisibleFromNpc = true;
        npc.RecordDamage(dealer, 2);
        long end = EndBattleDamaged(99);

        RunTo(end + 2900);
        Assert.That(npc.DamageByDealer.Any(), Is.True);
        RunTo(end + 3000);
        Assert.That(health.Current, Is.EqualTo(100));
        Assert.That(npc.DamageByDealer.Any(), Is.False);
        StatPackets();
        RunTo(end + 6000);
        Assert.That(StatPackets(), Is.Zero);
    }

    // A summon that took over its summoner's health (masterHP) regains up to that health, not its full health.
    [Test]
    public void Regen_StopsAtAMasterHpSummonsSummonedHealth() {
        SpawnWithSummonable();
        npc.Stats.Values[BasicAttribute.Health].Current = 40;
        npc.Summon(Summoned(), SummonOf(1, 1, 7, NodeSummonMaster.Slave, NodeSummonOption.MasterHp));
        FieldNpc summon = Field.Mobs.Values.Single(mob => mob.Value.Id == SummonedId);
        Stat health = summon.Stats.Values[BasicAttribute.Health];
        summon.BattleState.ForceTarget(test.Session.Player);
        RunTo(Field.FieldTick + 500, summon);
        Assert.That(summon.BattleState.InBattle, Is.True);
        health.Current = 30;

        typeof(BattleState).GetField("target", Any)!.SetValue(summon.BattleState, null);
        test.Session.Player.Position = new Vector3(-20000, 0, 0);
        RunTo(Field.FieldTick + 30000, summon);

        Assert.That(health.Current, Is.EqualTo(40));
        Assert.That(test.Errors, Is.Empty);
    }

    // The step waits for a hit that holds the health lock (a player's hit on the session thread): a killing hit that
    // lands while the step is due is not undone.
    [Test]
    public void Regen_WaitsForAHitInProgress() {
        Spawn([Standby(1200)]);
        Stat health = npc.Stats.Values[BasicAttribute.Health];
        long end = EndBattleDamaged(50);
        RunTo(end + 2900);

        System.Threading.Tasks.Task update;
        lock (npc.HealthLock) {
            long next = end + 3000;
            SetTick(next);
            update = System.Threading.Tasks.Task.Run(() => npc.Update(next));
            Assert.That(update.Wait(300), Is.False, "the step did not wait for the hit");
            health.Current = 0; // the killing hit
        }
        Assert.That(update.Wait(10000), Is.True);

        Assert.That(health.Current, Is.EqualTo(0));
    }

    // Retail: a field monster that trades no damage with its target gives up on it 8 s after it took it, whatever the
    // distance from its spawn, and walks home (Walk_A at its walk speed); it takes no target again on the way.
    [Test]
    public void Abandon_AFieldMonsterGivesUpAfterEightSecondsAndWalksHome() {
        Spawn([Standby(1200)], sequences: Walker, position: new Vector3(500, 0, 0), edit: metadata => metadata with {
            Action = metadata.Action with { WalkSpeed = 60, RunSpeed = 150 },
        });
        npc.Origin = new Vector3(1500, 0, 0);
        FromRegion();
        long start = Field.FieldTick;

        RunTo(start + 7900);
        Assert.That(npc.BattleState.TargetId, Is.Not.Zero);
        RunTo(start + 8000);
        Assert.Multiple(() => {
            Assert.That(npc.BattleState.TargetId, Is.Zero);
            Assert.That(npc.BattleState.LostReason, Is.EqualTo("abandoned"));
            Assert.That(npc.BattleState.Abandoned, Is.True);
            Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Walk));
            Assert.That(npc.Animation.PlayingSequence?.Name, Is.EqualTo("Walk_A"));
            Assert.That(typeof(MovementState).GetField("baseSpeed", Any)!.GetValue(npc.MovementState), Is.EqualTo(60f), "the walk speed");
        });
        // The test model's walk lasts one tick: the npc stands still from here and looks for targets again.
        RunTo(start + 8100);
        Assert.That(npc.BattleState.Abandoned, Is.True, "not while walking");
        RunTo(start + 9500);
        Assert.Multiple(() => {
            Assert.That(npc.BattleState.Abandoned, Is.False);
            Assert.That(npc.BattleState.TargetId, Is.Not.Zero, "the walk home ended");
        });
        Assert.That(test.Errors, Is.Empty);
    }

    // A monster whose battle ends with an endAni (Down_A) walks home once the animation is over, standing or chasing
    // when it gave up; while Down_A plays it takes no target, though its old target is still in sight.
    [TestCase(false)]
    [TestCase(true)]
    public void Abandon_TheWalkHomeFollowsTheBattleEndAnimation(bool chasing) {
        Spawn([chasing ? Trace(20000) : Standby(1200)], sequences: [.. Walker, "Up_A", "Down_A"], position: new Vector3(500, 0, 0),
            endAni: "Down_A", edit: metadata => metadata with {
                Action = metadata.Action with { WalkSpeed = 60, RunSpeed = 150 },
            });
        npc.Origin = new Vector3(1500, 0, 0);
        FromRegion();
        long start = Field.FieldTick;

        RunTo(start + 8000);
        Assert.That(npc.BattleState.Abandoned, Is.True);
        RunTo(start + 9000);
        Assert.Multiple(() => {
            Assert.That(((MovementState.NpcEmoteTask) CurrentTask!).Sequence, Is.EqualTo("Down_A"));
            Assert.That(npc.BattleState.Abandoned, Is.True, "not while Down_A plays");
            Assert.That(npc.BattleState.TargetId, Is.Zero);
        });

        CurrentTask!.Cancel(); // the animation's end
        RunTo(start + 9100);
        Assert.Multiple(() => {
            Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Walk));
            Assert.That(npc.Animation.PlayingSequence?.Name, Is.EqualTo("Walk_A"));
            Assert.That(npc.BattleState.Abandoned, Is.True);
        });
        Assert.That(test.Errors, Is.Empty);
    }

    // A rig without the battle's endAni plays nothing (the emote cancels itself as it starts): the walk home queued
    // behind it starts in the same update instead of waiting in the task queue for good.
    [TestCase(false)]
    [TestCase(true)]
    public void Abandon_TheWalkHomeStartsWhenTheRigHasNoEndAnimation(bool chasing) {
        Spawn([chasing ? Trace(20000) : Standby(1200)], sequences: Walker, position: new Vector3(500, 0, 0),
            endAni: "Down_A", edit: metadata => metadata with {
                Action = metadata.Action with { WalkSpeed = 60, RunSpeed = 150 },
            });
        npc.Origin = new Vector3(1500, 0, 0);
        FromRegion();
        long start = Field.FieldTick;

        RunTo(start + 8000);
        Assert.Multiple(() => {
            Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Walk));
            Assert.That(npc.Animation.PlayingSequence?.Name, Is.EqualTo("Walk_A"));
            Assert.That(npc.BattleState.TargetId, Is.Zero);
            Assert.That(npc.BattleState.Abandoned, Is.True);
        });
        Assert.That(test.Errors, Is.Empty);
    }

    // A battle that ends while a standby of the battle tree has time left (KMS AI_RuneBladeMob.xml stands by between
    // its traces): the endAni starts with the battle's end and the walk home follows it, with or without Down_A in the
    // rig. Before, the walk home queued under the standby and the endAni, queued when the standby ended, cancelled it:
    // a monster pushed away from its spawn stood where the battle left it.
    [TestCase(true)]
    [TestCase(false)]
    public void BattleEnd_DuringAStandby_TheWalkHomeFollowsTheEndAnimation(bool rigHasEndAni) {
        Spawn([Standby(5000)], sequences: rigHasEndAni ? [.. Walker, "Down_A"] : Walker, position: new Vector3(500, 0, 0),
            endAni: "Down_A", edit: metadata => metadata with {
                Action = metadata.Action with { WalkSpeed = 60, RunSpeed = 150 },
            });
        npc.Origin = new Vector3(1500, 0, 0);
        long start = Field.FieldTick;
        RunTo(start + 1000);
        Assert.That(CurrentTask, Is.InstanceOf<MovementState.NpcStandbyTask>());

        test.Session.Player.Position = new Vector3(0, 100000, 0);
        EndBattle();
        bool walked = false;
        for (long tick = start + 1100; tick <= start + 8000; tick += 100) {
            RunTo(tick);
            if (CurrentTask is MovementState.NpcEmoteTask { Sequence: "Down_A" } endAni) {
                endAni.Cancel(); // the animation's end
            }
            // The test model's walk lasts one tick (see Abandon_AFieldMonsterGivesUpAfterEightSecondsAndWalksHome).
            walked |= npc.MovementState.State == ActorState.Walk && npc.Animation.PlayingSequence?.Name == "Walk_A";
        }

        Assert.Multiple(() => {
            Assert.That(npc.BattleState.InBattle, Is.False);
            Assert.That(walked, Is.True, "the walk home started");
        });
        Assert.That(test.Errors, Is.Empty);
    }

    // A select's node with InitialCooltime 1 and Cooltime 999999 (a run-once opener of 19 KR AI scripts; KMS
    // AI_RuneBladeMob.xml's only attack) runs once, soon after the battle starts. Before, its first run waited
    // InitialCooltime + Cooltime.
    [Test]
    public void InitialCooltime_IsTheWaitForTheFirstRun() {
        Spawn([new SelectNode("select", [new SetValueNode("SetValue", [], "Opened", 1, 1, 999999, true, false), Standby(500)], [9999, 100], false)]);
        long start = Field.FieldTick;

        RunTo(start + 2000);
        Assert.That(npc.AiExtraData.GetValueOrDefault("Opened"), Is.EqualTo(1), "ran once");
        RunTo(start + 10000);
        Assert.That(npc.AiExtraData.GetValueOrDefault("Opened"), Is.EqualTo(1), "and not again");
        Assert.That(test.Errors, Is.Empty);
    }

    // A battle that ends without a death starts over at the walk home: the run-once opener runs again on the next pull.
    // Before, the battle tree's cooltimes stayed until the npc died, and the opener of a boss reset after a wipe never
    // ran again.
    [Test]
    public void InitialCooltime_TheOpenerRunsAgainAfterTheWalkHome() {
        Spawn([new SelectNode("select", [new SetValueNode("SetValue", [], "Opened", 1, 1, 999999, true, false), Standby(500)], [9999, 100], false)],
            sequences: Walker);
        long start = Field.FieldTick;
        RunTo(start + 2000);
        Assert.That(npc.AiExtraData.GetValueOrDefault("Opened"), Is.EqualTo(1), "ran once");

        test.Session.Player.Position = new Vector3(0, 100000, 0);
        EndBattle();
        RunTo(start + 5000);
        Assert.That(npc.BattleState.InBattle, Is.False, "the battle ended");

        test.Session.Player.Position = Vector3.Zero;
        npc.BattleState.ForceTarget(test.Session.Player);
        RunTo(start + 7000);
        Assert.That(npc.AiExtraData.GetValueOrDefault("Opened"), Is.EqualTo(2), "ran again on the next pull");
        Assert.That(test.Errors, Is.Empty);
    }

    // The walk home can clear the cooltimes while a jump is in the air; its landing does not start the jump's again.
    [Test]
    public void Cooltime_ClearedInTheAirStaysClearedAtTheLanding() {
        Spawn([new SelectNode("select", [new JumpNode("jump", [new SetValueNode("SetValue", [], "Landed", 1, 0, 0, true, false)], new Vector3(300, 0, 0), 100, 1f, NodeJumpType.JumpA, 999999, false), Standby(500)], [9999, 0], false)],
            sequences: Walker);
        long start = Field.FieldTick;
        RunTo(start + 1000);
        Assert.That(npc.MovementState.HoldsJump, Is.True, "in the air");
        npc.AiState.ResetBattleCooltimes();
        RunTo(start + 12000);
        Assert.That(npc.AiExtraData.GetValueOrDefault("Landed"), Is.EqualTo(2), "once more after the reset, then its cooltime holds");
        Assert.That(test.Errors, Is.Empty);
    }

    // Damage between the monster and its target, either way, counts the 8 s again.
    [TestCase(true)]
    [TestCase(false)]
    public void Abandon_ADamageExchangeCountsAgain(bool hitTaken) {
        Spawn([Standby(1200)]);
        FromRegion();
        long start = Field.FieldTick;

        RunTo(start + 6000);
        if (hitTaken) {
            npc.RecordDamage(test.Session.Player, 1);
        } else {
            npc.BattleState.Exchanged(test.Session.Player);
        }
        RunTo(start + 13900);
        Assert.That(npc.BattleState.TargetId, Is.Not.Zero);
        RunTo(start + 14000);
        Assert.That(npc.BattleState.TargetId, Is.Zero);
    }

    // A boss gives up after 15 s; an npc with its own combatAbandonTick after that time (999999: never in a fight).
    [TestCase(3, 0, 15000)]
    [TestCase(1, 999999, 999999)]
    [TestCase(1, 12000, 12000)]
    public void Abandon_TimeOfABossAndOfAnNpcsOwnTick(int npcClass, int abandonTick, int expected) {
        Spawn([Standby(1200)], edit: metadata => metadata with {
            Basic = metadata.Basic with { Class = npcClass },
            Combat = abandonTick == 0 ? null : new NpcMetadataCombat(abandonTick, 0, false, false),
        });
        FromRegion();
        long start = Field.FieldTick;

        RunTo(start + System.Math.Min(expected, 20000) - 100);
        Assert.That(npc.BattleState.TargetId, Is.Not.Zero);
        if (expected <= 20000) {
            RunTo(start + expected);
            Assert.That(npc.BattleState.TargetId, Is.Zero);
        }
    }

    // An npc of no spawn region (a script's or a trigger's) and a monster held in battle keep their target.
    [TestCase(false, false)]
    [TestCase(true, true)]
    public void Abandon_NotForAScriptNpcOrAMonsterHeldInBattle(bool region, bool keepBattle) {
        Spawn([Standby(1200)]);
        if (region) {
            FromRegion();
        }
        npc.BattleState.KeepBattle = keepBattle;

        RunTo(Field.FieldTick + 20000);

        Assert.That(npc.BattleState.TargetId, Is.Not.Zero);
    }

    // A monster in the air when its abandon time comes (an AI jump, or a step jump up a block) keeps its target until
    // it lands.
    [Test]
    public void Abandon_WaitsForAJumpToLand() {
        Spawn([Standby(1200)]);
        FromRegion();
        long start = Field.FieldTick;

        RunTo(start + 7900);
        npc.MovementState.StartJump(npc.Position, npc.Position + new Vector3(100, 0, 0), 1f, 1f);
        RunTo(start + 8100);
        Assert.Multiple(() => {
            Assert.That(npc.MovementState.IsJumping, Is.True);
            Assert.That(npc.BattleState.TargetId, Is.Not.Zero);
            Assert.That(npc.BattleState.Abandoned, Is.False);
        });
        RunTo(start + 9000);
        Assert.Multiple(() => {
            Assert.That(npc.MovementState.IsJumping, Is.False);
            Assert.That(npc.BattleState.TargetId, Is.Zero, "gave up once landed");
        });
    }

    // A monster that gives up next to its home (its walk home ends at once) looks for a target again 500 ms later, as
    // after any target search; the player it gave up on, still in its sight, is not taken back in the next update.
    [Test]
    public void Abandon_NextToHome_TheNextSearchIsHalfASecondLater() {
        Spawn([Standby(1200)]);
        npc.Origin = npc.Position;
        FromRegion();
        long start = Field.FieldTick;

        RunTo(start + 8000);
        Assert.That(npc.BattleState.Abandoned, Is.True);
        RunTo(start + 8100);
        Assert.That(npc.BattleState.Abandoned, Is.False, "home at once");
        RunTo(start + 8500);
        Assert.That(npc.BattleState.TargetId, Is.Zero);
        RunTo(start + 8600);
        Assert.That(npc.BattleState.TargetId, Is.Not.Zero);
    }

    // Retail: a target the monster cannot walk to (here 300 above the ground) is dropped after 6 s with no damage
    // between them, and not taken again until it is back in reach.
    [Test]
    public void Abandon_ATargetOutOfWalkReachIsDroppedAfterSixSeconds() {
        Spawn([Standby(1200)]);
        FromRegion();
        test.Session.Player.Position = new Vector3(0, 0, 300);
        long start = Field.FieldTick;

        RunTo(start + 5900);
        Assert.That(npc.BattleState.TargetId, Is.Not.Zero);
        RunTo(start + 6600);
        Assert.Multiple(() => {
            Assert.That(npc.BattleState.TargetId, Is.Zero);
            Assert.That(npc.BattleState.LostReason, Is.EqualTo("target out of reach"));
        });

        RunTo(start + 12000);
        Assert.That(npc.BattleState.TargetId, Is.Zero, "not taken again while out of reach");
        test.Session.Player.Position = Vector3.Zero;
        RunTo(start + 13000);
        Assert.That(npc.BattleState.TargetId, Is.Not.Zero, "taken again in reach");
    }

    // <battleEnd onlyDead="true">: no run when a battle ends with the npc alive.
    [Test]
    public void BattleEnd_OnlyDead_DoesNotRunWhenTheBattleEndsAlive() {
        Spawn([Standby(1200)], battleEnd: [SetValue("Ended", 1)], onlyDead: true);
        npc.AiState.Update(Field.FieldTick);

        EndBattle();
        SetTick(2_000_000); // the standby's limit has passed
        npc.AiState.Update(Field.FieldTick);
        npc.AiState.Update(Field.FieldTick);

        Assert.That(npc.AiExtraData.ContainsKey("Ended"), Is.False);
    }

    // At the death the tree runs through at once, onlyDead or not; a locked tree does not hold the thread.
    [TestCase(false)]
    [TestCase(true)]
    public void RunDeathBattleEnd_RunsTheTreeThrough(bool onlyDead) {
        Spawn([Standby(1200)], battleEnd: [SetValue("A", 1), SetValue("B", 2)], onlyDead: onlyDead);
        npc.AiState.Update(Field.FieldTick);

        npc.AiState.RunDeathBattleEnd();

        Assert.Multiple(() => {
            Assert.That(npc.AiExtraData["A"], Is.EqualTo(1));
            Assert.That(npc.AiExtraData["B"], Is.EqualTo(2));
        });
    }

    private static SummonNode SummonOne(NodeSummonMaster master) => new("summon", [], NpcId: 1, NpcCountMax: 0, NpcCount: 1,
        DelayTick: 0, LifeTime: 0, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Group: 0, master, [], 0, false);

    // KR: 44 battleEnd trees summon at the death (AI_Default_Summon.xml and others). The npc is dead when OnDeath runs
    // its battleEnd (Actor sets IsDead first), and Summon returned on IsDead, so none summoned. The death's summon does
    // not leave with its summoner: the corpse's removal (Despawn after Dead.Time, RemoveNpc) takes its slaves.
    [TestCase(NodeSummonMaster.Slave)]
    [TestCase(NodeSummonMaster.None)]
    public void RunDeathBattleEnd_SummonsAndTheSummonOutlivesTheCorpse(NodeSummonMaster master) {
        Spawn([Standby(1200)], battleEnd: [SummonOne(master)], summonNpcIds: [NpcId]);
        npc.AiState.Update(Field.FieldTick);
        typeof(Actor<Npc>).GetProperty(nameof(npc.IsDead))!.GetSetMethod(true)!.Invoke(npc, [true]);

        npc.AiState.RunDeathBattleEnd();
        FieldNpc[] summoned = Field.Mobs.Values.Where(mob => mob != npc).ToArray();
        Assert.That(summoned, Has.Length.EqualTo(1), "summoned at the death");

        Field.RemoveNpc(npc.ObjectId);
        Assert.That(Field.Mobs.ContainsKey(summoned[0].ObjectId), Is.True, "after the corpse is removed");
    }

    // A summon of a living npc (a delayed one comes later, from the scheduler) is dropped once the npc left the field.
    [Test]
    public void SummonOfAnNpcGoneFromTheField_SummonsNothing() {
        Spawn([Standby(1200)], summonNpcIds: [NpcId]);
        Assert.That(Field.NpcMetadata.TryGet(NpcId, out NpcMetadata? metadata), Is.True);
        Field.Mobs.TryRemove(npc.ObjectId, out _);

        npc.Summon(metadata!, SummonOne(NodeSummonMaster.Slave));
        Assert.That(Field.Mobs, Is.Empty);
    }

    [Test]
    public void RunDeathBattleEnd_WithoutATree_DoesNothing() {
        Spawn([Standby(1200)]);
        npc.AiState.Update(Field.FieldTick);

        Assert.DoesNotThrow(() => npc.AiState.RunDeathBattleEnd());
    }

    // <preset> use: the named definition's entries run in its place.
    [Test]
    public void Preset_RunsTheNamedDefinition() {
        Spawn([new AiPreset("Opening")], presets: [new AiPresetDefinition("Opening", [SetValue("Preset", 7)])]);

        npc.AiState.Update(Field.FieldTick);

        Assert.That(npc.AiExtraData["Preset"], Is.EqualTo(7));
    }

    // A skill index the npc lacks: the node casts nothing; the warning is logged once per npc, script and index.
    [Test]
    public void SkillNode_WithAnIndexTheNpcLacks_DoesNotThrow_AndWarnsOnce() {
        Spawn([SkillAt(5)]);

        Assert.DoesNotThrow(() => npc.AiState.Update(Field.FieldTick));

        Assert.Multiple(() => {
            Assert.That(AiState.FirstMissingSkill(NpcId, AiPath, 6), Is.True);
            Assert.That(AiState.FirstMissingSkill(NpcId, AiPath, 6), Is.False);
        });
    }

    private static SkillMetadataAttack HitAttack(int hitImmuneBreak) {
        var range = new SkillMetadataRange(SkillRegion.Box, 300, 150, 450, 0, 0, default, default, IncludeCasterType.Exclude,
            ApplyTargetType.Hostile, SkillTargetType.None);
        var arrow = new SkillMetadataArrow(Overlap: false, Explosion: false, RayPhysXTest: false, NonTarget: SkillTargetType.None,
            BounceType: BounceType.None, BounceCount: 0, BounceRadius: 0, BounceOverlap: false,
            Collision: default, CollisionAdd: default, RayType: 0);
        var damage = new SkillMetadataDamage(1, 1, 0, 0, false, 0, 0, false, null);
        return new SkillMetadataAttack("Attack_01", 0, 5, 0, 0, hitImmuneBreak, 0, [], null, range, arrow, damage, [], []);
    }

    private static readonly NpcControlRules.HitSource FromTheLeft = new(Vector3.Zero, Vector3.Zero, Vector3.UnitX);

    // A damaging hit on a monster that gives way (hitImmuneBreak above the npc's hitImmune): it plays Damg_A or
    // Damg_B and holds in the hit state; the hit is queued on the attacker's thread and applied in the npc's update.
    [Test]
    public void Hit_QueuedThenApplied_PlaysADamgSequence() {
        Spawn([Standby(1200)], sequences: ["Idle_A", "Damg_A", "Damg_B"]);
        npc.AiState.Update(Field.FieldTick);
        npc.TaskState.Update(Field.FieldTick);

        npc.MovementState.QueueHit(FromTheLeft, HitAttack(1));
        Assert.That(npc.MovementState.State, Is.Not.EqualTo(ActorState.Hit), "queued only");
        npc.MovementState.ApplyHits();

        Assert.Multiple(() => {
            Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Hit));
            Assert.That(npc.Animation.PlayingSequence?.Name, Is.AnyOf("Damg_A", "Damg_B"));
            Assert.That(npc.SendControl, Is.True);
        });
    }

    // hitImmuneBreak 0 does not break the npc's hitImmune 0; an npc without a Damg sequence is left alone.
    [Test]
    public void Hit_DoesNotReact_WithoutBreakOrWithoutSequences() {
        Spawn([Standby(1200)], sequences: ["Idle_A", "Damg_A"]);
        npc.AiState.Update(Field.FieldTick);
        npc.MovementState.QueueHit(FromTheLeft, HitAttack(0));
        npc.MovementState.ApplyHits();
        Assert.That(npc.MovementState.State, Is.Not.EqualTo(ActorState.Hit));

        Spawn([Standby(1200)], sequences: ["Idle_A"]);
        npc.AiState.Update(Field.FieldTick);
        npc.MovementState.QueueHit(FromTheLeft, HitAttack(1));
        npc.MovementState.ApplyHits();
        Assert.That(npc.MovementState.State, Is.Not.EqualTo(ActorState.Hit));
    }

    // setUserValue node: sets the trigger's user value the field's scripts read.
    [Test]
    public void TriggerSetUserValueNode_SetsTheFieldUserValue() {
        Spawn([new TriggerSetUserValueNode("triggerSetUserValue", [], 9001, "Wave", 3, 0, true)]);
        typeof(FieldManager).GetField(nameof(FieldManager.UserValues), Any)!.SetValue(Field, new TriggerUserValues());

        npc.AiState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(Field.UserValues.Get(9001, "Wave"), Is.EqualTo(3));
        });
    }

    // ride node: the listed npcs ride; isRideOff clears it; an empty list rides nothing.
    [TestCase(false, new[] { 21000002, 21000003 }, new[] { 21000002, 21000003 })]
    [TestCase(true, new[] { 21000002 }, null)]
    [TestCase(false, new int[0], null)]
    public void RideNode_SetsTheRideList(bool off, int[] ids, int[]? expected) {
        Spawn([new RideNode("ride", [], NodeRideType.Slave, off, ids)]);

        npc.AiState.Update(Field.FieldTick);

        Assert.That(npc.RideNpcIds, Is.EqualTo(expected));
    }

    // setMasterValue / setSlaveValue on an npc with no master and no slaves change nothing and do not throw.
    [Test]
    public void MasterAndSlaveValueNodes_WithoutMasterOrSlaves_DoNothing() {
        Spawn([new SetMasterValueNode("setMasterValue", [], "K", 1, false, 0, false, false),
            new SetSlaveValueNode("setSlaveValue", [], "K", 1, false, 0, false, false)]);

        Assert.DoesNotThrow(() => npc.AiState.Update(Field.FieldTick));

        Assert.That(npc.AiExtraData.ContainsKey("K"), Is.False);
    }

    // A stun buff holds the monster in the stun state until it leaves, then it idles; a repeat of either is a no-op.
    [Test]
    public void SetStunned_HoldsTheStunState_ThenIdles() {
        Spawn([Standby(1200)], sequences: ["Idle_A", "Attack_Idle_A"]);
        npc.AiState.Update(Field.FieldTick);
        npc.TaskState.Update(Field.FieldTick);

        npc.MovementState.SetStunned(true);
        Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Stun));
        npc.MovementState.SetStunned(true);
        Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Stun));

        npc.MovementState.SetStunned(false);
        Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Idle));
        npc.MovementState.SetStunned(false);
        Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Idle));
    }

    // A summoned pet of a dead owner stands in the summon-revive state; stun comes first and it idles when it ends.
    [Test]
    public void SetSummonRevive_StandsUntilOff_ButNotOverAStun() {
        Spawn([Standby(1200)], sequences: ["Idle_A", "Attack_Idle_A"]);
        npc.AiState.Update(Field.FieldTick);
        npc.TaskState.Update(Field.FieldTick);

        npc.MovementState.SetSummonRevive(true);
        Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.SummonRevive));
        npc.MovementState.SetSummonRevive(false);
        Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Idle));

        npc.MovementState.SetStunned(true);
        npc.MovementState.SetSummonRevive(true);
        Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Stun));
    }

    // A snare (stun 4) holds a mob that walks to its target: it stands in the stun state with no task while the buff
    // is held, and its trace walk starts again once the buff leaves. The client stands the npc stunned for any nonzero
    // stun value (AdditionalCliList::FUN_1409713b0); before, only 1 and 3 held the AI, so a snared mob walked and cast on.
    [Test]
    public void Snare_HoldsAWalkingNpcUntilItLeaves() {
        Spawn([Trace(410)], sequences: ["Idle_A", "Walk_A", "Run_A"]);
        var held = (ConcurrentDictionary<int, List<Buff>>) typeof(BuffManager).GetField("buffs", Any)!.GetValue(npc.Buffs)!;
        MethodInfo invalidate = typeof(BuffManager).GetMethod("InvalidateSums", Any)!;
        AdditionalEffectMetadata snare = BuffAttributeTests.Effect(50000170, DisabledBuffTests.Property with { Stun = 4, ImmuneBreak = 5, DurationTick = 600_000 }) with {
            Dot = new AdditionalEffectMetadataDot(null, null),
        };
        long tick = Field.FieldTick;
        held[snare.Id] = [new Buff(snare, 9001, npc, npc, tick, tick + 600_000, 1)];
        invalidate.Invoke(npc.Buffs, null);

        // The first update ends the spawn state; the stun takes the npc on the next.
        for (int i = 1; i <= 3; i++) {
            SetTick(tick + i * 100);
            npc.Update(Field.FieldTick);
        }
        Vector3 stunned = npc.Position;
        for (int i = 4; i <= 10; i++) {
            SetTick(tick + i * 100);
            npc.Update(Field.FieldTick);
        }
        Assert.That(test.Errors, Is.Empty);
        Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Stun));
        Assert.That(npc.Position, Is.EqualTo(stunned));
        Assert.That(CurrentTask, Is.Null);

        held.TryRemove(snare.Id, out _);
        invalidate.Invoke(npc.Buffs, null);
        SetTick(tick + 1100);
        npc.Update(Field.FieldTick);
        Assert.That(test.Errors, Is.Empty);
        Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Walk));
        Assert.That(CurrentTask, Is.InstanceOf<MovementState.NpcMoveTargetDistanceTask>());
    }

    // teleport node: the npc stands at the node's position and faces facePos (none given: facing unchanged). A position
    // on a block top (the floor here) stands one under it, as a spawn there does (NpcGround).
    [Test]
    public void TeleportNode_MovesTheNpc_AndFacesThePoint() {
        Spawn([new TeleportNode("teleport", [], new Vector3(200, 300, 0), 100, new Vector3(200, 900, 0), 0, 0, 0, false)]);

        npc.AiState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(npc.Position, Is.EqualTo(new Vector3(200, 300, -NpcGround.Depth)));
            Assert.That(npc.Transform.FrontAxis.Y, Is.GreaterThan(0.99f));
        });
    }

    [Test]
    public void TeleportNode_WithoutFacePos_KeepsTheFacing() {
        Spawn([new TeleportNode("teleport", [], new Vector3(200, 300, 0), 100, Vector3.Zero, 0, 0, 0, false)]);
        Vector3 before = npc.Transform.FrontAxis;

        npc.AiState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(npc.Position, Is.EqualTo(new Vector3(200, 300, -NpcGround.Depth)));
            Assert.That(npc.Transform.FrontAxis, Is.EqualTo(before));
        });
    }

    // say node: a balloon talk goes to the field (one cinematic packet).
    [Test]
    public void SayNode_BroadcastsABalloonTalk() {
        Spawn([new SayNode("say", [], "hello", 100, 3000, 0, 0, 0, false)]);

        npc.AiState.Update(Field.FieldTick);

        Assert.That(test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.Cinematic), Is.EqualTo(1));
    }

    // setData node: stores the value under its key.
    [Test]
    public void SetDataNode_StoresTheValue() {
        Spawn([new SetDataNode("setData", [], "Phase", 4, 0)]);

        npc.AiState.Update(Field.FieldTick);

        Assert.That(npc.AiExtraData["Phase"], Is.EqualTo(4));
    }

    private static readonly string[] Walker = ["Idle_A", "Attack_Idle_A", "Walk_A", "Run_A"];

    // A move in a direction that is zero or not a number would put the npc at a NaN position each tick: it is
    // cancelled instead.
    [TestCase(0f, 0f, 0f)]
    [TestCase(float.NaN, 0f, 0f)]
    public void MoveDirection_WithNoUsableDirection_IsCancelled(float x, float y, float z) {
        Spawn([Standby(1200)], sequences: Walker);
        npc.AiState.Update(Field.FieldTick);
        npc.TaskState.Update(Field.FieldTick);
        Vector3 before = npc.Position;

        NpcTask task = npc.MovementState.TryMoveDirection(new Vector3(x, y, z), true, "Walk_A");
        npc.TaskState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.True);
            Assert.That(npc.Position, Is.EqualTo(before));
        });
    }

    // A move in a direction turns the npc to it and walks.
    [Test]
    public void MoveDirection_TurnsAndWalks() {
        Spawn([Standby(1200)], sequences: Walker);
        npc.AiState.Update(Field.FieldTick);
        npc.TaskState.Update(Field.FieldTick);

        NpcTask task = npc.MovementState.TryMoveDirection(new Vector3(0, 5, 0), true, "Walk_A");
        npc.TaskState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.False);
            Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Walk));
            Assert.That(npc.Transform.FrontAxis.Y, Is.GreaterThan(0.99f));
        });
    }

    private const int SummonedId = 21000002;

    private static AiMetadata.SummonNode SummonOf(int count, int countMax, int group, NodeSummonMaster master, params NodeSummonOption[] option) =>
        new("summon", [], 0, countMax, count, 0, 0, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, group, master, option, 0, false);

    private void SpawnWithSummonable() {
        Spawn([Standby(1200)], sequences: Walker);
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field,
            NpcTable(Walker, Npc(NpcId), Npc(SummonedId)));
        typeof(FieldManager).GetField("<Pets>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldPet>());
    }

    private NpcMetadata Summoned() {
        Assert.That(Field.NpcMetadata.TryGet(SummonedId, out NpcMetadata? metadata), Is.True);
        return metadata!;
    }

    // A summon node makes npcCount summons a run while at most npcCountMax of its group are alive; a slave ties to
    // its summoner and each one is announced.
    [Test]
    public void Summon_SlavesUpToTheGroupMax() {
        SpawnWithSummonable();
        test.TakeSent();

        npc.Summon(Summoned(), SummonOf(2, 3, 7, NodeSummonMaster.Slave));
        npc.Summon(Summoned(), SummonOf(2, 3, 7, NodeSummonMaster.Slave));

        Assert.Multiple(() => {
            Assert.That(npc.SummonCount(7), Is.EqualTo(3));
            Assert.That(npc.SlaveCount(null), Is.EqualTo(3));
            Assert.That(npc.SlaveCount(8), Is.EqualTo(0));
            Assert.That(Field.Mobs.Values.Count(mob => mob.Value.Id == SummonedId && mob.Master == npc), Is.EqualTo(3));
            Assert.That(test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.FieldAddNpc), Is.EqualTo(3));
        });
    }

    // master="None": a summon no one's slave.
    [Test]
    public void Summon_MasterNone_IsNoSlave() {
        SpawnWithSummonable();

        npc.Summon(Summoned(), SummonOf(1, 1, 7, NodeSummonMaster.None));

        Assert.Multiple(() => {
            Assert.That(npc.SummonCount(7), Is.EqualTo(1));
            Assert.That(npc.SlaveCount(null), Is.EqualTo(0));
            Assert.That(Field.Mobs.Values.Single(mob => mob.Value.Id == SummonedId).Master, Is.Null);
        });
    }

    // masterHP: the summon takes over the summoner's health as it is, within its own total.
    [Test]
    public void Summon_MasterHp_InheritsTheSummonersHealth() {
        SpawnWithSummonable();
        npc.Stats.Values[BasicAttribute.Health].Current = 40;

        npc.Summon(Summoned(), SummonOf(1, 1, 7, NodeSummonMaster.Slave, NodeSummonOption.MasterHp));

        FieldNpc summon = Field.Mobs.Values.Single(mob => mob.Value.Id == SummonedId);
        Assert.That(summon.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(40));
    }

    // hitDamage: who hurt the summoner is credited at the summon's kill too, a pet's hits as its owner's.
    [Test]
    public void Summon_HitDamage_TakesOverTheDamageDealt() {
        SpawnWithSummonable();
        FieldPlayer first = AddPlayer(9001, 100);
        FieldPlayer second = AddPlayer(9002, 100);
        npc.RecordDamage(first, 30);
        npc.RecordDamage(first, 10);
        // A pet that second put away since: its hit is still second's.
        FieldPlayer pet = AddPlayer(9100, 100);
        npc.RecordDamage(pet, 20);
        Field.Players.TryRemove(pet.ObjectId, out _);
        ((ConcurrentDictionary<int, int>) typeof(FieldNpc).GetField("petOwnerIds", Any)!.GetValue(npc)!)[pet.ObjectId] = second.ObjectId;

        npc.Summon(Summoned(), SummonOf(1, 1, 7, NodeSummonMaster.None, NodeSummonOption.MasterHp, NodeSummonOption.HitDamage));

        FieldNpc summon = Field.Mobs.Values.Single(mob => mob.Value.Id == SummonedId);
        Assert.That(summon.CreditedPlayers(), Is.EquivalentTo(new[] { first, second }));
        summon.RecordDamage(first, 5);
        Assert.Multiple(() => {
            Assert.That(summon.CreditedDamage(), Is.EquivalentTo(new[] { (first.ObjectId, 45L), (second.ObjectId, 20L) }));
            Assert.That(npc.DamageTaken, Is.EqualTo(60), "the summoner's own record stays");
        });
    }

    // Dots, GM kills and hits credit damage on their own threads while the AI ranks the attackers or a new body takes
    // the record over: the list of a dealer's hits must not change under the reader.
    [Test]
    public void DamageRecord_IsReadWhileDamageIsCredited() {
        SpawnWithSummonable();
        FieldPlayer dealer = AddPlayer(9001, 100);
        const int hits = 40_000;
        System.Exception? failed = null;
        var writer = new System.Threading.Thread(() => {
            for (int i = 0; i < hits; i++) {
                if (i % 2 == 0) {
                    npc.RecordDotDamage(dealer, 1);
                } else {
                    npc.RecordDamage(dealer, 1);
                }
            }
        });
        writer.Start();
        try {
            while (writer.IsAlive) {
                _ = npc.DamageTaken;
                _ = npc.DamageByDealer.ToArray();
            }
        } catch (System.Exception ex) {
            failed = ex;
        }
        writer.Join();
        Assert.Multiple(() => {
            Assert.That(failed, Is.Null);
            Assert.That(npc.DamageTaken, Is.EqualTo(hits));
        });
    }

    // Without the option, and at the summoner's death (its kill was already rewarded), the summon starts with no dealer.
    [TestCase(NodeSummonOption.MasterHp, false)]
    [TestCase(NodeSummonOption.HitDamage, true)]
    public void Summon_WithoutHitDamageOrAtDeath_StartsWithNoDealer(NodeSummonOption option, bool atDeath) {
        SpawnWithSummonable();
        npc.RecordDamage(AddPlayer(9001, 100), 30);

        npc.Summon(Summoned(), SummonOf(1, 1, 7, NodeSummonMaster.None, option), atDeath);

        Assert.That(Field.Mobs.Values.Single(mob => mob.Value.Id == SummonedId).DamageTaken, Is.EqualTo(0));
    }

    // A dead summoner summons nothing.
    [Test]
    public void Summon_ByADeadSummoner_DoesNothing() {
        SpawnWithSummonable();
        typeof(Actor<Npc>).GetProperty(nameof(FieldNpc.IsDead))!.SetValue(npc, true);

        npc.Summon(Summoned(), SummonOf(2, 2, 7, NodeSummonMaster.Slave));

        Assert.That(Field.Mobs.Values.Count(mob => mob.Value.Id == SummonedId), Is.EqualTo(0));
    }

    // minimumHp node: the floor damage cannot take the npc under, a percent of its full health.
    [Test]
    public void MinimumHpNode_SetsTheFloorPercent() {
        Spawn([new MinimumHpNode("minimumHp", [], 30f)]);

        npc.AiState.Update(Field.FieldTick);

        Assert.That(npc.MinimumHpPercent, Is.EqualTo(30f));
    }

    // targetEffect and sidePopup nodes: one notice to the field each.
    [Test]
    public void TargetEffectAndSidePopupNodes_SendOneNoticeEach() {
        Spawn([new TargetEffectNode("targetEffect", [], "Eff_Test.xml"),
            new SidePopupNode("sidePopup", [], NodePopupType.Talk, "illust", 3000, "script", "sound", "voice")]);

        npc.AiState.Update(Field.FieldTick);

        Assert.That(test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.NpcNotice), Is.EqualTo(2));
    }

    // A sidePopup node is served with the client's kind byte (NpcNotice mode 3: 0 talk, 1 movie, 2 cutin, 3 talkbottom):
    // an AI cutin popup goes out as 2.
    [TestCase(NodePopupType.Talk, (byte) 0)]
    [TestCase(NodePopupType.CutIn, (byte) 2)]
    public void SidePopupNode_IsServedWithTheClientsKind(NodePopupType type, byte expected) {
        Spawn([new SidePopupNode("sidePopup", [], type, "illust", 3000, "script", "sound", "voice")]);

        npc.AiState.Update(Field.FieldTick);

        byte[][] notices = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.NpcNotice).ToArray();
        Assert.That(notices, Has.Length.EqualTo(1));
        Assert.That(notices[0][3], Is.EqualTo(expected), "kind byte after the op code and the mode");
        Assert.That(notices[0], Is.EqualTo(NpcNoticePacket.SidePopup(type, 3000, "illust", "voice", "script", "sound").ToArray()));
    }

    // targetEffect: NpcNotice mode 1 names the npc that carries the effect (the client finds it with FindNpcById and
    // sets its owner effect), so the packet holds the acting npc's object id, not the id of the player it fights.
    [Test]
    public void TargetEffectNode_NamesTheActingNpc() {
        Spawn([new TargetEffectNode("targetEffect", [], "Eff_Test.xml")]);
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(test.Session.Player, 777);
        npc.BattleState.ForceTarget(test.Session.Player);
        Assert.That(npc.BattleState.TargetId, Is.EqualTo(777));
        test.TakeSent();

        npc.AiState.Update(Field.FieldTick);

        byte[][] notices = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.NpcNotice).ToArray();
        Assert.That(notices, Has.Length.EqualTo(1));
        Assert.That(notices[0], Is.EqualTo(NpcNoticePacket.TargetEffect(npc.ObjectId, "Eff_Test.xml").ToArray()));
        Assert.That(npc.TargetEffect, Is.EqualTo("Eff_Test.xml"), "kept for a player who enters later");
    }

    private void KnowEffect(int id) {
        var skills = (SkillMetadataStorage) typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.GetValue(Field)!;
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(id, (short) 1), BuffAttributeTests.Effect(id, DisabledBuffTests.Property with { DurationTick = 10000 })]);
    }

    // buff node: an effect on the npc (a node without a level is level 1), on its target with isTarget, and its removal.
    [Test]
    public void BuffNode_AddsOnTheNpcOrItsTarget_AndRemoves() {
        Spawn([new BuffNode("buff", [], 70000001, NodeBuffType.Add, 0, 100, 0, 0, false, false),
            new BuffNode("buff", [], 70000002, NodeBuffType.Add, 0, 100, 0, 0, true, false)], skill: new NpcMetadataSkill([], 0));
        KnowEffect(70000001);
        KnowEffect(70000002);

        npc.AiState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(npc.Buffs.EnumerateBuffs(70000001), Has.Count.EqualTo(1));
            Assert.That(npc.Buffs.EnumerateBuffs(70000002), Is.Empty);
            Assert.That(test.Session.Player.Buffs.EnumerateBuffs(70000002), Has.Count.EqualTo(1));
        });

        Spawn([new BuffNode("buff", [], 70000001, NodeBuffType.Remove, 1, 100, 0, 0, false, false)], skill: new NpcMetadataSkill([], 0));
        KnowEffect(70000001);
        npc.Buffs.AddBuff(npc, npc, 70000001, 1, Field.FieldTick);
        Assert.That(npc.Buffs.EnumerateBuffs(70000001), Has.Count.EqualTo(1));
        npc.AiState.Update(Field.FieldTick);
        Assert.That(npc.Buffs.EnumerateBuffs(70000001), Is.Empty);
    }

    // setValueRangeTarget: the key goes on each npc within the radius and the height of the npc that runs the node
    // (itself included), not on those outside; a radius or height of 0 is 10; isModify adds to the held value.
    [Test]
    public void SetValueRangeTargetNode_SetsTheKeyOnTheNpcsInRange() {
        Spawn([new SetValueRangeTargetNode("setValueRangeTarget", [], "Hit", 2, 100, 500, 0, true, false)]);
        FieldNpc near = Field.SpawnNpc(npc.Value.Metadata, npc.Position + new Vector3(300, 0, 0), Vector3.Zero)!;
        FieldNpc far = Field.SpawnNpc(npc.Value.Metadata, npc.Position + new Vector3(900, 0, 0), Vector3.Zero)!;
        FieldNpc high = Field.SpawnNpc(npc.Value.Metadata, npc.Position + new Vector3(0, 0, 400), Vector3.Zero)!;
        near.AiExtraData["Hit"] = 5;

        npc.AiState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(npc.AiExtraData["Hit"], Is.EqualTo(2));
            Assert.That(near.AiExtraData["Hit"], Is.EqualTo(7));
            Assert.That(far.AiExtraData.ContainsKey("Hit"), Is.False);
            Assert.That(high.AiExtraData.ContainsKey("Hit"), Is.False);
        });
    }

    // announce node: one notice to the field.
    [Test]
    public void AnnounceNode_SendsOneNotice() {
        Spawn([new AnnounceNode("announce", [], "hello", 3000, 0)]);

        npc.AiState.Update(Field.FieldTick);

        Assert.That(test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.NpcNotice), Is.EqualTo(1));
    }

    // A block floor with its top at 0 under the whole test area and past it (the mesh is 2000 wide): a point off the
    // mesh over it stands one under it, as a spawn there does.
    private void FloorUnderTheField() {
        var cells = new List<(int, int, int)>();
        for (int x = -30; x <= 30; x++) {
            for (int y = -30; y <= 30; y++) {
                cells.Add((x, y, -1));
            }
        }
        Field.Navigation.Collision = new FieldCollision(cells, [], []);
    }

    // A teleport puts the agent there too (the next path starts from the new place) and the client gets the place this
    // tick: the position alone moved the npc under the agent and sent nothing until the next cadence block.
    [Test]
    public void TeleportNode_MovesTheAgent_AndSendsTheControlThisTick() {
        Spawn([new TeleportNode("teleport", [], new Vector3(300, 600, 0), 100, Vector3.Zero, 0, 0, 0, false)]);
        npc.Update(Field.FieldTick);
        npc.SendControl = false;

        npc.AiState.Update(Field.FieldTick);

        Vector3 agent = npc.Navigation!.GetAgentPosition();
        Assert.Multiple(() => {
            Assert.That(npc.Position, Is.EqualTo(new Vector3(300, 600, -NpcGround.Depth)));
            Assert.That(agent.X, Is.EqualTo(300).Within(1f));
            Assert.That(agent.Y, Is.EqualTo(600).Within(1f));
            Assert.That(npc.SendControl, Is.True);
        });
    }

    // A jump to a point off the mesh lands standing as a spawn there would (the raw point was kept before); the jump
    // packet carries the place, so no control block is added.
    [Test]
    public void JumpNode_OffTheMesh_LandsStandingOnTheFloor() {
        Spawn([new JumpNode("jump", [], new Vector3(3000, 0, 3), 100, 1f, NodeJumpType.JumpA, 0, false)]);
        FloorUnderTheField();
        npc.SendControl = false;

        AgentNavigation.SnapCalls = 0;
        npc.AiState.Update(Field.FieldTick);
        int snaps = AgentNavigation.SnapCalls;
        bool sent = npc.SendControl;
        // The arc's landing point (the jump's second member).
        var jump = ((Vector3 From, Vector3 To, float Scale, long Start, long Duration, long Hold, bool IsStep)?) typeof(MovementState).GetField("jump", Any)!.GetValue(npc.MovementState);

        Assert.Multiple(() => {
            Assert.That(jump?.To, Is.EqualTo(new Vector3(3000, 0, -NpcGround.Depth)));
            Assert.That(sent, Is.False);
            Assert.That(snaps, Is.EqualTo(1), "the failed snap is not repeated by the placement");
        });
    }

    // A rider whose car is off the mesh stands on the floor under the car, not at the car's raw height.
    [Test]
    public void Ride_CarOffTheMesh_RiderStandsOnTheFloor() {
        Spawn([]);
        FloorUnderTheField();
        Assert.That(Field.NpcMetadata.TryGet(NpcId, out NpcMetadata? metadata), Is.True);
        FieldNpc car = Field.SpawnNpc(metadata!, new Vector3(300, 0, 0), Vector3.Zero)!;
        car.Position = new Vector3(3000, 0, 3);
        ((List<(int Group, FieldNpc Npc, bool LeavesWithSummoner)>) typeof(FieldNpc).GetField("summons", Any)!.GetValue(npc)!).Add((1, car, true));
        npc.RideNpcIds = [NpcId];
        npc.SendControl = false;

        AgentNavigation.SnapCalls = 0;
        typeof(FieldNpc).GetMethod("FollowVehicle", Any)!.Invoke(npc, null);

        Assert.Multiple(() => {
            Assert.That(npc.Position, Is.EqualTo(new Vector3(3000, 0, -NpcGround.Depth)));
            Assert.That(npc.SendControl, Is.True);
            Assert.That(AgentNavigation.SnapCalls, Is.EqualTo(1), "the failed snap is not repeated by the placement");
        });
    }

    // AI teleport points are authored 1 to 150 units above the floor (e.g. Erda TypeB at +150, Kandura at +130,
    // Devorak at z 1900 over the 1800 floor, Pyrros Fard and Varrekant at +50, Ishura and Infernog at +10) or slightly
    // below a floor (Bjorn and Rogues at -50 within SpawnReachUp = 75). NpcStand treated any height over one grid step
    // above the floor as a flier and left the boss floating; NpcFloor drops (or lifts within SpawnReachUp) the teleport
    // onto the floor under it, both with map collision loaded and on the navmesh alone.
    [TestCase(true, 150f)]
    [TestCase(true, 130f)]
    [TestCase(true, 100f)]
    [TestCase(true, 50f)]
    [TestCase(true, 10f)]
    [TestCase(true, -50f)]
    [TestCase(false, 150f)]
    [TestCase(false, 130f)]
    [TestCase(false, 100f)]
    [TestCase(false, -50f)]
    public void TeleportNode_AboveTheFloor_DropsOntoTheFloor(bool withCollision, float heightAboveFloor) {
        Spawn([new TeleportNode("teleport", [], new Vector3(300, 600, heightAboveFloor), 100, Vector3.Zero, 0, 0, 0, false)]);
        if (withCollision) {
            FloorUnderTheField();
        }
        npc.Update(Field.FieldTick);
        npc.SendControl = false;

        npc.AiState.Update(Field.FieldTick);

        Vector3 agent = npc.Navigation!.GetAgentPosition();
        Assert.Multiple(() => {
            Assert.That(npc.Position, Is.EqualTo(new Vector3(300, 600, -NpcGround.Depth)));
            Assert.That(agent.X, Is.EqualTo(300).Within(1f));
            Assert.That(agent.Y, Is.EqualTo(600).Within(1f));
            Assert.That(agent.Z, Is.EqualTo(-NpcGround.Depth).Within(0.01f));
            Assert.That(npc.SendControl, Is.True);
        });
    }

    // With map collision loaded and no floor under the teleport point (open air), NpcFloor keeps the point's own height
    // instead of stealing a distant navmesh polygon's height.
    [Test]
    public void TeleportNode_OverOpenAirWithCollision_KeepsItsHeight() {
        Spawn([new TeleportNode("teleport", [], new Vector3(6000, 0, 100), 100, Vector3.Zero, 0, 0, 0, false)]);
        FloorUnderTheField(); // only covers x, y in [-4500..4500]
        npc.Update(Field.FieldTick);
        npc.SendControl = false;

        npc.AiState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(npc.Position, Is.EqualTo(new Vector3(6000, 0, 100)));
            Assert.That(npc.SendControl, Is.True);
        });
    }

    // Stacked-stage teleports authored at a block's base whose top lies above SpawnReachUp (75) must not drop past the
    // missing floor onto a lower stage below FloorReachDown (150):
    // - Nyxie on 02000350_bf: teleport at z 3450 (block top 3600) with a previous Dark Stream stage 900 units below (2550).
    // - Alvanos phase 1 on 02000390_bf/52100013_qd: teleport at z 900 (unbroken phase 1 floor 1050) with basement 300 below (600).
    [TestCase(900f, 300f)]   // Alvanos phase 1: 300 over basement (600 -> 900)
    [TestCase(3450f, 900f)]  // Nyxie 02000350: 900 over previous stage (2550 -> 3450)
    public void TeleportNode_StackedStageBelowWindow_KeepsItsHeight(float teleportZ, float dropToLowerStage) {
        int lowerTopCell = (int) System.MathF.Round((teleportZ - dropToLowerStage) / Constant.BlockSize) - 1;
        var cells = new List<(int, int, int)>();
        for (int x = -10; x <= 10; x++) {
            for (int y = -10; y <= 10; y++) {
                cells.Add((x, y, lowerTopCell));
            }
        }
        Spawn([new TeleportNode("teleport", [], new Vector3(0, 0, teleportZ), 100, Vector3.Zero, 0, 0, 0, false)]);
        Field.Navigation.Collision = new FieldCollision(cells, [], []);
        npc.Update(Field.FieldTick);
        npc.SendControl = false;

        npc.AiState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(npc.Position, Is.EqualTo(new Vector3(0, 0, teleportZ)));
            Assert.That(npc.SendControl, Is.True);
        });
    }

    // An off-mesh AI jump whose authored target sits within FloorReachDown (150) above the collision floor lands one
    // unit under that floor.
    [Test]
    public void JumpNode_OffTheMeshAboveTheFloor_LandsOnTheFloor() {
        Spawn([new JumpNode("jump", [], new Vector3(3000, 0, 100), 100, 1f, NodeJumpType.JumpA, 0, false)]);
        FloorUnderTheField();
        npc.SendControl = false;

        npc.AiState.Update(Field.FieldTick);
        var jump = ((Vector3 From, Vector3 To, float Scale, long Start, long Duration, long Hold, bool IsStep)?) typeof(MovementState).GetField("jump", Any)!.GetValue(npc.MovementState);

        Assert.That(jump?.To, Is.EqualTo(new Vector3(3000, 0, -NpcGround.Depth)));
    }

    // A skyward off-mesh escape jump (MK 52 Beta Event on 02000099_bf: target z 4380 with a floor 1,005 units below at
    // 3375) lies well above FloorReachDown (150) and must keep its airborne height instead of being pulled down.
    [Test]
    public void JumpNode_OffTheMeshSkywardAboveWindow_KeepsItsHeight() {
        Spawn([new JumpNode("jump", [], new Vector3(3000, 0, 1005), 100, 1f, NodeJumpType.JumpA, 0, false)]);
        FloorUnderTheField(); // floor top at 0, 1,005 units below the jump target
        npc.SendControl = false;

        npc.AiState.Update(Field.FieldTick);
        var jump = ((Vector3 From, Vector3 To, float Scale, long Start, long Duration, long Hold, bool IsStep)?) typeof(MovementState).GetField("jump", Any)!.GetValue(npc.MovementState);

        Assert.That(jump?.To, Is.EqualTo(new Vector3(3000, 0, 1005)));
    }

    // Without map collision loaded, NpcFloor's navmesh fallback only accepts a poly directly under the point and within
    // the same vertical window (-SpawnReachUp .. +FloorReachDown): open air 100 units sideways off a ledge (within
    // NearestPolyExtents +/-200) and airborne/underground points outside [-75, +150] (within +/-400) keep their height.
    [TestCase(2100f, 0f, 100f)]   // 100 sideways off the 2000-wide navmesh ledge (over open air)
    [TestCase(300f, 600f, 300f)]  // 300 directly above the navmesh at z 0 (> FloorReachDown 150)
    [TestCase(300f, 600f, -150f)] // 150 directly under the navmesh at z 0 (> SpawnReachUp 75)
    public void TeleportNode_NoCollision_RejectsSidewaysAndHighNavmeshSnap(float x, float y, float z) {
        Spawn([new TeleportNode("teleport", [], new Vector3(x, y, z), 100, Vector3.Zero, 0, 0, 0, false)]);
        npc.Update(Field.FieldTick);
        npc.SendControl = false;

        npc.AiState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(npc.Position, Is.EqualTo(new Vector3(x, y, z)));
            Assert.That(npc.SendControl, Is.True);
        });
    }

    // A teleport authored at the base of a solid arena floor block (Pathos on 83000002/83000003_colosseum: teleport at
    // z 1350, the base of the layer-9 1350..1500 arena floor, with layer 8 hollow and a layer-7 sub-arena brick at
    // 1050..1200 exactly FloorReachDown = 150 below) must not drop under the arena floor onto 1199; an open-air +150
    // teleport above the same arena floor (Erda TypeB: 3750 over 3600) still drops onto it.
    [TestCase(-150f, -1350f, 1350f, 1350f)] // Pathos Colosseum block-base over sub-arena brick (west)
    [TestCase(150f, -1350f, 1350f, 1350f)]  // Pathos Colosseum block-base over sub-arena brick (east)
    [TestCase(-150f, -1350f, 1650f, 1499f)] // Open-air +150 above the 1500 arena floor (Erda TypeB geometry)
    public void TeleportNode_ColosseumBlockBaseOverSubArena_KeepsItsHeight(float x, float y, float teleportZ, float expectedZ) {
        var cells = new List<(int, int, int)>();
        for (int cx = -2; cx <= 2; cx++) {
            for (int cy = -10; cy <= -8; cy++) {
                cells.Add((cx, cy, 7)); // sub-arena brick 1050..1200 (top 1200, 150 below z = 1350)
                cells.Add((cx, cy, 9)); // playable arena floor 1350..1500 (top 1500; layer 8 hollow)
            }
        }
        Spawn([new TeleportNode("teleport", [], new Vector3(x, y, teleportZ), 100, Vector3.Zero, 0, 0, 0, false)]);
        Field.Navigation.Collision = new FieldCollision(cells, [], []);
        npc.Update(Field.FieldTick);
        npc.SendControl = false;

        npc.AiState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(npc.Position, Is.EqualTo(new Vector3(x, y, expectedZ)));
            Assert.That(npc.SendControl, Is.True);
        });
    }

    // Chaos Balrog (AI_Balrog_Chaos on 02000419_bf) teleports to (4425, 4425, 2750) — the exact 4-tile corner seam of
    // four 180-degree-rotated slab boxes whose top sits at 2700 above a 2550 sub-floor. FloorOnBox must not slip
    // through the rotated seam and leave the boss floating at 2750.
    [Test]
    public void TeleportNode_OnRotatedBoxSeam_DropsOntoThePlatform() {
        var rot = Matrix4x4.CreateRotationZ(System.MathF.PI);
        var axisX = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitX, rot));
        var axisY = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, rot));
        var axisZ = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, rot));
        var half = new Vector3(75f, 75f, (2700f - 2663.868f) * 0.5f);
        float centerZ = 2700f - half.Z;
        FieldCollision.Box[] slabs = [
            new(new Vector3(4350, 4350, centerZ), axisX, axisY, axisZ, half),
            new(new Vector3(4500, 4350, centerZ), axisX, axisY, axisZ, half),
            new(new Vector3(4350, 4500, centerZ), axisX, axisY, axisZ, half),
            new(new Vector3(4500, 4500, centerZ), axisX, axisY, axisZ, half),
        ];
        var cells = new List<(int, int, int)>();
        for (int cx = 28; cx <= 31; cx++) {
            for (int cy = 28; cy <= 31; cy++) {
                cells.Add((cx, cy, 16)); // sub-floor 2400..2550
            }
        }
        Spawn([new TeleportNode("teleport", [], new Vector3(4425, 4425, 2750), 100, Vector3.Zero, 0, 0, 0, false)]);
        Field.Navigation.Collision = new FieldCollision(cells, slabs, []);
        npc.Update(Field.FieldTick);
        npc.SendControl = false;

        npc.AiState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(npc.Position.X, Is.EqualTo(4425));
            Assert.That(npc.Position.Y, Is.EqualTo(4425));
            Assert.That(npc.Position.Z, Is.EqualTo(2700 - NpcGround.Depth).Within(0.01f));
            Assert.That(npc.SendControl, Is.True);
        });
    }

    // The search window: within the radius, up to heightUp above and heightDown (less 10) below.
    [TestCase(1000f, 0f, true)]
    [TestCase(1000f, 150f, true)]
    [TestCase(1000f, 151f, false)]
    [TestCase(1000f, -105f, true)]
    [TestCase(1000f, -111f, false)]
    [TestCase(1500f, 0f, false)]
    public void IsInRange_RadiusAndHeightWindow(float distance, float vertical, bool expected) {
        Spawn([Standby(1200)]);

        Assert.That(npc.BattleState.IsInRange(distance * distance, vertical, 1200 * 1200, 150, -100), Is.EqualTo(expected));
    }

    // A target node's window on the distance (from to to): rand, mid, near and far take an actor inside it only.
    // A rand node with no window (0 to 0) takes anyone in sight.
    [TestCase(NodeTargetType.Rand, 500, 1500, 1000f, true)]
    [TestCase(NodeTargetType.Rand, 500, 1500, 1800f, false)]
    [TestCase(NodeTargetType.Rand, 0, 0, 1000f, true)]
    [TestCase(NodeTargetType.Mid, 500, 1500, 1000f, true)]
    [TestCase(NodeTargetType.Mid, 500, 1500, 400f, false)]
    [TestCase(NodeTargetType.Near, 500, 1500, 1000f, true)]
    [TestCase(NodeTargetType.Near, 500, 1500, 300f, false)]
    [TestCase(NodeTargetType.Far, 500, 1500, 1000f, true)]
    [TestCase(NodeTargetType.Far, 500, 1500, 1700f, false)]
    public void TargetNodeWindow_TakesTheActorsInsideIt(NodeTargetType type, int from, int to, float distance, bool expected) {
        Spawn([Standby(1200)]);
        FieldPlayer other = AddPlayer(2, distance);
        npc.BattleState.TargetNode = Target(type, from, to);

        Assert.That(npc.BattleState.ShouldTargetActor(other, 3000 * 3000, 300, 300), Is.EqualTo(expected));
    }

    // Near keeps only a closer actor than the best so far; far only a farther one.
    [Test]
    public void NearAndFar_KeepTheBestSoFar() {
        Spawn([Standby(1200)]);
        FieldPlayer other = AddPlayer(2, 1000);
        float best = 500 * 500;

        npc.BattleState.TargetNode = Target(NodeTargetType.Near, 0, 2000);
        bool nearer = npc.BattleState.ShouldTargetActor(other, 3000 * 3000, 300, 300, ref best, null);
        best = 1500 * 1500;
        bool nearerStill = npc.BattleState.ShouldTargetActor(other, 3000 * 3000, 300, 300, ref best, null);
        Assert.Multiple(() => {
            Assert.That(nearer, Is.False, "the best so far is closer");
            Assert.That(nearerStill, Is.True);
            Assert.That(best, Is.EqualTo(1000f * 1000f).Within(1));
        });

        npc.BattleState.TargetNode = Target(NodeTargetType.Far, 0, 2000);
        best = 1500 * 1500;
        Assert.That(npc.BattleState.ShouldTargetActor(other, 3000 * 3000, 300, 300, ref best, null), Is.False, "the best so far is farther");
    }
}
