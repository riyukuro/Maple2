using System.Collections.Generic;
using System.Text.Json;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Parser.Xml.Object;
using Maple2.Model.Common;
using Maple2.Model.Metadata;
using Maple2.Server.Game;
using Serilog;

namespace Maple2.Server.Tests.Ingest;

// The home's trap cubes (ControlType Skill, skillobject) and npc cubes (ControlType InstallNPC, spawner): both nodes
// are on every object, and count only for the cube's own control type.
public class CubeTrapIngestTests {
    [Test]
    public void ATrapCube_HasItsSkill() {
        // Object 50300004, the stun trap.
        var skill = new SkillObject { skillID = 70000141, skillLevel = 1 };
        var none = new Spawner();
        Assert.That(TableMapper.CubeTrap("Skill", skill, none), Is.EqualTo(new CubeTrapTable.Entry(70000141, 1, 0)));
        Assert.That(TableMapper.CubeTrap("None", skill, none), Is.Null);
        Assert.That(TableMapper.CubeTrap("Skill", new SkillObject(), none), Is.Null);
    }

    [Test]
    public void AnNpcCube_HasItsNpc_AMonsterBoxHasNone() {
        // Object 50300007, the fan.
        var spawner = new Spawner { npcID = 52000003, npcCount = 1 };
        var none = new SkillObject();
        Assert.That(TableMapper.CubeTrap("InstallNPC", none, spawner), Is.EqualTo(new CubeTrapTable.Entry(0, 0, 52000003)));
        Assert.That(TableMapper.CubeTrap("SpawnNPC", none, spawner), Is.Null);
        Assert.That(TableMapper.CubeTrap("InstallNPC", none, new Spawner { npcID = 52000003, npcCount = 0 }), Is.Null);
    }

    [Test]
    public void TheTable_IsStoredAndRead() {
        Table table = new CubeTrapTable(new Dictionary<int, CubeTrapTable.Entry> { [50300004] = new(70000141, 1, 0) });
        var read = (CubeTrapTable) JsonSerializer.Deserialize<Table>(JsonSerializer.Serialize(table))!;
        Assert.That(read.Entries[50300004], Is.EqualTo(new CubeTrapTable.Entry(70000141, 1, 0)));
    }

    // A database ingested before the row was read loads (TableMetadataStorage gives the empty table), and the start says so once.
    [Test]
    public void ServerStart_WarnsOnceWithoutTheRow() {
        var lines = new List<string>();
        using Serilog.Core.Logger logger = new LoggerConfiguration().WriteTo.Sink(new Lines(lines)).CreateLogger();
        GameServer.WarnWithoutCubeTraps(new CubeTrapTable(new Dictionary<int, CubeTrapTable.Entry>()), logger);
        Assert.That(lines, Is.Empty);
        GameServer.WarnWithoutCubeTraps(CubeTrapTable.Empty, logger);
        Assert.That(lines, Has.Count.EqualTo(1).And.One.Contains(TableNames.CUBE_TRAP));
    }

    private sealed class Lines(List<string> lines) : Serilog.Core.ILogEventSink {
        public void Emit(Serilog.Events.LogEvent logEvent) => lines.Add(logEvent.RenderMessage());
    }
}
