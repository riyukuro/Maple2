using System;
using System.Collections.Generic;
using System.Reflection;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Trigger;

namespace Maple2.Server.Tests.Game;

public class TriggerRateTests : TriggerTestBase {
    // A field that stood empty for a minute: its script goes on at one step each 100 ms, the minute is not caught up.
    [Test]
    public void Trigger_AfterAnEmptyMinuteKeepsItsRate() {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Start();
        var trigger = (FieldTrigger) typeof(TriggerContext).GetField("owner", any)!.GetValue(context)!;
        typeof(FieldTrigger).GetField(nameof(FieldTrigger.Context), any)!.SetValue(trigger, context);
        long now = Environment.TickCount64;
        typeof(FieldTrigger).GetField("nextTick", any)!.SetValue(trigger, now - 60_000);
        FieldInfo due = typeof(FieldTrigger).GetField("tickDue", any)!;

        var steps = new List<int>();
        for (int elapsed = 0; elapsed < 300; elapsed += 15) {
            FieldTrigger.EnterAll([trigger], now + elapsed);
            if ((bool) due.GetValue(trigger)!) {
                steps.Add(elapsed);
            }
        }

        // The steps after a small lag make up for it (210 is 200 seen by a 15 ms update).
        Assert.That(steps, Is.EqualTo(new[] { 0, 105, 210 }));
    }
}
