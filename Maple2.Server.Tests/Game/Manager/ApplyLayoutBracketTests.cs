using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Manager;

// A blueprint layout apply buys the cubes it does not find in furnishing storage: each goes into storage with its own
// storage update (the one the client answers with a "take item" line), then out of it again for the place. The apply is
// bracketed by ResponseCube 32 and 33 like the model house build, so the client holds the lines for the whole apply.
// A planner plot takes nothing from storage and sends no purchase update and no bracket. The item ids are made up.
public class ApplyLayoutBracketTests {
    private const int CubeItem = 50400001, OtherCubeItem = 50400002;
    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Plot plot = null!;
    private ItemMetadata metadata = null!, other = null!;

    private static ItemMetadata Furniture(int id) => TestGameSession.Metadata(id) with {
        Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.None, false),
        Install = new ItemMetadataInstall(true, 0, 0, false, MapAttribute.none),
    };

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry>()));
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        test.SetTable(new FurnishingShopTable(new Dictionary<int, FurnishingShopTable.Entry> {
            [CubeItem] = new(CubeItem, true, FurnishingCurrencyType.Meso, 100),
            [OtherCubeItem] = new(OtherCubeItem, true, FurnishingCurrencyType.Meso, 100),
        }));
        metadata = Furniture(CubeItem);
        other = Furniture(OtherCubeItem);
        test.Register(metadata, other);
        test.Start();
        session.Housing.InitNewHome("home", null);
        session.Player.Value.Home.SetArea(5);
        session.Player.Value.Home.SetHeight(4);
        session.Currency.Meso = 10_000;
        plot = test.EnterHome();
        test.TakeSent();
    }

    private HomeLayout Layout(params PlotCube[] cubes) => new(1, "layout", 5, 4, DateTimeOffset.UtcNow, cubes.ToList());

    private static PlotCube At(ItemMetadata item, int x) => new(item, 0) { Position = new Vector3B(x, -4, 1), Type = PlotCube.CubeType.Default };

    // The ResponseCube modes 32 and 33 and the furnishing storage updates in send order: "storage" for a purchase
    // update (mode 5, the one the client answers with a notice unless the bracket holds it), "other" for the rest.
    private List<string> Sent() => test.TakeSent()
        .Where(packet => TestGameSession.Op(packet) is SendOp.ResponseCube or SendOp.FurnishingStorage)
        .Where(packet => TestGameSession.Op(packet) == SendOp.FurnishingStorage || packet[2] is 32 or 33)
        .Select(packet => TestGameSession.Op(packet) == SendOp.ResponseCube ? $"cube {packet[2]}" : packet[2] == 5 ? "storage" : "other")
        .ToList();

    [Test]
    public void BlueprintWithPurchases_IsBracketed() {
        session.Housing.ApplyLayout(plot, Layout(At(metadata, -4), At(metadata, -3), At(other, -2)), isBlueprint: true);

        List<string> sent = Sent();
        Assert.Multiple(() => {
            Assert.That(plot.Cubes, Has.Count.EqualTo(3));
            Assert.That(sent.Count(entry => entry == "storage"), Is.EqualTo(3));
            Assert.That(sent.Where(entry => entry.StartsWith("cube")), Is.EqualTo(new[] { "cube 32", "cube 33" }));
            int start = sent.IndexOf("cube 32"), end = sent.IndexOf("cube 33");
            Assert.That(end, Is.GreaterThan(start));
            Assert.That(sent.Take(start).Concat(sent.Skip(end + 1)), Does.Not.Contain("storage"));
        });
    }

    // A cube the layout cannot place (here: no metadata for it) ends the loop's pass for that cube, never the bracket.
    [Test]
    public void BlueprintWithAnUnknownCube_StillEndsTheBracket() {
        session.Housing.ApplyLayout(plot, Layout(At(Furniture(50499999), -4), At(metadata, -3)), isBlueprint: true);

        Assert.That(Sent().Where(entry => entry.StartsWith("cube")), Is.EqualTo(new[] { "cube 32", "cube 33" }));
    }

    // A planner apply works as before: the cubes are planned (no purchase, no storage update) and no bracket is sent.
    [Test]
    public void PlannerBlueprint_StillAppliesAndSendsNoBracket() {
        plot.SetPlannerMode(PlotMode.DecorPlanner);

        session.Housing.ApplyLayout(plot, Layout(At(metadata, -4), At(other, -3)), isBlueprint: true);

        Assert.Multiple(() => {
            Assert.That(plot.Cubes, Has.Count.EqualTo(2));
            Assert.That(Sent().Where(entry => entry != "other"), Is.Empty);
        });
    }
}
