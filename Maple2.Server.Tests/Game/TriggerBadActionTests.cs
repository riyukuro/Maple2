using System.Collections.Generic;
using System.Linq;
using System.Xml;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

public class TriggerBadActionTests {
    // A bad list leaves out its own action and the script still loads with the others.
    [Test]
    public void ABadActionDropsOnlyThatAction() {
        var document = new XmlDocument();
        document.LoadXml("<ms2><state name=\"s\"><onEnter>"
            + "<action name=\"set_agent\" trigger_ids=\"1.2\" visible=\"1\" />"
            + "<action name=\"set_agent\" trigger_ids=\"3,oops\" visible=\"1\" />"
            + "<action name=\"set_agent\" trigger_ids=\"4\" visible=\"0\" />"
            + "</onEnter><condition name=\"monster_dead\" spawn_ids=\"9,bad\"><transition state=\"t\" /></condition>"
            + "<condition name=\"monster_dead\" spawn_ids=\"9\"><transition state=\"t\" /></condition></state>"
            + "<state name=\"t\" /></ms2>");
        var failures = new List<string>();

        Maple2.Server.Game.Trigger.Helpers.Trigger trigger = TriggerCache.ParseTrigger("map", "script", document, failures);

        Assert.That(failures, Has.Count.EqualTo(2));
        Assert.That(failures[0], Does.Contain("map/script").And.Contain("state 's'").And.Contain("set_agent").And.Contain("trigger_ids=\"3,oops\""));
        Assert.That(failures[1], Does.Contain("monster_dead").And.Contain("spawn_ids=\"9,bad\""));
        Maple2.Server.Game.Trigger.Helpers.Trigger.State state = trigger.States.First();
        Assert.That(state.Enter!.Actions.Count, Is.EqualTo(2));
        Assert.That(state.Conditions.Count, Is.EqualTo(1));
    }
}
