using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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

// The skills of a server pack against the game's own data: what it changes must be in the imported row, and nothing beside
// it may be another than before. Needs MS2_DATA_FOLDER, MS2_PLAYED_CLIENT_XML, LOCALE and MS2_FEATURE_ENV as the ingest
// takes them; ignored without them.
[NonParallelizable]
public class PackSkillsDataTests {
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true };
    private static readonly string[] Moves = ["movedistance", "keyMove", "moveHeight", "moveMid", "movetype", "moveangle", "movevangle", "moveEaseType",
        "loopCount", "sequenceName", "sequenceSpeed", "autoTargetUseMove", "autoTargetingMaxDistance"];

    private string root = null!, playedPath = null!, locale = null!, env = null!, scratch = null!;
    private Dictionary<string, int> features = null!;

    [SetUp]
    public void SetUp() {
        string? folder = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER"), played = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(folder) || !System.IO.File.Exists(Path.Combine(folder, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out locale, out string error), Is.True, error);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out env), Is.True);
        (root, playedPath) = (Path.Combine(folder!, "Xml.m2d"), played ?? string.Empty);
        scratch = Directory.CreateTempSubdirectory("ms2-pack-skills-test-").FullName;
        features = FeatureLocaleFilter.Features;
    }

    [TearDown]
    public void TearDown() {
        if (scratch != null) {
            FeatureLocaleFilter.Features = features;
            Directory.Delete(scratch, true);
        }
    }

    private sealed record Change(int Id, string Path, string From, string To);

    [Test]
    public void TheGamesOwnSkills_PassTheirOwnRules() {
        foreach ((string path, string folder, string[] skillPath) in new[] { (root, "skill/", Array.Empty<string>()), (playedPath, "skilldata/", ["skill"]) }) {
            if (!System.IO.File.Exists(path)) {
                continue;
            }
            using var reader = new M2dReader(path);
            XmlElement[] files = reader.Files.Where(file => file.Name.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                .Select(file => reader.GetXmlDocument(file).DocumentElement!).ToArray();
            var rules = new PackSkillRules();
            foreach (XmlElement file in files) {
                rules.Learn(file);
            }
            XmlElement[] skills = skillPath.Length == 0 ? files : files.SelectMany(file => file.ChildNodes.OfType<XmlElement>()).ToArray();
            Assert.That(skills, Has.Length.GreaterThan(1000), path);
            Assert.That(skills.SelectMany(skill => rules.Problems(skill, skillPath, skill).Select(problem => $"{skill.GetAttribute("id")}: {problem}")), Is.Empty, path);
        }
    }

    [Test]
    public void AChangedAndANewSkillOfTheDataFolder_AreTheOnlyOtherRows() {
        using var reader = new M2dReader(root);
        Filter.Load(reader, locale, env);
        FeatureLevels.Apply();
        Dictionary<int, StoredSkillMetadata> rows = MappedRows.Get("en", root, null, language => new SkillMapper(reader, language)).ToDictionary(row => row.Id);

        // The first skill with damage that moves nobody, changed under its own id and written as a new skill.
        (string name, XmlDocument document, int id) = reader.Files.Where(file => file.Name.StartsWith("skill/", StringComparison.OrdinalIgnoreCase))
            .Select(file => (file.Name, Document: reader.GetXmlDocument(file), Id: int.TryParse(Path.GetFileNameWithoutExtension(file.Name), out int id) ? id : 0))
            .First(file => rows.TryGetValue(file.Id, out StoredSkillMetadata? row) && row.Levels.Values.All(level => level.Motions.Length > 0
                && level.Motions.All(motion => motion.MotionProperty.MoveDistance == 0) && level.Motions.Any(motion => motion.Attacks.Any(attack => attack.Damage.Rate > 0)))
                && !Learned(new PackSkillRules(), file.Document).Problems(file.Document.DocumentElement!, [], null).Any());
        const int added = 99990001;
        Assert.That(rows.ContainsKey(added), Is.False);
        string copy = Path.Combine(scratch, "new.xml"), changedFile = Path.Combine(scratch, "changed.xml"), pack = Path.Combine(scratch, "Xml.m2d");
        document.Save(copy);
        foreach (XmlAttribute rate in document.SelectNodes("//damageProperty/@rate")!) {
            rate.Value = "1.2345";
        }
        document.Save(changedFile);
        PlayedClientOverlay.Merge(root, new Dictionary<string, string> { [name] = changedFile, [$"skill/999/{added}.xml"] = copy }, pack);

        var messages = new List<string>();
        PackSkills? found = PackSkills.Read(pack, null, [], locale, env, option => option == PackSkills.DataOption ? Path.GetDirectoryName(root) : null, messages);
        Assert.That(messages, Is.Empty);
        Assert.That(found!.ToString(), Does.Contain("2 in the data folder (1 new)"));
        using var packed = new M2dReader(pack);
        var mapper = new SkillMapper(packed, "en", null, found);
        mapper.Process();
        Dictionary<int, StoredSkillMetadata> with = mapper.Results.ToDictionary(row => row.Id);

        Assert.That(with.Keys.Except(rows.Keys), Is.EqualTo(new[] { added }));
        Assert.That(rows.Keys.Except(with.Keys), Is.Empty);
        Assert.That(rows.Keys.Where(one => JsonSerializer.Serialize(rows[one], Options) != JsonSerializer.Serialize(with[one], Options)), Is.EqualTo(new[] { id }));
        Dictionary<string, string> was = Leaves(rows[id]), got = Leaves(with[id]);
        string[] changed = was.Keys.Union(got.Keys).Where(leaf => was.GetValueOrDefault(leaf) != got.GetValueOrDefault(leaf)).ToArray();
        Assert.That(changed, Is.Not.Empty.And.All.EndsWith(".Damage.Rate"));
        Assert.That(changed.Select(leaf => got[leaf]), Is.All.EqualTo("1.2345"));
        Assert.That(JsonSerializer.Serialize(with[added].Levels, Options), Is.EqualTo(JsonSerializer.Serialize(rows[id].Levels, Options)));
    }

    private static PackSkillRules Learned(PackSkillRules rules, XmlDocument document) {
        rules.Learn(document.DocumentElement!);
        return rules;
    }

    [Test]
    public void EveryValueOfThePlayedClient_ReachesItsRow_AndNothingElseChanges() {
        if (!System.IO.File.Exists(playedPath)) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set");
        }
        using var reader = new M2dReader(root);
        using var played = new M2dReader(playedPath);
        Filter.Load(reader, locale, env);
        FeatureLevels.Apply();
        FeatureLocaleFilter.Features = FeatureLevels.PlayedEnabled(played, locale, env, out int _) ?? FeatureLocaleFilter.Features;

        PackFileEntry[] files = played.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name)).ToArray();
        List<XmlDocument> before = files.Select(file => played.GetXmlDocument(file)).ToList(), after = files.Select(file => played.GetXmlDocument(file)).ToList();
        var stock = Select(before);
        var changed = Select(after);
        Dictionary<(int, short), PlayedClientActionAdditionals.LevelUses> stockEffects = Effects(before);
        Dictionary<int, StoredSkillMetadata> rows = MappedRows.Get("en", root, playedPath, language => new SkillMapper(reader, language, played)).ToDictionary(row => row.Id);

        // The values the game has at each place, and the skills that have one there.
        var values = new Dictionary<string, HashSet<string>>();
        var places = new Dictionary<string, List<int>>();
        foreach ((int id, (XmlElement skill, List<(short, XmlElement)> levels)) in changed.Where(skill => rows.ContainsKey(skill.Key)).OrderBy(skill => skill.Key)) {
            foreach ((string path, XmlAttribute attribute) in Attributes(skill, levels)) {
                if (values.TryAdd(path, [])) {
                    places.Add(path, []);
                }
                values[path].Add(attribute.Value);
                if (places[path].LastOrDefault() != id) {
                    places[path].Add(id);
                }
            }
        }

        var rules = new PackSkillRules();
        before.ForEach(document => rules.Learn(document.DocumentElement!));
        var changes = new Dictionary<int, Change>();
        int refused = 0;
        foreach ((string path, List<int> ids) in places.OrderBy(place => place.Value.Count)) {
            int taken = 0;
            foreach (int id in ids.Where(id => !changes.ContainsKey(id))) {
                XmlAttribute attribute = Attributes(changed[id].Skill, changed[id].Levels).First(one => one.Path == path).Attribute;
                string old = attribute.Value, name = path[(path.LastIndexOf('@') + 1)..];
                string? other = values[path].FirstOrDefault(value => value != old && value.Length > 0 && value != "0");
                if (other == null || name is "id" && !path.Contains('/') || path == "level@value" || name is "feature" or "locale") {
                    continue;
                }
                attribute.Value = other;
                string[] problems = rules.Problems(changed[id].Skill, ["skill"], stock[id].Skill).ToArray();
                if (problems.Length > 0) {
                    attribute.Value = old;
                    if (taken == 0 && refused++ >= 0) {
                        Assert.That(problems[0].Contains("how a skill moves its caster") || problems[0].Contains("throws its target"), Is.True, $"{path}: {problems[0]}");
                        Assert.That(Moves.Contains(name) || name == "pushUpDistance" || path.Contains("glide"), Is.True, $"{path}: {problems[0]}");
                    }
                    break;
                }
                changes.Add(id, new Change(id, path, old, other));
                if (++taken == 3) {
                    break;
                }
            }
        }
        Assert.That(changes, Has.Count.GreaterThan(100));

        string pack = Path.Combine(scratch, "Xml.m2d");
        var overlay = new Dictionary<string, string>();
        for (int i = 0; i < files.Length; i++) {
            if (before[i].OuterXml != after[i].OuterXml) {
                after[i].Save(overlay[files[i].Name] = Path.Combine(scratch, $"{i}.xml"));
            }
        }
        PlayedClientOverlay.Merge(playedPath, overlay, pack);
        var messages = new List<string>();
        PackSkills? found = PackSkills.Read(root, pack, [], locale, env, name => name == PackSkills.PlayedOption ? playedPath : null, messages);
        Assert.That(messages, Is.Empty);
        Assert.That(found!.ToString(), Does.Contain($"{changes.Count} in the played client (0 new, 0 taken out)"));

        using var packed = new M2dReader(pack);
        Dictionary<int, StoredSkillMetadata> without = Map(reader, packed, null), with = Map(reader, packed, found);
        Assert.That(with.Keys, Is.EquivalentTo(rows.Keys));
        List<string> wrong = [], unread = [], readPlaces = [];
        int missed = 0, reached = 0;
        Dictionary<(int, short), PlayedClientActionAdditionals.LevelUses> changedEffects = Effects(after);
        // A skill keeps the effect level it has when the effects lack the one the played client names.
        HashSet<(int, short)> effectLevels = MappedRows.Get("en", root, playedPath, language => new AdditionalEffectMapper(reader, played)).Select(effect => (effect.Id, effect.Level)).ToHashSet();
        foreach ((int id, StoredSkillMetadata row) in with) {
            if (!changes.TryGetValue(id, out Change? change)) {
                if (JsonSerializer.Serialize(row, Options) != JsonSerializer.Serialize(rows[id], Options)) {
                    wrong.Add($"{id}: changed without a change");
                }
                continue;
            }
            // The sensor is the whole skill's, so it reaches the levels that only the data folder has too.
            bool Known(string leaf) => !leaf.Contains(".Sensor.") || stock[id].Levels.Any(level => leaf.StartsWith($".Levels.{level.Value}."));
            (string[] Gone, string[] Come) expected = Difference(Built(id, stock[id], stockEffects, effectLevels), Built(id, changed[id], changedEffects, effectLevels)), got = Difference(rows[id], row);
            if (expected.Come.Length == 0 && expected.Gone.Length == 0) {
                unread.Add(change.Path);
            } else {
                readPlaces.Add(change.Path);
                // A row may have the changed file's value already.
                string[] has = All(row), missing = expected.Come.Except(has).ToArray();
                reached += missing.Length == 0 ? 1 : 0;
                missed += expected.Come.Except(All(without[id])).Any() ? 1 : 0;
                wrong.AddRange(missing.Take(2).Select(leaf => $"{change}: not in the row: {leaf}"));
            }
            wrong.AddRange(got.Come.Except(expected.Come).Where(Known).Take(2).Select(leaf => $"{change}: beside it came {leaf}"));
            wrong.AddRange(got.Gone.Except(expected.Gone).Where(leaf => Known(leaf) && !expected.Gone.Concat(expected.Come).Any(other => Place(other) == Place(leaf))).Take(2)
                .Select(leaf => $"{change}: beside it went {leaf}"));
        }
        TestContext.Out.WriteLine($"{places.Count} places, {refused} refused, {changes.Count} changes, {reached} reached their row ({missed} not without the skills of the pack), " +
                                  $"{unread.Count} are not in the built rows. Places of which none is:\n{string.Join("\n", unread.Except(readPlaces).Order())}");
        Assert.That(wrong, Is.Empty, $"{wrong.Count} wrong:\n{string.Join("\n", wrong.Take(80))}");
    }

    private static Dictionary<int, StoredSkillMetadata> Map(M2dReader reader, M2dReader played, PackSkills? skills) {
        var mapper = new SkillMapper(reader, "en", played, skills);
        mapper.Process();
        return mapper.Results.ToDictionary(row => row.Id);
    }

    private static Dictionary<int, (XmlElement Skill, List<(short Value, XmlElement Level)> Levels)> Select(List<XmlDocument> files) =>
        PlayedClientSkills.SelectSkills(files, ClientListedRows.Available, (a, b) => PlayedNpcStats.SelectFeatureElement(a, b,
            feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale));

    private static Dictionary<(int, short), PlayedClientActionAdditionals.LevelUses> Effects(List<XmlDocument> files) =>
        PlayedClientActionAdditionals.Read(files, out int _, ClientListedRows.Available, (a, b) => PlayedNpcStats.SelectFeatureElement(a, b,
            feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale));

    private static StoredSkillMetadata Built(int id, (XmlElement Skill, List<(short Value, XmlElement Level)> Levels) skill,
                                             Dictionary<(int, short), PlayedClientActionAdditionals.LevelUses> effects, HashSet<(int, short)> effectLevels) => new(
        id, null, PlayedClientSkills.BuildProperty(skill.Skill, skill.Levels.Max(level => level.Value)), PlayedClientSkills.BuildState(id, skill.Skill),
        skill.Levels.ToDictionary(level => level.Value, level => {
            SkillMetadataLevel built = PackSkills.Build(skill.Skill, level.Level, level.Value);
            return effects.TryGetValue((id, level.Value), out PlayedClientActionAdditionals.LevelUses? uses)
                ? PlayedClientActionAdditionals.Merge(built, uses, (effect, effectLevel) => effectLevels.Contains((effect, effectLevel)), out int _, out int _, out int _) : built;
        }));

    // What the one row has and the other has not. An effect's place in its list does not count: the row's list has the
    // effects of both of the game's files.
    private static (string[] Gone, string[] Come) Difference(StoredSkillMetadata from, StoredSkillMetadata to) {
        string[] a = All(from), b = All(to);
        return (a.Except(b).ToArray(), b.Except(a).ToArray());
    }

    // The level of a skill that another one changes to is not in the played client's files, and nothing reads it.
    // CooldownShownInUi counts on the skill alone (ConfigManager), an effect's only tells which file its row is from.
    private static string[] All(StoredSkillMetadata row) => Leaves(row)
        .Where(leaf => !leaf.Key.EndsWith(".Condition.Condition.CooldownShownInUi") && !Regex.IsMatch(leaf.Key, @"\.Change\.Skills\[\d+\]\.Level$"))
        .Select(leaf => $"{Regex.Replace(leaf.Key, @"(?<!\.Change)(\.Skills(OnDamage)?)\[\d+\]", "$1[]")} = {leaf.Value}")
        .GroupBy(leaf => leaf).SelectMany(leaf => leaf.Select((text, i) => $"{text} #{i}")).ToArray();

    private static string Place(string leaf) => leaf[..leaf.IndexOf(" = ", StringComparison.Ordinal)];

    // Of the whole skill and of its first level that counts.
    private static IEnumerable<(string Path, XmlAttribute Attribute)> Attributes(XmlElement skill, List<(short Value, XmlElement Level)> levels) {
        IEnumerable<(string, XmlAttribute)> own = skill.ChildNodes.OfType<XmlElement>().Where(child => child.Name != "level").SelectMany(child => Of(child, child.Name));
        return levels.Count == 0 ? own : own.Concat(Of(levels[0].Level, "level"));
    }

    private static IEnumerable<(string Path, XmlAttribute Attribute)> Of(XmlElement element, string path) => element.Attributes.OfType<XmlAttribute>()
        .Select(attribute => ($"{path}@{attribute.Name}", attribute))
        .Concat(element.ChildNodes.OfType<XmlElement>().SelectMany(child => Of(child, $"{path}/{child.Name}")));

    private static Dictionary<string, string> Leaves(StoredSkillMetadata row) {
        var leaves = new Dictionary<string, string>();
        Add(JsonSerializer.SerializeToNode(row, Options), string.Empty);
        return leaves;

        void Add(JsonNode? node, string path) {
            if (node is JsonObject values) {
                foreach ((string name, JsonNode? value) in values) {
                    Add(value, $"{path}.{name}");
                }
            } else if (node is JsonArray list) {
                for (int i = 0; i < list.Count; i++) {
                    Add(list[i], $"{path}[{i}]");
                }
            } else if (node != null) {
                leaves[path] = node.ToJsonString();
            }
        }
    }
}
