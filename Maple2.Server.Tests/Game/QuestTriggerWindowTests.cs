using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Trigger.Helpers;

namespace Maple2.Server.Tests.Game;

// Quest chains whose next quest starts at an npc only a trigger spawns: the shipped script of each map, ingested and
// walked with the server's conditions for a player who completed one quest, left the map and came back before taking
// the next. No completion talk of these quests goes on to the next quest's (questscript_epic.xml: no redirect).
public class QuestTriggerWindowTests : TriggerTestBase {
    // Every such window of the KR data: quests with a start npc that stands on no map once the quest before is
    // completed and that do not start by themselves or by mail.
    private static readonly object[] Windows = [
        new object[] { "63000042_cs", "wakeup02", 9900, 60100005, 60100010, 103 },
        new object[] { "52000124_qd", "main", 2001, 60100105, 60100110, 201 },
        new object[] { "52000037_qd", "main", 9000, 60100125, 60100130, 601 },
        new object[] { "52000037_qd", "main", 9000, 60100130, 60100135, 603 },
        new object[] { "52000124_qd", "main_01", 2001, 60100145, 60100150, 301 },
        new object[] { "52000125_qd", "main", 2001, 60100185, 60100190, 102 },
        new object[] { "52000125_qd", "main", 2001, 60100190, 60100195, 102 },
        new object[] { "52000125_qd", "main_01", 2001, 60100190, 60100195, 202 },
        new object[] { "52000127_qd", "main", 2001, 60100220, 60100225, 101 },
        new object[] { "52000055_qd", "jordy", 9000, 60100235, 60100240, 103 },
    ];

    private static readonly Dictionary<(string, string), string> Scripts = new();

    // Needs MS2_DATA_FOLDER (and optionally MS2_PLAYED_CLIENT_XML) as TriggerDataParseTests; ignored without a pack.
    [OneTimeSetUp]
    public void ReadScripts() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        using var dataReader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        using M2dReader? playedReader = !string.IsNullOrEmpty(playedPath) && System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
        var mapper = new TriggerMapper(dataReader, playedReader);
        mapper.Process();
        foreach (TriggerMetadata script in mapper.Results) {
            Scripts[(script.MapXBlock, script.Name)] = script.Xml;
        }
    }

    // The spawn points up once the script has settled: from its first state the first true condition is taken, a wait
    // counting as over, until a state has none true.
    private HashSet<int> Settle(string xBlock, string name) {
        var document = new XmlDocument();
        document.LoadXml(Scripts[(xBlock, name)]);
        Dictionary<string, XmlElement> states = document.SelectNodes("//state")!.Cast<XmlElement>().ToDictionary(state => state.GetAttribute("name"));
        XmlElement? state = document.SelectSingleNode("//state") as XmlElement;
        HashSet<int> up = [];
        for (int step = 0; state != null; step++) {
            Assert.That(step, Is.LessThan(100), "the script does not settle");
            foreach (XmlElement action in state.SelectNodes("onEnter/action")!.Cast<XmlElement>()) {
                int[] spawnIds = TriggerFunctionMapping.ParseIntArray(action.GetAttribute("spawn_ids"));
                if (action.GetAttribute("name") == "spawn_monster") {
                    up.UnionWith(spawnIds);
                } else if (action.GetAttribute("name") == "destroy_monster") {
                    up.ExceptWith(spawnIds);
                }
            }
            XmlElement? next = state.ChildNodes.OfType<XmlElement>().FirstOrDefault(node => node.Name == "condition" && IsTrue(node));
            state = next == null ? null : states[((XmlElement) next.SelectSingleNode("transition")!).GetAttribute("state")];
        }
        return up;
    }

    private bool IsTrue(XmlElement condition) {
        string name = condition.GetAttribute("name");
        return name == "wait_tick" || TriggerFunctionMapping.ConditionMap[name](condition.Attributes).Evaluate(context);
    }

    private void StartInBox(int boxId) {
        Start(new Ms2TriggerBox(Vector3.Zero, new Vector3(300, 300, 300), boxId, true));
        test.Session.Player.Position = Vector3.Zero;
    }

    [TestCaseSource(nameof(Windows))]
    public void CompletedAndNextNotTaken_StartNpcStands(string xBlock, string name, int boxId, int completed, int next, int spawnId) {
        StartInBox(boxId);
        test.SetQuest(completed, QuestState.Completed);

        Assert.That(Settle(xBlock, name), Does.Contain(spawnId));
    }

    // The next quest taken or completed closes the window: with it completed no exit of this quest is met.
    [TestCaseSource(nameof(Windows))]
    public void NextCompleted_WindowClosed(string xBlock, string name, int boxId, int completed, int next, int spawnId) {
        StartInBox(boxId);
        test.SetQuest(completed, QuestState.Completed);
        test.SetQuest(next, QuestState.Completed);
        var document = new XmlDocument();
        document.LoadXml(Scripts[(xBlock, name)]);

        List<XmlElement> met = document.SelectNodes($"//condition[@name='quest_user_detected' and @quest_ids='{completed}' and @quest_states='3']")!
            .Cast<XmlElement>().ToList();

        Assert.That(met, Has.Count.EqualTo(1));
        Assert.That(IsTrue(met[0]), Is.False);
    }
}
