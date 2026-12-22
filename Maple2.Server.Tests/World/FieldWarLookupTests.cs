using System;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Metadata;
using Maple2.Server.Channel.Service;
using Maple2.Server.World.Containers;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.Tests.World;

// A character joins a field war once (FieldWarLookup): a repeat enter (from the new session after a move out of a
// room) gets no room, and the field-enter announce no longer finds the war for that character.
public class FieldWarLookupTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int MapId = 2020061;
    // A made-up close time.
    private static readonly DateTimeOffset CloseTime = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    // A channel that makes room 100, 101, ... for each GetField.
    private sealed class FakeChannel : ChannelClient {
        public readonly List<int> Rooms = [];
        // Called at each GetField, before the room is made.
        public Action? OnGetField;

        public override TimeEventResponse TimeEvent(TimeEventRequest request, CallOptions options) {
            if (request.GetField == null) {
                return new TimeEventResponse();
            }
            OnGetField?.Invoke();
            int roomId = 100 + Rooms.Count;
            Rooms.Add(roomId);
            return new TimeEventResponse {
                Field = new Maple2.Server.Channel.Service.FieldInfo {
                    MapId = request.GetField.MapId,
                    RoomId = roomId,
                },
            };
        }
    }

    private static void AddChannel(ChannelClientLookup lookup, int id, ChannelClient client) {
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object channel = Activator.CreateInstance(channelType, Any, null,
            [Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active"), id, false, new IPEndPoint(IPAddress.Loopback, 0), client, null, (ushort) 0, 0], null)!;
        var channels = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(lookup)!;
        channels[id] = channel;
    }

    private static (FieldWarLookup, FakeChannel) Lookup() {
        var channels = new ChannelClientLookup();
        var channel = new FakeChannel();
        AddChannel(channels, 1, channel);
        var tables = (ServerTableMetadataStorage) RuntimeHelpers.GetUninitializedObject(typeof(ServerTableMetadataStorage));
        typeof(ServerTableMetadataStorage).GetField("constantsTable", Any)!
            .SetValue(tables, new Lazy<ConstantsTable>(() => new ConstantsTable(FieldWarInstanceEnterableDurationSeconds: 600)));
        typeof(ServerTableMetadataStorage).GetField("instanceFieldTable", Any)!
            .SetValue(tables, new Lazy<InstanceFieldTable>(() => new InstanceFieldTable(new Dictionary<int, InstanceFieldMetadata>())));
        return (new FieldWarLookup(channels, tables), channel);
    }

    [Test]
    public void Join_OncePerCharacter() {
        (FieldWarLookup lookup, FakeChannel channel) = Lookup();
        long uid = lookup.Open(new FieldWarMetadata(1, 1, 100, MapId, 0, 0), CloseTime);

        Assert.That(lookup.Get(10)?.EventId, Is.EqualTo(uid));
        Assert.That(lookup.Join(uid, 10)?.RoomId, Is.EqualTo(100));
        lookup.Arrive(10, MapId, 100);
        // The same character again (a new session after the room sent it out): no room, no new room made.
        Assert.That(lookup.Join(uid, 10), Is.Null);
        Assert.That(channel.Rooms, Is.EqualTo(new[] { 100 }));
        // Another character still joins the open room.
        Assert.That(lookup.Join(uid, 11)?.RoomId, Is.EqualTo(100));
    }

    [Test]
    public void Get_SkipsACharacterThatJoined() {
        (FieldWarLookup lookup, _) = Lookup();
        long uid = lookup.Open(new FieldWarMetadata(1, 1, 100, MapId, 0, 0), CloseTime);
        lookup.Join(uid, 10);
        lookup.Arrive(10, MapId, 100);

        Assert.That(lookup.Get(10), Is.Null);
        Assert.That(lookup.Get(11)?.EventId, Is.EqualTo(uid));
    }

    // The debug command's opening: refused while a war is open, the open war kept; allowed again once it closed.
    [Test]
    public void TryOpen_WhileAWarIsOpen_OpensNothing() {
        (FieldWarLookup lookup, _) = Lookup();
        long? first = lookup.TryOpen(new FieldWarMetadata(1, 1, 100, MapId, 0, 0), CloseTime);
        Assert.That(first, Is.Not.Null);

        Assert.That(lookup.TryOpen(new FieldWarMetadata(2, 1, 100, MapId, 0, 0), CloseTime), Is.Null);
        Assert.That(lookup.Get(10)?.EventId, Is.EqualTo(first));
        Assert.That(lookup.Get(10)?.FieldWarId, Is.EqualTo(1));
        lookup.Close(first!.Value);
        Assert.That(lookup.TryOpen(new FieldWarMetadata(2, 1, 100, MapId, 0, 0), CloseTime), Is.Not.Null);
    }

    // A new war (a new uid) takes every character again.
    [Test]
    public void NextWar_TakesTheCharacterAgain() {
        (FieldWarLookup lookup, _) = Lookup();
        long first = lookup.Open(new FieldWarMetadata(1, 1, 100, MapId, 0, 0), CloseTime);
        lookup.Join(first, 10);
        lookup.Close(first);
        long second = lookup.Open(new FieldWarMetadata(1, 1, 100, MapId, 0, 0), CloseTime);

        Assert.That(lookup.Join(first, 10), Is.Null);
        Assert.That(lookup.Get(10)?.EventId, Is.EqualTo(second));
        Assert.That(lookup.Join(second, 10)?.RoomId, Is.EqualTo(101));
    }

    // The announce id is the war's close time in unix seconds; a second war closing in the same second takes the next id.
    [Test]
    public void Open_IdIsTheCloseTimeInSeconds() {
        (FieldWarLookup lookup, _) = Lookup();
        long first = lookup.Open(new FieldWarMetadata(1, 1, 100, MapId, 0, 0), CloseTime);
        long second = lookup.Open(new FieldWarMetadata(1, 1, 100, MapId, 0, 0), CloseTime);

        Assert.That(first, Is.EqualTo(CloseTime.ToUnixTimeSeconds()));
        Assert.That(second, Is.EqualTo(first + 1));
    }

    // A character whose move to the war was refused or lost never arrived: the war is announced to it again and it
    // joins the same room. Before, the join alone counted, and the war was closed to that character.
    [Test]
    public void Join_WithoutArriving_CanJoinAgain() {
        (FieldWarLookup lookup, FakeChannel channel) = Lookup();
        long uid = lookup.Open(new FieldWarMetadata(1, 1, 100, MapId, 0, 0), CloseTime);
        lookup.Join(uid, 10);

        Assert.That(lookup.Get(10)?.EventId, Is.EqualTo(uid));
        Assert.That(lookup.Join(uid, 10)?.RoomId, Is.EqualTo(100));
        Assert.That(channel.Rooms, Is.EqualTo(new[] { 100 }));
    }

    // A field entry on another map does not wait for a war room the channel is still making. Before, each one waited
    // for the lock the join holds during the call.
    [Test]
    public void ArrivingElsewhere_DoesNotWaitForARoomBeingMade() {
        (FieldWarLookup lookup, FakeChannel channel) = Lookup();
        long uid = lookup.Open(new FieldWarMetadata(1, 1, 100, MapId, 0, 0), CloseTime);
        using var asked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        channel.OnGetField = () => {
            asked.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        Task join = Task.Run(() => lookup.Join(uid, 10));
        bool arrived;
        try {
            Assume.That(asked.Wait(TimeSpan.FromSeconds(10)), Is.True);
            arrived = Task.Run(() => lookup.Arrive(11, 2000001, 1)).Wait(TimeSpan.FromSeconds(3));
        } finally {
            release.Set();
            join.Wait(TimeSpan.FromSeconds(10));
        }

        Assert.That(arrived, Is.True);
    }

    // Only an arrival in a room of the war counts.
    [TestCase(MapId, 555)]
    [TestCase(2000001, 100)]
    public void ArrivingElsewhere_IsNotJoining(int mapId, int roomId) {
        (FieldWarLookup lookup, _) = Lookup();
        long uid = lookup.Open(new FieldWarMetadata(1, 1, 100, MapId, 0, 0), CloseTime);
        lookup.Join(uid, 10);
        lookup.Arrive(10, mapId, roomId);

        Assert.That(lookup.Join(uid, 10)?.RoomId, Is.EqualTo(100));
    }
}
