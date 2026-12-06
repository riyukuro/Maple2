using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.IO;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Commands;

namespace Maple2.Server.Tests.Game.Commands;

// "field-war start <id>" asks the World server to open the war the way its time event does (TimeEventRequest
// StartFieldWar), so every channel gets the announce; an id the field war table does not have asks nothing. The World
// opens it for the lifetime of its group's event row. The ids are made up.
public class FieldWarStartCommandTests {
    private const int WarId = 3;
    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetServerTable(new TimeEventTable(new Dictionary<int, GlobalPortalMetadata>(), new Dictionary<int, WorldBossMetadata>(),
            FieldWar: new Dictionary<int, FieldWarMetadata> { [WarId] = new(WarId, 1, 100, 2020061, 0, 0) }));
        test.Start();
    }

    private int Run(params string[] args) => new FieldWarCommand(test.Session).Invoke(args, new TestConsole());

    [Test]
    public void Start_AsksTheWorldServer() {
        Assert.That(Run("start", WarId.ToString()), Is.Zero);
        Assert.That(test.World.FieldWarStarts, Has.Count.EqualTo(1));
        Assert.That(test.World.FieldWarStarts[0].FieldWarId, Is.EqualTo(WarId));
    }

    [Test]
    public void Start_WhileAWarIsOpen_Fails() {
        test.World.TimeEventError = 2;
        Assert.That(Run("start", WarId.ToString()), Is.Not.Zero);
    }

    [Test]
    public void Start_AnUnknownId_AsksNothing() {
        Assert.That(Run("start", (WarId + 1).ToString()), Is.Not.Zero);
        Assert.That(test.World.FieldWarStarts, Is.Empty);
    }

    // The lifetime of the lowest event row of the war's group; none when no row runs the group.
    [Test]
    public void LifeTime_IsTheGroupsEventRow() {
        var war = new FieldWarMetadata(WarId, 2, 100, 2020061, 0, 0);
        FieldWarEventMetadata Row(int id, int group, int minutes) => new(id, 100, DateTime.MinValue, DateTime.MaxValue,
            TimeSpan.FromHours(2), TimeSpan.Zero, TimeSpan.FromMinutes(minutes), group);
        Assert.Multiple(() => {
            Assert.That(FieldWarRules.LifeTime(war, [Row(9, 1, 30), Row(8, 2, 5), Row(7, 2, 0), Row(10, 2, 9)]), Is.EqualTo(TimeSpan.FromMinutes(5)));
            Assert.That(FieldWarRules.LifeTime(war, [Row(9, 1, 30)]), Is.Null);
        });
    }
}
