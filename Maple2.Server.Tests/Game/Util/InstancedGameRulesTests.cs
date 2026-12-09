using System;
using System.Collections;
using System.Net;
using System.Reflection;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.Tests.Game.Util;

// A server with an instanced-content Game server (channel 0) runs homes and dungeon rooms there; the player comes in
// from a channel of the list and goes back to it. A server without one moves exactly as before.
public class InstancedGameRulesTests {
    // On the instanced Game server, a portal or warp out of a home to a map of the list leaves the server; to an
    // instance field (another home) it stays.
    [Test]
    public void OnTheInstancedGame_AFieldChangeToAMapOfTheList_Migrates() {
        Assert.Multiple(() => {
            Assert.That(InstancedGameRules.FieldChangeMigrates(true, arrival: false, instanceField: false, roomId: 0), Is.True);
            Assert.That(InstancedGameRules.FieldChangeMigrates(true, arrival: false, instanceField: true, roomId: 0), Is.False);
        });
    }

    // The arrival the World sent here (a home, a room, or the return field of a room that closed meanwhile) and a
    // move into a room are opened on the instanced Game server: no move back and forth.
    [Test]
    public void OnTheInstancedGame_AnArrivalOrARoom_StaysHere() {
        Assert.Multiple(() => {
            Assert.That(InstancedGameRules.FieldChangeMigrates(true, arrival: true, instanceField: false, roomId: 0), Is.False);
            Assert.That(InstancedGameRules.FieldChangeMigrates(true, arrival: false, instanceField: false, roomId: 7), Is.False);
        });
    }

    // From the instanced Game server to a map of the list: the World is asked for the channel the player came from.
    // To an instance field, or with no channel recorded, nothing is asked: the World picks.
    [Test]
    public void OnTheInstancedGame_TheWayBackAsksForTheReturnChannel() {
        Assert.Multiple(() => {
            Assert.That(InstancedGameRules.ReturnChannelRequest(true, targetInstanced: false, returnChannel: 4), Is.EqualTo(4));
            Assert.That(InstancedGameRules.ReturnChannelRequest(true, targetInstanced: true, returnChannel: 4), Is.Null);
            Assert.That(InstancedGameRules.ReturnChannelRequest(true, targetInstanced: false, returnChannel: 0), Is.Null);
        });
    }

    // The return channel asked for is not exact: when it is gone the World gives the first active channel.
    [Test]
    public void AReturnChannelThatIsNotActive_GoesToTheFirstChannel() {
        Assert.Multiple(() => {
            Assert.That(WorldService.PickGameChannel(4, false, id => id is 1 or 4, id => id is 1 or 4, () => 1), Is.EqualTo(4));
            Assert.That(WorldService.PickGameChannel(4, false, id => id is 1, id => id is 1 or 4, () => 1), Is.EqualTo(1));
            Assert.That(WorldService.PickGameChannel(4, false, id => id is 1, id => id is 1, () => 1), Is.EqualTo(1));
        });
    }

    // A move into a home or a dungeon room records the channel the player is on; on the instanced Game server (a
    // dungeon entered from a home) the channel recorded on the way in is kept, not the instanced channel 0.
    [Test]
    public void TheReturnChannel_IsTheChannelOfTheList() {
        Assert.Multiple(() => {
            Assert.That(InstancedGameRules.ReturnChannelOnEntry(false, channel: 3, returnChannel: 0), Is.EqualTo(3));
            Assert.That(InstancedGameRules.ReturnChannelOnEntry(true, channel: 0, returnChannel: 3), Is.EqualTo(3));
        });
    }

    // No instanced Game server (one Game server, or channels only): no field change migrates, no channel is asked
    // for, and the return channel is the current one, as before.
    [Test]
    public void WithoutAnInstancedGame_MovesAreUnchanged() {
        Assert.Multiple(() => {
            Assert.That(InstancedGameRules.FieldChangeMigrates(false, arrival: false, instanceField: false, roomId: 0), Is.False);
            Assert.That(InstancedGameRules.FieldChangeMigrates(false, arrival: false, instanceField: true, roomId: 0), Is.False);
            Assert.That(InstancedGameRules.ReturnChannelRequest(false, targetInstanced: false, returnChannel: 4), Is.Null);
            Assert.That(InstancedGameRules.ReturnChannelRequest(false, targetInstanced: true, returnChannel: 4), Is.Null);
            Assert.That(InstancedGameRules.ReturnChannelOnEntry(false, channel: 2, returnChannel: 5), Is.EqualTo(2));
        });
    }

    // Dungeon rooms (solo, party, matched) are made, closed and asked about on the instanced channel while it is
    // active, else on the first channel.
    [Test]
    public void DungeonRooms_GoToTheInstancedChannelWhenActive() {
        Assert.Multiple(() => {
            Assert.That(ChannelClientLookup.PickRoomChannel(0, firstChannel: 1), Is.EqualTo(0));
            Assert.That(ChannelClientLookup.PickRoomChannel(null, firstChannel: 1), Is.EqualTo(1));
            Assert.That(ChannelClientLookup.PickRoomChannel(null, firstChannel: -1), Is.EqualTo(-1));
        });
    }

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class FakeChannel : ChannelClient;

    // Puts a channel in the lookup directly (Register would start the probe of its server).
    private static void AddChannel(ChannelClientLookup lookup, int id, bool instanced, string status) {
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        Type statusType = typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!;
        object channel = Activator.CreateInstance(channelType, Any, null,
            [Enum.Parse(statusType, status), id, instanced, new IPEndPoint(IPAddress.Loopback, 0), new FakeChannel(), null, (ushort) 0, 0], null)!;
        var channels = (IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(lookup)!;
        channels[id] = channel;
    }

    // A World with no active instanced channel (none registered, or one still starting) puts rooms on the first
    // channel, as before; with one active, rooms go there.
    [Test]
    public void RoomChannel_IsTheInstancedChannelOnlyWhileItIsActive() {
        var lookup = new ChannelClientLookup();
        Assert.That(lookup.RoomChannel(), Is.EqualTo(-1), "no channel");

        AddChannel(lookup, 1, false, "Active");
        Assert.That(lookup.RoomChannel(), Is.EqualTo(1), "a channel of the list only");

        AddChannel(lookup, 0, true, "Pending");
        Assert.That(lookup.RoomChannel(), Is.EqualTo(1), "the instanced channel still starting");

        AddChannel(lookup, 0, true, "Active");
        Assert.That(lookup.RoomChannel(), Is.EqualTo(0), "the instanced channel active");

        AddChannel(lookup, 0, true, "Inactive");
        Assert.That(lookup.RoomChannel(), Is.EqualTo(1), "the instanced channel gone again");
    }

    // A line for one channel sent from the instanced Game server goes to the channel the sender came from; from a
    // channel, or with no channel recorded, it stays on the sending server.
    [Test]
    public void AChannelLine_FromTheInstancedGame_GoesToTheReturnChannel() {
        Assert.Multiple(() => {
            Assert.That(InstancedGameRules.ChannelLineTarget(true, returnChannel: 3), Is.EqualTo((short) 3));
            Assert.That(InstancedGameRules.ChannelLineTarget(true, returnChannel: 0), Is.Null);
            Assert.That(InstancedGameRules.ChannelLineTarget(false, returnChannel: 3), Is.Null);
        });
    }
}
