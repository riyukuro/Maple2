using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Database;
using static Maple2.Model.Metadata.AiMetadata;

namespace Maple2.Server.Tests.Game;

// What an npc needs when it spawns is read before, off the field's thread (NpcReadAhead).
public class NpcReadAheadTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Boss = 23000001, Minion = 21000002, Risen = 21000003, Unasked = 21000004;
    private const int Cast = 90000001, Placed = 90000002, Given = 90000011, Ticking = 90000012, AiBuff = 90000013;
    private const string Tag = "risen"; // the main tag a region spawn's row names

    private ConcurrentQueue<string> read = null!;
    private MetadataContext rows = null!;
    private NpcMetadataStorage npcs = null!;
    private AiMetadataStorage ais = null!;
    private SkillMetadataStorage skills = null!;
    private NpcReadAhead ahead = null!;
    private Func<object, bool> fail = null!;

    [SetUp]
    public void SetUp() {
        read = [];
        fail = _ => false;
        rows = MetadataRows.Database(Add);
        npcs = new NpcMetadataStorage(rows);
        ais = new AiMetadataStorage(rows);
        skills = new SkillMetadataStorage(rows);
        ahead = new NpcReadAhead(npcs, ais, skills);
        MetadataRows.OnRead((_, row) => {
            read.Enqueue(Name(row));
            if (fail(row)) {
                throw new InvalidOperationException("The read failed.");
            }
        });
    }

    [TearDown]
    public void TearDown() {
        MetadataRows.OnRead(null);
        rows.Dispose();
    }

    private static string Name(object row) => row switch {
        NpcMetadata npc => $"npc {npc.Id}",
        AnimationMetadata animation => $"animation {animation.Model}",
        AiMetadata ai => $"ai {ai.Name}",
        StoredSkillMetadata skill => $"skill {skill.Id}",
        AdditionalEffectMetadata effect => $"effect {effect.Id}",
        _ => row.GetType().Name,
    };

    // The boss casts Cast, which places Placed on the ground; Placed gives Given, whose tick gives Ticking, and that one
    // gives Given again. Its AI summons the minion and gives AiBuff; the minion's AI summons the boss. It rises as Risen.
    private static void Add(MetadataContext rows) {
        NpcMetadata boss = Npc(Boss, new NpcMetadataSkill([new NpcMetadataSkill.Entry(Cast, 1)], 0));
        rows.Add(boss with { Basic = boss.Basic with { SummonNpcIds = [Minion] }, Dead = boss.Dead with { Revival = Risen, Count = 1 } });
        NpcMetadata minion = Npc(Minion);
        rows.Add(minion with { Basic = minion.Basic with { SummonNpcIds = [Boss] } });
        NpcMetadata risen = Npc(Risen);
        rows.Add(risen with { Basic = risen.Basic with { MainTags = [Tag] } });
        rows.Add(Npc(Unasked));
        rows.Add(new AiMetadata(Ai(Boss), [new Condition("hp", [Summon(1)])],
            [new Node("select", [new BuffNode("Buff", [], AiBuff, NodeBuffType.Add, 1, 100, 0, 0, false, false)])], [], []));
        rows.Add(new AiMetadata(Ai(Minion), [], [Summon(1)], [], []));
        rows.Add(new AiMetadata(Ai(Risen), [], [], [], []));
        rows.Add(new AiMetadata(Ai(Unasked), [], [], [], []));
        foreach (int id in new[] { Boss, Minion, Risen, Unasked }) {
            rows.Add(new AnimationMetadata(Model(id), new Dictionary<string, AnimationSequenceMetadata>()));
        }
        rows.Add(Skill(Cast, new SkillEffectMetadata(1, [new SkillEffectMetadata.Skill(Placed, 1)], null,
            new SkillEffectMetadataSplash(0, 0, 0, false, false, false, false, false, false, null))));
        rows.Add(Skill(Placed, Gives(Given)));
        rows.Add(Effect(Given, tick: Gives(Ticking)));
        rows.Add(Effect(Ticking, tick: Gives(Given)));
        rows.Add(Effect(AiBuff));
    }

    private static string Ai(int id) => $"AI_{id}.xml";
    private static string Model(int id) => $"model_{id}";

    private static NpcMetadata Npc(int id, NpcMetadataSkill? skill = null) {
        NpcMetadata npc = AiStateTests.Npc(id, skill);
        return npc with { AiPath = Ai(id), Model = npc.Model with { Name = Model(id) } };
    }

    private static SummonNode Summon(int index) => new("Summon", [], index, 1, 1, 0, 0, default, default, default, default, default, 0,
        NodeSummonMaster.Master, [], 0, false);

    private static T Blank<T>() => (T) RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static SkillEffectMetadata Gives(int effect) => new(1, [new SkillEffectMetadata.Skill(effect, 1)],
        new SkillEffectMetadataCondition(Blank<BeginCondition>(), SkillTargetType.Owner, SkillTargetType.Owner, 0, false), null);

    private static StoredSkillMetadata Skill(int id, params SkillEffectMetadata[] effects) {
        SkillMetadata skill = QuestConditionWiringTests.CastSkill(id);
        return new StoredSkillMetadata(id, skill.Name, skill.Property, skill.State,
            new Dictionary<short, SkillMetadataLevel> { [1] = skill.Data with { Skills = effects } });
    }

    private static AdditionalEffectMetadata Effect(int id, params SkillEffectMetadata[] tick) => DisabledBuffTests.Effect(id) with {
        Condition = Blank<BeginCondition>(), Consume = Blank<AdditionalEffectMetadataConsume>(), Reflect = Blank<AdditionalEffectMetadataReflect>(),
        Update = Blank<AdditionalEffectMetadataUpdate>(), Dot = Blank<AdditionalEffectMetadataDot>(), TickSkills = tick,
    };

    private void ReadAll() => Assert.That(ahead.Reads.Wait(TimeSpan.FromSeconds(30)), Is.True);

    private static readonly string[] BossRows = [
        $"ai {Ai(Boss)}", $"ai {Ai(Minion)}", $"ai {Ai(Risen)}",
        $"animation {Model(Boss)}", $"animation {Model(Minion)}", $"animation {Model(Risen)}",
        $"effect {Given}", $"effect {Ticking}", $"effect {AiBuff}", $"skill {Cast}", $"skill {Placed}",
    ];

    // All of the boss, of the npc it summons and of the one it rises as, each row once although the chains go round;
    // the npc nobody asked for is not read.
    [Test]
    public void ABossIsReadWithAllItLeadsTo() {
        ahead.Add([Boss]);
        ReadAll();
        Assert.That(read, Is.EquivalentTo(BossRows));

        read.Clear();
        Assert.That(npcs.GetAnimation(Model(Minion)), Is.Not.Null);
        Assert.That(ais.TryGet(Ai(Risen), out _), Is.True);
        Assert.That(skills.TryGet(Placed, 1, out _), Is.True);
        Assert.That(skills.TryGetEffect(Ticking, 1, out _), Is.True);
        Assert.That(read, Is.Empty, "the spawn finds them in memory");
    }

    [Test]
    public void TheSameNpcsAreReadOnce() {
        ahead.Add([Risen, Risen, 0]);
        ReadAll();
        Assert.That(read, Is.EquivalentTo(new[] { $"ai {Ai(Risen)}", $"animation {Model(Risen)}" }));
        ahead.Add([Risen]);
        ReadAll();
        Assert.That(read, Has.Count.EqualTo(2));
    }

    // The thread that adds (a field's) waits for no read.
    [Test]
    public void AddDoesNotWaitForTheDatabase() {
        using var go = new ManualResetEventSlim();
        int reader = 0;
        fail = _ => {
            reader = Environment.CurrentManagedThreadId;
            go.Wait(TimeSpan.FromSeconds(30));
            return false;
        };
        ahead.Add([Risen]);
        ahead.Add([Unasked]);
        Assert.That(ahead.Reads.IsCompleted, Is.False);
        go.Set();
        ReadAll();
        Assert.That(reader, Is.Not.EqualTo(Environment.CurrentManagedThreadId));
        Assert.That(read, Has.Count.EqualTo(4));
    }

    // A database that does not answer stops the reads, and the next field that wants the npcs asks again.
    [Test]
    public void AfterAFailedRead_TheNextFieldAsksAgain() {
        fail = row => row is AdditionalEffectMetadata;
        ahead.Add([Boss]);
        ReadAll();
        Assert.That(read, Has.None.EqualTo($"animation {Model(Minion)}"));

        fail = _ => false;
        ahead.Add([Boss]);
        ReadAll();
        Assert.That(read.Distinct(), Is.EquivalentTo(BossRows));
    }

    [Test]
    public void AnNpcWithoutItsRows_IsNoError() {
        rows.Add(Npc(11000001, new NpcMetadataSkill([new NpcMetadataSkill.Entry(99999999, 1)], 0)) with { AiPath = "AI_DefaultNew.xml" });
        rows.SaveChanges();
        ahead.Add([99, 11000001, Risen]);
        ReadAll();
        Assert.That(read, Has.Member($"animation {Model(Risen)}"), "those after it are read");
    }

    // The field's list: trigger points, points that name groups, plain points and the map's own world bosses.
    [Test]
    public void LaterNpcs_AreThoseOfThePointsAndTheWorldBossesOfTheMap() {
        Start();
        var plain = new SpawnPointNPC("", 1, default, default, true, false, 0, [new SpawnPointNPCListEntry(1, 1)], 0, null);
        var trigger = new EventSpawnPointNPC("", 2, default, default, true, false, 0, 1, [new SpawnPointNPCListEntry(2, 1)], 0, 0, "");
        var group = new EventSpawnGroupNPC("", 3, default, default, true, false, 0, 1, 0, 0, "", "", [new SpawnGroupEntry(1, 1, 1, [3, 4])]);
        Set("NpcSpawns", new List<SpawnPointNPC> { plain });
        Set("EventNpcSpawns", new Dictionary<int, EventSpawnPointNPC> { [2] = trigger, [3] = group });
        Set("ObjectWeapons", new Dictionary<Vector3B, ObjectWeapon>());
        test.SetServerTable(new TimeEventTable(new Dictionary<int, GlobalPortalMetadata>(),
            new Dictionary<int, WorldBossMetadata> { [1] = WorldBoss(Field.MapId, 5), [2] = WorldBoss(Field.MapId + 1, 6) }));

        Assert.That(Field.LaterNpcs(), Is.EquivalentTo(new[] { 1, 2, 3, 4, 5 }));
        return;

        void Set(string name, object value) => typeof(MapEntityMetadata).GetField($"<{name}>k__BackingField", Any)!.SetValue(Field.Entities, value);
    }

    private static WorldBossMetadata WorldBoss(int map, int npc) => new(1, 100, DateTime.MinValue, DateTime.MaxValue, TimeSpan.FromHours(1),
        TimeSpan.Zero, TimeSpan.FromMinutes(15), [map], [1], [npc], 0, false, false, 0, true, true);

    // The npcs the rules pick for a region spawn are read before it spawns them.
    [Test]
    public void ARegionSpawnAddsTheNpcsItPicked() {
        Start();
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, npcs);
        typeof(FieldManager).GetField("<ReadAhead>k__BackingField", Any)!.SetValue(Field, ahead);
        typeof(FieldManager).GetField("fieldMobSpawns", Any)!.SetValue(Field, new ConcurrentDictionary<int, Maple2.Server.Game.Model.FieldMobSpawn>());
        test.SetTable(new FieldMetaTable(new Dictionary<int, IReadOnlyList<int>>(), new Dictionary<int, IReadOnlyList<int>>(), null, null));
        var row = new MapMetadataSpawn(1, 0, 100, 1, 10, [Tag], 0, 0, new Dictionary<int, int>());
        Assert.That(Field.AddMobSpawn(row, new Ms2RegionSpawn(1, false, Vector3.Zero, Vector3.Zero), [Risen]), Is.Not.Null);
        ReadAll();
        Assert.That(read, Has.Member($"animation {Model(Risen)}"));
    }
}
