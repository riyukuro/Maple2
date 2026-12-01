using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using Maple2.File.Ingest.Mapper;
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
        var spellings = new Dictionary<string, int>();
        int conditions = 0, remotes = 0;
        for (int i = 0; i < rows.Count; i++) {
            foreach ((string element, Func<QuestDataNew, int> parsedRemote) in new (string, Func<QuestDataNew, int>)[] {
                ("remoteAccept", row => (int) row.remoteAccept.useRemote), ("remoteComplete", row => (int) row.remoteComplete.useRemote),
            }) {
                string name = (nodes[i]!.SelectSingleNode(element) as XmlElement)?.GetAttribute("useRemote") ?? string.Empty;
                if (name.Length == 0) {
                    continue;
                }
                remotes++;
                if (!Enum.TryParse(name, true, out Maple2.Model.Enum.QuestRemoteType expectedRemote) ||
                    parsedRemote(rows[i]) != (int) expectedRemote) {
                    differs.Add($"{rows[i].id}:{element}={name}");
                }
            }
            XmlElement[] written = nodes[i]!.SelectNodes("condition")!.OfType<XmlElement>().ToArray();
            Assert.That(rows[i].condition, Has.Count.EqualTo(written.Length), $"quest {rows[i].id}: conditions read");
            for (int c = 0; c < written.Length; c++) {
                conditions++;
                string name = written[c].GetAttribute("type");
                spellings[name] = spellings.GetValueOrDefault(name) + 1;
                var parsed = (ConditionType) rows[i].condition[c].type;
                if (!Enum.TryParse(name, true, out ConditionType expected)) {
                    unknown.Add($"{rows[i].id}:{name}");
                } else if (parsed != expected) {
                    differs.Add($"{rows[i].id}:{name}={parsed}");
                }
            }
        }
        TestContext.Progress.WriteLine($"quest table rows {rows.Count}, conditions {conditions}, remote types {remotes}, spellings {spellings.Count}, " +
            $"not a case-insensitive enum name {unknown.Count}, parsed differently {differs.Count}");
        Assert.Multiple(() => {
            Assert.That(conditions, Is.GreaterThan(0));
            Assert.That(remotes, Is.GreaterThan(0));
            Assert.That(unknown, Is.Empty, $"names that are no ConditionType: {string.Join(", ", unknown.Take(20))}");
            Assert.That(differs, Is.Empty, $"types parsed as another member (conditions, remote types): {string.Join(", ", differs.Take(20))}");
        });
    }
}
