using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Autofac;
using Caching;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game.Commands;

// Debug GM command "home plot [number] [days]" / "home plot clear" (AdminPermissions.Debug): gives the current
// character an outdoor plot contract on the current outdoor map (such as Tria 2000001) without charging currency
// or requiring a re-ingest, so LoadCubes PlotOwners and CubePacket.BuyPlot populate the plot for live housing checks.
public class HomePlotCommandTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int TriaMapId = 2000001;
    private const int MesoItemId = 90000001;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private readonly Dictionary<int, long> rowIds = new();

    [SetUp]
    public void SetUp() {
        rowIds.Clear();
        test = new TestGameSession();
        test.Start();
        session.Housing.InitNewHome("TestHome", null);

        UgcMapGroup group1 = Group(1);
        UgcMapGroup group2 = Group(2);
        var ugcMaps = (LRUCache<int, UgcMapMetadata>) typeof(MapMetadataStorage)
            .GetField("UgcCache", Any)!.GetValue(test.MapMetadata)!;
        ugcMaps.AddReplace(TriaMapId, new UgcMapMetadata(TriaMapId, new Dictionary<int, UgcMapGroup> {
            [1] = group1,
            [2] = group2,
        }));

        using (var context = new Ms2Context(test.Options)) {
            foreach (int num in new[] { 1, 2 }) {
                var model = new Maple2.Database.Model.UgcMap {
                    MapId = TriaMapId,
                    Number = num,
                    Indoor = false,
                    OwnerId = 0,
                    Name = string.Empty,
                    ExpiryTime = default,
                };
                context.UgcMap.Add(model);
                context.SaveChanges();
                rowIds[num] = model.Id;
            }
        }

        test.EnterMap(TestGameSession.Map(TriaMapId));
        test.ServeField();
        FieldManager field = session.Field!;
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!
            .SetValue(field, new FieldActor(field, 99, field.Metadata, null!));
        typeof(FieldManager).GetField("fieldPortals", Any)!
            .SetValue(field, new ConcurrentDictionary<int, FieldPortal>());
        typeof(FieldManager).GetField("fieldFunctionInteracts", Any)!
            .SetValue(field, new ConcurrentDictionary<string, FieldFunctionInteract>());
        typeof(FieldManager).GetField("fittingDolls", Any)!
            .SetValue(field, new ConcurrentDictionary<long, FieldFittingDoll>());
        // Real outdoor fields hold a synthetic Plots[0] placeholder for liftable cubes (FieldManager.cs:388-395).
        field.Plots[0] = new Plot(new UgcMapGroup(0, 0, 0,
            new UgcMapGroup.Cost(0, 0, 0), new UgcMapGroup.Cost(0, 0, 0),
            new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0)));
        field.Plots[1] = new Plot(group1) { Id = rowIds[1], MapId = TriaMapId, Number = 1 };
        field.Plots[2] = new Plot(group2) { Id = rowIds[2], MapId = TriaMapId, Number = 2 };
        session.Currency.Meso = 1234;
        session.Player.Value.Account.AdminPermissions = AdminPermissions.Debug;
        test.TakeSent();
    }

    private static UgcMapGroup Group(int number) => new(
        number,
        0,
        0,
        new UgcMapGroup.Cost(19_530_000, MesoItemId, 30),
        new UgcMapGroup.Cost(17_577_000, MesoItemId, 30),
        new UgcMapGroup.Limits(4, 2, 1, 0, 0, 0));

    private CommandRouter BuildRouter() {
        var builder = new ContainerBuilder();
        builder.RegisterInstance(test.TableMetadata).As<TableMetadataStorage>();
        builder.RegisterType<HomeCommand>().As<GameCommand>().InstancePerDependency();
        IContainer container = builder.Build();
        var router = new CommandRouter(session, container);
        router.RegisterCommands();
        return router;
    }

    private List<byte[]> RunLoadUgcMap() {
        test.TakeSent();
        new LoadUgcMapHandler { GameStorage = session.GameStorage }.Handle(
            session,
            TestGameSession.Packet(writer => writer.WriteInt(GameSession.FIELD_KEY)));
        return test.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.LoadCubes).ToList();
    }

    private List<(int Number, int Apartment, string Name, long OwnerId)> ReadPlotOwnersFromLoadUgcMap() {
        byte[] ownersPacket = RunLoadUgcMap().Single(p => p.Length > 2 && p[2] == 2);
        var reader = new ByteReader(ownersPacket, 0);
        Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.LoadCubes));
        Assert.That(reader.ReadByte(), Is.EqualTo(2)); // Command.LoadPlots (PlotOwners)
        int count = reader.ReadInt();
        var result = new List<(int, int, string, long)>(count);
        for (int i = 0; i < count; i++) {
            result.Add((reader.ReadInt(), reader.ReadInt(), reader.ReadUnicodeString(), reader.ReadLong()));
        }
        Assert.That(reader.Available, Is.EqualTo(0));
        return result;
    }

    private (int CubeCount, int ExpiryCount) ReadCubesAndExpiryCountsFromLoadUgcMap() {
        List<byte[]> packets = RunLoadUgcMap();
        var cubes = new ByteReader(packets.Single(p => p.Length > 2 && p[2] == 0), 0);
        cubes.Read<SendOp>();
        cubes.ReadByte();
        cubes.ReadBool();
        int cubeCount = cubes.ReadInt();

        var expiry = new ByteReader(packets.Single(p => p.Length > 2 && p[2] == 3), 0);
        expiry.Read<SendOp>();
        expiry.ReadByte();
        int expiryCount = expiry.ReadInt();
        return (cubeCount, expiryCount);
    }

    // The client takes the owner of a plot for the owner of a home, so the command makes the home as a purchase does.
    [Test]
    public void HomePlot_OfAnAccountWithoutAHome_MakesTheHome() {
        PlotInfo indoor = session.Player.Value.Home.Indoor;
        indoor.ClearName();
        indoor.ExpiryTime = 0;

        Assert.That(HomeCommand.GrantPlot(session, 1, 30, out string message), Is.True, message);

        Assert.That((indoor.Name, indoor.ExpiryTime), Is.EqualTo((session.PlayerName, Home.HomeExpiryTime.ToUnixTimeSeconds())));
    }

    [Test]
    public void WithoutCommand_TriaPlotOwnersListIsEmptyAndNothingChanges() {
        Assert.That(session.Player.Value.Home.Outdoor, Is.Null);
        Assert.That(ReadPlotOwnersFromLoadUgcMap(), Is.Empty);
    }

    [Test]
    public void WithoutDebugPermission_HomePlotIsRefusedAndChangesNothing() {
        session.Player.Value.Account.AdminPermissions = AdminPermissions.None;
        CommandRouter router = BuildRouter();
        test.TakeSent();

        router.Invoke("home plot");

        Assert.That(session.Player.Value.Home.Outdoor, Is.Null);
        Assert.That(ReadPlotOwnersFromLoadUgcMap(), Is.Empty);
        Assert.That(test.World.PlotUpdates, Is.Empty);
    }

    [Test]
    public void HomePlot_SkipsSyntheticPlotZeroAndContractsLowestOpenTriaPlot() {
        CommandRouter router = BuildRouter();
        test.TakeSent();

        int exit = router.Invoke("home plot");

        Assert.That(exit, Is.EqualTo(0));
        Assert.That(session.Currency.Meso, Is.EqualTo(1234));
        PlotInfo? outdoor = session.Player.Value.Home.Outdoor;
        Assert.That(outdoor, Is.Not.Null);
        Assert.That((outdoor!.MapId, outdoor.Number, outdoor.OwnerId, outdoor.State),
            Is.EqualTo((TriaMapId, 1, session.AccountId, PlotState.Taken)));

        List<byte[]> sent = test.TakeSent();
        byte[] expectedBuy = CubePacket.BuyPlot(outdoor).ToArray();
        Assert.That(sent, Has.Some.EqualTo(expectedBuy));

        using (var context = new Ms2Context(test.Options)) {
            Maple2.Database.Model.UgcMap row = context.UgcMap.Single(r => r.Id == rowIds[1]);
            Assert.That(row.OwnerId, Is.EqualTo(session.AccountId));
            Assert.That(row.ExpiryTime, Is.GreaterThan(DateTimeOffset.UtcNow + TimeSpan.FromDays(29)));
        }

        Assert.That(test.World.PlotUpdates, Has.Count.EqualTo(1));
        Assert.That((test.World.PlotUpdates[0].MapId, test.World.PlotUpdates[0].PlotNumber, test.World.PlotUpdates[0].UpdatePlot.Forfeit),
            Is.EqualTo((TriaMapId, 1, false)));

        List<(int Number, int Apartment, string Name, long OwnerId)> owners = ReadPlotOwnersFromLoadUgcMap();
        Assert.That(owners, Is.EqualTo(new[] { (1, 0, session.PlayerName, session.AccountId) }));
    }

    // A house of apartments is not sold as one plot in global mode, by the command as little as by the client's request:
    // the lowest open plot is the next one, and its number asked for is refused. The Korean mode sells it as before.
    [Test]
    public void HomePlot_AHouseOfApartments_IsNotGivenInGlobalMode() {
        session.Field!.Plots[1] = new Plot(Group(1) with { Type = HomeEditRules.ApartmentHouse }) { Id = rowIds[1], MapId = TriaMapId, Number = 1 };
        CommandRouter router = BuildRouter();

        if (ClientVersion.IsGms2) {
            Assert.That(router.Invoke("home plot 1"), Is.Not.EqualTo(0));
            Assert.That(session.Player.Value.Home.Outdoor, Is.Null);
            Assert.That(session.Field.Plots[1].OwnerId, Is.EqualTo(0));
        }
        Assert.That(router.Invoke("home plot"), Is.EqualTo(0));
        Assert.That(session.Player.Value.Home.Outdoor?.Number, Is.EqualTo(ClientVersion.IsGms2 ? 2 : 1));
    }

    [Test]
    public void HomePlot_ExplicitNumberAndDays_AndClearReturnsPlotToOpenForReuse() {
        CommandRouter router = BuildRouter();
        test.TakeSent();

        Assert.That(router.Invoke("home plot 2 14"), Is.EqualTo(0));
        PlotInfo? outdoor = session.Player.Value.Home.Outdoor;
        Assert.That(outdoor, Is.Not.Null);
        Assert.That((outdoor!.MapId, outdoor.Number), Is.EqualTo((TriaMapId, 2)));
        long expectedMinExpiry = (DateTimeOffset.UtcNow + TimeSpan.FromDays(13)).ToUnixTimeSeconds();
        long expectedMaxExpiry = (DateTimeOffset.UtcNow + TimeSpan.FromDays(15)).ToUnixTimeSeconds();
        Assert.That(outdoor.ExpiryTime, Is.InRange(expectedMinExpiry, expectedMaxExpiry));
        Assert.That(ReadPlotOwnersFromLoadUgcMap(), Is.EqualTo(new[] { (2, 0, session.PlayerName, session.AccountId) }));

        // Second contract while already owning an outdoor plot is refused without changing the plot.
        Assert.That(router.Invoke("home plot 1"), Is.Not.EqualTo(0));
        Assert.That(session.Player.Value.Home.Outdoor?.Number, Is.EqualTo(2));

        // Clear releases the plot and restores it to Open (not Pending) so it can be contracted again.
        Assert.That(router.Invoke("home plot clear"), Is.EqualTo(0));
        Assert.That(session.Player.Value.Home.Outdoor, Is.Null);
        Assert.That(session.Field!.Plots[2].State, Is.EqualTo(PlotState.Open));
        Assert.That(session.Field!.Plots[2].OwnerId, Is.EqualTo(0));
        Assert.That(session.Field!.Plots[2].Name, Is.EqualTo(string.Empty));
        using (var context = new Ms2Context(test.Options)) {
            Maple2.Database.Model.UgcMap row = context.UgcMap.Single(r => r.Id == rowIds[2]);
            Assert.That(row.OwnerId, Is.EqualTo(0));
            Assert.That(row.ExpiryTime, Is.EqualTo(DateTimeOffset.MinValue));
        }
        Assert.That(ReadPlotOwnersFromLoadUgcMap(), Is.Empty);
        Assert.That(ReadCubesAndExpiryCountsFromLoadUgcMap(), Is.EqualTo((0, 0)));
        Assert.That(test.World.PlotUpdates.Any(u => u.PlotNumber == 2 && u.UpdatePlot.Forfeit), Is.True);
        Assert.That(test.World.PlotUpdates.Last().UpdatePlot.Forfeit, Is.False);

        // Contracting the same plot number again succeeds immediately.
        Assert.That(router.Invoke("home plot 2"), Is.EqualTo(0));
        Assert.That(session.Player.Value.Home.Outdoor?.Number, Is.EqualTo(2));
        Assert.That(session.Field!.Plots[2].State, Is.EqualTo(PlotState.Taken));
    }

    [Test]
    public void HomePlotClear_RemovesCubesWalkSpaceInteractsPortalsAndName() {
        CommandRouter router = BuildRouter();
        Assert.That(router.Invoke("home plot 2 14"), Is.EqualTo(0));

        FieldManager field = session.Field!;
        Plot plot = field.Plots[2];
        var pos = new Vector3B(3, 4, 1);
        ItemMetadata cubeMeta = TestGameSession.Metadata(50400001) with {
            Install = new ItemMetadataInstall(IsSolidCube: true, FunctionId: 1001, ObjectCubeId: 0, IndoorPortal: true, MapAttribute: default),
        };
        var funcMeta = new FunctionCubeMetadata(1001, 0, default, default, InteractCubeControlType.None, [], 0, null);
        var portalSettings = new CubePortalSettings();
        FieldPortal cubePortal = field.SpawnPortal(new Portal(
            500, TriaMapId, -1, default, PortalActionType.Interact,
            new Vector3(450, 600, 150), Vector3.Zero, new Vector3(75, 75, 75), 0, 0, true, false, true));
        portalSettings.PortalObjectId = cubePortal.ObjectId;
        var interact = new InteractCube("func_cube_2", funcMeta, portalSettings, null);
        var cube = new PlotCube(cubeMeta, 555) {
            Position = pos,
            PlotId = 2,
            Type = PlotCube.CubeType.Construction,
            Interact = interact,
        };
        plot.Cubes[pos] = cube;
        plot.MarkCubesChanged();
        field.AddFieldFunctionInteract(cube, plot, announce: false);
        FieldPortal? homePortal = field.SpawnFieldToHomePortal(cube, session.AccountId);
        Assert.That(homePortal, Is.Not.Null);

        var interacts = (ConcurrentDictionary<string, FieldFunctionInteract>) typeof(FieldManager)
            .GetField("fieldFunctionInteracts", Any)!.GetValue(field)!;
        Assert.That(plot.Cubes, Has.Count.EqualTo(1));
        Assert.That(plot.WalkSpace.Cubes, Is.Not.Empty);
        Assert.That(interacts.ContainsKey(interact.Id), Is.True);
        Assert.That(field.GetPortals(), Has.Count.EqualTo(2));
        Assert.That(ReadCubesAndExpiryCountsFromLoadUgcMap().CubeCount, Is.EqualTo(1));

        test.TakeSent();
        Assert.That(router.Invoke("home plot clear"), Is.EqualTo(0));

        List<byte[]> sent = test.TakeSent();
        byte[] removeCube = CubePacket.RemoveCube(field.FieldActor.ObjectId, pos).ToArray();
        Assert.That(sent, Has.Some.EqualTo(removeCube));

        Plot cleared = field.Plots[2];
        Assert.That(cleared.Cubes, Is.Empty);
        Assert.That(cleared.WalkSpace.Cubes, Is.Empty);
        Assert.That(cleared.Name, Is.EqualTo(string.Empty));
        Assert.That(cleared.State, Is.EqualTo(PlotState.Open));
        Assert.That(interacts.ContainsKey(interact.Id), Is.False);
        Assert.That(field.GetPortals(), Is.Empty);
        Assert.That(ReadCubesAndExpiryCountsFromLoadUgcMap(), Is.EqualTo((0, 0)));
    }

    [Test]
    public void HomePlot_RefusesPlotAlreadyOwnedByAnotherAccount() {
        long otherOwner = session.AccountId + 99;
        DateTimeOffset future = DateTimeOffset.UtcNow + TimeSpan.FromDays(10);
        using (var context = new Ms2Context(test.Options)) {
            Maple2.Database.Model.UgcMap row = context.UgcMap.Single(r => r.Id == rowIds[1]);
            row.OwnerId = otherOwner;
            row.Name = "Other";
            row.ExpiryTime = future;
            context.SaveChanges();
        }
        Plot plot1 = session.Field!.Plots[1];
        plot1.OwnerId = otherOwner;
        plot1.Name = "Other";
        plot1.ExpiryTime = future.ToUnixTimeSeconds();

        CommandRouter router = BuildRouter();
        test.TakeSent();

        Assert.That(router.Invoke("home plot 1"), Is.Not.EqualTo(0));
        Assert.That(session.Player.Value.Home.Outdoor, Is.Null);
        Assert.That(session.Field!.Plots[1].OwnerId, Is.EqualTo(otherOwner));
        Assert.That(test.World.PlotUpdates, Is.Empty);
        using (var context = new Ms2Context(test.Options)) {
            Maple2.Database.Model.UgcMap row = context.UgcMap.Single(r => r.Id == rowIds[1]);
            Assert.That(row.OwnerId, Is.EqualTo(otherOwner));
        }
    }

    [Test]
    public void HomePlot_RefusedInsideIndoorHome() {
        test.EnterHome();
        CommandRouter router = BuildRouter();
        test.TakeSent();

        Assert.That(router.Invoke("home plot"), Is.Not.EqualTo(0));
        Assert.That(session.Player.Value.Home.Outdoor, Is.Null);
    }

    // A level the housing table lacks (or a negative exp) is refused: the decoration rewards read the table by the level.
    [TestCase("home level 99")]
    [TestCase("home level 0")]
    [TestCase("home setexp -5")]
    public void HomeLevelOrExp_OutsideTheTable_IsRefused(string command) {
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        Home home = session.Player.Value.Home;
        (long, long) before = (home.DecorationLevel, home.DecorationExp);

        Assert.That(BuildRouter().Invoke(command), Is.Not.EqualTo(0));

        Assert.That(((long) home.DecorationLevel, (long) home.DecorationExp), Is.EqualTo(before));
    }
}
