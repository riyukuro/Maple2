using System;
using System.Collections.Generic;
using System.Linq;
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

    private static (FieldWarLookup, FakeChannel) Lookup(int maxCount = 0) {
        var channels = new ChannelClientLookup();
        var channel = new FakeChannel();
        AddChannel(channels, 1, channel);
        var tables = (ServerTableMetadataStorage) RuntimeHelpers.GetUninitializedObject(typeof(ServerTableMetadataStorage));
        typeof(ServerTableMetadataStorage).GetField("constantsTable", Any)!
            .SetValue(tables, new Lazy<ConstantsTable>(() => new ConstantsTable(FieldWarInstanceEnterableDurationSeconds: 600)));
        typeof(ServerTableMetadataStorage).GetField("instanceFieldTable", Any)!
            .SetValue(tables, new Lazy<InstanceFieldTable>(() => new InstanceFieldTable(maxCount == 0 ? new Dictionary<int, InstanceFieldMetadata>()
                : new Dictionary<int, InstanceFieldMetadata> { [MapId] = Instance(maxCount) })));
        return (new FieldWarLookup(channels, tables), channel);
    }

    private static InstanceFieldMetadata Instance(int maxCount) {
        var instance = (InstanceFieldMetadata) RuntimeHelpers.GetUninitializedObject(typeof(InstanceFieldMetadata));
        return instance with { MaxCount = maxCount };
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

    // An arrival on the war's own map, the announce at a field enter and the war's close do not wait either: the
    // channel is asked outside the lock.
    [Test]
    public void ARoomBeingMade_HoldsNoArrivalAnnounceOrClose() {
        (FieldWarLookup lookup, FakeChannel channel) = Lookup();
        long uid = lookup.Open(new FieldWarMetadata(1, 1, 100, MapId, 0, 0), CloseTime);
        using var asked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        channel.OnGetField = () => {
            asked.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        Task<Maple2.Server.World.Service.FieldWarInfo?> join = Task.Run(() => lookup.Join(uid, 10));
        bool arrived, announced, closed;
        try {
            Assume.That(asked.Wait(TimeSpan.FromSeconds(10)), Is.True);
            arrived = Task.Run(() => lookup.Arrive(11, MapId, 1)).Wait(TimeSpan.FromSeconds(3));
            announced = Task.Run(() => lookup.Get(11)).Wait(TimeSpan.FromSeconds(3));
            closed = Task.Run(() => lookup.Close(uid)).Wait(TimeSpan.FromSeconds(3));
        } finally {
            release.Set();
            join.Wait(TimeSpan.FromSeconds(10));
        }

        Assert.Multiple(() => {
            Assert.That(arrived, Is.True);
            Assert.That(announced, Is.True);
            Assert.That(closed, Is.True);
            // The war closed before its room was there: nobody is sent to it.
            Assert.That(join.Result, Is.Null);
        });
    }

    // Joins at once still share one room up to the cap, and a repeated ask keeps its place; the join that had the
    // room made is not left without a place by the ones that waited.
    [Test]
    public void JoinsWhileARoomIsMade_ShareIt() {
        (FieldWarLookup lookup, FakeChannel channel) = Lookup(maxCount: 3);
        long uid = lookup.Open(new FieldWarMetadata(1, 1, 100, MapId, 0, 0), CloseTime);
        channel.OnGetField = () => Thread.Sleep(200);
        Task<Maple2.Server.World.Service.FieldWarInfo?>[] joins = Enumerable.Range(0, 6)
            .Select(i => Task.Factory.StartNew(() => lookup.Join(uid, 10 + i), TaskCreationOptions.LongRunning)).ToArray();
        Assert.That(Task.WaitAll(joins, TimeSpan.FromSeconds(20)), Is.True);

        Assert.That(channel.Rooms, Is.EqualTo(new[] { 100, 101 }));
        Assert.That(joins.GroupBy(join => join.Result?.RoomId).Select(room => (room.Key, room.Count())),
            Is.EquivalentTo(new (int?, int)[] { (100, 3), (101, 3) }));
        int kept = Enumerable.Range(0, 6).First(i => joins[i].Result!.RoomId == 101);
        Assert.That(lookup.Join(uid, 10 + kept)?.RoomId, Is.EqualTo(101));
        Assert.That(channel.Rooms, Has.Count.EqualTo(2));
    }

    // A room the channel could not make fails the joins that waited for it too, once; the next join asks again.
    [Test]
    public void ARoomThatIsNotMade_FailsTheWaitingJoins() {
        (FieldWarLookup lookup, FakeChannel channel) = Lookup();
        long uid = lookup.Open(new FieldWarMetadata(1, 1, 100, MapId, 0, 0), CloseTime);
        using var asked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int calls = 0;
        channel.OnGetField = () => {
            Interlocked.Increment(ref calls);
            asked.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            throw new RpcException(new Status(StatusCode.DeadlineExceeded, "late"));
        };
        Task<Maple2.Server.World.Service.FieldWarInfo?> first = Task.Run(() => lookup.Join(uid, 10));
        Assume.That(asked.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Task<Maple2.Server.World.Service.FieldWarInfo?> second = Task.Factory.StartNew(() => lookup.Join(uid, 11), TaskCreationOptions.LongRunning);
        Thread.Sleep(300);
        release.Set();
        Assert.That(Task.WaitAll([first, second], TimeSpan.FromSeconds(10)), Is.True);

        Assert.That(first.Result, Is.Null);
        Assert.That(second.Result, Is.Null);
        Assert.That(calls, Is.EqualTo(1));
        channel.OnGetField = null;
        Assert.That(lookup.Join(uid, 11)?.RoomId, Is.EqualTo(100));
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
