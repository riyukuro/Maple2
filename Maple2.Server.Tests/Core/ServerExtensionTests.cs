using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.Tests.Login;
using Maple2.Server.World.Service;
using GameExtensionHandler = Maple2.Server.Game.PacketHandlers.ExtensionHandler;
using GameVersionHandler = Maple2.Server.Game.PacketHandlers.ResponseVersionHandler;
using LoginExtensionHandler = Maple2.Server.Login.PacketHandlers.ExtensionHandler;
using ServerEnterHandler = Maple2.Server.Login.PacketHandlers.ServerEnterHandler;
using LoginVersionHandler = Maple2.Server.Login.PacketHandlers.ResponseVersionHandler;

namespace Maple2.Server.Tests.Core;

// The extension handshake (Network/ServerExtensions.cs): the hello offers the extensions after the 19 bytes every
// client reads, a client with extensions answers with its own block after ResponseVersion, and only the extensions
// both named are on. The original client's packets get nothing beyond the retail ones.
[NonParallelizable] // Target.ServerExtensions is process wide
public class ServerExtensionTests {
    private const int RetailHelloSize = 19;

    [TearDown]
    public void TearDown() {
        Target.ServerExtensions = true;
    }

    // The original client's ResponseVersion (CNetworkService::SendResponseVersion): int version, short feature level,
    // short region; nothing after it.
    private static void RetailVersion(ByteWriter writer) {
        writer.WriteInt((int) Session.VERSION);
        writer.WriteShort(47);
        writer.WriteShort(0);
    }

    // What a login connection offers with the default settings.
    private static readonly ExtensionSet LoginOffer = ExtensionSet.Implemented.Union(ExtensionSet.Of(ServerExtension.Register));

    private static IByteReader VersionWithBlock(ulong bits) => TestGameSession.Packet(writer => {
        RetailVersion(writer);
        ExtensionBlock.Write(writer, new ExtensionSet(bits));
    });

    private static List<byte[]> ExtensionPackets(List<byte[]> sent) => sent.Where(packet => TestGameSession.Op(packet) == SendOp.Extension).ToList();

    [Test]
    public void TheHelloKeepsItsRetailStartAndAppendsTheOffer() {
        var test = new TestLoginSession();
        LoginSession session = test.Start();
        Target.ServerExtensions = false;
        byte[] retail = session.WriteHello().ToArray();
        Target.ServerExtensions = true;
        byte[] offered = session.WriteHello().ToArray();

        var reader = new ByteReader(offered, RetailHelloSize);
        Assert.Multiple(() => {
            Assert.That(retail, Has.Length.EqualTo(RetailHelloSize));
            Assert.That(offered.Take(RetailHelloSize), Is.EqualTo(retail));
            Assert.That(ExtensionBlock.TryRead(reader, out ExtensionSet offer), Is.True);
            Assert.That(offer, Is.EqualTo(LoginOffer));
            Assert.That(offer.Has(ServerExtension.ChannelLoad), Is.True);
            Assert.That(reader.Available, Is.Zero);
            Assert.That(session.ExtensionsOffered, Is.EqualTo(LoginOffer));
        });
        session.Dispose();
    }

