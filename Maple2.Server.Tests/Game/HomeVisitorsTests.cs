using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Channel.Service;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maple2.Server.Tests.Game;

// Visitors of a home that runs on another server than the one the owner is on: a block or a home set to private goes
// through the World (FieldPlotRequest.HomeVisitorsOut) and the server with the home moves them out.
public class HomeVisitorsTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private TestGameSession ownerTest = null!;
    private TestGameSession visitorTest = null!;
    private TestGameSession secondTest = null!;
    private GameSession owner => ownerTest.Session;
    private GameSession visitor => visitorTest.Session;

    [SetUp]
    public void SetUp() {
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        ownerTest = new TestGameSession(options);
        visitorTest = new TestGameSession(options);
        secondTest = new TestGameSession(options);
        ownerTest.Start();
        visitorTest.Start();
        secondTest.Start();
        owner.Player.Value.Home.Indoor.Name = "home";
        SetHomes(owner);
        ownerTest.TakeSent();
    }

    // The homes that run on the session's server.
    internal static void SetHomes(GameSession session, params HomeFieldManager[] homes) {
        typeof(GameSession).GetField("<FieldFactory>k__BackingField", Any)!.SetValue(session, Factory(homes));
    }

    private static FieldManager.Factory Factory(params HomeFieldManager[] homes) {
        var factory = (FieldManager.Factory) RuntimeHelpers.GetUninitializedObject(typeof(FieldManager.Factory));
        typeof(FieldManager.Factory).GetField("homes", Any)!.SetValue(factory,
            new ConcurrentDictionary<long, HomeFieldManager>(homes.ToDictionary(home => home.OwnerId)));
        return factory;
    }

    private void Block(long characterId) {
        new HomeBlockHandler { BanWordStorage = TestGameSession.BanWords("badword") }.Handle(owner, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteLong(characterId);
            writer.WriteUnicodeString("");
        }));
    }

    // The owner stands elsewhere, and so far as this server knows the visitor is not in the home.
    [Test]
    public void Block_WithTheHomeOnAnotherServer_GoesThroughTheWorld() {
        Block(visitor.CharacterId);

        FieldPlotRequest request = ownerTest.World.PlotUpdates.Single();
        Assert.Multiple(() => {
            Assert.That(request.MapId, Is.GreaterThan(0)); // the World refuses a request without a map
            Assert.That(request.HomeVisitorsOut.OwnerId, Is.EqualTo(owner.AccountId));
            Assert.That(request.HomeVisitorsOut.VisitorId, Is.EqualTo(visitor.AccountId));
        });
    }

    [Test]
    public void Block_Refused_TellsNoOne() {
        Block(999999);

        Assert.That(ownerTest.World.PlotUpdates, Is.Empty);
    }

    [TestCase(HomeOpenRules.PrivatePasscode, 1)]
    [TestCase("123456", 0)]
    [TestCase("", 0)]
    public void SetPasscode_WithTheHomeOnAnotherServer_OnlyPrivateMovesVisitorsOut(string passcode, int requests) {
        owner.Housing.SetPasscode(passcode);

        Assert.That(owner.Player.Value.Home.Passcode, Is.EqualTo(passcode));
        Assert.That(ownerTest.World.PlotUpdates, Has.Count.EqualTo(requests));
        if (requests > 0) {
            FieldPlotRequest.Types.HomeVisitorsOut request = ownerTest.World.PlotUpdates[0].HomeVisitorsOut;
            Assert.That((request.OwnerId, request.VisitorId), Is.EqualTo((owner.AccountId, 0L)));
        }
    }

    // The World does not answer: the setting is stored all the same.
    [Test]
    public void SetPasscode_WorldAway_IsStored() {
        ownerTest.World.PlotUpdateError = new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.Unavailable, ""));

        owner.Housing.SetPasscode(HomeOpenRules.PrivatePasscode);

        Assert.That(owner.Player.Value.Home.Passcode, Is.EqualTo(HomeOpenRules.PrivatePasscode));
    }

    // Any failure of the call, not only one with a gRPC status.
    [Test]
    public void SetPasscode_WorldCallFails_IsStored() {
        ownerTest.World.PlotUpdateError = new InvalidOperationException("no address");

        Assert.That(() => owner.Housing.SetPasscode(HomeOpenRules.PrivatePasscode), Throws.Nothing);

        Assert.That(owner.Player.Value.Home.Passcode, Is.EqualTo(HomeOpenRules.PrivatePasscode));
    }

    // The owner in the own home: the visitors leave at once, and the other servers are told as well, since without a
    // server for instances each channel has a copy of the home.
    [KmsClientOnly]
    [TestCase(true)]
    [TestCase(false)]
    public void WithTheOwnerInTheHome_VisitorsLeaveAndTheOtherServersAreTold(bool block) {
        Visited();

        if (block) {
            Block(visitor.CharacterId);
        } else {
            owner.Housing.SetPasscode(HomeOpenRules.PrivatePasscode);
        }

        Assert.Multiple(() => {
            Assert.That(Kicked(visitorTest), Is.True);
            Assert.That(Kicked(secondTest), Is.EqualTo(!block));
            Assert.That(ownerTest.World.PlotUpdates.Count(request => request.HomeVisitorsOut?.VisitorId == (block ? visitor.AccountId : 0)), Is.EqualTo(1));
        });
    }

    // The home on this server and the owner on another map: the visitors leave on the home's own thread.
    [KmsClientOnly]
    [TestCase(true)]
    [TestCase(false)]
    public void WithTheOwnerElsewhere_VisitorsLeaveOnTheHomesThread(bool block) {
        HomeFieldManager home = Visited();
        ownerTest.EnterMap(TestGameSession.Map(2000062));
        SetHomes(owner, home);

        if (block) {
            Block(visitor.CharacterId);
        } else {
            owner.Housing.SetPasscode(HomeOpenRules.PrivatePasscode);
        }

        Assert.That((Kicked(visitorTest), Kicked(secondTest)), Is.EqualTo((false, false)), "not from the owner's thread");
        home.RunFieldActions();
        Assert.Multiple(() => {
            Assert.That(Kicked(visitorTest), Is.True);
            Assert.That(Kicked(secondTest), Is.EqualTo(!block));
            Assert.That(ownerTest.World.PlotUpdates.Count(request => request.HomeVisitorsOut != null), Is.EqualTo(1));
        });
    }

    // The home with its owner and two visitors in it.
    private HomeFieldManager Visited() {
        ownerTest.EnterHome();
        var home = (HomeFieldManager) owner.Field!;
        int objectId = 5000;
        foreach (TestGameSession guest in new[] { visitorTest, secondTest }) {
            guest.EnterMap(TestGameSession.Map(Constant.DefaultHomeMapId));
            guest.Session.Player.Value.Character.MapId = Constant.DefaultHomeMapId;
            guest.Session.Field = home;
            home.Players[objectId++] = guest.Session.Player;
            guest.TakeSent();
        }
        ownerTest.TakeSent();
        return home;
    }

    private static bool Kicked(TestGameSession test) {
        byte[] kicked = HomeBlockPacket.Result(HomeBlockPacket.Error.Kicked).ToArray();
        bool told = test.TakeSent().Any(packet => packet.SequenceEqual(kicked));
        Assert.That(test.World.Moves, Has.Count.EqualTo(told ? 1 : 0));
        return told;
    }

    // The server with the home: only the blocked visitor leaves, or with 0 every visitor; the owner never does. A home
    // of someone else that runs here is left alone.
    [KmsClientOnly]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void HomeVisitorsOut_MovesThemOutOfThatHome(bool everyone, bool otherHome) {
        HomeFieldManager home = Visited();
        var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
        typeof(GameServer).GetField("fieldFactory", Any)!.SetValue(server, Factory(home));
        var channel = new ChannelService(server, null!, ownerTest.Storage, null!, null!, null!);

        channel.UpdateFieldPlot(new FieldPlotRequest {
            IgnoreChannel = -1,
            MapId = Constant.DefaultHomeMapId,
            HomeVisitorsOut = new FieldPlotRequest.Types.HomeVisitorsOut {
                OwnerId = otherHome ? 987654 : owner.AccountId,
                VisitorId = everyone ? 0 : visitor.AccountId,
            },
        }, null!);
        home.RunFieldActions();

        Assert.Multiple(() => {
            Assert.That(Kicked(visitorTest), Is.EqualTo(!otherHome));
            Assert.That(Kicked(secondTest), Is.EqualTo(everyone));
            Assert.That(Kicked(ownerTest), Is.False);
        });
    }
}
