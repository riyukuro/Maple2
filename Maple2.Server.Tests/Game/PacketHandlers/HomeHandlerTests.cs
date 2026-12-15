using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// RequestHome: accept 0 (the invited player's answer, passed on to the inviter as HomeInvite result), invite 1 and
// the go-home menu entry 3 (UIGameMenuDialog). The client shows one notice per HomeInvite result code
// (CSceneStateGame::OnHomeInviteResult, scenestategame.cpp:6637).
public class HomeHandlerTests {
    private TestGameSession playerTest = null!;
    private TestGameSession otherTest = null!;
    private GameSession player => playerTest.Session;
    private GameSession other => otherTest.Session;
    private HomeHandler handler = null!;

    [SetUp]
    public void SetUp() {
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        playerTest = new TestGameSession(options);
        otherTest = new TestGameSession(options);
        playerTest.AddMap(TestGameSession.Map(2000023));
        playerTest.Start();
        otherTest.Start();
        playerTest.EnterMap(TestGameSession.Map(2000023));
        handler = new HomeHandler { MapMetadataStorage = playerTest.MapMetadata, World = playerTest.World };
        playerTest.TakeSent();
    }

    // Both sessions are on one server: each finds the other.
    private void Online(params GameSession[] sessions) {
        foreach (GameSession session in sessions) {
            var server = typeof(GameSession).GetField("server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session);
            var map = (ConcurrentDictionary<long, GameSession>) typeof(Maple2.Server.Game.GameServer)
                .GetField("sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
            foreach (GameSession member in sessions) {
                map[member.CharacterId] = member;
            }
        }
    }

    private void Invite(string name) {
        handler.Handle(player, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteUnicodeString(name);
        }));
    }

