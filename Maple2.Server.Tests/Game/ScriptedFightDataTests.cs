using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using Caching;
using M2dXmlGenerator;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Trigger;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Ingest;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// Fights with the data pack's own AI, npcs, skills, effects and scripts on a bare field: the skill breaks of the four Eye
// of Lapenta dungeons (ScriptedFightDataTests.SkillBreak.cs) and the effects scripts give npcs
// (ScriptedFightDataTests.NpcEffects.cs). Needs MS2_DATA_FOLDER (Xml.m2d and Server.m2d) and optionally
// MS2_PLAYED_CLIENT_XML; without a pack every test here is ignored.
[NonParallelizable]
public partial class ScriptedFightDataTests : NpcCastFixture {
    private const int Step = 50;

    private static NpcMetadataStorage? npcStorage;
    private static AiMetadataStorage? aiStorage;
    private static SkillMetadataStorage? skillStorage;
    private static Dictionary<int, NpcMetadata>? npcRows;
    private static List<TriggerMetadata>? scripts;
    private static MagicPathTable? magicPaths;

    private readonly List<(FieldTrigger Trigger, long Entered, long Written)> triggers = [];
    private readonly Dictionary<int, DungeonMission> missions = [];
    private readonly List<string> log = [];
    // Every effect each npc has held since the start: the bosses of one fight take theirs at different times.
    private readonly HashSet<(int ObjectId, int Effect)> had = [];
    private long start;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || !System.IO.File.Exists(Path.Combine(root, "Server.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d and Server.m2d");
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            string xmlPath = Path.Combine(root!, "Xml.m2d");
            using var reader = new M2dReader(xmlPath);
            using var server = new M2dReader(Path.Combine(root!, "Server.m2d"));
            using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
            Filter.Load(reader, locale, env);
            PackTables.Load(reader, locale);
            FeatureLevels.Apply();
            if (played != null && FeatureLevels.PlayedEnabled(played, locale, env, out int _) is { } enabled) {
                FeatureLocaleFilter.Features = enabled;
            }
            string? playedFile = played == null ? null : playedPath;

            var ais = new AiMapper(server);
            ais.Process();
            AiMetadata[] trees = ais.Results.Where(ai => ai.Name.Contains("EyeOfLapenta/") || ai.Name.Contains("IshuraRbladerDark/") || ai.Name.Contains("TurkaHoodForce/") || ai.Name.Contains("DevilHugeBlue/") || ai.Name.Contains("SandstoneGiant/AI_SandstoneGiant_NPC_default"))
                .Append(new AiMetadata("AI_StateTest.xml", [], [], [], [])).ToArray();

            var paths = trees.Select(ai => ai.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            npcRows = MappedRows.Get("en", xmlPath, playedFile, language => new NpcMapper(reader, language, played))
                .Where(row => paths.Contains(row.AiPath) || row.Id == Train).ToDictionary(row => row.Id);
            // An npc's path may differ from the file's name in case only; the server's database does not tell them apart.
            AiMetadata[] allTrees = trees.Concat(npcRows.Values.Select(row => row.AiPath).Distinct()
                .SelectMany(path => trees.Where(ai => ai.Name != path && string.Equals(ai.Name, path, StringComparison.OrdinalIgnoreCase)).Select(ai => ai with { Name = path }))).ToArray();
            aiStorage = AiStateTests.AiTable();
            // More trees than the test table holds at once.
            var aiCache = new LRUCache<string, AiMetadata>(5000, 1);
            foreach (AiMetadata tree in allTrees) {
                aiCache.AddReplace(tree.Name, tree);
            }
            typeof(MetadataStorage<string, AiMetadata>).GetField("Cache", Any)!.SetValue(aiStorage, aiCache);
            typeof(MetadataStorage<string, AiMetadata>).GetField("Context", Any)!.SetValue(aiStorage,
                new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
            HashSet<int> used = npcRows.Values.SelectMany(row => row.Skill.Entries).Select(entry => entry.Id).Append(TubeRing).Append(TrainHit).Concat(AuraSkills).ToHashSet();

            skillStorage = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
            object skillCache = typeof(MetadataStorage<(int, short), SkillMetadata>).GetField("Cache", Any)!.GetValue(skillStorage)!;
            foreach (StoredSkillMetadata skill in MappedRows.Get("en", xmlPath, playedFile, language => new SkillMapper(reader, language, played)).Where(row => used.Contains(row.Id))) {
                foreach ((short level, SkillMetadataLevel data) in skill.Levels) {
                    ((LRUCache<(int, short), SkillMetadata>) skillCache).AddReplace((skill.Id, level), new SkillMetadata(skill.Id, level, skill.Name, skill.Property, skill.State, data));
                }
            }
            var effectCache = (LRUCache<(int, short), AdditionalEffectMetadata>) typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skillStorage)!;
            var effects = new AdditionalEffectMapper(reader, played);
            effects.Process();
            foreach (AdditionalEffectMetadata effect in effects.Results) {
                effectCache.AddReplace((effect.Id, effect.Level), effect);
            }

            var animations = new AnimationMapper(reader);
            animations.Process();
            npcStorage = AiStateTests.NpcTable(["Idle_A"], npcRows.Values.Append(AiStateTests.Npc(CasterId)).ToArray());
            typeof(MetadataStorage<int, NpcMetadata>).GetField("Context", Any)!.SetValue(npcStorage,
                new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
            var rigs = (LRUCache<string, AnimationMetadata>) typeof(NpcMetadataStorage).GetField("AniCache", Any)!.GetValue(npcStorage)!;
            var models = npcRows.Values.Select(row => row.Model.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var newRigs = new LRUCache<string, AnimationMetadata>(200, 1);
            Assert.That(rigs.TryGet("test_model", out AnimationMetadata? plain), Is.True);
            newRigs.AddReplace("test_model", plain!);
            foreach (AnimationMetadata rig in animations.Results.Where(rig => models.Contains(rig.Model))) {
                foreach (string name in models.Where(name => string.Equals(name, rig.Model, StringComparison.OrdinalIgnoreCase))) {
                    newRigs.AddReplace(name, rig with { Sequences = AnimationMetadata.IgnoreCase(rig.Sequences) });
                }
            }
            typeof(NpcMetadataStorage).GetField("AniCache", Any)!.SetValue(npcStorage, newRigs);

            var triggerMapper = new TriggerMapper(reader, played);
            triggerMapper.Process();
            scripts = triggerMapper.Results.ToList();

            magicPaths = TableMapper.MagicPaths(reader.GetString(reader.GetEntry("table/magicpath.xml")),
                ClientListedRows.PlayedTableForLocale(played, "magicpath.xml", Sanitizer.SanitizeMagicPath), PackTables.Locale, out _);
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    [OneTimeTearDown]
    public void Drop() {
        npcStorage = null;
        aiStorage = null;
        skillStorage = null;
        npcRows = null;
        scripts = null;
        magicPaths = null;
    }

    // The field of the dungeon with the named scripts on it, the player in every box and the missions of the test open.
    private void Enter(string xblock, int[] boxes, int[] missionIds, params (int Id, string Name)[] models) {
        triggers.Clear();
        missions.Clear();
        log.Clear();
        had.Clear();
        StartCaster(["Idle_A"]);
        Field.RemoveNpc(npc.ObjectId);
        test.SetTable(magicPaths!);
        start = Environment.TickCount64;
        SetTick(start);
        SetTriggers(boxes.Select(id => (Ms2Trigger) new Ms2TriggerBox(Vector3.Zero, new Vector3(9000, 9000, 9000), id, true)).ToArray());
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(Field, skillStorage);
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, npcStorage);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field, aiStorage);
        typeof(FieldManager).GetField("fieldProperties", Any)!.SetValue(Field, new ConcurrentDictionary<FieldProperty, IFieldProperty>());
        typeof(FieldManager).GetField("fieldSkills", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldSkill>());
        typeof(FieldManager).GetField("removedSkills", Any)!.SetValue(Field, Activator.CreateInstance(typeof(FieldManager).GetField("removedSkills", Any)!.FieldType));
        typeof(FieldManager).GetField("fieldTriggers", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldTrigger>());
        typeof(FieldManager).GetField(nameof(FieldManager.UserValues), Any)!.SetValue(Field, new TriggerUserValues());
        typeof(MapMetadata).GetField("<XBlock>k__BackingField", Any)!.SetValue(Field.Metadata, xblock);
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!.SetValue(Field, new FieldActor(Field, 99, Field.Metadata, null!));
        FieldPlayer player = test.Session.Player;
        typeof(Actor<Player>).GetField("DamageDealers", Any)!.SetValue(player, new ConcurrentDictionary<int, DamageRecordTarget>());
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(player, new RegenClock());
        test.Session.Ride = new RideManager(test.Session);
        typeof(FieldPlayer).GetField("healthSync", Any)!.SetValue(player, new HealthSyncClock());
        Stat health = player.Stats.Values[BasicAttribute.Health];
        health.AddTotal(2_000_000_000 - health.Total);
        health.Add(health.Total);

        var record = (DungeonUserRecord) RuntimeHelpers.GetUninitializedObject(typeof(DungeonUserRecord));
        foreach (int id in missionIds) {
            missions[id] = new DungeonMission(new DungeonMissionMetadata(id, DungeonMissionType.Trigger, [], 0, 500, 0, false));
        }
        record.Missions = missions;
        typeof(DungeonUserRecord).GetField("accumulation", Any)!.SetValue(record, new long[Enum.GetValues<DungeonAccumulationRecordType>().Length]);
        test.Session.Dungeon.UserRecord = record;

        var cache = new TriggerCache(null!);
        typeof(FieldManager).GetField("<TriggerCache>k__BackingField", Any)!.SetValue(Field, cache);
        foreach ((int id, string name) in models) {
            TriggerMetadata row = scripts!.Single(script => string.Equals(script.MapXBlock, xblock, StringComparison.OrdinalIgnoreCase) && string.Equals(script.Name, name, StringComparison.OrdinalIgnoreCase));
            var document = new XmlDocument();
            document.LoadXml(row.Xml);
            cache.AddReplace((xblock, name), TriggerCache.ParseTrigger(xblock, name, document));
            triggers.Add((Field.AddTrigger(new TriggerModel(id, name, Vector3.Zero, Vector3.Zero))!, start, start));
        }
        test.TakeSent();
    }

    private FieldNpc Spawn(int npcId, int spawnId, Vector3 position, bool ai = true) {
        if (!npcRows!.ContainsKey(npcId)) {
            Assert.Ignore($"the data pack has no npc {npcId}");
        }
        FieldNpc spawned = Field.SpawnNpc(npcRows[npcId] with { AiPath = ai ? npcRows[npcId].AiPath : "AI_StateTest.xml" }, position, Vector3.Zero)!;
        spawned.SpawnPointId = spawnId;
        spawned.BattleState.ForceTarget(test.Session.Player);
        return spawned;
    }

    private void SetTick(long tick) => typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);

    // One update of the field: the npcs, then the scripts. A script's wait counts on the system clock from the tick its
    // state was entered at (TriggerContext.WaitTick), so its start is moved back by the time this test let pass.
    private void Update() {
        long tick = Field.FieldTick + Step;
        SetTick(tick);
        foreach (FieldNpc each in Field.EnumerateNpcs()) {
            each.Update(tick);
            had.UnionWith(each.Buffs.EnumerateBuffs().Select(buff => (each.ObjectId, buff.Id)));
        }
        foreach (FieldSkill skill in Field.DebugFieldSkills.ToArray()) {
            skill.Update(tick);
        }
        for (int i = 0; i < triggers.Count; i++) {
            (FieldTrigger trigger, long entered, long written) = triggers[i];
            if (trigger.Context.StartTick != written) {
                entered = trigger.Context.StartTick;
            }
            trigger.Context.StartTick = Environment.TickCount64 - (tick - entered);
            triggers[i] = (trigger, entered, trigger.Context.StartTick);
            string state = trigger.StateName;
            trigger.Update(tick);
            if (trigger.StateName != state) {
                Note($"{trigger.Value.Name}: {trigger.StateName}");
            }
        }
        // An npc its AI takes away leaves with the scheduler.
        Field.Scheduler.InvokeAll();
        test.TakeSent();
    }

    private void Note(string text) => log.Add($"{(Field.FieldTick - start) / 1000.0:F2} {text}");

    private static bool Holds(FieldNpc boss, int effect) => boss.Buffs.HasBuff(effect);

    private static int Value(FieldNpc boss, string key) => boss.AiExtraData.GetValueOrDefault(key, 0);

    // The field runs until the condition holds, at most so many milliseconds.
    private bool Until(Func<bool> done, int milliseconds) {
        for (int passed = 0; passed < milliseconds; passed += Step) {
            if (done()) {
                return true;
            }
            Update();
        }
        return done();
    }

    private string Log() => string.Join('\n', log);

    // What an npc holds and is at, for the message of a failed step.
    private static string State(FieldNpc boss) => $"{boss.Value.Id} at {boss.Position}, health {boss.Stats.Values[BasicAttribute.Health].Current} of " +
        $"{boss.Stats.Values[BasicAttribute.Health].Total}, dead {boss.IsDead}, battle {boss.BattleState.InBattle}, effects [{string.Join(' ', boss.Buffs.EnumerateBuffs().Select(buff => $"{buff.Id}:{buff.Level}"))}], " +
        $"values [{string.Join(' ', boss.AiExtraData.Select(entry => $"{entry.Key}={entry.Value}"))}]";

    private bool Had(FieldNpc boss, int effect) => had.Contains((boss.ObjectId, effect));

    private bool Cleared(int mission) => missions[mission].Score > 0;

    [TearDown]
    public void Print() {
        TestContext.Out.WriteLine(Log());
    }
}
