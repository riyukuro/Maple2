using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using ChannelPartyRequest = Maple2.Server.Channel.Service.PartyRequest;
using ChannelPartyResponse = Maple2.Server.Channel.Service.PartyResponse;

namespace Maple2.Server.Tests.World;

// The run of a party's room got its result (the channel's DungeonRoomEnded): the party's room flag is cleared when
// the party still has that room set, so the party can search for a room again instead of getting error 43.
public class PartyRoomEndTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const long Leader = 3001;
    private const long Member = 3002;
    private const int DungeonId = 100;
    private const int RoomId = 9001;

    private sealed class FakeChannel : ChannelClient {
        public readonly List<ChannelPartyRequest> Requests = [];

        public override ChannelPartyResponse Party(ChannelPartyRequest request, CallOptions options) {
            Requests.Add(request.Clone());
            return new ChannelPartyResponse();
        }
    }

    private TestGameSession test = null!;
    private FakeChannel channel = null!;
    private PlayerInfoLookup playerLookup = null!;
    private PartySearchLookup partySearch = null!;
    private PartyLookup lookup = null!;
    private WorldService world = null!;

    private static PlayerInfo Info(long characterId) {
        return new PlayerInfo(new CharacterInfo(characterId + 100, characterId, "p" + characterId, "", "", Gender.Male, Job.Newbie, 60), "",
            new AchievementInfo(), []) {
            Channel = 1,
        };
    }

    private static void AddChannel(ChannelClientLookup channels, int id, ChannelClient client) {
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object entry = Activator.CreateInstance(channelType, Any, null,
            [Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active"), id, false, new IPEndPoint(IPAddress.Loopback, 0), client, null, (ushort) 0, 0], null)!;
        var entries = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(channels)!;
        entries[id] = entry;
    }

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        var channels = new ChannelClientLookup();
        channel = new FakeChannel();
        AddChannel(channels, 1, channel);
        playerLookup = new PlayerInfoLookup(test.Storage, channels);
        var cache = (ConcurrentDictionary<long, PlayerInfo>) typeof(PlayerInfoLookup).GetField("cache", Any)!.GetValue(playerLookup)!;
        cache[Leader] = Info(Leader);
        cache[Member] = Info(Member);
        partySearch = new PartySearchLookup(channels);
        lookup = new PartyLookup(channels, playerLookup, partySearch, test.ServerTableMetadata);
        world = new WorldService(null!, null!, channels, playerLookup, null!, lookup, partySearch, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!);
    }

    [TearDown]
    public void TearDown() {
        lookup.Dispose();
        partySearch.Dispose();
        playerLookup.Dispose();
    }

    private PartyResponse Call(long requestorId, Action<PartyRequest> fill) {
        var request = new PartyRequest { RequestorId = requestorId };
        fill(request);
        channel.Requests.Clear();
        return world.Party(request, null!).GetAwaiter().GetResult();
    }

    // A party of the leader and one member whose leader set a room.
    private PartyManager PartyWithRoom(int roomId = RoomId) {
        Assert.That(lookup.Create(Leader, out int partyId, Info(Leader)), Is.EqualTo(PartyError.none));
        Assert.That(lookup.TryGet(partyId, out PartyManager? manager), Is.True);
        Assert.That(manager!.Join(Info(Member)), Is.EqualTo(PartyError.none));
        PartyResponse set = Call(Leader, request => request.SetDungeon = new PartyRequest.Types.SetDungeon {
            PartyId = partyId, DungeonId = DungeonId, DungeonRoomId = roomId, Set = true, MaxUsers = 4,
        });
        Assert.That(set.Error, Is.Zero);
        Assert.That(manager.Party.DungeonSet, Is.True);
        return manager;
    }

    private PartyResponse RoomEnded(int partyId, int roomId) =>
        Call(0, request => request.DungeonRoomEnded = new PartyRequest.Types.DungeonRoomEnded { PartyId = partyId, DungeonRoomId = roomId });

    private PartyResponse Search() =>
        lookup.SearchDungeonMatch(Leader, Info(Leader), 1, [new DungeonMatchRoom(200, 1, 4, false)]);

    [Test]
    public void APartyWhoseRoomEndedSearchesAgain() {
        PartyManager manager = PartyWithRoom();
        Assert.That(Search().Error, Is.EqualTo((int) PartyError.s_party_err_dungeon_match_another));

        Assert.That(RoomEnded(manager.Party.Id, RoomId).Error, Is.Zero);

        Party party = manager.Party;
        Assert.That((party.DungeonSet, party.DungeonId, party.DungeonLobbyRoomId), Is.EqualTo((false, 0, 0)));
        Assert.That(Search().Error, Is.Zero);
    }

    // Every member hears the room cleared, marked as a run end (no reset notice on the channel).
    [Test]
    public void TheMembersHearTheRoomClearedAsARunEnd() {
        PartyManager manager = PartyWithRoom();

        RoomEnded(manager.Party.Id, RoomId);

        ChannelPartyRequest[] sets = channel.Requests.Where(request => request.SetDungeon != null).ToArray();
        Assert.That(sets, Has.Length.EqualTo(1));
        Assert.That(sets[0].ReceiverIds, Is.EquivalentTo(new[] { Leader, Member }));
        Assert.That((sets[0].SetDungeon.Set, sets[0].SetDungeon.DungeonId, sets[0].SetDungeon.DungeonRoomId, sets[0].SetDungeon.RunEnded),
            Is.EqualTo((false, 0, 0, true)));
    }

    // The end of an older room leaves a newer room the leader set in the meantime.
    [Test]
    public void TheEndOfAnotherRoomLeavesTheSetRoom() {
        PartyManager manager = PartyWithRoom(RoomId + 1);

        Assert.That(RoomEnded(manager.Party.Id, RoomId).Error, Is.Zero);

        Assert.That((manager.Party.DungeonSet, manager.Party.DungeonLobbyRoomId), Is.EqualTo((true, RoomId + 1)));
        Assert.That(channel.Requests, Is.Empty);
    }

    [Test]
    public void AGonePartyIsNotFound() {
        Assert.That(RoomEnded(77, RoomId).Error, Is.EqualTo((int) PartyError.s_party_err_not_found));
    }
}