    private void Accept(GameSession from, string inviter, byte answer) {
        handler.Handle(from, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteUnicodeString(inviter);
            writer.WriteByte(answer);
        }));
    }

    private static byte[] Bytes(Maple2.PacketLib.Tools.ByteWriter packet) => packet.ToArray();

    [Test]
    public void Invite_AnEmptyOrUnknownNameGetsTheInvalidUserBox() {
        player.Housing.InitNewHome("home", null);
        Invite("");
        Invite("nobody");

        byte[] box = Bytes(NoticePacket.MessageBox(StringCode.s_fail_enterfield_invaliduser));
        Assert.That(playerTest.TakeSent(), Is.EqualTo(new[] { box, box }));
    }

    [Test]
    public void Invite_YourselfAnswersTheSelfNotice() {
        Invite(player.PlayerName.ToUpperInvariant());

        Assert.That(playerTest.TakeSent(), Is.EqualTo(new[] { Bytes(HomeInvitePacket.Result(HomeInvitePacket.InviteResult.Self, string.Empty)) }));
    }

    [Test]
    public void Invite_WithoutASetUpHomeGetsTheInvalidStateBox() {
        Invite(other.PlayerName);

        Assert.That(playerTest.TakeSent(), Is.EqualTo(new[] { Bytes(NoticePacket.MessageBox(StringCode.s_home_returnable_invalid_state)) }));
    }

    [Test]
    public void Invite_AnOfflineCharacterAnswersOffline() {
        player.Housing.InitNewHome("home", null);

        Invite(other.PlayerName);

        Assert.That(playerTest.TakeSent(), Is.EqualTo(new[] { Bytes(HomeInvitePacket.Result(HomeInvitePacket.InviteResult.Offline, other.PlayerName)) }));
    }

    [Test]
    public void Invite_ReachesTheOnlinePlayerAndTheirAnswerReachesTheInviter() {
        player.Housing.InitNewHome("home", null);
        Online(player, other);
        otherTest.TakeSent();

        Invite(other.PlayerName);

        Assert.That(otherTest.TakeSent(), Is.EqualTo(new[] { Bytes(HomeInvitePacket.Invite(player.Player.Value.Character)) }));
        Assert.That(playerTest.TakeSent(), Is.Empty);

        Accept(other, player.PlayerName, 1);

        Assert.That(playerTest.TakeSent(), Is.EqualTo(new[] { Bytes(HomeInvitePacket.Result(HomeInvitePacket.InviteResult.Accepted, other.PlayerName)) }));
        // The invite is used up by the answer: a second one is not passed on.
        Accept(other, player.PlayerName, 2);
        Assert.That(playerTest.TakeSent(), Is.Empty);
        // Both are on this server: nothing goes through the World server.
        Assert.That(playerTest.World.PlayerWarps, Is.Empty);
    }

    // The other server's channel call (a channel or the server that runs homes), here holding the given sessions.
    private static ChannelService OtherServer(TestGameSession test, params GameSession[] sessions) {
        var server = (Maple2.Server.Game.GameServer) RuntimeHelpers.GetUninitializedObject(typeof(Maple2.Server.Game.GameServer));
        var map = new ConcurrentDictionary<long, GameSession>();
        foreach (GameSession session in sessions) {
            map[session.CharacterId] = session;
        }
        typeof(Maple2.Server.Game.GameServer).GetField("sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(server, map);
        return new ChannelService(server, null!, test.Storage, null!, null!, null!);
    }

    // The inviter is in their home, which runs on another server than the invited player's channel: the invite and
    // the answer each go through the World server to the other one.
    [Test]
    public void Invite_ToAPlayerOnAnotherServer_GoesThroughTheWorldAndTheAnswerComesBack() {
        player.Housing.InitNewHome("home", null);
        otherTest.TakeSent();
        ChannelService otherServer = OtherServer(otherTest, other, player);
        playerTest.World.PlayerWarpRelay = request => otherServer.PlayerWarp(request, null!).GetAwaiter().GetResult();

        Invite(other.PlayerName);

        PlayerWarpRequest sent = playerTest.World.PlayerWarps.Single();
        Assert.That(sent.RequesterId, Is.EqualTo(player.CharacterId));
        Assert.That(sent.HomeInvite.TargetId, Is.EqualTo(other.CharacterId));
        Assert.That(otherTest.TakeSent(), Is.EqualTo(new[] { Bytes(HomeInvitePacket.Invite(player.Player.Value.Character)) }));
        Assert.That(playerTest.TakeSent(), Is.Empty);

        Accept(other, player.PlayerName, 1);

        PlayerWarpRequest answer = playerTest.World.PlayerWarps.Last();
        Assert.That(answer.RequesterId, Is.EqualTo(other.CharacterId));
        Assert.That(answer.HomeInviteResult.InviterId, Is.EqualTo(player.CharacterId));
        Assert.That(playerTest.TakeSent(), Is.EqualTo(new[] { Bytes(HomeInvitePacket.Result(HomeInvitePacket.InviteResult.Accepted, other.PlayerName)) }));
        // The invite is used up by the answer: a second one is not passed on.
        Accept(other, player.PlayerName, 2);
        Assert.That(playerTest.TakeSent(), Is.Empty);
    }

    [Test]
    public void Invite_APlayerNoServerHasOrAWorldThatDoesNotAnswer_IsOfflineAndLeavesNoInvite() {
        player.Housing.InitNewHome("home", null);
        ChannelService otherServer = OtherServer(otherTest, player);
        playerTest.World.PlayerWarpRelay = request => otherServer.PlayerWarp(request, null!).GetAwaiter().GetResult();

        Invite(other.PlayerName);
        playerTest.World.PlayerWarpRelay = _ => throw new RpcException(new Status(StatusCode.Unavailable, "no world"));
        Invite(other.PlayerName);

        byte[] offline = Bytes(HomeInvitePacket.Result(HomeInvitePacket.InviteResult.Offline, other.PlayerName));
        Assert.That(playerTest.TakeSent(), Is.EqualTo(new[] { offline, offline }));
        // Both invites went to the World: the answer is Offline because of the World's reply, not a local check.
        Assert.That(playerTest.World.PlayerWarps, Has.Count.EqualTo(2));
        Assert.That(playerTest.World.PlayerWarps, Has.All.Matches<PlayerWarpRequest>(r => r.HomeInvite.TargetId == other.CharacterId));
        // No invite is left waiting: a late answer from the other server tells nobody.
        otherServer.PlayerWarp(new PlayerWarpRequest {
            RequesterId = other.CharacterId,
            HomeInviteResult = new PlayerWarpRequest.Types.HomeInviteResult { InviterId = player.CharacterId, InviteeName = other.PlayerName, Result = 1 },
        }, null!).GetAwaiter().GetResult();
        Assert.That(playerTest.TakeSent(), Is.Empty);
    }

    // The player's home with the player in it, as the server that runs homes has it.
    private HomeFieldManager HomeWithOwner() {
        var field = (HomeFieldManager) RuntimeHelpers.GetUninitializedObject(typeof(HomeFieldManager));
        typeof(HomeFieldManager).GetField("<Home>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(field, player.Player.Value.Home);
        var players = new ConcurrentDictionary<int, FieldPlayer> { [player.Player.ObjectId] = player.Player };
        typeof(FieldManager).GetField("<Players>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(field, players);
        return field;
    }

    // The invited client answers yes by asking to visit the home first and answering after; the move takes it to
    // the server that runs homes, so its answer reaches no session there. Its arrival in the home is the answer.
    [Test]
    public void Arrival_InTheInvitersHome_TellsTheInviterOnce() {
        player.Housing.InitNewHome("home", null);
        ChannelService otherServer = OtherServer(otherTest, other);
        playerTest.World.PlayerWarpRelay = request => otherServer.PlayerWarp(request, null!).GetAwaiter().GetResult();
        Invite(other.PlayerName);
        playerTest.TakeSent();
        HomeFieldManager home = HomeWithOwner();
        player.Field = home;
        other.Field = home;

        HomeHandler.AnswerInviteOnArrival(other);
        HomeHandler.AnswerInviteOnArrival(other);

        Assert.That(playerTest.TakeSent(), Is.EqualTo(new[] { Bytes(HomeInvitePacket.Result(HomeInvitePacket.InviteResult.Accepted, other.PlayerName)) }));
        // The answer the client sent after the move, had it arrived, is not told again.
        Accept(other, player.PlayerName, 1);
        Assert.That(playerTest.TakeSent(), Is.Empty);
    }

    // An owner may invite from outside the home (a set-up home is enough). The guest enters the home without them:
    // the World server names the owner's online character, and the accept goes to its server.
    [Test]
    public void Arrival_InTheHomeOfAnInviterElsewhere_TellsTheInviterThroughTheWorldOnce() {
        player.Housing.InitNewHome("home", null);
        ChannelService otherServer = OtherServer(otherTest, other);
        playerTest.World.PlayerWarpRelay = request => otherServer.PlayerWarp(request, null!).GetAwaiter().GetResult();
        Invite(other.PlayerName);
        playerTest.TakeSent();
        HomeFieldManager home = HomeWithOwner();
        home.Players.Clear();
        other.Field = home;
        ChannelService inviterServer = OtherServer(playerTest, player);
        otherTest.World.AccountInfoWorld = request => new PlayerInfoResponse {
            AccountId = request.AccountId,
            CharacterId = request.AccountId == player.AccountId ? player.CharacterId : 0,
            Channel = 1,
        };
        otherTest.World.PlayerWarpRelay = request => inviterServer.PlayerWarp(request, null!).GetAwaiter().GetResult();

        HomeHandler.AnswerInviteOnArrival(other).Wait();
        HomeHandler.AnswerInviteOnArrival(other).Wait();

        Assert.That(playerTest.TakeSent(), Is.EqualTo(new[] { Bytes(HomeInvitePacket.Result(HomeInvitePacket.InviteResult.Accepted, other.PlayerName)) }));
        PlayerWarpRequest sent = otherTest.World.PlayerWarps.First();
        Assert.That(sent.RequesterId, Is.EqualTo(other.CharacterId));
        Assert.That(sent.HomeInviteResult.InviterId, Is.EqualTo(player.CharacterId));
        Assert.That(sent.HomeInviteResult.Result, Is.EqualTo((int) HomeInvitePacket.InviteResult.Accepted));
    }

    // With the owner offline, or a World server that does not answer, the arrival tells nobody and nothing fails.
    [Test]
    public void Arrival_InTheHomeOfAnOfflineOwnerOrWithoutAWorld_TellsNobody() {
        player.Housing.InitNewHome("home", null);
        HomeFieldManager home = HomeWithOwner();
        home.Players.Clear();
        other.Field = home;

        HomeHandler.AnswerInviteOnArrival(other).Wait();
        Assert.That(otherTest.World.PlayerWarps, Is.Empty);

        otherTest.World.AccountInfoWorld = _ => throw new RpcException(new Status(StatusCode.Unavailable, "no world"));
        HomeHandler.AnswerInviteOnArrival(other).Wait();

        Assert.That(otherTest.World.PlayerWarps, Is.Empty);
        Assert.That(playerTest.TakeSent(), Is.Empty);
    }

    [Test]
    public void Arrival_WithoutALiveInviteOrInYourOwnHome_TellsNobody() {
        player.Housing.InitNewHome("home", null);
        HomeFieldManager home = HomeWithOwner();
        player.Field = home;
        other.Field = home;

        HomeHandler.AnswerInviteOnArrival(other);
        HomeHandler.AnswerInviteOnArrival(player);

        Assert.That(playerTest.TakeSent(), Is.Empty);
    }

    [Test]
    public void Accept_FromAnotherServerWithoutALiveInvite_TellsNobody() {
        player.Housing.InitNewHome("home", null);
        ChannelService otherServer = OtherServer(otherTest, player);
        playerTest.World.PlayerWarpRelay = request => otherServer.PlayerWarp(request, null!).GetAwaiter().GetResult();

        Accept(other, player.PlayerName, 1);

        Assert.That(playerTest.World.PlayerWarps.Single().HomeInviteResult.InviterId, Is.EqualTo(player.CharacterId));
        Assert.That(playerTest.TakeSent(), Is.Empty);
    }

    [TestCase((byte) 2)]
    [TestCase((byte) 5)]
    [TestCase((byte) 6)]
    public void Accept_EachAnswerCodeIsPassedOnAsIs(byte answer) {
        player.Housing.InitNewHome("home", null);
        Online(player, other);
        Invite(other.PlayerName);
        playerTest.TakeSent();

        Accept(other, player.PlayerName, answer);

        Assert.That(playerTest.TakeSent(), Is.EqualTo(new[] { Bytes(HomeInvitePacket.Result((HomeInvitePacket.InviteResult) answer, other.PlayerName)) }));
    }

    [Test]
    public void Accept_WithoutAnInviteOrWithAnUnknownCodeTellsNobody() {
        player.Housing.InitNewHome("home", null);
        Online(player, other);
        Accept(other, player.PlayerName, 1);
        Invite(other.PlayerName);
        playerTest.TakeSent();

        Accept(other, player.PlayerName, 3);
        Accept(other, "", 1);
        Accept(other, other.PlayerName, 1);
        Accept(other, "nobody", 1);

        Assert.That(playerTest.TakeSent(), Is.Empty);
    }

    [Test]
    public void Warp_ADeadPlayerGetsTheInvalidStateBox() {
        typeof(Maple2.Server.Game.Manager.ConfigManager).GetField("session", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(player.Config, player);
        typeof(Maple2.Server.Game.Model.FieldPlayer).GetProperty("IsDead")!.GetSetMethod(true)!.Invoke(player.Player, [true]);
        handler.Handle(player, TestGameSession.Packet(writer => writer.WriteByte(3)));

        Assert.That(player.Player.IsDead, Is.True);
        Assert.That(playerTest.TakeSent(), Is.EqualTo(new[] { Bytes(NoticePacket.MessageBox(StringCode.s_home_returnable_invalid_state)) }));
        Assert.That(playerTest.World.Moves, Is.Empty);
    }

    [Test]
    public void Warp_FromAMapThatIsNotReturnableGetsTheForbiddenBox() {
        playerTest.EnterMap(TestGameSession.Map(2000023, homeReturnable: false));

        handler.Handle(player, TestGameSession.Packet(writer => writer.WriteByte(3)));

        Assert.That(playerTest.TakeSent(), Is.EqualTo(new[] { Bytes(NoticePacket.MessageBox(StringCode.s_home_returnable_forbidden)) }));
    }

    [Test]
    public void Warp_InYourOwnHomeGetsTheSamePlaceBox() {
        player.Housing.InitNewHome("home", null);
        playerTest.EnterHome();
        playerTest.TakeSent();

        handler.Handle(player, TestGameSession.Packet(writer => writer.WriteByte(3)));

        Assert.That(playerTest.TakeSent(), Is.EqualTo(new[] { Bytes(NoticePacket.MessageBox(StringCode.s_home_returnable_forbidden_to_sameplace)) }));
    }

    [Test]
    public void Warp_ASetUpHomeMovesToItsMap() {
        player.Housing.InitNewHome("home", null);

        handler.Handle(player, TestGameSession.Packet(writer => writer.WriteByte(3)));

        Assert.That(playerTest.World.Moves, Has.Count.EqualTo(1));
        Assert.That(playerTest.World.Moves[0].MapId, Is.EqualTo(player.Player.Value.Home.Indoor.MapId));
    }

    [Test]
    public void Warp_ARefusedTemplateIdMovesNobody_AndAValidOneNamesTheHome() {
        handler.Handle(player, TestGameSession.Packet(writer => {
            writer.WriteByte(3);
            writer.WriteInt(7);
        }));
        Assert.That(playerTest.World.Moves, Is.Empty);
        Assert.That(player.Player.Value.Home.IsHomeSetup, Is.False);

        handler.Handle(player, TestGameSession.Packet(writer => {
            writer.WriteByte(3);
            writer.WriteInt(-1);
        }));

        Assert.That(player.Player.Value.Home.IsHomeSetup, Is.True);
        Assert.That(player.Player.Value.Home.Indoor.Name, Is.EqualTo(player.PlayerName));
        Assert.That(playerTest.World.Moves, Has.Count.EqualTo(1));
    }
}
