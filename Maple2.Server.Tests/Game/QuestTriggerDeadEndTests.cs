using System.Linq;
using System.Numerics;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Trigger.Helpers;

namespace Maple2.Server.Tests.Game;

// 02000026_in main, the script that spawns Anos (spawn point 102) for the 50001568-50001573 chain: its states as the
// KR client writes them, run through the ingest and walked with the server's conditions from "start" for a player in
// box 9000. 50001569 and 50001573 start at Anos; a player who completed 50001568 or 50001572 and came back before
// taking the next quest reached "condition check 02" and stayed there, with no Anos.
public class QuestTriggerDeadEndTests : TriggerTestBase {
    private const string QuestUserDetected = "\uD018\uC2A4\uD2B8\uC720\uC800\uB97C\uAC10\uC9C0\uD558\uBA74"; // "when a quest user is detected"
    private const string CheckCond01 = "\uC870\uAC74\uCCB4\uD06C01"; // "condition check 01"
    private const string CheckCond02 = "\uC870\uAC74\uCCB4\uD06C02"; // "condition check 02"
    private const string AnosHere01 = "\uC544\uB178\uC2A4\uC788\uC74C01"; // "Anos here 01"
    private const string DefaultState = "\uAE30\uBCF8\uC0C1\uD0DC"; // "default state"

    private static string Exit(string quests, string states, string target, bool negate = false) =>
        $"""<condition name="{(negate ? "!" : "")}{QuestUserDetected}" arg1="9000" arg2="{quests}" arg3="{states}"><transition state="{target}" /></condition>""";

    // The client's states on the way to Anos (the 50001567 and 50001568-in-progress branches of "start" left out).
    private static readonly string Script = $"""
        <ms2>
            <state name="start">
                {Exit("50001568", "3", CheckCond01)}
                {Exit("50001568", "2", AnosHere01)}
            </state>
            <state name="{CheckCond01}">
                {Exit("50001569", "1", AnosHere01)}
                {Exit("50001569", "1", CheckCond02, negate: true)}
            </state>
            <state name="{CheckCond02}">
                {Exit("50001573", "3", DefaultState)}
                {Exit("50001568-50001573", "2-2", AnosHere01)}
            </state>
            <state name="{DefaultState}" />
            <state name="{AnosHere01}" />
        </ms2>
        """;

    private static XmlDocument Ingested(string script) {
        var document = new XmlDocument();
        document.LoadXml(script);
        TriggerMapper.NormalizeTriggerXmlNames(document);
        return document;
    }

    // The state the script settles in: from "start", the first true condition's transition is taken until a state
    // has none true (a state with no conditions is where Anos is spawned or the script waits).
    private string Settle(XmlDocument document) {
        string state = "start";
        for (int step = 0; step < 10; step++) {
            XmlNode node = document.SelectNodes("//state")!.Cast<XmlNode>().First(found => found.Attributes!["name"]!.Value == state);
            string? next = null;
            foreach (XmlNode condition in node.SelectNodes("condition")!) {
                XmlAttributeCollection attributes = condition.Attributes!;
                if (TriggerFunctionMapping.ConditionMap[attributes["name"]!.Value](attributes).Evaluate(context)) {
                    next = condition.SelectSingleNode("transition")!.Attributes!["state"]!.Value;
                    break;
                }
            }
            if (next == null) {
                return state;
            }
            state = next;
        }
        return state;
    }

    private void StartInBox() {
        Start(new Ms2TriggerBox(Vector3.Zero, new Vector3(300, 300, 300), 9000, true));
        test.Session.Player.Position = Vector3.Zero;
    }

    private void Completed(params int[] questIds) {
        foreach (int questId in questIds) {
            test.SetQuest(questId, QuestState.Completed);
        }
    }

    [Test]
    public void Completed1568_Next1569NotTaken_AnosSpawns() {
        StartInBox();
        Completed(50001568);

        Assert.That(Settle(Ingested(Script)), Is.EqualTo(AnosHere01));
    }

    [Test]
    public void Completed1572_Next1573NotTaken_AnosSpawns() {
        StartInBox();
        Completed(50001568, 50001569, 50001570, 50001571, 50001572);

        Assert.That(Settle(Ingested(Script)), Is.EqualTo(AnosHere01));
    }

    [Test]
    public void Completed1573_NoAnos() {
        StartInBox();
        Completed(50001568, 50001569, 50001570, 50001571, 50001572, 50001573);

        Assert.That(Settle(Ingested(Script)), Is.EqualTo(DefaultState));
    }

    // The fix needs the state as the client writes it: a script whose "condition check 02" has other exits keeps them.
    [Test]
    public void OtherScript_Untouched() {
        string other = Script.Replace("arg2=\"50001568-50001573\"", "arg2=\"50001568-50001572\"");
        XmlDocument document = Ingested(other);
        XmlNode state = document.SelectNodes("//state")!.Cast<XmlNode>().First(found => found.Attributes!["name"]!.Value == CheckCond02);

        Assert.That(state.SelectNodes("condition")!.Count, Is.EqualTo(2));
    }
}
