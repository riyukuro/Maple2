using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using MigrateOutRequest = Maple2.Server.World.Service.MigrateOutRequest;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The channel change without a loading screen (bit 7, command 7): only a client that asked for it, on an open field,
// gets the word that its field stays; every other channel change is the original's, byte for byte.
public class SeamlessChannelTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly Vector3 Spot = new(150, -300, 75);

    private static TestGameSession Start(bool agreed = true, long inField = SeamlessChannelRules.MinFieldTime + 1000) {
        var test = new TestGameSession();
        GameSession session = test.Start();
        if (agreed) {
            typeof(Maple2.Server.Core.Network.Session).GetProperty(nameof(Maple2.Server.Core.Network.Session.Extensions))!
                .SetValue(session, ExtensionSet.Of(ServerExtension.SeamlessChannel));
        }
        session.Player.Position = Spot;
        session.Player.Rotation = new Vector3(0, 0, 90);
        typeof(GameSession).GetField("fieldEnteredAt", Any)!.SetValue(session, Environment.TickCount64 - inField);
        // What the field enter reads: the player's field and the field's instance row.
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(session.Player, session.Field);
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(session.Field,
            RuntimeHelpers.GetUninitializedObject(typeof(InstanceFieldMetadata)));
        test.TakeSent();
        return test;
    }

    private static void Ask(TestGameSession test, short channel, int mapId) {
        new Maple2.Server.Game.PacketHandlers.ExtensionHandler().Handle(test.Session, TestGameSession.Packet(writer => {
            writer.Write<ExtensionCommand>(ExtensionCommand.SeamlessChannel);
            writer.WriteShort(channel);
            writer.WriteInt(mapId);
        }));
    }

    private static List<byte[]> Change(TestGameSession test, short channel = 1) {
        new ChannelHandler { World = test.World }.Handle(test.Session, TestGameSession.Packet(writer => writer.WriteShort(channel)));
        return test.TakeSent();
    }

    private static SendOp[] Ops(IEnumerable<byte[]> packets) => packets.Select(TestGameSession.Op).ToArray();

    private static void IsTheOriginalsMove(TestGameSession test, List<byte[]> sent) {
        MigrateOutRequest move = test.World.Moves.Single();
        Assert.Multiple(() => {
            Assert.That(Ops(sent), Is.EqualTo(new[] { SendOp.GameToGame }));
            Assert.That(move.KeptField, Is.False);
            Assert.That(move.MapId, Is.Zero);
            Assert.That(new Vector3(move.PositionX, move.PositionY, move.PositionZ), Is.EqualTo(Vector3.Zero));
            Assert.That(test.Session.State, Is.EqualTo(SessionState.ChangeChannel));
        });
    }

    [Test]
    public void Asked_TheFieldStays_WithTheServersSpotAndFacing() {
        TestGameSession test = Start();
        int mapId = test.Session.Field!.MapId;
        Ask(test, 1, mapId);

        List<byte[]> sent = Change(test);

        MigrateOutRequest move = test.World.Moves.Single();
        Assert.Multiple(() => {
            Assert.That(Ops(sent), Is.EqualTo(new[] { SendOp.Extension, SendOp.GameToGame }));
            Assert.That(sent[0], Is.EqualTo(ExtensionPacket.SeamlessChannel(mapId).ToArray()));
            Assert.That(move.KeptField, Is.True);
            Assert.That(move.MapId, Is.EqualTo(mapId));
            Assert.That(new Vector3(move.PositionX, move.PositionY, move.PositionZ), Is.EqualTo(Spot));
            Assert.That(move.KeptRotation, Is.EqualTo(test.Session.Player.Rotation.Z));
            Assert.That(move.Channel, Is.EqualTo(1));
        });
    }

    [Test]
    public void NotAsked_IsTheOriginalsMove() {
        TestGameSession test = Start();
        IsTheOriginalsMove(test, Change(test));
    }

    [Test]
    public void AskedWithoutTheBit_IsTheOriginalsMove() {
        TestGameSession test = Start(agreed: false);
        Ask(test, 1, test.Session.Field!.MapId);
        IsTheOriginalsMove(test, Change(test));
    }

    [Test]
    public void AskedForAnotherMapOrChannel_IsTheOriginalsMove() {
        TestGameSession otherMap = Start();
        Ask(otherMap, 1, otherMap.Session.Field!.MapId + 1);
        IsTheOriginalsMove(otherMap, Change(otherMap));

        TestGameSession otherChannel = Start();
        Ask(otherChannel, 2, otherChannel.Session.Field!.MapId);
        IsTheOriginalsMove(otherChannel, Change(otherChannel));
    }

    // Going from channel to channel for a boss: without the loading screen this wait is what slows it.
    [Test]
    public void SoonAfterTheEntry_IsTheOriginalsMove() {
        TestGameSession test = Start(inField: 1000);
        Ask(test, 1, test.Session.Field!.MapId);
        IsTheOriginalsMove(test, Change(test));
    }

    // The request of a dead character is refused before (ChannelRules.CanChange); the save between the two takes time.
    [Test]
    public void DeadByTheEndOfTheSave_TheFieldDoesNotStay() {
        TestGameSession test = Start();
        int mapId = test.Session.Field!.MapId;
        long now = Environment.TickCount64;
        Assert.That(test.Session.KeepsField(mapId, now), Is.True);
        typeof(FieldPlayer).GetField("isDead", Any)!.SetValue(test.Session.Player, true);
        Assert.That(test.Session.KeepsField(mapId, now), Is.False);
    }

    // The ask goes with one request, also with a refused one.
    [Test]
    public void AnAskIsForOneRequest() {
        TestGameSession test = Start();
        Ask(test, 1, test.Session.Field!.MapId);
        test.Session.Player.InBattle = true;
        test.TakeSent();
        Assert.That(Change(test), Is.Empty);
        test.Session.Player.InBattle = false;
        test.TakeSent();
        IsTheOriginalsMove(test, Change(test));
    }

    [Test]
    public void AShortOrLongAskIsNone() {
        foreach (int extra in new[] { -1, 1 }) {
            TestGameSession test = Start();
            new Maple2.Server.Game.PacketHandlers.ExtensionHandler().Handle(test.Session, TestGameSession.Packet(writer => {
                writer.Write<ExtensionCommand>(ExtensionCommand.SeamlessChannel);
                writer.WriteShort(1);
                writer.WriteBytes(BitConverter.GetBytes(test.Session.Field!.MapId).Concat(new byte[1]).Take(4 + extra).ToArray());
            }));
            IsTheOriginalsMove(test, Change(test));
        }
    }

    [Test]
    public void TheTargetSaysTheFieldStays_RightBeforeTheFieldEnter() {
        TestGameSession test = Start();
        int mapId = test.Session.Field!.MapId;

        test.Session.SendFieldEnter((mapId, Spot));

        List<byte[]> sent = test.TakeSent();
        Assert.That(Ops(sent), Is.EqualTo(new[] { SendOp.Extension, SendOp.RequestFieldEnter }));
        Assert.That(sent[0], Is.EqualTo(ExtensionPacket.SeamlessChannel(mapId).ToArray()));
    }

    // Another map (a return field), another spot (a portal), no such move, or a client without the bit.
    [Test]
    public void TheTargetSaysNothing_WhenTheEntryIsAnother() {
        TestGameSession test = Start();
        int mapId = test.Session.Field!.MapId;
        foreach ((int, Vector3)? kept in new (int, Vector3)?[] { null, (mapId + 1, Spot), (mapId, Spot + Vector3.UnitZ), (mapId, Vector3.Zero) }) {
            test.Session.SendFieldEnter(kept);
            Assert.That(Ops(test.TakeSent()), Is.EqualTo(new[] { SendOp.RequestFieldEnter }), $"{kept}");
        }

        TestGameSession original = Start(agreed: false);
        original.Session.SendFieldEnter((mapId, Spot));
        Assert.That(Ops(original.TakeSent()), Is.EqualTo(new[] { SendOp.RequestFieldEnter }));
    }

    [Test]
    public void OnlyAnOpenFieldStays() {
        TestGameSession test = Start();
        FieldManager field = test.Session.Field!;
        Assert.That(SeamlessChannelRules.Leaves(field.MapId, field, Spot, SeamlessChannelRules.MinFieldTime), Is.True);
        Assert.That(SeamlessChannelRules.Leaves(field.MapId, field, Vector3.Zero, SeamlessChannelRules.MinFieldTime), Is.False);
        Assert.That(SeamlessChannelRules.Leaves(field.MapId, null, Spot, SeamlessChannelRules.MinFieldTime), Is.False);
        typeof(FieldManager).GetField("<FieldType>k__BackingField", Any)!.SetValue(field, FieldType.Dungeon);
        Assert.That(SeamlessChannelRules.Leaves(field.MapId, field, Spot, SeamlessChannelRules.MinFieldTime), Is.False);
        Assert.That(SeamlessChannelRules.Arrives(field.MapId, Spot, field, Spot), Is.False);
    }
}
