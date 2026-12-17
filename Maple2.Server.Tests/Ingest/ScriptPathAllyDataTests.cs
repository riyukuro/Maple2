using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using M2dXmlGenerator;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Ingest;

// The whole list of friendly npcs a trigger walks along a path (move_npc) in the data pack (MS2_DATA_FOLDER, KR or NA):
// they fight the monsters in sight on the way and walk on along the path after the fight (NpcTargetRules
// .ResumesScriptPath), as Lennon (21900093) does in the GMS2 retail run of Root of Darkness (52000076). A path that loops
// never ends, so a rule that held the npc to its path kept the walkers sent on a looping path from every fight for the
// whole run: of more than one waypoint, in both packs Lennon on 02000349 and 52000076 (spawn point 2002,
// MS2PatrolData2002_AB) and 24002205 on 02000355 (spawn point 2097, MS2PatrolData2097_A); of one waypoint, 39 rows (12
// npcs on 7 maps) in both packs, among them Lennon's 2002_C and 2003_A-2006_A. Every test here calls Assert.Ignore without
// the data pack.
public class ScriptPathAllyDataTests {
    private record Walker(string Map, int SpawnId, string Patrol, NpcMetadata Npc, MapXBlockCensus.Patrol Path, List<NpcMetadata> Monsters);

    private static List<Walker>? walkers;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        IReadOnlyDictionary<string, MapXBlockCensus.Map>? maps = MapXBlockCensus.Maps();
        if (maps == null) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Resource/Exported.m2d");
        }
        if (walkers != null) {
            return;
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
        string? playedFile = played == null ? null : playedPath;
        IReadOnlyList<TriggerMetadata> scripts;
        Dictionary<int, NpcMetadata> npcs;
        // The npc rows under the pack's feature filter, as NpcSkillHitDataTests maps them.
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (played != null && FeatureLevels.PlayedEnabled(played, locale, env, out int _) is { } enabled) {
                FeatureLocaleFilter.Features = enabled;
            }
            scripts = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), playedFile, _ => new TriggerMapper(reader, played));
            npcs = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), playedFile,
                language => new NpcMapper(reader, language, played)).ToDictionary(npc => npc.Id);
        } finally {
            FeatureLocaleFilter.Features = features;
        }

        var found = new List<Walker>();
        var action = new Regex("<action name=\"move_npc\" ([^>]*)>");
        var attribute = new Regex("(\\w+)=\"([^\"]*)\"");
        foreach (TriggerMetadata script in scripts) {
            if (!maps!.TryGetValue(script.MapXBlock.ToLower(), out MapXBlockCensus.Map? map)) {
                continue;
            }
            List<NpcMetadata> monsters = map.SpawnNpcs.Values.SelectMany(ids => ids)
                .Select(id => npcs.GetValueOrDefault(id)).OfType<NpcMetadata>().Where(npc => npc.Basic.Friendly == 0).ToList();
            foreach (Match match in action.Matches(script.Xml)) {
                Dictionary<string, string> args = attribute.Matches(match.Groups[1].Value).ToDictionary(arg => arg.Groups[1].Value, arg => arg.Groups[2].Value);
                if (!int.TryParse(args.GetValueOrDefault("spawn_id"), out int spawnId)
                    || !map.Patrols.TryGetValue(args.GetValueOrDefault("patrol_name") ?? "", out MapXBlockCensus.Patrol? path)
                    || !map.SpawnNpcs.TryGetValue(spawnId, out List<int>? ids)) {
                    continue;
                }
                foreach (NpcMetadata npc in ids.Select(id => npcs.GetValueOrDefault(id)).OfType<NpcMetadata>().Where(npc => npc.Basic.Friendly == 1)) {
                    found.Add(new Walker(script.MapXBlock.ToLower(), spawnId, args["patrol_name"], npc, path, monsters));
                }
            }
        }
        walkers = found;
    }

    // Every battle npc a script walks along a path fights on the way and keeps its path for after the fight.
    [Test]
    public void EveryScriptWalker_FightsOnThePathAndResumesIt() {
        Assert.That(walkers!.Count, Is.GreaterThan(300), "KR: 446 walker rows (78 npcs on 46 maps), NA: 444 (76 npcs on 45 maps)");
        Assert.That(walkers!.Where(walker => !NpcTargetRules.ResumesScriptPath(walker.Npc.Basic.Friendly, true))
            .Select(walker => $"{walker.Map} {walker.SpawnId} {walker.Npc.Id}"), Is.Empty);
    }

    // The walkers on a looping path of more than one waypoint: the path never ends, so any fight of theirs is on the path.
    // Lennon has monsters of his maps to fight; 24002205 has none.
    [Test]
    public void LoopingPathWalkers_AreTheKnownThreeAndLennonHasMonstersToFight() {
        List<Walker> looping = walkers!.Where(walker => walker.Path.IsLoop && walker.Path.WayPoints > 1).ToList();
        Assert.That(looping.Select(walker => $"{walker.Map} {walker.SpawnId} {walker.Patrol} {walker.Npc.Id}").Distinct().Order(), Is.EqualTo(new[] {
            "02000349_bf 2002 MS2PatrolData2002_AB 21900093",
            "02000355_bf 2097 MS2PatrolData2097_A 24002205",
            "52000076_qd 2002 MS2PatrolData2002_AB 21900093",
        }));
        // Of them Lennon fights the monsters of his maps and they fight him (attack and defense groups,
        // NpcTargetRules.FightsNpc); 24002205 carries the monsters' own groups (1/2), so no monster of 02000355 is its foe.
        Assert.That(looping.Where(walker => walker.Monsters.Any(monster =>
                NpcTargetRules.FightsNpc(1, walker.Npc.Basic.AttackGroup, 0, monster.Basic.DefenseGroup)
                && NpcTargetRules.FightsNpc(0, monster.Basic.AttackGroup, 1, walker.Npc.Basic.DefenseGroup)))
            .Select(walker => $"{walker.Map} {walker.Npc.Id}").Distinct().Order(), Is.EqualTo(new[] {
            "02000349_bf 21900093",
            "52000076_qd 21900093",
        }));
    }
}
