using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.IO;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Commands;
using Maple2.Server.World.Service;

namespace Maple2.Server.Tests.Game.Commands;

// "world-boss start <id>" asks the World server to start the boss the way its schedule does (TimeEventRequest
// StartWorldBoss), so every channel announces and spawns it; an id the time event table does not have asks nothing.
// The ids are made up.
public class WorldBossStartCommandTests {
    private const int BossId = 7;
    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        var boss = new WorldBossMetadata(BossId, 100, DateTime.MinValue, DateTime.MaxValue, TimeSpan.FromHours(1),
            TimeSpan.Zero, TimeSpan.FromMinutes(15), [2000001], [1], [23000094], 0, true, false, 0f, false, false);
        test.SetServerTable(new TimeEventTable(new Dictionary<int, GlobalPortalMetadata>(),
            new Dictionary<int, WorldBossMetadata> { [BossId] = boss }));
        test.Start();
    }

    private int Run(params string[] args) => new WorldBossCommand(test.Session).Invoke(args, new TestConsole());

    [Test]
    public void Start_AsksTheWorldServer() {
        Assert.That(Run("start", BossId.ToString()), Is.Zero);
        Assert.That(test.World.WorldBossStarts, Has.Count.EqualTo(1));
        Assert.That(test.World.WorldBossStarts[0].MetadataId, Is.EqualTo(BossId));
    }

    [Test]
    public void Start_ABossStillAlive_Fails() {
        test.World.TimeEventError = 2;
        Assert.That(Run("start", BossId.ToString()), Is.Not.Zero);
    }

    [Test]
    public void Start_AnUnknownId_AsksNothing() {
        Assert.That(Run("start", (BossId + 1).ToString()), Is.Not.Zero);
        Assert.That(test.World.WorldBossStarts, Is.Empty);
    }
}
