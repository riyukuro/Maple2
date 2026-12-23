using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// Every NPC the played client has NPC data for (MS2_PLAYED_CLIENT_XML) is ingested with the fields the client reads
// from its own row (CNpcData::LoadXml, commonfiles/npcdata.cpp:1446), also when the data pack has the NPC with other
// values: level, propertyTags, kind, the skill ids, levels and probabilities, the additional effect codes and levels,
// the five drop box lists, the model kfm, the capsule, the dead extendRoomTime and the normal actions and movearea;
// and the AI file (with its summonNpcIDs) the row names when the server pack has it.
// A skill level or prob, or a movearea, the row does not name keeps the pack's (PlayedNpcFields), and so does the
// drop scatter. A skill level the server skill table (the skill ingest's own output) lacks is not taken: every skill
// level an NPC gets that the pack did not give it is one the server has.
// The expected values are read straight from the played xml, with the client's defaults for an attribute left out
// (CNpcData(), :647; Unk_NpcDrop(), :482; Unk_NpcDead(), :410). Needs MS2_DATA_FOLDER (with Xml.m2d and Server.m2d)
// and MS2_PLAYED_CLIENT_XML: the test calls Assert.Ignore without them, so CI runs none of it.
[NonParallelizable]
public class PlayedNpcFieldsDataTests {
    [Test]
    public void EveryPlayedNpc_HasTheClientsFields() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || !System.IO.File.Exists(Path.Combine(root, "Server.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d and Server.m2d");
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath)) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to the played client's Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var xml = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using var server = new M2dReader(Path.Combine(root!, "Server.m2d"));
            using var played = new M2dReader(playedPath!);
            // The filter the ingest sets (Program.cs): the pack's feature table, then the played client's.
            Filter.Load(xml, locale, env);
            FeatureLevels.Apply();
            Dictionary<string, int>? playedFeatures = FeatureLevels.PlayedEnabled(played, locale, env, out int level);
            Assert.That(playedFeatures != null && level > 0, Is.True, $"the played client has no {env} level for {locale}");
            FeatureLocaleFilter.Features = playedFeatures!;

            Func<XmlElement, bool> available = node =>
                FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
            // The environment the client keeps of each NPC; a later row of an id replaces an earlier one
            // (NpcDataTableCli::Load).
            var environments = new Dictionary<int, XmlElement>();
            foreach (PackFileEntry file in played.Files.Where(file => PlayedClientNpcs.IsNpcFile(file.Name))) {
                foreach (XmlElement npc in played.GetXmlDocument(file).DocumentElement?.SelectNodes("npc")?.OfType<XmlElement>() ?? []) {
                    if (!int.TryParse(npc.GetAttribute("id"), out int id) || id == 0) continue;
                    XmlElement? environment = PlayedNpcStats.SelectEnvironment(npc, available,
                        feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale);
                    if (environment != null) environments[id] = environment;
                }
            }

            var mapper = new NpcMapper(xml, "en", played, null, server);
            mapper.Process();
            // The pack's own NPCs (no played client), for the probs and movearea a row leaves out.
            var packMapper = new NpcMapper(xml, "en", null, null, server);
            packMapper.Process();
            Dictionary<int, NpcMetadata> packNpcs = packMapper.Results.ToDictionary(npc => npc.Id);
            // The levels the server skill table has: what the skill ingest stores, with the played client's levels.
            var skillMapper = new SkillMapper(xml, "en", played);
            skillMapper.Process();
            Dictionary<int, short[]> serverLevels = skillMapper.Results.ToDictionary(skill => skill.Id, skill => skill.Levels.Keys.Order().ToArray());
            bool OnServer(string id, string level) =>
                serverLevels.TryGetValue(int.Parse(id), out short[]? levels) && levels.Contains(short.Parse(level));
            int levelsNotOnServer = 0, skillsNotOnServer = 0;
            var wrong = new SortedDictionary<string, List<string>>();
            int checkedNpcs = 0, aiChecked = 0, aiNotChecked = 0;
            foreach (NpcMetadata npc in mapper.Results.OrderBy(npc => npc.Id)) {
                if (!environments.TryGetValue(npc.Id, out XmlElement? environment)) continue;
                checkedNpcs++;
                NpcMetadata? pack = packNpcs.GetValueOrDefault(npc.Id);
                string Attribute(XmlElement? element, string name) => element?.GetAttribute(name).Trim() ?? string.Empty;
                string[] List(XmlElement? element, string name) =>
                    Attribute(element, name).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                string Number(XmlElement? element, string name, string fallback) =>
                    Attribute(element, name) is { Length: > 0 } text ? float.Parse(text, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture) : fallback;
                string Floats(float value) => value.ToString(CultureInfo.InvariantCulture);

                Check("level", Number(environment, "level", "1"), npc.Basic.Level.ToString());
                Check("kind", Number(environment, "kind", "0"), npc.Basic.Kind.ToString());
                Check("property tags", string.Join(",", List(environment, "propertyTags")), string.Join(",", npc.Basic.PropertyTags ?? []));

                XmlElement? skill = environment["skill"];
                string[] skillIds = List(skill, "ids"), skillLevels = List(skill, "levels"), skillProbs = List(skill, "probs");
                // A skill level or prob the row does not list is the pack's of the same skill (the row's n-th entry of
                // a skill id the pack's n-th, else its last); with none, the client's default (level 1,
                // Unk_NpcSkill::GetSkill, npcdata.cpp:286; prob 0).
                NpcMetadataSkill.Entry? PackEntry(string id, int i) {
                    NpcMetadataSkill.Entry[] same = (pack?.Skill.Entries ?? []).Where(entry => entry.Id.ToString() == id).ToArray();
                    int n = skillIds.Take(i).Count(other => other == id);
                    return same.Length == 0 ? null : same[Math.Min(n, same.Length - 1)];
                }
                // A level the server lacks: the pack's when the server has it, else the highest server level below,
                // else the played one.
                string SkillLevel(string id, int i) {
                    NpcMetadataSkill.Entry? packEntry = PackEntry(id, i);
                    string level = i < skillLevels.Length ? skillLevels[i] : packEntry?.Level.ToString() ?? "1";
                    if ((packEntry == null || level != packEntry.Level.ToString()) && !OnServer(id, level)) {
                        if (packEntry != null && OnServer(id, packEntry.Level.ToString())) return packEntry.Level.ToString();
                        short[] below = serverLevels.GetValueOrDefault(int.Parse(id), []).Where(value => value < short.Parse(level)).ToArray();
                        if (below.Length > 0) return below.Max().ToString();
                    }
                    return level;
                }
                string Prob(string id, int i) => i < skillProbs.Length ? skillProbs[i] : PackEntry(id, i)?.Prob.ToString() ?? "0";
                Check("skills", string.Join(",", skillIds.Select((id, i) => $"{id}:{SkillLevel(id, i)}:{Prob(id, i)}")),
                    string.Join(",", npc.Skill.Entries.Select(entry => $"{entry.Id}:{entry.Level}:{entry.Prob}")));
                // Every skill level the NPC gets that the pack did not give it resolves on the server (a skill the server
                // has no level of at all is counted, not checked: no level would make that slot cast).
                foreach (NpcMetadataSkill.Entry entry in npc.Skill.Entries) {
                    if (pack?.Skill.Entries.Any(own => own.Id == entry.Id && own.Level == entry.Level) == true || OnServer(entry.Id.ToString(), entry.Level.ToString())) continue;
                    if (!serverLevels.TryGetValue(entry.Id, out short[]? serverHas)) {
                        skillsNotOnServer++;
                    } else if (serverHas.Any(value => value <= entry.Level)) {
                        Check("skill level the server lacks", "", $"{entry.Id} lv{entry.Level}");
                    } else {
                        levelsNotOnServer++;
                    }
                }

                XmlElement? effect = environment["additionalEffect"];
                string[] codes = List(effect, "codes"), levels = List(effect, "levels");
                Check("additional effects", string.Join(",", codes.Select((code, i) => $"{code}:{(i < levels.Length ? levels[i] : "?")}")),
                    string.Join(",", npc.Property.Buffs.Select(buff => $"{buff.Id}:{buff.Level}")));
                string[] rewards = List(effect, "rewardCodes"), rewardLevels = List(effect, "rewardLevels");
                Check("death buffs", string.Join(",", rewards.Select((code, i) => $"{code}:{(i < rewardLevels.Length ? rewardLevels[i] : "1")}")),
                    string.Join(",", (npc.Property.RewardBuffs ?? []).Select(buff => $"{buff.Id}:{buff.Level}")));

                XmlElement? drop = environment["dropiteminfo"];
                Check("global drop boxes", string.Join(",", List(drop, "globalDropBoxId")), string.Join(",", npc.DropInfo.GlobalDropBoxIds));
                Check("global dead drop boxes", string.Join(",", List(drop, "globalDeadDropBoxId")), string.Join(",", npc.DropInfo.DeadGlobalDropBoxIds));
                Check("individual drop boxes", string.Join(",", List(drop, "individualDropBoxId")), string.Join(",", npc.DropInfo.IndividualDropBoxIds));
                Check("global hit drop boxes", string.Join(",", List(drop, "globalHitDropBoxId")), string.Join(",", npc.DropInfo.GlobalHitDropBoxIds));
                Check("individual hit drop boxes", string.Join(",", List(drop, "individualHitDropBoxId")), string.Join(",", npc.DropInfo.IndividualHitDropBoxIds));
                // The drop scatter stays the pack's (the server reads it another way than the client).
                if (pack != null) {
                    Check("drop distance", $"{Floats(pack.DropInfo.DropDistanceBase)}/{pack.DropInfo.DropDistanceRandom}",
                        $"{Floats(npc.DropInfo.DropDistanceBase)}/{npc.DropInfo.DropDistanceRandom}");
                }

                Check("model", Attribute(environment["model"], "kfm"), npc.Model.Name);
                XmlElement? capsule = environment["capsule"];
                Check("capsule", $"{Number(capsule, "radius", "0")}/{Number(capsule, "height", "0")}",
                    $"{Floats(npc.Property.Capsule.Radius)}/{Floats(npc.Property.Capsule.Height)}");
                Check("extend room time", Number(environment["dead"], "extendRoomTime", "0"), npc.Dead.ExtendRoomTime.ToString());

                // No <normal> is Idle_A at prob 1 (npcdata.cpp:1685-1688); a missing movearea keeps the pack's.
                XmlElement? normal = environment["normal"];
                string actions = normal == null ? "Idle_A:1"
                    : string.Join(",", List(normal, "action").Zip(List(normal, "prob"), (action, prob) => $"{action}:{prob}"));
                Check("normal actions", $"{actions}/{Number(normal, "movearea", pack?.Action.MoveArea.ToString() ?? "200")}",
                    $"{string.Join(",", npc.Action.Actions.Select(action => $"{action.Name}:{action.Probability}"))}/{npc.Action.MoveArea}");

                // The AI file is the row's only when the server pack has it; else the pack's stays (not the client's).
                string aiPath = PlayedNpcFields.RawAiPath(environment);
                if (aiPath.Length > 0 && server.GetEntry($"AI/{aiPath}") != null) {
                    aiChecked++;
                    Check("ai path", aiPath, npc.AiPath);
                    Check("summon npc ids", string.Join(",", NpcMapper.ParseSummonNpcIds(environment.OuterXml) ?? []), string.Join(",", npc.Basic.SummonNpcIds ?? []));
                } else {
                    aiNotChecked++;
                }

                void Check(string field, string expected, string actual) {
                    if (expected != actual) {
                        (wrong.TryGetValue(field, out List<string>? rows) ? rows : wrong[field] = []).Add($"{npc.Id}: {actual}, the client reads {expected}");
                    }
                }
            }
            TestContext.Out.WriteLine($"{locale}: played npcs checked {checkedNpcs}, AI path checked {aiChecked} (not: {aiNotChecked}, the row names none or a file the server pack lacks)");
            TestContext.Out.WriteLine($"{locale}: skill entries taken that the server cannot resolve: {skillsNotOnServer} of a skill it has no level of, {levelsNotOnServer} below its lowest level");
            foreach ((string field, List<string> rows) in wrong) {
                TestContext.Out.WriteLine($"  {field}: {rows.Count} ({string.Join("; ", rows.Take(5))})");
            }
            Assert.That(checkedNpcs, Is.GreaterThan(1000));
            Assert.That(wrong.Keys, Is.Empty, "played npcs ingested with other fields than the client reads");
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }
}
