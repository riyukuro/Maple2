using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Manager;

// The concept of a plot purchase (RequestCube 2) builds the buyer's unnamed indoor home: model house c (0..2) is
// exported UGC map c + 1, -1 and any other value make the empty home, and a home with a name is left alone. The
// three templates here are made up and told apart by their size; they have no cubes.
public class HomeConceptTests {
    private const int CubeItem = 50400001;
    private TestGameSession test = null!;

    private GameSession Start() {
        test = new TestGameSession();
        GameSession session = test.Start();
        var cache = (Dictionary<string, ExportedUgcMapMetadata>) typeof(MapMetadataStorage)
            .GetField("ExportedUgcCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(test.MapMetadata)!;
        for (byte i = 1; i <= 3; i++) {
            cache[i.ToString()] = new ExportedUgcMapMetadata(i.ToString(), new Vector3B(-3, -3, 0), [(byte) (10 + i), (byte) (10 + i), (byte) (4 + i)], []);
        }
        return session;
    }

    [TestCase(-1, null)]
    [TestCase(0, "1")]
    [TestCase(1, "2")]
    [TestCase(2, "3")]
    [TestCase(3, null)]
    [TestCase(-2, null)]
    [TestCase(int.MaxValue, null)]
    public void ConceptTemplate_IsTheExportedMapOneUp(int concept, string? template) {
        Assert.That(HousingManager.ConceptTemplate(concept), Is.EqualTo(template));
    }

    [TestCase(0, 11, 5)]
    [TestCase(1, 12, 6)]
    [TestCase(2, 13, 7)]
    public void UnnamedHome_GetsTheModelHouse(int concept, int area, int height) {
        GameSession session = Start();
        Assert.That(session.Player.Value.Home.Indoor.Name, Is.Empty);

        Assert.That(session.Housing.InitHomeForConcept(concept), Is.True);
        Assert.That(session.Player.Value.Home.Indoor.Name, Is.EqualTo(session.Player.Value.Character.Name));
        Assert.That(session.Player.Value.Home.Area, Is.EqualTo(area));
        Assert.That(session.Player.Value.Home.Height, Is.EqualTo(height));
    }

    // -1 is the dialog's empty house; an out-of-range concept is taken the same way: the home is made with the
    // empty-home size (area 10, height 4) and no template.
    [TestCase(-1)]
    [TestCase(3)]
    [TestCase(-7)]
    public void EmptyOrOutOfRange_MakesTheEmptyHome(int concept) {
        GameSession session = Start();

        Assert.That(session.Housing.InitHomeForConcept(concept), Is.True);
        Assert.That(session.Player.Value.Home.Indoor.Name, Is.EqualTo(session.Player.Value.Character.Name));
        Assert.That(session.Player.Value.Home.Area, Is.EqualTo(10));
        Assert.That(session.Player.Value.Home.Height, Is.EqualTo(4));
    }

    [Test]
    public void NamedHome_IsLeftAlone() {
        GameSession session = Start();
        session.Housing.InitNewHome("home", null);
        session.Player.Value.Home.SetArea(20);

        Assert.That(session.Housing.InitHomeForConcept(1), Is.False);
        Assert.That(session.Player.Value.Home.Indoor.Name, Is.EqualTo("home"));
        Assert.That(session.Player.Value.Home.Area, Is.EqualTo(20));
    }

    // The owner of an outdoor plot names a home that was never made: it is made, not only named.
    [Test]
    public void NamingAnUnmadeHome_MakesIt() {
        GameSession session = Start();
        test.EnterMap(TestGameSession.Map(2000001));

        session.Housing.SetName("my house");

        using GameStorage.Request db = test.Storage.Context();
        Home stored = db.GetHome(session.AccountId)!;
        Assert.Multiple(() => {
            Assert.That((stored.Indoor.Name, stored.Indoor.ExpiryTime), Is.EqualTo(("my house", Home.HomeExpiryTime.ToUnixTimeSeconds())));
            Assert.That((stored.Area, stored.Height, stored.DecorationLevel), Is.EqualTo(((byte) 10, (byte) 4, 1L)));
            Assert.That(stored.Message, Is.Not.Empty);
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // An unnamed indoor home that holds a cube keeps it: no model house, no name, the cube row stays.
    [Test]
    public void UnnamedHomeWithCubes_IsLeftAlone() {
        GameSession session = Start();
        test.Register(TestGameSession.Metadata(CubeItem));
        session.ItemMetadata.TryGet(CubeItem, out ItemMetadata? metadata);
        PlotInfo indoor = session.Player.Value.Home.Indoor;
        long cubeId;
        using (GameStorage.Request db = test.Storage.Context()) {
            PlotCube? cube = db.CreateCube(indoor, new PlotCube(metadata!) { Position = new Vector3B(1, 1, 0), Type = PlotCube.CubeType.Construction });
            Assert.That(cube, Is.Not.Null);
            cubeId = cube!.Id;
        }

        Assert.That(session.Housing.InitHomeForConcept(0), Is.False);
        Assert.That(indoor.Name, Is.Empty);
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.GetCube(cubeId), Is.Not.Null);
            Assert.That(db.HasCubes(indoor.Id), Is.True);
        }
    }

    // 0x27 (DesignRankReward) packets sent since the last TakeSent: (account id, level) of each.
    private List<(long Account, long Level)> GradesSent() {
        return test.TakeSent()
            .Where(p => TestGameSession.Op(p) == SendOp.ResponseCube && p[2] == 39)
            .Select(p => (BitConverter.ToInt64(p, 3), BitConverter.ToInt64(p, 19)))
            .ToList();
    }

    // A home made in the session (the plot purchase's concept, or RequestHome on an unnamed home) is at decoration
    // level 1, and the client is told so: while feature HousingLevelhurdle is on, its cube lock compares each item's
    // interior level with the level of the last 0x27, and a new account logs in at level 0.
    [TestCase(-1)]
    [TestCase(0)]
    public void MadeHome_SendsItsDecorationLevel(int concept) {
        GameSession session = Start();
        Assert.That(session.Player.Value.Home.DecorationLevel, Is.Zero);
        test.TakeSent();

        Assert.That(session.Housing.InitHomeForConcept(concept), Is.True);
        Assert.That(GradesSent(), Is.EqualTo(new[] { (session.AccountId, 1L) }));
    }

    [Test]
    public void RequestHomeMade_SendsItsDecorationLevel() {
        GameSession session = Start();
        test.TakeSent();

        session.Housing.InitNewHome(session.Player.Value.Character.Name, null);
        Assert.That(GradesSent(), Is.EqualTo(new[] { (session.AccountId, 1L) }));
    }

    // A home that is left as it is changes no level: nothing is sent.
    [Test]
    public void NamedHome_SendsNoLevel() {
        GameSession session = Start();
        session.Housing.InitNewHome("home", null);
        session.Player.Value.Home.DecorationLevel = 4;
        test.TakeSent();

        Assert.That(session.Housing.InitHomeForConcept(1), Is.False);
        Assert.That(GradesSent(), Is.Empty);
    }
}
