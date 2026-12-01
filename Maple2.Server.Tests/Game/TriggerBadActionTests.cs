using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using Maple2.Server.Game.Trigger.Helpers;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

public class TriggerBadActionTests {
    private static XmlDocument Script(string xml) {
        var document = new XmlDocument();
        document.LoadXml(xml);
        return document;
    }

    // A bad list leaves out its own action and the script still loads with the others.
    [Test]
    public void ABadActionDropsOnlyThatAction() {
        XmlDocument document = Script("<ms2><state name=\"s\"><onEnter>"
            + "<action name=\"set_agent\" trigger_ids=\"1.2\" visible=\"1\" />"
            + "<action name=\"set_agent\" trigger_ids=\"3,oops\" visible=\"1\" />"
            + "<action name=\"set_agent\" trigger_ids=\"4\" visible=\"0\" />"
            + "</onEnter><condition name=\"monster_dead\" spawn_ids=\"9\"><transition state=\"t\" />"
            + "<action name=\"destroy_monster\" spawn_ids=\"5,bad\" /><action name=\"destroy_monster\" spawn_ids=\"6\" /></condition></state>"
            + "<state name=\"t\" /></ms2>");
        var failures = new List<string>();

        Maple2.Server.Game.Trigger.Helpers.Trigger trigger = TriggerCache.ParseTrigger("map", "script", document, failures);

        Assert.That(failures, Has.Count.EqualTo(2));
        Assert.That(failures[0], Does.Contain("map/script").And.Contain("state 's'").And.Contain("set_agent").And.Contain("trigger_ids=\"3,oops\""));
        Assert.That(failures[1], Does.Contain("destroy_monster").And.Contain("spawn_ids=\"5,bad\""));
        Maple2.Server.Game.Trigger.Helpers.Trigger.State state = trigger.States.First();
        Assert.That(state.Enter!.Actions.Count, Is.EqualTo(2));
        Assert.That(state.Conditions.Single().Actions.Count, Is.EqualTo(1));
    }

    // A condition that does not build drops the whole script: without it the state would take its other transition
    // (here the timer) when the script says it should wait for the kill.
    [Test]
    public void ABadConditionDropsTheScript() {
        XmlDocument document = Script("<ms2><state name=\"s\">"
            + "<condition name=\"monster_dead\" spawn_ids=\"9,bad\"><transition state=\"t\" /></condition>"
            + "<condition name=\"wait_tick\" wait_tick=\"1000\"><transition state=\"u\" /></condition></state>"
            + "<state name=\"t\" /><state name=\"u\" /></ms2>");
        var failures = new List<string>();

        var ex = Assert.Throws<ArgumentException>(() => TriggerCache.ParseTrigger("map", "script", document, failures));

        Assert.That(ex!.Message, Does.Contain("monster_dead").And.Contain("spawn_ids=\"9,bad\"").And.Contain("not loaded"));
        Assert.That(failures, Has.Count.EqualTo(1));
    }

    // An all_of without its one bad part would be left with no part and pass on every tick.
    [Test]
    public void ABadPartOfAGroupDropsTheScript() {
        XmlDocument document = Script("<ms2><state name=\"s\">"
            + "<condition name=\"all_of\"><group><condition name=\"monster_dead\" spawn_ids=\"9,bad\" /></group><transition state=\"t\" />"
            + "<action name=\"set_agent\" trigger_ids=\"1\" visible=\"0\" /></condition></state><state name=\"t\" /></ms2>");
        var failures = new List<string>();

        Assert.Throws<ArgumentException>(() => TriggerCache.ParseTrigger("map", "script", document, failures));
        Assert.That(failures.Single(), Does.Contain("group condition 'monster_dead'"));
    }

    // NA 52000135_qd writes return_view="11000032" where the KR copy of the row writes "1".
    [TestCase("1", true)]
    [TestCase("11000032", true)]
    [TestCase("true", true)]
    [TestCase("0", false)]
    [TestCase("false", false)]
    [TestCase("", false)]
    public void AFlagReadsAnyNumberButZeroAsSet(string value, bool expected) {
        Assert.That(TriggerFunctionMapping.ParseBool(value), Is.EqualTo(expected));
    }
}
