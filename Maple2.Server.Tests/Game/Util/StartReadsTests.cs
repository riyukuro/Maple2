using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Server.Game.Util;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Game.Util;

// The reads ahead at the server's start. One that failed ended the whole start, with nothing that named it.
public class StartReadsTests {
    private sealed class Lines : ILogEventSink {
        public readonly List<LogEvent> All = [];
        public void Emit(LogEvent logEvent) => All.Add(logEvent);
        public string[] Of(LogEventLevel level) => All.Where(line => line.Level == level).Select(line => line.RenderMessage()).ToArray();
    }

    private Lines lines = null!;
    private List<string> ran = null!;

    [SetUp]
    public void SetUp() {
        lines = new Lines();
        ran = [];
    }

    private StartReads Start(TimeSpan limit) => new(limit, new LoggerConfiguration().WriteTo.Sink(lines).CreateLogger());

    private int Ran(string name, int rows = 1) {
        ran.Add(name);
        return rows;
    }

    [Test]
    public void AFailedReadIsNamedAndTheOthersStillRun() {
        StartReads start = Start(TimeSpan.FromMinutes(5));

        start.Step("trophies", () => throw new InvalidOperationException("Table 'achievement' doesn't exist"));
        start.Step("quests", () => Ran("quests"));
        start.End();

        Assert.That(ran, Is.EqualTo(new[] { "quests" }));
        Assert.That(lines.Of(LogEventLevel.Error), Has.One.Contains("trophies"));
        Assert.That(lines.All.Single(line => line.Level == LogEventLevel.Error).Exception, Is.TypeOf<InvalidOperationException>());
    }

    [Test]
    public void AnEmptyTableIsNamed() {
        StartReads start = Start(TimeSpan.FromMinutes(5));

        start.Step("quests", () => Ran("quests", 0));
        start.Step("skills", () => Ran("skills"));

        Assert.That(lines.Of(LogEventLevel.Warning), Has.Length.EqualTo(1).And.One.Contains("quests"));
    }

    [Test]
    public void ASlowDatabaseDoesNotHoldTheStart() {
        StartReads start = Start(TimeSpan.Zero);

        start.Step("quests", () => Ran("quests"));
        start.Step("skills", () => Ran("skills"));
        start.End();

        Assert.That(ran, Is.Empty);
        Assert.That(lines.Of(LogEventLevel.Warning), Has.Length.EqualTo(1).And.One.Contains("quests").And.One.Contains("skills"));
    }
}
