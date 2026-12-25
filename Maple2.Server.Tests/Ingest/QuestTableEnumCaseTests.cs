using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.Model.Metadata;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser.Xml.Quest;
using ConditionType = Maple2.Model.Enum.ConditionType;

namespace Maple2.Server.Tests.Ingest;

// The client reads the quest table's names without regard to case (the table spells "Interact_object", "Cinematic"
// and "Fri" next to "interact_object", "cinematic" and "fri"), so a name that differs from the enum only in case must
// give the same value as the lower case spelling, never the unknown one.
public class QuestTableEnumCaseTests {
    private static List<QuestDataNew> Read(string xml) => QuestMapper.ReadQuestTable(xml, _ => true);

    // Whether a written value is a member name of the enum (any case). Enum.TryParse also takes a number, which the
    // client's readers do not: the remote type reader (FUN_1407513c0, commonfiles/questdata.cpp:2772) knows only
    // "cinematic", "popup" and "system" and gives 0, no remote, for anything else.
    private static bool IsName<T>(string value, out T member) where T : struct, Enum {
        member = default;
        return Enum.GetNames<T>().Any(name => string.Equals(name, value, StringComparison.OrdinalIgnoreCase)) &&
            Enum.TryParse(value, true, out member);
    }

    // The condition type a table row with only this condition spelling is read as.
    private static ConditionType ParsedCondition(string spelling) {
        string xml = $"""<ms2><quest id="1"><basic /><condition type="{System.Security.SecurityElement.Escape(spelling)}" code="1" value="1" /></quest></ms2>""";
        return (ConditionType) Read(xml).Single().condition.Single().type;
    }

    // Quest 10003452 of the table (the main quest after 10003451) has its only condition spelled with a capital I.
    [Test]
    public void ConditionType_CapitalInteractObjectIsInteractObject() {
        const string xml = """
            <ms2>
              <quest id="10003452" feature="EpicApocalypse03">
                <basic chapterID="5035" standardLevel="76" disableGiveup="1" useNavi="1" />
                <start npc="11004817" />
                <complete npc="11003883" />
                <progressMap progressMap="02000487" />
                <condition type="Interact_object" code="10001457" value="1" />
              </quest>
            </ms2>
            """;

        QuestDataNew row = Read(xml).Single();

        Assert.That(row.condition, Has.Count.EqualTo(1));
        Assert.Multiple(() => {
            Assert.That((ConditionType) row.condition[0].type, Is.EqualTo(ConditionType.interact_object));
            Assert.That(row.condition[0].code, Is.EqualTo(new[] { "10001457" }));
            Assert.That(row.condition[0].value, Is.EqualTo(1));
        });
    }

    // Every condition of the played client's quest table (MS2_PLAYED_CLIENT_XML, the restored KR client's Xml.m2d):
    // the parsed type is the enum member the written name gives when case is ignored, and none is unknown; the same for
    // the remote accept and complete types ("Cinematic" in 75 rows).
    [Test]
    public void ConditionType_EveryTableConditionIsTheEnumMemberOfItsName() {
        string? path = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to the played client's Xml.m2d");
        }
        using var played = new M2dReader(path!);
        PackFileEntry? table = played.Files.FirstOrDefault(file =>
            string.Equals(file.Name, PlayedClientQuests.QuestTable, StringComparison.OrdinalIgnoreCase));
        Assert.That(table, Is.Not.Null, "the played client has no quest table");
        string xml = played.GetString(table!);
        List<QuestDataNew> rows = Read(xml);
        var document = new XmlDocument();
        document.LoadXml(Maple2.File.Parser.Tools.Sanitizer.SanitizeQuest(xml));
        XmlNodeList nodes = document.DocumentElement!.SelectNodes("quest")!;
        Assert.That(nodes, Has.Count.EqualTo(rows.Count));

