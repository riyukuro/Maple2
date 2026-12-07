using System.Xml;
using Maple2.File.Ingest.Mapper;

namespace Maple2.Server.Tests.Ingest;

// set_skip and set_scene_skip name a state: the ingest must fix that name the same way as the state's own
// name, or the server never finds the skip target. Made-up script.
public class TriggerSkipStateIngestTests {
    private const string Xml = """
        <ms2>
            <state name="1-대사">
                <onEnter>
                    <action name="스킵을설정한다" arg1="2-대사" />
                    <action name="SetSceneSkip" arg1="2-대사" arg2="nextState" />
                </onEnter>
            </state>
            <state name="2-대사" />
        </ms2>
        """;

    [Test]
    public void SkipTargets_MatchTheFixedStateNames() {
        var xml = new XmlDocument();
        xml.LoadXml(Xml);
        TriggerMapper.NormalizeTriggerXmlNames(xml);

        string target = xml.SelectNodes("//state")![1]!.Attributes!["name"]!.Value;
        Assert.That(target, Is.Not.EqualTo("2-대사"));
        XmlNodeList actions = xml.SelectNodes("//action")!;
        Assert.That(actions[0]!.Attributes!["name"]!.Value, Is.EqualTo("set_skip"));
        Assert.That(actions[0]!.Attributes!["state"]!.Value, Is.EqualTo(target));
        Assert.That(actions[1]!.Attributes!["name"]!.Value, Is.EqualTo("set_scene_skip"));
        Assert.That(actions[1]!.Attributes!["state"]!.Value, Is.EqualTo(target));
    }

    // An empty skip target clears the skip key (set_skip state=""): it stays empty. It became "State", which named a
    // state of that name or none, so the skip was never cleared.
    [Test]
    public void EmptySkipTargets_StayEmpty() {
        var xml = new XmlDocument();
        xml.LoadXml("""
            <ms2>
                <state name="1-a">
                    <onEnter>
                        <action name="SetSkip" arg1="" />
                        <action name="SetSceneSkip" arg1="" />
                    </onEnter>
                </state>
            </ms2>
            """);
        TriggerMapper.NormalizeTriggerXmlNames(xml);

        XmlNodeList actions = xml.SelectNodes("//action")!;
        Assert.Multiple(() => {
            Assert.That(actions[0]!.Attributes!["name"]!.Value, Is.EqualTo("set_skip"));
            Assert.That(actions[0]!.Attributes!["state"]?.Value ?? "", Is.Empty);
            Assert.That(actions[1]!.Attributes!["name"]!.Value, Is.EqualTo("set_scene_skip"));
            Assert.That(actions[1]!.Attributes!["state"]?.Value ?? "", Is.Empty);
        });
    }

    // set_state names states in its list: they are fixed like the state names, or GetStates finds none of them.
    [Test]
    public void SetStateTargets_MatchTheFixedStateNames() {
        var xml = new XmlDocument();
        xml.LoadXml("""
            <ms2>
                <state name="1-a">
                    <onEnter>
                        <action name="SetState" arg1="1" arg2="1-a,2-b" />
                    </onEnter>
                </state>
                <state name="2-b" />
            </ms2>
            """);
        TriggerMapper.NormalizeTriggerXmlNames(xml);

        XmlNodeList states = xml.SelectNodes("//state")!;
        string first = states[0]!.Attributes!["name"]!.Value, second = states[1]!.Attributes!["name"]!.Value;
        XmlNode action = xml.SelectNodes("//action")![0]!;
        Assert.Multiple(() => {
            Assert.That(first, Is.Not.EqualTo("1-a"));
            Assert.That(action.Attributes!["name"]!.Value, Is.EqualTo("set_state"));
            Assert.That(action.Attributes!["states"]!.Value, Is.EqualTo($"{first},{second}"));
        });
    }
}
