using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Game;

// A map's interact object without a row in interactobject.xml is not made and named in the log, once for a map and id.
public class MissingInteractTests {
    [Test]
    public void AddInteract_WithoutARow_WarnsOnce() {
        var test = new TestGameSession();
        test.Start();
        test.SetTable(new InteractObjectTable(new Dictionary<int, InteractObjectMetadata>()));
        var lines = new List<string>();
        using Logger logger = new LoggerConfiguration().WriteTo.Sink(new Lines(lines)).CreateLogger();
        FieldManager field = test.Session.Field!;
        typeof(FieldManager).GetField("logger", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(field, logger);

        Assert.That(field.AddInteract("a", new Ms2InteractActor(990014721, Vector3.Zero, Vector3.Zero)), Is.Null);
        Assert.That(field.AddInteract("b", new Ms2InteractActor(990014721, Vector3.Zero, Vector3.Zero)), Is.Null);
        Assert.That(field.AddInteract("c", new Ms2InteractActor(990014722, Vector3.Zero, Vector3.Zero)), Is.Null);

        Assert.That(lines, Has.Count.EqualTo(2));
        Assert.That(lines, Has.One.Contains("990014721").And.One.Contains("990014722"));
    }

    private sealed class Lines(List<string> lines) : ILogEventSink {
        public void Emit(LogEvent logEvent) => lines.Add(logEvent.RenderMessage());
    }
}