    // The original client's login: the 19-byte hello it reads is the retail one, its ResponseVersion turns nothing on,
    // it is asked to log in as before, and the server list comes with no extension packet.
    [Test]
    public void TheOriginalClientsLoginGetsNoExtension() {
        var test = new TestLoginSession();
        test.World.ChannelOnline = 50;
        LoginSession session = test.Start();
        session.WriteHello();
        test.TakeSent();

        new LoginVersionHandler().Handle(session, TestGameSession.Packet(RetailVersion));
        List<byte[]> afterVersion = test.TakeSent();
        session.ListServers(test.AccountId, sendChannelLoad: true);
        new LoginExtensionHandler().Handle(session, TestGameSession.Packet(writer => writer.WriteByte((byte) ExtensionCommand.ChannelLoad)));

        Assert.Multiple(() => {
            Assert.That(session.Extensions.IsEmpty, Is.True);
            Assert.That(afterVersion.Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(RequestPacket.Login().ToArray()) }));
            Assert.That(ExtensionPackets(test.TakeSent()), Is.Empty);
        });
        session.Dispose();
    }

    // A client that asked gets the agreed set, and the channel load with the server list. Bits the server does not
    // have, a longer bit array and a later block version's extra fields are ignored.
    [TestCase(1UL, (ushort) 1)]
    [TestCase(0xFFFF_FFFF_FFFF_FFFFUL, (ushort) 1)]
    [TestCase(1UL, (ushort) 2)]
    public void AClientThatAskedGetsTheChannelLoad(ulong bits, ushort blockVersion) {
        var test = new TestLoginSession();
        test.World.ChannelOnline = 50;
        LoginSession session = test.Start();
        session.WriteHello();
        test.TakeSent();

        new LoginVersionHandler().Handle(session, TestGameSession.Packet(writer => {
            RetailVersion(writer);
            writer.Write<uint>(ExtensionBlock.Magic);
            writer.Write<ushort>(blockVersion);
            writer.Write<ushort>(10);
            for (int i = 0; i < 10; i++) {
                writer.WriteByte(i < 8 ? (byte) (bits >> (i * 8)) : (byte) 0xFF);
            }
            writer.WriteInt(1234); // a later version's field after the bits
        }));
        test.TakeSent();
        session.ListServers(test.AccountId, sendChannelLoad: true);

        byte[] load = ExtensionPackets(test.TakeSent()).Single();
        var reader = new ByteReader(load, 2);
        Assert.Multiple(() => {
            Assert.That(session.Extensions, Is.EqualTo(bits == ulong.MaxValue ? LoginOffer : ExtensionSet.Of(ServerExtension.ChannelLoad)));
            Assert.That(reader.Read<ExtensionCommand>(), Is.EqualTo(ExtensionCommand.ChannelLoad));
            Assert.That(reader.Read<ushort>(), Is.EqualTo(1));
            Assert.That(reader.ReadShort(), Is.EqualTo(1));
            Assert.That(reader.ReadByte(), Is.EqualTo(ServerListPacket.TrafficPercent(50, 1, Target.ChannelCapacity)));
            Assert.That(reader.Available, Is.Zero);
        });
        session.Dispose();
    }

    // A block the server cannot read (another magic, cut short, no bit it has) or a hello sent without an offer turns
    // nothing on.
    [TestCase(false, 0x1234_5678U, 1UL)]
    [TestCase(false, ExtensionBlock.Magic, 0UL)]
    [TestCase(false, ExtensionBlock.Magic, 2UL)]
    [TestCase(true, ExtensionBlock.Magic, 1UL)]
    public void AnUnreadableOrUnofferedRequestTurnsNothingOn(bool extensionsOff, uint magic, ulong bits) {
        var test = new TestLoginSession();
        test.World.ChannelOnline = 50;
        LoginSession session = test.Start();
        Target.ServerExtensions = !extensionsOff;
        session.WriteHello();
        test.TakeSent();

        new LoginVersionHandler().Handle(session, TestGameSession.Packet(writer => {
            RetailVersion(writer);
            writer.Write<uint>(magic);
            writer.Write<ushort>(1);
            writer.Write<ushort>(1);
            writer.WriteByte((byte) bits);
        }));
        test.TakeSent();
        session.ListServers(test.AccountId, sendChannelLoad: true);

        Assert.Multiple(() => {
            Assert.That(session.Extensions.IsEmpty, Is.True);
            Assert.That(ExtensionPackets(test.TakeSent()), Is.Empty);
        });
        session.Dispose();
    }

    [Test]
    public void ABlockCutShortReadsAsNone() {
        var writer = new ByteWriter();
        writer.Write<uint>(ExtensionBlock.Magic);
        writer.Write<ushort>(1);
        writer.Write<ushort>(4);
        writer.WriteByte(1);
        var reader = new ByteReader(writer.ToArray(), 0);

        Assert.Multiple(() => {
            Assert.That(ExtensionBlock.TryRead(reader, out ExtensionSet set), Is.False);
            Assert.That(set.IsEmpty, Is.True);
        });
    }

    [TestCase(0UL, new byte[] { 0x4D, 0x32, 0x45, 0x58, 1, 0, 1, 0, 0 })]
    [TestCase(1UL, new byte[] { 0x4D, 0x32, 0x45, 0x58, 1, 0, 1, 0, 1 })]
    [TestCase(0x201UL, new byte[] { 0x4D, 0x32, 0x45, 0x58, 1, 0, 2, 0, 1, 2 })]
    public void TheBlockLayout(ulong bits, byte[] expected) {
        var writer = new ByteWriter();
        ExtensionBlock.Write(writer, new ExtensionSet(bits));
        ExtensionBlock.TryRead(new ByteReader(writer.ToArray(), 0), out ExtensionSet read);

        Assert.Multiple(() => {
            Assert.That(writer.ToArray(), Is.EqualTo(expected));
            Assert.That(ExtensionBlock.Size(new ExtensionSet(bits)), Is.EqualTo(expected.Length));
            Assert.That(read.Bits, Is.EqualTo(bits));
        });
    }

    // A game connection: the minimap's and system menu's ask is answered at most once a second, and only when the
    // connection agreed on it; an unknown command is dropped.
    [Test]
    public void AGameConnectionAnswersTheAskOncePerWait() {
        var test = new TestGameSession();
        test.World.ChannelOnline.AddRange([200, 0]);
        GameSession session = test.Start();
        var handler = new GameExtensionHandler();
        IByteReader Ask() => TestGameSession.Packet(writer => writer.WriteByte((byte) ExtensionCommand.ChannelLoad));
        test.TakeSent();

        handler.Handle(session, Ask());
        List<byte[]> notAgreed = ExtensionPackets(test.TakeSent());

        session.WriteHello();
        new GameVersionHandler().Handle(session, VersionWithBlock(1));
        test.TakeSent();
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(0xEE)));
        List<byte[]> unknown = ExtensionPackets(test.TakeSent());
        handler.Handle(session, Ask());
        List<byte[]> first = ExtensionPackets(test.TakeSent());
        handler.Handle(session, Ask());
        List<byte[]> again = ExtensionPackets(test.TakeSent());

        var reader = new ByteReader(first.Single(), 3);
        Assert.Multiple(() => {
            Assert.That(notAgreed, Is.Empty);
            Assert.That(unknown, Is.Empty);
            Assert.That(again, Is.Empty);
            Assert.That(reader.Read<ushort>(), Is.EqualTo(2));
            Assert.That((reader.ReadShort(), reader.ReadByte()), Is.EqualTo(((short) 1, (byte) 100)));
            Assert.That((reader.ReadShort(), reader.ReadByte()), Is.EqualTo(((short) 2, (byte) 0)));
        });
    }

    // The movement copies and the resume are of game connections only: a login connection does not offer them.
    [Test]
    public void OnlyAGameConnectionOffersRemoteMotion() {
        GameSession game = new TestGameSession().Start();
        game.WriteHello();
        var loginTest = new TestLoginSession();
        LoginSession login = loginTest.Start();
        login.WriteHello();

        Assert.Multiple(() => {
            Assert.That(game.ExtensionsOffered, Is.EqualTo(ExtensionSet.Of(
                ServerExtension.ChannelLoad, ServerExtension.RemoteMotion, ServerExtension.SessionResume, ServerExtension.PacketCompression,
                ServerExtension.SeamlessChannel, ServerExtension.BalanceTables, ServerExtension.DesignLabScript, ServerExtension.ServerRestart,
                ServerExtension.ServerRates)));
            Assert.That(login.ExtensionsOffered.Has(ServerExtension.RemoteMotion), Is.False);
            Assert.That(login.ExtensionsOffered.Has(ServerExtension.PacketCompression), Is.False);
            Assert.That(login.ExtensionsOffered.Has(ServerExtension.SessionResume), Is.False);
            Assert.That(login.ExtensionsOffered.Has(ServerExtension.ServerRates), Is.False);
        });
        login.Dispose();
    }

    // A World without the per-channel counts (older than them): no answer, so the lists stay as they are.
    [Test]
    public void AWorldWithoutCountsSendsNoLoad() {
        var response = new ChannelsResponse { Channels = { 1, 2 }, Online = 5 };

        Assert.That(ExtensionPacket.ChannelLoad(response, Target.ChannelCapacity), Is.Null);
    }

    [Test]
    public void TheChannelLoadTurnWaits() {
        var test = new TestLoginSession();
        LoginSession session = test.Start();

        Assert.Multiple(() => {
            Assert.That(session.TakeChannelLoadTurn(5000), Is.True);
            Assert.That(session.TakeChannelLoadTurn(5000 + Session.ChannelLoadWait - 1), Is.False);
            Assert.That(session.TakeChannelLoadTurn(5000 + Session.ChannelLoadWait), Is.True);
        });
        session.Dispose();
    }

    // The load goes with the server list login's list only: the list sent at ServerEnter (back to the character list)
    // has no channel to pick, so a client that agreed gets no load with it.
    [Test]
    public void OnlyTheServerListLoginsListSendsTheLoad() {
        var test = new TestLoginSession();
        test.World.ChannelOnline = 50;
        LoginSession session = test.Start();
        session.WriteHello();
        new LoginVersionHandler().Handle(session, VersionWithBlock(1));
        test.TakeSent();

        new ServerEnterHandler().Handle(session, TestGameSession.Packet(writer => writer.WriteInt(1)));
        List<byte[]> atServerEnter = test.TakeSent();
        session.ListServers(test.AccountId, sendChannelLoad: true);
        List<byte[]> atServerList = test.TakeSent();

        Assert.Multiple(() => {
            Assert.That(session.Extensions.Has(ServerExtension.ChannelLoad), Is.True);
            Assert.That(atServerEnter.Select(TestGameSession.Op), Does.Contain(SendOp.ServerList));
            Assert.That(ExtensionPackets(atServerEnter), Is.Empty);
            Assert.That(ExtensionPackets(atServerList), Has.Count.EqualTo(1));
        });
        session.Dispose();
    }

    // An ask waits at most ChannelsDeadline for the World on a login and on a game connection: it is answered on the
    // packet thread, and a World slow to answer must not hold the session for a word beside the channel.
    [Test]
    public void AnAskWaitsForTheWorldOnlyBriefly() {
        var login = new TestLoginSession();
        login.World.ChannelOnline = 50;
        LoginSession loginSession = login.Start();
        loginSession.WriteHello();
        new LoginVersionHandler().Handle(loginSession, VersionWithBlock(1));
        new LoginExtensionHandler().Handle(loginSession, TestGameSession.Packet(writer => writer.WriteByte((byte) ExtensionCommand.ChannelLoad)));
        DateTime loginLatest = DateTime.UtcNow.Add(LoginExtensionHandler.ChannelsDeadline);

        var game = new TestGameSession();
        game.World.ChannelOnline.AddRange([200, 0]);
        GameSession gameSession = game.Start();
        gameSession.WriteHello();
        new GameVersionHandler().Handle(gameSession, VersionWithBlock(1));
        new GameExtensionHandler().Handle(gameSession, TestGameSession.Packet(writer => writer.WriteByte((byte) ExtensionCommand.ChannelLoad)));
        DateTime gameLatest = DateTime.UtcNow.Add(GameExtensionHandler.ChannelsDeadline);

        Assert.Multiple(() => {
            Assert.That(ExtensionPackets(login.TakeSent()), Has.Count.EqualTo(1));
            Assert.That(ExtensionPackets(game.TakeSent()), Has.Count.EqualTo(1));
            Assert.That(LoginExtensionHandler.ChannelsDeadline, Is.LessThanOrEqualTo(TimeSpan.FromSeconds(1)));
            Assert.That(login.World.ChannelsDeadline, Is.Not.Null);
            Assert.That(login.World.ChannelsDeadline, Is.LessThanOrEqualTo(loginLatest));
            Assert.That(game.World.ChannelsDeadline, Is.Not.Null);
            Assert.That(game.World.ChannelsDeadline, Is.LessThanOrEqualTo(gameLatest));
        });
        loginSession.Dispose();
    }

    // The World counts the characters of each listed channel, in the list's order.
    [Test]
    public void TheWorldCountsEachChannel() {
        short[] players = [1, 1, 2, 3, -1];

        Assert.That(WorldService.OnlinePerChannel(players, [2, 1, 4]), Is.EqualTo(new[] { 1, 2, 0 }));
    }
}
