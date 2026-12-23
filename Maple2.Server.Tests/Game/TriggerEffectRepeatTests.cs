using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Xml;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// set_effect in scripts that run step by step: the "on" of a state that goes straight back to itself goes out once, a
// loop through another state sends it each time.
public class TriggerEffectRepeatTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Effect = 7305;
    private static readonly Vector3 Inside = Vector3.Zero;
    private static readonly Vector3 Outside = new(5000, 0, 0);

    // 02000337_bf's last explosion: its state goes back to itself while a player stands in box 705.
    private const string Explosion = "<ms2><state name=\"wait\">"
        + "<condition name=\"count_users\" box_id=\"705\" min_users=\"1\"><transition state=\"explode\" /></condition>"
        + "</state><state name=\"explode\"><onEnter><action name=\"set_effect\" trigger_ids=\"7305\" visible=\"1\" /></onEnter>"
        + "<condition name=\"count_users\" box_id=\"705\" min_users=\"1\"><transition state=\"explode\" /></condition>"
        + "</state></ms2>";

    // 51000003_dg's fog script, its waits left out: "check" turns the effect on each round and nothing turns it off.
    private const string Rounds = "<ms2><state name=\"check\"><onEnter><action name=\"set_effect\" trigger_ids=\"7305\" visible=\"1\" /></onEnter>"
        + "<condition name=\"always\"><transition state=\"round\" /></condition>"
        + "</state><state name=\"round\"><condition name=\"always\"><transition state=\"check\" /></condition></state></ms2>";

    // Another script of the map turns the effect off.
    private const string Off = """<action name="set_effect" trigger_ids="7305" visible="0" />""";

    private TriggerCache cache = null!;
    private FieldTrigger trigger = null!;
    private long tick;

    [TearDown]
    public void DisposeCache() => cache?.Dispose();

    private void Run(string xml, bool shown) {
        Start(new Ms2TriggerBox(Vector3.Zero, new Vector3(300, 300, 300), 705, true), new Ms2TriggerEffect(Effect, shown));
        test.Session.Player.Position = Outside;
        cache = new TriggerCache(null!);
        typeof(FieldManager).GetField("<TriggerCache>k__BackingField", Any)!.SetValue(Field, cache);
        typeof(FieldManager).GetField("fieldTriggers", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldTrigger>());
        typeof(FieldManager).GetField(nameof(FieldManager.UserValues), Any)!.SetValue(Field, new TriggerUserValues());
        typeof(MapMetadata).GetField("<XBlock>k__BackingField", Any)!.SetValue(Field.Metadata, "xblock");
        var document = new XmlDocument();
        document.LoadXml(xml);
        cache.AddReplace(("xblock", "script"), TriggerCache.ParseTrigger("xblock", "script", document));
        trigger = Field.AddTrigger(new TriggerModel(1, "script", Vector3.Zero, Vector3.Zero))!;
        tick = Field.FieldTick;
        test.TakeSent();
    }

    // The effect's packets of this many steps of the script.
    private bool[] Steps(int count) {
        for (int i = 0; i < count; i++) {
            FieldTrigger.UpdateAll([trigger], tick += 1_000_000);
        }
        return Updates().Where(update => update.Id == Effect).Select(update => update.Visible).ToArray();
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AStateThatGoesStraightBackToItself_SendsItsOnOncePerEntry(bool shown) {
        Run(Explosion, shown);
        Assert.That(Steps(3), Is.Empty, "nobody in the box");

        test.Session.Player.Position = Inside;
        Assert.That(Steps(10), Is.EqualTo(new[] { true }));
        Assert.That(Steps(10), Is.Empty, "still in the box");

        test.Session.Player.Position = Outside;
        Assert.That(Steps(3), Is.Empty);

        test.Session.Player.Position = Inside;
        Assert.That(Steps(10), Is.EqualTo(new[] { true }), "back in the box");
    }

    [Test]
    public void AnEffectTurnedOffMeanwhile_IsTurnedOnByTheLoop() {
        Run(Explosion, false);
        test.Session.Player.Position = Inside;
        Assert.That(Steps(5), Is.EqualTo(new[] { true }));

        Action(Off);
        Assert.That(Steps(5), Is.EqualTo(new[] { false, true }));
    }

    [Test]
    public void ALoopThroughASecondState_SendsEachOn() {
        Run(Rounds, true);
        // One round is two steps: "check", "round".
        Assert.That(Steps(2), Is.EqualTo(new[] { true }));
        Assert.That(Steps(6), Is.EqualTo(new[] { true, true, true }));
    }
}
