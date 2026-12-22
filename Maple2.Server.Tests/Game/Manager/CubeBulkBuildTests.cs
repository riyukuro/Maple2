using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Manager;

// A model house (InitNewHome with a template) puts every cube into furnishing storage, each with its storage update.
// The build is bracketed by ResponseCube 32 before the first update and 33 after the last, on every exit, so the
// client holds its "take item" notices for the build. The item ids and the template are made up.
public class CubeBulkBuildTests {
    private const int CubeItem = 50400001;
    private TestGameSession test = null!;
    private ExportedUgcMapMetadata template = null!;

    private GameSession Start() {
        test = new TestGameSession();
        GameSession session = test.Start();
        var cache = (Dictionary<string, ExportedUgcMapMetadata>) typeof(MapMetadataStorage)
            .GetField("ExportedUgcCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(test.MapMetadata)!;
        template = new ExportedUgcMapMetadata("1", new Vector3B(-3, -3, 0), [11, 11, 5], [
            new ExportedUgcMapMetadata.Cube(CubeItem, new Vector3B(0, 0, 0), 0, 0),
            new ExportedUgcMapMetadata.Cube(CubeItem, new Vector3B(1, 0, 0), 0, 0),
            new ExportedUgcMapMetadata.Cube(CubeItem, new Vector3B(2, 0, 0), 0, 0),
        ]);
        cache["1"] = template;
        test.Register(TestGameSession.Metadata(CubeItem) with {
            Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.None, false),
            Install = new ItemMetadataInstall(true, 0, 0, false, MapAttribute.none),
        });
        test.TakeSent();
        return session;
    }

    // The ResponseCube modes and the furnishing storage updates in send order: "storage" for an add or a purchase (the
    // updates with a notice), "count" for the others. The new home's decoration level (mode 39) is no part of the build:
    // HomeConceptTests checks it.
    private List<string> Sent() => test.TakeSent()
        .Where(packet => TestGameSession.Op(packet) is SendOp.ResponseCube or SendOp.FurnishingStorage)
        .Where(packet => TestGameSession.Op(packet) != SendOp.ResponseCube || packet[2] != 39)
        .Select(packet => TestGameSession.Op(packet) == SendOp.ResponseCube ? $"cube {packet[2]}" : packet[2] is 3 or 5 ? "storage" : "count")
        .ToList();

    private static void AssertBracketed(List<string> sent, params string[] after) {
        Assert.Multiple(() => {
            Assert.That(sent.Count(entry => entry == "storage"), Is.GreaterThan(0));
            Assert.That(sent.Where(entry => entry.StartsWith("cube")), Is.EqualTo(new[] { "cube 32", "cube 33" }.Concat(after)));
            int start = sent.IndexOf("cube 32"), end = sent.IndexOf("cube 33");
            Assert.That(end, Is.GreaterThan(start));
            Assert.That(sent.Take(start).Concat(sent.Skip(end + 1)), Does.Not.Contain("storage"));
        });
    }

    [Test]
    public void ModelHouse_BracketsTheStorageUpdates() {
        GameSession session = Start();

        session.Housing.InitNewHome("home", template);

        AssertBracketed(Sent());
    }

    // The save fails after the cubes went through storage: the end of the bracket still goes out, then the error.
    [Test]
    public void ModelHouse_FailedSave_StillEndsTheBracket() {
        GameSession session = Start();
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Home>().Any();

        session.Housing.InitNewHome("home", template);
        test.FailSave = null;

        AssertBracketed(Sent(), "cube 2");
    }

    // No template: nothing goes to storage and no bracket is sent.
    [Test]
    public void NewHomeWithoutTemplate_SendsNoBracket() {
        GameSession session = Start();

        session.Housing.InitNewHome("home", null);

        Assert.That(Sent(), Is.Empty);
    }
}