        var unknown = new List<string>();
        var differs = new List<string>();
        var numericDiffers = new List<string>();
        var spellings = new Dictionary<string, int>();
        int conditions = 0, remotes = 0, numericRemotes = 0;
        for (int i = 0; i < rows.Count; i++) {
            foreach ((string element, Func<QuestDataNew, int> parsedRemote) in new (string, Func<QuestDataNew, int>)[] {
                ("remoteAccept", row => (int) row.remoteAccept.useRemote), ("remoteComplete", row => (int) row.remoteComplete.useRemote),
            }) {
                string name = (nodes[i]!.SelectSingleNode(element) as XmlElement)?.GetAttribute("useRemote") ?? string.Empty;
                if (name.Length == 0) {
                    continue;
                }
                remotes++;
                if (IsName(name, out Maple2.Model.Enum.QuestRemoteType expectedRemote)) {
                    if (parsedRemote(rows[i]) != (int) expectedRemote) {
                        differs.Add($"{rows[i].id}:{element}={name}");
                    }
                    continue;
                }
                // Not a name ("1" in many rows): the client reads no remote, the parser the number. Both complete the
                // quest the same way only on a remoteComplete of a quest with no complete npc and no required field
                // or dungeon clear (QuestRules.CanCompleteAt); anywhere else the server would differ from the client.
                numericRemotes++;
                var remote = (XmlElement) nodes[i]!.SelectSingleNode(element)!;
                if (element != "remoteComplete" || nodes[i]!.SelectSingleNode("complete") != null ||
                    remote.GetAttribute("requireField") is not ("" or "0") || remote.GetAttribute("requireDungeonClear") is not ("" or "0")) {
                    numericDiffers.Add($"{rows[i].id}:{element}={name}");
                }
            }
            XmlElement[] written = nodes[i]!.SelectNodes("condition")!.OfType<XmlElement>().ToArray();
            Assert.That(rows[i].condition, Has.Count.EqualTo(written.Length), $"quest {rows[i].id}: conditions read");
            for (int c = 0; c < written.Length; c++) {
                conditions++;
                string name = written[c].GetAttribute("type");
                spellings[name] = spellings.GetValueOrDefault(name) + 1;
                var parsed = (ConditionType) rows[i].condition[c].type;
                if (!IsName(name, out ConditionType expected)) {
                    unknown.Add($"{rows[i].id}:{name}");
                } else if (parsed != expected) {
                    differs.Add($"{rows[i].id}:{name}={parsed}");
                }
            }
        }
        TestContext.Progress.WriteLine($"quest table rows {rows.Count}, conditions {conditions}, remote types {remotes} ({numericRemotes} not a name), spellings {spellings.Count}, " +
            $"not a case-insensitive enum name {unknown.Count}, parsed differently {differs.Count}");
        Assert.Multiple(() => {
            Assert.That(conditions, Is.GreaterThan(0));
            Assert.That(remotes, Is.GreaterThan(0));
            Assert.That(unknown, Is.Empty, $"names that are no ConditionType: {string.Join(", ", unknown.Take(20))}");
            Assert.That(differs, Is.Empty, $"types parsed as another member (conditions, remote types): {string.Join(", ", differs.Take(20))}");
            Assert.That(numericDiffers, Is.Empty, $"remote types that are no name where the server's reading changes the quest: {string.Join(", ", numericDiffers.Take(20))}");
        });
    }

    // Every condition type spelling of the data pack's quest files (MS2_DATA_FOLDER, every environment of every file):
    // the conditions of every quest the pack has are read from these files (a played table lays only its npcs and
    // requires over them), and all quests are without a played client. The parse
    // is the same for a file and a table row (one condition class, its type read by name without regard to case), so
    // each spelling is read once through a table row. Runs on the KR and the NA pack alike.
    [Test]
    public void ConditionType_EveryPackQuestFileConditionIsTheEnumMemberOfItsName() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        var spellings = new Dictionary<string, int>();
        var remoteSpellings = new Dictionary<string, int>();
        int files = 0;
        foreach (PackFileEntry file in reader.Files.Where(file => file.Name.StartsWith("quest/", StringComparison.OrdinalIgnoreCase))) {
            if (reader.GetXmlDocument(file).DocumentElement is not { } element) {
                continue;
            }
            files++;
            foreach (XmlElement condition in element.SelectNodes(".//condition")!.OfType<XmlElement>()) {
                string name = condition.GetAttribute("type");
                spellings[name] = spellings.GetValueOrDefault(name) + 1;
            }
            foreach (XmlElement remote in element.SelectNodes(".//remoteAccept|.//remoteComplete")!.OfType<XmlElement>()) {
                string name = remote.GetAttribute("useRemote");
                remoteSpellings[name] = remoteSpellings.GetValueOrDefault(name) + 1;
            }
        }
        var unknown = new List<string>();
        var differs = new List<string>();
        foreach (string name in spellings.Keys) {
            if (!IsName(name, out ConditionType expected)) {
                unknown.Add($"{name} ({spellings[name]})");
            } else if (ParsedCondition(name) is var parsed && parsed != expected) {
                differs.Add($"{name}={parsed}");
            }
        }
        int namedRemotes = remoteSpellings.Where(pair => IsName<Maple2.Model.Enum.QuestRemoteType>(pair.Key, out _)).Sum(pair => pair.Value);
        TestContext.Progress.WriteLine($"quest files {files}, conditions {spellings.Values.Sum()}, spellings {spellings.Count}, " +
            $"not a case-insensitive enum name {unknown.Count}, parsed differently {differs.Count}; remote types {remoteSpellings.Values.Sum()}, " +
            $"of them names {namedRemotes} ({string.Join(", ", remoteSpellings.Select(pair => $"{pair.Key} {pair.Value}"))})");
        Assert.Multiple(() => {
            Assert.That(files, Is.GreaterThan(0));
            Assert.That(spellings, Is.Not.Empty);
            Assert.That(unknown, Is.Empty, $"names that are no ConditionType: {string.Join(", ", unknown.Take(20))}");
            Assert.That(differs, Is.Empty, $"names parsed as another member: {string.Join(", ", differs.Take(20))}");
        });
    }

    // A quest file with remoteAccept useRemote="1" has no remote accept in the client (IsName above). The parser gives
    // it the first member, cinematic, and the server then started the quest without its start npc. The mapped quests of
    // the whole pack against the files' own text, on the KR and the NA pack alike.
    [Test]
    public void ARemoteAcceptWithoutANameIsNone() {
        string xml = Path.Combine(Environment.GetEnvironmentVariable("MS2_DATA_FOLDER") ?? "", "Xml.m2d");
        if (!System.IO.File.Exists(xml)) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string error), Is.True, error);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        using var reader = new M2dReader(xml);
        Maple2.File.Parser.Tools.Filter.Load(reader, locale, env);
        FeatureLevels.Apply();
        var mapper = new QuestMapper(reader, locale == "KR" ? "kr" : "en");
        mapper.Process();
        Dictionary<string, PackFileEntry> files = reader.Files
            .Where(file => file.Name.StartsWith("quest/", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(file => Path.GetFileNameWithoutExtension(file.Name));

        int named = 0, unnamed = 0;
        var wrong = new List<string>();
        foreach (QuestMetadata quest in mapper.Results) {
            if (!files.TryGetValue($"{quest.Id:D8}", out PackFileEntry? file)) {
                continue;
            }
            string[] spellings = reader.GetXmlDocument(file).SelectNodes("//remoteAccept")!.OfType<XmlElement>()
                .Select(accept => accept.GetAttribute("useRemote")).Where(name => name != "").ToArray();
            if (spellings.Any(name => IsName<Maple2.Model.Enum.QuestRemoteType>(name, out _))) {
                named++;
            } else if (spellings.Length > 0) {
                unnamed++;
                if (quest.RemoteAccept.Type != Maple2.Model.Enum.QuestRemoteType.None) {
                    wrong.Add($"{quest.Id} (start npc {quest.Basic.StartNpc})");
                }
            }
        }
        TestContext.Progress.WriteLine($"remote accepts: {named} named, {unnamed} not named");
        Assert.That(mapper.Results, Is.Not.Empty);
        Assert.That(wrong, Is.Empty, $"{wrong.Count}: {string.Join(", ", wrong.Take(12))}");
    }
}
