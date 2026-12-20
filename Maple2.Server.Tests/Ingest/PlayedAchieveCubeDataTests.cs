using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Ingest.Helpers;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.Server.Tests.Ingest;

// The played client's trophies and function cubes against the ingested metadata, on the played data
// (MS2_DATA_FOLDER + MS2_PLAYED_CLIENT_XML; ignored without them).
[NonParallelizable]
public class PlayedAchieveCubeDataTests {
    // Every played trophy is ingested as the played client's achieve XML has it, read here straight from the attribute
    // text of the rows the client picks (ClientTableFiles.RowPick): condition type, goal, code, target and party counts,
    // reward type, code, value, rank and tree, and the account flag. A trophy only the pack has is not ingested. (The
    // parser's XML reader cannot be the second reader: it has no item_collect_script_function, the client's condition 11
    // that KR trophy 22200019 counts, and fails on that file.)
    [Test]
    public void EveryPlayedTrophy_IsIngestedAsTheClientReadsIt() {
        using PlayedClientData data = PlayedClientData.Open();
        var mapper = new AchievementMapper(data.Xml, data.Played);
        mapper.Process();
        Dictionary<int, AchievementMetadata> ingested = mapper.Results.ToDictionary(trophy => trophy.Id);
        ClientTables.RowPick pick = ClientTableFiles.RowPick();

        var wrong = new List<string>();
        var played = new HashSet<int>();
        int grades = 0;
        foreach (PackFileEntry file in data.Played.Files.Where(file => file.Name.StartsWith("achieve/") && file.Name.EndsWith(".xml"))) {
            XElement? root = ClientTables.RowPick.Ms2Root(data.Played.GetString(file));
            if (root == null) continue;
            foreach (XElement row in pick.Collect(root, "achieves", "id")) {
                int id = int.Parse((string) row.Attribute("id")!);
                if (id < 10000000) continue;
                played.Add(id);
                if (!ingested.TryGetValue(id, out AchievementMetadata? trophy)) {
                    wrong.Add($"{id}: not ingested");
                    continue;
                }
                bool account = Text(row, "account") is "1" or "true" or "True" or "TRUE";
                if (trophy.AccountWide != account) wrong.Add($"{id}: account {trophy.AccountWide}");
                // the last row of a grade is the one the client keeps (SetAt)
                foreach (XElement grade in row.Elements("grade").GroupBy(grade => Text(grade, "value")).Select(group => group.Last())) {
                    grades++;
                    int value = int.Parse(Text(grade, "value"));
                    if (!trophy.Grades.TryGetValue(value, out AchievementMetadataGrade? got)) {
                        wrong.Add($"{id}/{value}: no grade");
                        continue;
                    }
                    XElement? condition = grade.Element("condition");
                    string expected = condition == null ? "unknown 1 null null 0 0"
                        : $"{Text(condition, "type")} {Goal(Text(condition, "value"))} {Codes(Text(condition, "code"))} {Codes(Text(condition, "target"))} "
                          + $"{Number(Text(condition, "partyCount"), 0)} {Number(Text(condition, "guildPartyCount"), 0)}";
                    string have = $"{got.Condition.Type} {got.Condition.Value} {Json(got.Condition.Codes)} {Json(got.Condition.Target)} {got.Condition.PartyCount} {got.Condition.GuildPartyCount}";
                    if (have != expected) wrong.Add($"{id}/{value}: condition {have} != {expected}");
                    XElement? reward = grade.Element("reward");
                    string rewardType = reward == null ? "" : Text(reward, "type").ToLowerInvariant();
                    string expectedReward = rewardType is "" or "none" ? "none"
                        : $"{rewardType} {Number(Text(reward!, "code"), 0)} {Number(Text(reward!, "value"), 0)} {Number(Text(reward!, "rank"), 1)} {Number(Text(reward!, "subJobLevel"), 0)}";
                    string haveReward = got.Reward == null ? "none" : $"{got.Reward.Type} {got.Reward.Code} {got.Reward.Value} {got.Reward.Rank} {got.Reward.SubJobLevel}";
                    if (haveReward != expectedReward) wrong.Add($"{id}/{value}: reward {haveReward} != {expectedReward}");
                }
            }
        }
        List<int> packOnly = ingested.Keys.Where(id => !played.Contains(id)).Order().ToList();
        TestContext.Out.WriteLine($"played trophies {played.Count} ({grades} grades), ingested {ingested.Count}");
        Assert.Multiple(() => {
            Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(60)));
            Assert.That(packOnly, Is.Empty, "pack-only trophies ingested");
            AchievementMetadataGrade guardian = ingested[22200019].Grades[1];
            Assert.That((guardian.Condition.Type, guardian.Condition.Codes?.Integers?.Single()), Is.EqualTo((ConditionType.item_collect_script_function, 30000181)));
        });
    }

    private static string Text(XElement row, string name) => (string?) row.Attribute(name) ?? "";

    private static long Number(string text, long fallback) => long.TryParse(text.Trim(), out long value) ? value : fallback;

    private static long Goal(string text) => Number(text, 1) is 0 ? 1 : Number(text, 1);

    // The client ignores an empty code or "0" (conditionutil.cpp:336-339).
    private static string Codes(string text) =>
        text is "" or "0" ? "null" : Json(text.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(item => item.Trim()).ToArray().ConvertCodes());

    // Every played function cube is ingested with the played client's firstAdditionalEffect (objectdata.cpp:286-294),
    // read here straight from its object XML, unless no pack has data for the client's effect id: then the pack's
    // effect stays (KR Live: the 18 trophy switches, 50770003 names 79070003 and keeps the pack's 90000243). The
    // lighting switches 50201169-50201174 are only in the played client.
    [Test]
    public void EveryPlayedCube_HasTheClientsFirstEffect() {
        using PlayedClientData data = PlayedClientData.Open();
        var mapper = new FunctionCubeMapper(data.Xml, data.Played);
        mapper.Process();
        Dictionary<int, FunctionCubeMetadata> ingested = mapper.Results.ToDictionary(cube => cube.Id);
        var effects = new HashSet<int>(FunctionCubeMapper.EffectIds(data.Xml.Files.Select(file => file.Name)));
        effects.UnionWith(FunctionCubeMapper.EffectIds(data.Played.Files.Select(file => file.Name)));
        Dictionary<string, PackFileEntry> packObjects = data.Xml.Files.Where(file => file.Name.StartsWith("object/")).ToDictionary(file => file.Name);

        var wrong = new List<string>();
        var kept = new List<int>();
        int checkedCubes = 0;
        foreach (PackFileEntry file in data.Played.Files.Where(file => file.Name.StartsWith("object/") && file.Name.EndsWith(".xml"))) {
            int id = int.Parse(file.Name["object/".Length..^4]);
            XElement? effect = FirstEffect(data.Played.GetString(file));
            if (effect == null) continue;
            if (!ingested.TryGetValue(id, out FunctionCubeMetadata? cube)) {
                wrong.Add($"{id}: not ingested");
                continue;
            }
            checkedCubes++;
            int effectId = (int?) effect.Attribute("firstAdditionalEffectID") ?? 0;
            if (effectId > 0 && !effects.Contains(effectId) && packObjects.TryGetValue(file.Name, out PackFileEntry? packFile)
                && FirstEffect(data.Xml.GetString(packFile)) is { } packEffect && effects.Contains((int?) packEffect.Attribute("firstAdditionalEffectID") ?? 0)) {
                kept.Add(id);
                effect = packEffect;
                effectId = (int?) effect.Attribute("firstAdditionalEffectID") ?? 0;
            }
            string expected = effectId == 0 ? "none" : $"{effectId} {(short?) effect.Attribute("firstAdditionalEffectLevel") ?? 0}";
            string got = cube.FirstEffect == null ? "none" : $"{cube.FirstEffect.Id} {cube.FirstEffect.Level}";
            if (got != expected) wrong.Add($"{id}: {got} != {expected}");
        }
        TestContext.Out.WriteLine($"cubes checked {checkedCubes}, ingested {ingested.Count}, pack effect kept {kept.Count}: {string.Join(",", kept)}");
        Assert.Multiple(() => {
            Assert.That(checkedCubes, Is.GreaterThan(400));
            Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(40)));
            Assert.That(kept, Has.Count.EqualTo(18));
            Assert.That(ingested[50770003].FirstEffect?.Id, Is.EqualTo(90000243));
            // Of the kept pack effects, only 50770010's 90000740 has no file in the played client (FORK.md names it).
            var playedEffects = new HashSet<int>(FunctionCubeMapper.EffectIds(data.Played.Files.Select(file => file.Name)));
            Assert.That(kept.Where(id => !playedEffects.Contains(ingested[id].FirstEffect!.Id)).Select(id => $"{id}:{ingested[id].FirstEffect!.Id}"),
                Is.EqualTo(new[] { "50770010:90000740" }));
            Assert.That(Enumerable.Range(50201169, 6).All(ingested.ContainsKey), Is.True);
        });

        static XElement? FirstEffect(string xml) => XDocument.Parse(xml).Root?.Element("FunctionCube")?.Element("firstAdditionalEffect");
    }

    private static string Json(object? value) => System.Text.Json.JsonSerializer.Serialize(value);
}
