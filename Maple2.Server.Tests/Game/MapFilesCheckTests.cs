using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Maple2.Server.Game.Util;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Game;

// A Game server whose Navmeshes folder is empty (a ZIP download, a clone without the submodule) or whose ingest did not
// finish opened its port and refused every player, and no line at its start said why.
public class MapFilesCheckTests {
    private readonly List<LogEvent> lines = [];
    private Logger logger = null!;
    private string folder = null!;

    [SetUp]
    public void SetUp() {
        lines.Clear();
        logger = new LoggerConfiguration().WriteTo.Sink(new Lines(lines)).CreateLogger();
        folder = Directory.CreateTempSubdirectory("navmeshes ").FullName;
    }

    [TearDown]
    public void TearDown() {
        logger.Dispose();
        Directory.Delete(folder, true);
    }

    private static MapFilesCheck.Map Map(int id, string? xblock = null, bool notInPlayedClient = false) => new(id, xblock ?? $"{id:D8}_test", notInPlayedClient);

    private bool Run(params MapFilesCheck.Map[] maps) => Run(maps, maps.Select(map => map.XBlock));

    private bool Run(MapFilesCheck.Map[] maps, IEnumerable<string> withEntities, string? meshes = null) =>
        MapFilesCheck.Run(maps, withEntities.ToHashSet(), meshes ?? folder, logger);

    private void Mesh(params string[] xblocks) {
        foreach (string xblock in xblocks) {
            System.IO.File.WriteAllBytes(Path.Combine(folder, $"{xblock}.navmesh"), [0]);
        }
    }

    // A channel the World server gave out stays taken for its start grace, so a server that will not start asks for none.
    [Test]
    public void TheCheck_RunsBeforeTheWorldIsAskedForAChannel() {
        string program = System.IO.File.ReadAllText(Path.Combine(Maple2.Tools.Paths.SOLUTION_DIR, "Maple2.Server.Game", "Program.cs"));
        int check = program.IndexOf("MapFilesCheck.Run(", StringComparison.Ordinal);
        Assert.That(check, Is.GreaterThan(0));
        Assert.That(program.IndexOf(".AddChannel(", StringComparison.Ordinal), Is.GreaterThan(check));
    }

    [Test]
    public void AllThere_SaysNothing() {
        Mesh("02000001_test", "02000062_test");
        Assert.That(Run(Map(2000001), Map(2000062)), Is.True);
        Assert.That(lines, Is.Empty);
    }

    [Test]
    public void AnEmptyFolder_StopsTheStart_AndNamesTheWaysOut() {
        // The folder of a clone holds the submodule's own files at most.
        System.IO.File.WriteAllText(Path.Combine(folder, "README.md"), "");
        Assert.That(Run(Map(2000001), Map(2000062)), Is.False);
        Assert.That(lines, Has.Count.EqualTo(1));
        Assert.That(lines[0].Level, Is.EqualTo(LogEventLevel.Error));
        Assert.That(lines[0].RenderMessage(), Does.Contain(folder).And.Contain("git submodule update --init").And.Contain("--run-navmesh")
            .And.Contain("setup.bat").And.Contain("build Maple2.Server.Game again"));
    }

    [Test]
    public void NoFolder_StopsTheStart() {
        Assert.That(Run([Map(2000001)], ["02000001_test"], Path.Combine(folder, "none")), Is.False);
        Assert.That(lines, Has.Count.EqualTo(1));
    }

    [Test]
    public void NoMapRows_OrNoEntityRows_StopTheStart_AndNameTheIngest() {
        Mesh("02000001_test");
        Assert.That(Run([], ["02000001_test"]), Is.False);
        Assert.That(Run([Map(2000001)], []), Is.False);
        Assert.That(lines.Select(line => line.Level), Is.EqualTo(new[] { LogEventLevel.Error, LogEventLevel.Error }));
        Assert.That(lines[0].RenderMessage(), Does.Contain("maps").And.Contain("ingest"));
        Assert.That(lines[1].RenderMessage(), Does.Contain("map entities").And.Contain("ingest"));
    }

    [Test]
    public void SomeMissing_StartWithOneLine_WithTheCountAndAFewNames() {
        Mesh("02000001_test");
        MapFilesCheck.Map[] maps = Enumerable.Range(2000001, 41).Select(id => Map(id)).ToArray();
        Assert.That(Run(maps), Is.True);
        Assert.That(lines, Has.Count.EqualTo(1));
        Assert.That(lines[0].Level, Is.EqualTo(LogEventLevel.Warning));
        string text = lines[0].RenderMessage();
        Assert.That(text, Does.StartWith("40 maps").And.Contain("02000002_test").And.Contain("02000006_test").And.Contain("..."));
        Assert.That(text, Does.Not.Contain("02000007_test"));
    }

    // What the data itself has no field for is not the owner's fault: the client's own scenes, a map without entities, a
    // map the played client does not have. Two maps of one xblock are one file.
    [Test]
    public void TheDatasOwnGaps_AreNotNamed() {
        Mesh("02000001_test");
        MapFilesCheck.Map[] maps = [
            Map(2000001), Map(1, "login"), Map(1001, "gamemode"), Map(52010036), Map(99999915), Map(52100023, notInPlayedClient: true), Map(2000002, "02000001_test"),
        ];
        Assert.That(Run(maps, ["02000001_test", "login", "gamemode", "99999915_test", "52100023_test"]), Is.True);
        Assert.That(lines, Is.Empty);
    }

    private sealed class Lines(List<LogEvent> lines) : ILogEventSink {
        public void Emit(LogEvent logEvent) => lines.Add(logEvent);
    }
}
