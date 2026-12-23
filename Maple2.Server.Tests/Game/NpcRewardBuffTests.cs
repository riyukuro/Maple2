using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Trigger.Helpers;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Ingest;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// The buffs an npc's death gives (npc data additionalEffect rewardCodes/rewardLevels), and the guild raid's first room
// (02100001_bf, room 26001001) that is won with them: a kill gives a stack of its kind, a full stack becomes the kind's
// aura, each of the five objects takes one aura, all five within the timer clear the room.
// The tests on the data need MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d), LOCALE and MS2_FEATURE_ENV as the
// ingest takes them, and call Assert.Ignore without the data pack.
[NonParallelizable]
public class NpcRewardBuffTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Dead_A"];
    private const int StackId = 90000201, OtherId = 90000202;

    // A kind of the room: the npcs that give it, the stack and the second effect of a kill, the kills for the aura, the
    // aura and the object that takes it.
    public readonly record struct Kind(int NpcId, int Stack, int Canceller, int Kills, int Aura, int ObjectId);
    private static readonly Kind[] Kinds = [
        new(34000110, 71000012, 71000022, 5, 71000017, 10001234),
        new(34000300, 71000013, 71000023, 30, 71000018, 10001235),
        new(34000103, 71000014, 71000024, 60, 71000019, 10001236),
        new(34000105, 71000015, 71000025, 50, 71000020, 10001237),
        new(34000107, 71000016, 71000026, 40, 71000021, 10001238),
    ];

    // The begin conditions of the room's effects read the player's ride.
    protected override void OnStarted() => test.Session.Ride = new RideManager(test.Session);

    private void UseEffects(IEnumerable<AdditionalEffectMetadata> effects) {
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        foreach (AdditionalEffectMetadata effect in effects) {
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(effect.Id, effect.Level), effect]);
        }
        typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(Field, skills);
    }

    private static NpcMetadata Rewards(NpcMetadata metadata, params NpcMetadataBuff[]? buffs) =>
        metadata with { Property = metadata.Property with { RewardBuffs = buffs } };

    private static void Hit(FieldNpc target, FieldPlayer dealer, long damage) {
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var skill = new SkillMetadata(1, 1, null, property, null!, null!);
        SkillMetadataAttack attack = Attack("p0") with {
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: true, Value: damage,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        target.ApplyDamage(dealer, new DamageRecord(skill, attack), attack);
    }

    // The dealer kills the npc; the death is taken at the npc's next update.
    private void Kill(FieldNpc target, FieldPlayer dealer) {
        Hit(target, dealer, 1_000_000);
        target.Update(Field.FieldTick + 1000);
        Assert.That(target.IsDead, Is.True);
    }

    private void StartRewards(params NpcMetadataBuff[]? buffs) {
        CasterMetadata = Rewards(AiStateTests.Npc(CasterId), buffs);
        StartCaster(Rig);
        AdditionalEffectMetadataProperty property = DisabledBuffTests.Property with { DurationTick = 60000, MaxCount = 5 };
        UseEffects([BuffAttributeTests.Effect(StackId, property), BuffAttributeTests.Effect(OtherId, property)]);
    }

    private static int Stacks(FieldPlayer player, int id) => player.Buffs.EnumerateBuffs(id).Sum(buff => buff.Stacks);

    // Everybody who dealt damage gets every buff of the list once, whoever dealt the last hit; a player in the field
    // who dealt none gets nothing.
    [Test]
    public void TheDeath_GivesItsBuffsToEveryDealer() {
        StartRewards(new NpcMetadataBuff(StackId, 1), new NpcMetadataBuff(OtherId, 1));
        FieldPlayer killer = test.Session.Player;
        FieldPlayer dealer = SecondPlayer().Session.Player;

        Hit(npc, dealer, 10);
        Assert.That(Stacks(dealer, StackId), Is.Zero, "a hit alone gives none");
        Kill(npc, killer);

        Assert.Multiple(() => {
            Assert.That((Stacks(killer, StackId), Stacks(killer, OtherId)), Is.EqualTo((1, 1)), "the killer");
            Assert.That((Stacks(dealer, StackId), Stacks(dealer, OtherId)), Is.EqualTo((1, 1)), "the other dealer");
        });
    }

    [Test]
    public void ABystander_GetsNothing() {
        StartRewards(new NpcMetadataBuff(StackId, 1));
        FieldPlayer bystander = SecondPlayer().Session.Player;
        bystander.Position = npc.Position;

        Kill(npc, test.Session.Player);

        Assert.That(Stacks(test.Session.Player, StackId), Is.EqualTo(1));
        Assert.That(Stacks(bystander, StackId), Is.Zero);
    }

    [Test]
    public void ADealerWhoIsDead_GetsNothing() {
        StartRewards(new NpcMetadataBuff(StackId, 1));
        FieldPlayer dealer = SecondPlayer().Session.Player;
        Hit(npc, dealer, 10);
        typeof(FieldPlayer).GetField("isDead", Any)!.SetValue(dealer, true);
        Assert.That(dealer.IsDead, Is.True);

        Kill(npc, test.Session.Player);

        Assert.That(Stacks(test.Session.Player, StackId), Is.EqualTo(1));
        Assert.That(Stacks(dealer, StackId), Is.Zero);
    }

    // A row without the list, and a code the effect data lacks, before one it has.
    [Test]
    public void NoList_OrACodeNotInTheData_GivesNone() {
        StartRewards(null);
        Kill(npc, test.Session.Player);
        Assert.That(test.Session.Player.Buffs.EnumerateBuffs(StackId), Is.Empty);

        StartRewards(new NpcMetadataBuff(90000299, 1), new NpcMetadataBuff(StackId, 1));
        Kill(npc, test.Session.Player);
        Assert.That(Stacks(test.Session.Player, StackId), Is.EqualTo(1));
    }

    // Kills of the kinds A, B and A within a second: the second effect of kind A is still held from the first kill and keeps
    // its end (resetCondition 1), and takes kind B's stack away all the same.
    [Test]
    public void AKindKilledAgainWithinASecond_TakesTheOtherKindsStacks() {
        const int cancelsOther = 90000203, cancelsStack = 90000204;
        StartRewards();
        AdditionalEffectMetadataProperty stacks = DisabledBuffTests.Property with { DurationTick = 60000, MaxCount = 5 };
        AdditionalEffectMetadataProperty second = DisabledBuffTests.Property with { DurationTick = 1000, ResetCondition = BuffResetCondition.PersistEndTick };
        AdditionalEffectMetadata Effect(int id, AdditionalEffectMetadataProperty property) =>
            BuffAttributeTests.Effect(id, property) with { Dot = new AdditionalEffectMetadataDot(null, null) };
        AdditionalEffectMetadata Canceller(int id, int takes) => Effect(id, second) with {
            Update = new AdditionalEffectMetadataUpdate(new AdditionalEffectMetadataUpdate.CancelEffect(false, true, [takes], []), [], [], [], []),
        };
        UseEffects([Effect(StackId, stacks), Effect(OtherId, stacks), Canceller(cancelsOther, OtherId), Canceller(cancelsStack, StackId)]);
        NpcMetadata kindA = Rewards(AiStateTests.Npc(CasterId), new NpcMetadataBuff(StackId, 1), new NpcMetadataBuff(cancelsOther, 1));
        NpcMetadata kindB = Rewards(AiStateTests.Npc(CasterId), new NpcMetadataBuff(OtherId, 1), new NpcMetadataBuff(cancelsStack, 1));
        FieldPlayer player = test.Session.Player;

        KillAnother(player, kindA);
        RunBuffs(player, 200);
        KillAnother(player, kindB);
        RunBuffs(player, 200);
        Assert.That((Stacks(player, StackId), Stacks(player, OtherId)), Is.EqualTo((0, 1)));
        long end = player.Buffs.EnumerateBuffs(cancelsOther).Single().EndTick;

        KillAnother(player, kindA);
        RunBuffs(player, 200);
        Assert.That((Stacks(player, StackId), Stacks(player, OtherId)), Is.EqualTo((1, 0)));
        Assert.That(player.Buffs.EnumerateBuffs(cancelsOther).Single().EndTick, Is.EqualTo(end), "its end is kept");
    }

    // The same in the room's own data, for every two kinds.
    [Test]
    public void AKindKilledAgainWithinASecond_TakesTheOtherKindsStacks_InTheRoom() {
        List<AdditionalEffectMetadata> effects = RoomEffects();
        CasterMetadata = Row(Kinds[0]);
        StartCaster(Rig);
        UseEffects(effects);
        FieldPlayer player = test.Session.Player;
        foreach (Kind kind in Kinds) {
            foreach (Kind other in Kinds.Where(other => other != kind)) {
                foreach (Kind killed in new[] { kind, other, kind }) {
                    KillAnother(player, Row(killed));
                    RunBuffs(player, 200);
                }
                Assert.That((Stacks(player, kind.Stack), Stacks(player, other.Stack)), Is.EqualTo((1, 0)), $"{kind}, {other}, {kind}");
                foreach (Kind held in Kinds) {
                    player.Buffs.Remove(held.Stack, player.ObjectId);
                    player.Buffs.Remove(held.Canceller, player.ObjectId);
                }
            }
        }
    }

    private static M2dReader OpenPack() {
        // Loads the feature filter too, and ignores the test without a pack.
        NpcDataRulesTests.Rows();
        return new M2dReader(Path.Combine(Environment.GetEnvironmentVariable("MS2_DATA_FOLDER")!, "Xml.m2d"));
    }

    private static List<AdditionalEffectMetadata>? roomEffects;

    private static List<AdditionalEffectMetadata> RoomEffects() {
        using M2dReader reader = OpenPack();
        if (roomEffects == null) {
            var mapper = new AdditionalEffectMapper(reader);
            mapper.Process();
            roomEffects = mapper.Results.Where(effect => effect.Id is >= 71000012 and <= 71000037).ToList();
        }
        Assert.That(roomEffects.Select(effect => effect.Id).Distinct().Count(id => id <= 71000026), Is.EqualTo(15));
        return roomEffects;
    }

    private static InteractObjectMetadata RoomObject(int id) {
        using M2dReader reader = OpenPack();
        var table = (InteractObjectTable) typeof(TableMapper).GetMethod("ParseInteractObject", Any)!.Invoke(new TableMapper(reader, "en"), null)!;
        return table.Entries[id];
    }

    private static NpcMetadata Row(Kind kind) =>
        Rewards(AiStateTests.Npc(CasterId), NpcDataRulesTests.Rows().Single(row => row.Id == kind.NpcId).Property.RewardBuffs);

    private void KillAnother(FieldPlayer dealer, NpcMetadata metadata) {
        FieldNpc next = Field.SpawnNpc(metadata, SpawnAt, Vector3.Zero)!;
        Assert.That(next, Is.Not.Null);
        Kill(next, dealer);
    }

    // The player's buffs run on for so many milliseconds.
    private void RunBuffs(FieldPlayer player, int milliseconds) {
        for (int step = 0; step < milliseconds; step += 100) {
            long tick = Field.FieldTick + 100;
            typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            player.Buffs.Update(tick);
        }
    }

    // With the data's own effects and objects: one kill short of the count there is no aura and the object refuses the
    // player; the last kill makes the aura, which takes the stacks away and opens the object, and only this one.
    [TestCaseSource(nameof(Kinds))]
    public void AKindsKills_MakeItsAura_WhichOpensItsObject(Kind kind) {
        List<AdditionalEffectMetadata> effects = RoomEffects();
        NpcMetadata row = Row(kind);
        CasterMetadata = row;
        StartCaster(Rig);
        UseEffects(effects);
        FieldPlayer player = test.Session.Player;
        FieldInteract[] objects = Kinds.Select(other => {
            InteractObjectMetadata metadata = RoomObject(other.ObjectId);
            return test.AddInteract(metadata, new InteractMeshObject("aura" + other.ObjectId, new Ms2InteractMesh(other.ObjectId, Vector3.Zero, Vector3.Zero)));
        }).ToArray();
        int[] Open() => objects.Where(interact => InteractObjectHandler.Refusal(test.Session, interact) == null).Select(interact => interact.Value.Id).ToArray();

        for (int kill = 1; kill < kind.Kills; kill++) {
            KillAnother(player, row);
            // The kills are seconds apart.
            RunBuffs(player, 1500);
            Assert.That(Stacks(player, kind.Stack), Is.EqualTo(kill), $"kill {kill}");
        }
        Assert.That(player.Buffs.HasBuff(kind.Aura), Is.False, "one kill short");
        Assert.That(Open(), Is.Empty, "one kill short");

        KillAnother(player, row);
        RunBuffs(player, 1500);

        Assert.Multiple(() => {
            Assert.That(player.Buffs.HasBuff(kind.Aura), Is.True, "the aura");
            Assert.That(player.Buffs.HasBuff(kind.Stack), Is.False, "the stacks are spent");
            Assert.That(Open(), Is.EqualTo(new[] { kind.ObjectId }), "its object");
        });
    }

    // A kill of another kind takes the stacks and the aura away: a player gathers one kind at a time. This is why the
    // buffs go to the dealers and not to everybody near.
    [Test]
    public void AKillOfAnotherKind_TakesTheStacksAndTheAura() {
        List<AdditionalEffectMetadata> effects = RoomEffects();
        CasterMetadata = Row(Kinds[0]);
        StartCaster(Rig);
        UseEffects(effects);
        FieldPlayer player = test.Session.Player;
        foreach (Kind kind in Kinds) {
            foreach (Kind other in Kinds.Where(other => other != kind)) {
                player.Buffs.AddBuff(player, player, kind.Aura, 1, Field.FieldTick);
                player.Buffs.AddBuff(player, player, kind.Stack, 1, Field.FieldTick);
                Assert.That((player.Buffs.HasBuff(kind.Aura), player.Buffs.HasBuff(kind.Stack)), Is.EqualTo((true, true)), $"{kind}");

                KillAnother(player, Row(other));
                RunBuffs(player, 200);

                Assert.That((player.Buffs.HasBuff(kind.Aura), player.Buffs.HasBuff(kind.Stack)), Is.EqualTo((false, false)), $"{kind} after {other}");
                Assert.That(Stacks(player, other.Stack), Is.EqualTo(1));
                foreach (Kind held in Kinds) {
                    player.Buffs.Remove(held.Stack, player.ObjectId);
                    player.Buffs.Remove(held.Canceller, player.ObjectId);
                }
            }
        }
    }

    // The placas (34000105, 34000106) spawn with a buff that takes 99% of the damage off (71000028). The room gives every
    // player 71000030, which fires a region (70000119) around a player who plays a score; its hit cancels the buff.
    // Without this the 50 placa kills would be out of a normal party's reach.
    [TestCase(ActorState.PlayInstrument, ActorSubState.PlayInstrument_Playing_Score_Solo, false)]
    [TestCase(ActorState.PlayInstrument, ActorSubState.PlayInstrument_Playing_Score_Ensemble, false)]
    [TestCase(ActorState.Idle, ActorSubState.None, true)]
    public void AScorePlayedBesideAPlaca_TakesItsShield(ActorState state, ActorSubState subState, bool shielded) {
        const int shield = 71000028, given = 71000030, region = 70000119;
        List<AdditionalEffectMetadata> effects = RoomEffects();
        StoredSkillMetadata skill;
        using (M2dReader reader = OpenPack()) {
            skill = MappedRows.Get("en", Path.Combine(Environment.GetEnvironmentVariable("MS2_DATA_FOLDER")!, "Xml.m2d"), null,
                language => new SkillMapper(reader, language, null)).Single(row => row.Id == region);
        }
        CasterMetadata = Row(Kinds[3]);
        StartCaster(Rig);
        UseEffects(effects);
        object cache = typeof(SkillMetadataStorage).BaseType!.GetField("Cache", Any)!.GetValue(Field.SkillMetadata)!;
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(region, (short) 1),
            new SkillMetadata(region, 1, skill.Name, skill.Property, skill.State, skill.Levels[1])]);
        typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("fieldSkills", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldSkill>());
        typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("removedSkills", Any)!.SetValue(Field,
            new ConcurrentDictionary<int, (FieldSkill Skill, long RemovedTick)>());
        Field.Mobs[npc.ObjectId] = npc;
        FieldPlayer player = test.Session.Player;
        typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("<MapId>k__BackingField", Any)?.SetValue(Field, 2100001);
        player.Position = npc.Position + new Vector3(150, 0, 0);
        npc.Buffs.AddBuff(npc, npc, shield, 1, Field.FieldTick);
        Assert.That(npc.Buffs.HasBuff(shield), Is.True);

        player.State = state;
        player.SubState = subState;
        player.Buffs.AddBuff(player, player, given, 1, Field.FieldTick);
        for (int step = 0; step < 50; step++) {
            RunBuffs(player, 100);
            foreach (FieldSkill fired in Field.DebugFieldSkills.ToArray()) {
                fired.Update(Field.FieldTick);
            }
        }

        Assert.That(npc.Buffs.HasBuff(shield), Is.EqualTo(shielded));
    }

    // The room's own script: in the state of the 300 s timer, the fifth used object goes to the state chain that ends
    // in dungeon_clear; four of five do not move it.
    [Test]
    public void AllFiveObjects_InTheTimer_ClearTheRoom() {
        TriggerMetadata script;
        using (M2dReader reader = OpenPack()) {
            script = new TriggerMapperScripts(reader).Single("02100001_bf", "01_mainmission");
        }
        var document = new XmlDocument();
        document.LoadXml(script.Xml);
        Trigger trigger = TriggerCache.ParseTrigger("02100001_bf", "01_mainmission", document);
        Start();
        FieldInteract[] objects = Kinds.Select(kind => test.AddInteract(RoomObject(kind.ObjectId),
            new InteractMeshObject("aura" + kind.ObjectId, new Ms2InteractMesh(kind.ObjectId, Vector3.Zero, Vector3.Zero)))).ToArray();
        var timed = new TriggerState(trigger, trigger.States.Single(state => state.Name == "TimmerStart"), context);
        Assert.That(document.SelectSingleNode("//state[@name='TimmerStart']/onEnter/action[@name='set_timer']/@seconds")?.Value, Is.EqualTo("300"));

        foreach (FieldInteract interact in objects) {
            Assert.That(timed.OnTick(), Is.Null, $"before {interact.Value.Id}");
            typeof(FieldInteract).GetField("<State>k__BackingField", Any)!.SetValue(interact, InteractState.Normal);
        }
        TriggerState? next = timed.OnTick();
        Assert.That(next?.Name, Is.EqualTo("MissionComplete"));

        // The chain of the first transitions from there.
        var chain = new List<string>();
        for (string? name = next!.Name; name != null && !chain.Contains(name);) {
            chain.Add(name);
            name = trigger.States.Single(state => state.Name == name).Conditions.FirstOrDefault()?.NextState;
        }
        string[] clearing = document.SelectNodes("//state[onEnter/action[@name='dungeon_clear']]/@name")!.OfType<XmlAttribute>().Select(name => name.Value).ToArray();
        Assert.That(clearing, Is.Not.Empty);
        Assert.That(chain.Intersect(clearing), Is.Not.Empty, string.Join(" > ", chain));
    }

    // The scripts of a pack as the ingest maps them.
    private sealed class TriggerMapperScripts(M2dReader reader) {
        public TriggerMetadata Single(string xBlock, string name) {
            var mapper = new TriggerMapper(reader);
            var mapped = (IEnumerable<TriggerMetadata>) typeof(TriggerMapper).GetMethod("Map", Any)!.Invoke(mapper, null)!;
            return mapped.First(script => script.MapXBlock == xBlock && script.Name == name);
        }
    }
}
