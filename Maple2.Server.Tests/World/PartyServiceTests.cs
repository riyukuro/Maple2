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
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using ChannelPartyRequest = Maple2.Server.Channel.Service.PartyRequest;
using ChannelPartyResponse = Maple2.Server.Channel.Service.PartyResponse;

namespace Maple2.Server.Tests.World;

// The World's party create, invite, invite answer and leader change (Party 1, 2, 3, 0x11) through
// WorldService.Party as a channel calls it: who may invite, the invite the invitee answers, and what the members hear.
public class PartyServiceTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class FakeChannel : ChannelClient {
        public readonly List<ChannelPartyRequest> Requests = [];
        public int InviteAnswer;
        public bool Throw;
        public Action<ChannelPartyRequest>? OnParty;

        public readonly List<PartySearchRequest> Searches = [];

        public override PartySearchResponse PartySearch(PartySearchRequest request, CallOptions options) {
            Searches.Add(request.Clone());
            return new PartySearchResponse();
        }

        public override ChannelPartyResponse Party(ChannelPartyRequest request, CallOptions options) {
            Requests.Add(request.Clone());
            OnParty?.Invoke(request);
            if (Throw) {
                throw new RpcException(new Status(StatusCode.Unavailable, "channel down"));
            }
            return new ChannelPartyResponse { Error = request.Invite != null ? InviteAnswer : 0 };
        }
    }

    private TestGameSession test = null!;
    private FakeChannel channel = null!;
    private FakeChannel otherChannel = null!;
    private PlayerInfoLookup playerLookup = null!;
    private PartySearchLookup partySearch = null!;
    private PartyLookup lookup = null!;
    private WorldService world = null!;
    private const long Leader = 2001;
    private const long Guest = 2002;
    private const long Third = 2003;
    private const long Fourth = 2004;

    private static PlayerInfo Info(long characterId, string name) {
        return new PlayerInfo(new CharacterInfo(characterId + 100, characterId, name, "", "", Gender.Male, Job.Newbie, 60), "",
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
        otherChannel = new FakeChannel();
        AddChannel(channels, 2, otherChannel);
        playerLookup = new PlayerInfoLookup(test.Storage, channels);
        var cache = (ConcurrentDictionary<long, PlayerInfo>) typeof(PlayerInfoLookup).GetField("cache", Any)!.GetValue(playerLookup)!;
        cache[Leader] = Info(Leader, "Leader");
        cache[Guest] = Info(Guest, "Guest");
        cache[Third] = Info(Third, "Third");
        cache[Fourth] = Info(Fourth, "Fourth");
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

    private int Create() {
        PartyResponse response = Call(Leader, request => request.Create = new PartyRequest.Types.Create());
        Assert.That(response.Error, Is.Zero);
        return response.Party.Id;
    }

    private PartyResponse Invite(int partyId, long requestorId, long receiverId) =>
        Call(requestorId, request => request.Invite = new PartyRequest.Types.Invite { PartyId = partyId, ReceiverId = receiverId });

    private PartyResponse Respond(int partyId, long characterId, PartyInviteResponse reply) =>
        Call(characterId, request => request.RespondInvite = new PartyRequest.Types.RespondInvite { PartyId = partyId, Reply = (int) reply });

    [Test]
    public void Create_TheRequesterLeads() {
        int partyId = Create();

        Assert.That(lookup.TryGet(partyId, out PartyManager? manager), Is.True);
        Assert.That((manager!.Party.LeaderCharacterId, manager.Party.LeaderName), Is.EqualTo((Leader, "Leader")));
        Assert.That(manager.Party.Members.Keys, Is.EqualTo(new[] { Leader }));
    }

    // The leader's invite goes to the invitee's channel with the sender; an accept joins the party and the members
    // hear the new member.
    [Test]
    public void Invite_ThenAccept_Joins() {
        int partyId = Create();

        Assert.That(Invite(partyId, Leader, Guest).Error, Is.Zero);
        ChannelPartyRequest sent = channel.Requests.Single();
        Assert.That((sent.ReceiverIds.Single(), sent.Invite.SenderId, sent.Invite.SenderName), Is.EqualTo((Guest, Leader, "Leader")));
        // The answer holds the party: the inviter's channel sets a party made for the invite from it.
        Assert.That(Invite(partyId, Leader, Third).Party?.Id, Is.EqualTo(partyId));

        PartyResponse joined = Respond(partyId, Guest, PartyInviteResponse.Accept);

        Assert.That(joined.Error, Is.Zero);
        Assert.That(joined.Party.Members.Select(member => member.CharacterId), Is.EquivalentTo(new[] { Leader, Guest }));
        Assert.That(channel.Requests.Single(request => request.AddMember != null).AddMember.CharacterId, Is.EqualTo(Guest));
    }

    // A rejection is told to the members with its reply; the invite is used up, so a later accept is refused.
    [Test]
    public void Invite_ThenReject_TellsTheMembers() {
        int partyId = Create();
        Invite(partyId, Leader, Guest);

        PartyResponse rejected = Respond(partyId, Guest, PartyInviteResponse.RejectInvite);

        Assert.That((rejected.Error, rejected.PartyId), Is.EqualTo((0, partyId)));
        ChannelPartyRequest reply = channel.Requests.Single();
        Assert.That((reply.InviteReply.Name, reply.InviteReply.Reply), Is.EqualTo(("Guest", (int) PartyInviteResponse.RejectInvite)));
        Assert.That(Respond(partyId, Guest, PartyInviteResponse.Accept).Error, Is.EqualTo((int) PartyError.s_party_err_cannot_invite));
        Assert.That(lookup.TryGet(partyId, out PartyManager? manager) && manager!.Party.Members.ContainsKey(Guest), Is.False);
    }

    // Not a member, a member who is not the leader, a player already in, an unknown player, an unknown party, and
    // the invitee's channel refusing (its own answer is passed on).
    [Test]
    public void Invite_Refusals() {
        int partyId = Create();
        Invite(partyId, Leader, Guest);
        Respond(partyId, Guest, PartyInviteResponse.Accept);

        Assert.Multiple(() => {
            Assert.That(Invite(partyId, Third, Third).Error, Is.EqualTo((int) PartyError.s_party_err_not_exist));
            Assert.That(Invite(partyId, Guest, Third).Error, Is.EqualTo((int) PartyError.s_party_err_not_chief));
            Assert.That(Invite(partyId, Leader, Guest).Error, Is.EqualTo((int) PartyError.s_party_err_cannot_invite));
            Assert.That(Invite(partyId, Leader, 99_999).Error, Is.EqualTo((int) PartyError.s_party_err_cannot_invite));
            Assert.That(Invite(partyId + 100, Leader, Third).Error, Is.EqualTo((int) PartyError.s_party_err_not_found));
        });

        channel.InviteAnswer = (int) PartyError.s_party_err_already;
        Assert.That(Invite(partyId, Leader, Third).Error, Is.EqualTo((int) PartyError.s_party_err_already));
    }

    // An answer with no invite open (none sent, or another party's) is refused.
    // A player in a party gets no second one: a create from a party member is refused. Before, World made a second
    // party and the player was in both.
    [Test]
    public void Create_InAParty_IsRefused() {
        int partyId = Create();

        PartyResponse second = Call(Leader, request => request.Create = new PartyRequest.Types.Create());

        Assert.That(second.Error, Is.EqualTo((int) PartyError.s_party_err_already));
        Assert.That(lookup.TryGet(partyId, out PartyManager? manager) && manager!.Party.Members.ContainsKey(Leader), Is.True);
    }

    // An invitee in a party of one (a search or recruit party) joins on accept and the party of one goes. Before,
    // the party of one stayed in World with the invitee in it, a member of two parties.
    [Test]
    public void Accept_FromAPartyOfOne_ReplacesIt() {
        int own = Call(Guest, request => request.Create = new PartyRequest.Types.Create()).Party.Id;
        int partyId = Create();
        Assert.That(Invite(partyId, Leader, Guest).Error, Is.Zero);

        PartyResponse joined = Respond(partyId, Guest, PartyInviteResponse.Accept);

        Assert.That(joined.Error, Is.Zero);
        Assert.That(lookup.TryGet(own, out _), Is.False);
        Assert.That(lookup.TryGetByCharacter(Guest, out PartyManager? manager) ? manager!.Party.Id : 0, Is.EqualTo(partyId));
    }

    // An invitee whose party has others in it is refused on accept (Game refuses such an invite before asking);
    // the party keeps the invitee. Before, World joined them to the second party too.
    [Test]
    public void Accept_FromAPartyWithOthers_IsRefused() {
        int own = Call(Guest, request => request.Create = new PartyRequest.Types.Create()).Party.Id;
        Assert.That(Invite(own, Guest, Third).Error, Is.Zero);
        Assert.That(Respond(own, Third, PartyInviteResponse.Accept).Error, Is.Zero);
        int partyId = Create();
        Assert.That(Invite(partyId, Leader, Guest).Error, Is.Zero);

        PartyResponse joined = Respond(partyId, Guest, PartyInviteResponse.Accept);

        Assert.That(joined.Error, Is.EqualTo((int) PartyError.s_party_err_already));
        Assert.That(lookup.TryGet(partyId, out PartyManager? manager) && manager!.Party.Members.ContainsKey(Guest), Is.False);
        Assert.That(lookup.TryGet(own, out PartyManager? kept) && kept!.Party.Members.ContainsKey(Guest), Is.True);
    }

    // The leader of a party of one (a party finder or dungeon recruit party) leaves: the disband carries notify, so
    // the game server sends Party 7 and the client drops the party (OnPartyDisband). Before, the client kept it.
    [Test]
    public void Leave_PartyOfOne_DisbandTellsTheLeader() {
        int partyId = Create();
        Assert.That(lookup.TryGet(partyId, out PartyManager? manager), Is.True);
        channel.Requests.Clear();

        Assert.That(manager!.Leave(Leader), Is.EqualTo(PartyError.none));

        ChannelPartyRequest disband = channel.Requests.Single(request => request.Disband != null);
        Assert.That((disband.ReceiverIds.Single(), disband.Disband.Notify), Is.EqualTo((Leader, true)));
        Assert.That(lookup.TryGet(partyId, out _), Is.False);
    }

    private PartySearchResponse List(int partyId) => world.PartySearch(new PartySearchRequest {
        PartyId = partyId,
        Create = new PartySearchRequest.Types.Create { Name = "come", Size = 4, RequestorId = Leader },
    }, null!).GetAwaiter().GetResult();

    // A listing's cancel tells the members once. Before, Remove sent it and then Dispose sent it again.
    [Test]
    public void PartySearchRemove_TellsTheMembersOnce() {
        int partyId = Create();
        Assert.That(List(partyId).Error, Is.Zero);
        Assert.That(partySearch.TryGetByPartyId(partyId, out PartySearchManager? listing), Is.True);
        channel.Searches.Clear();

        PartySearchResponse removed = world.PartySearch(new PartySearchRequest { Id = listing!.PartySearch.Id, Remove = new PartySearchRequest.Types.Remove { RequestorId = Leader } }, null!)
            .GetAwaiter().GetResult();

        Assert.That(removed.Error, Is.Zero);
        Assert.That(channel.Searches.Count(request => request.Remove != null), Is.EqualTo(1));
        Assert.That(partySearch.TryGetByPartyId(partyId, out _), Is.False);
    }

    // A listing is made as a party step (a disband in the same step either sees it or comes first), and its channel
    // call is made after the step. Before, the create ran beside the steps and called the channel under the lock.
    [Test]
    public void PartySearchCreate_InAStep_CallsTheChannelAfterIt() {
        int partyId = Create();
        channel.Searches.Clear();

        lookup.DungeonMatchStep(() => {
            Assert.That(List(partyId).Error, Is.Zero);
            Assert.That(channel.Searches, Is.Empty, "no channel call under the lock");
            lookup.Disband(partyId);
        });

        Assert.That(partySearch.TryGetByPartyId(partyId, out _), Is.False, "the disband took the listing with it");
        Assert.That(channel.Searches.Select(request => request.PartySearchCase),
            Is.EqualTo(new[] { PartySearchRequest.PartySearchOneofCase.Set, PartySearchRequest.PartySearchOneofCase.Remove }));
    }

    // A listing's update is told to the members of the step it was made in: a member who leaves later in the same
    // step still hears it. Before, the members were read after the step.
    [Test]
    public void PartySearchCreate_TellsTheMembersOfItsStep() {
        int partyId = Create();
        Assert.That(Invite(partyId, Leader, Guest).Error, Is.Zero);
        Assert.That(Respond(partyId, Guest, PartyInviteResponse.Accept).Error, Is.Zero);
        Assert.That(Invite(partyId, Leader, Third).Error, Is.Zero);
        Assert.That(Respond(partyId, Third, PartyInviteResponse.Accept).Error, Is.Zero);
        channel.Searches.Clear();

        lookup.DungeonMatchStep(() => {
            Assert.That(List(partyId).Error, Is.Zero);
            Assert.That(lookup.TryGet(partyId, out PartyManager? manager), Is.True);
            Assert.That(manager!.Leave(Guest), Is.EqualTo(PartyError.none));
        });

        PartySearchRequest set = channel.Searches.First(request => request.Set != null);
        Assert.That(set.ReceiverIds, Is.EquivalentTo(new[] { Leader, Guest, Third }));
    }

    // An accept that found the party before it was disbanded is refused once its step runs; the invitee keeps their
    // own party of one. Before, the accept joined the removed party and the invitee's own party went.
    [Test]
    public void Accept_ToAPartyDisbandedMeanwhile_IsNotFound() {
        int own = Call(Guest, request => request.Create = new PartyRequest.Types.Create()).Party.Id;
        int partyId = Create();
        Assert.That(Invite(partyId, Leader, Guest).Error, Is.Zero);

        PartyResponse? joined = null;
        var accept = new System.Threading.Thread(() => joined = Respond(partyId, Guest, PartyInviteResponse.Accept));
        lookup.DungeonMatchStep(() => {
            accept.Start();
            // The accept has looked the party up and waits for the step.
            System.Threading.SpinWait.SpinUntil(() => (accept.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, 5000);
            lookup.Disband(partyId);
        });
        Assert.That(accept.Join(5000), Is.True);

        Assert.That(joined!.Error, Is.EqualTo((int) PartyError.s_party_err_not_found));
        Assert.That(lookup.TryGet(own, out PartyManager? kept) && kept!.Party.Members.ContainsKey(Guest), Is.True);
    }

    [Test]
    public void Respond_WithoutAnInvite_IsRefused() {
        int partyId = Create();

        Assert.That(Respond(partyId, Guest, PartyInviteResponse.Accept).Error, Is.EqualTo((int) PartyError.s_party_err_cannot_invite));
        Assert.That(Respond(partyId + 100, Guest, PartyInviteResponse.Accept).Error, Is.EqualTo((int) PartyError.s_party_err_not_found));
    }

    // Only the leader hands the party over, and only to a member; the members hear the new leader.
    [Test]
    public void UpdateLeader_ByTheLeaderToAMember() {
        int partyId = Create();
        Invite(partyId, Leader, Guest);
        Respond(partyId, Guest, PartyInviteResponse.Accept);

        PartyResponse Hand(long requestor, long to) => Call(requestor, request =>
            request.UpdateLeader = new PartyRequest.Types.UpdateLeader { PartyId = partyId, CharacterId = to });

        Assert.That(Hand(Guest, Guest).Error, Is.EqualTo((int) PartyError.s_party_err_not_chief));
        Assert.That(Hand(Leader, Third).Error, Is.EqualTo((int) PartyError.s_party_err_not_found));
        Assert.That(Hand(Leader, Guest).Error, Is.Zero);

        Assert.That(lookup.TryGet(partyId, out PartyManager? manager), Is.True);
        Assert.That((manager!.Party.LeaderCharacterId, manager.Party.LeaderName), Is.EqualTo((Guest, "Guest")));
        Assert.That(channel.Requests.Single().UpdateLeader.CharacterId, Is.EqualTo(Guest));
    }

    // An invite the invitee's channel refused or that did not reach it cannot be accepted: the invitee never saw it.
    // Before, the World kept it for 30 seconds either way, so a hand-made accept joined the party.
    [TestCase(false)]
    [TestCase(true)]
    public void UndeliveredInvite_CannotBeAccepted(bool channelDown) {
        int partyId = Create();
        if (channelDown) {
            channel.Throw = true;
        } else {
            channel.InviteAnswer = (int) PartyError.s_party_err_already;
        }

        Assert.That(Invite(partyId, Leader, Guest).Error, Is.Not.Zero);
        channel.Throw = false;

        Assert.That(Respond(partyId, Guest, PartyInviteResponse.Accept).Error, Is.EqualTo((int) PartyError.s_party_err_cannot_invite));
        Assert.That(lookup.TryGet(partyId, out PartyManager? manager) && manager!.Party.Members.ContainsKey(Guest), Is.False);
    }

    private PartySearchResponse Unlist(long listingId, long requestorId) => world.PartySearch(new PartySearchRequest {
        Id = listingId,
        Remove = new PartySearchRequest.Types.Remove { RequestorId = requestorId },
    }, null!).GetAwaiter().GetResult();

    // The channel asks its own copy of the party who leads and how many there are; the World asks again.
    [Test]
    public void PartySearchCreate_AsksTheWorldsParty() {
        int partyId = Create();
        Assert.That(Invite(partyId, Leader, Guest).Error, Is.Zero);
        Assert.That(Respond(partyId, Guest, PartyInviteResponse.Accept).Error, Is.Zero);
        PartySearchResponse Add(long requestor, int size) => world.PartySearch(new PartySearchRequest {
            PartyId = partyId,
            Create = new PartySearchRequest.Types.Create { Name = "come", Size = size, RequestorId = requestor },
        }, null!).GetAwaiter().GetResult();

        Assert.That(Add(Guest, 4).Error, Is.EqualTo((int) PartySearchError.s_partysearch_err_server_not_chief));
        Assert.That(Add(Leader, 2).Error, Is.EqualTo((int) PartySearchError.s_partysearch_err_server_max_member));
        Assert.That(partySearch.TryGetByPartyId(partyId, out _), Is.False);
        Assert.That(Add(Leader, 4).Error, Is.Zero);
    }

    // Only the leader takes the listing down, and the party stays: alone too, as someone may have joined it on the World
    // a moment before. A listing gone already is answered with the error the client has for it (106, request type 1).
    [Test]
    public void PartySearchRemove_ByTheLeaderOnly_KeepsTheParty() {
        int partyId = Create();
        Assert.That(List(partyId).Error, Is.Zero);
        Assert.That(partySearch.TryGetByPartyId(partyId, out PartySearchManager? listing), Is.True);
        long listingId = listing!.PartySearch.Id;
        channel.Requests.Clear();

        Assert.That(Unlist(listingId, Guest).Error, Is.EqualTo((int) PartySearchError.s_partysearch_err_server_not_chief));
        Assert.That(partySearch.TryGetByPartyId(partyId, out _), Is.True);

        Assert.That(Unlist(listingId, Leader).Error, Is.Zero);
        Assert.That(partySearch.TryGetByPartyId(partyId, out _), Is.False);
        Assert.That(lookup.TryGet(partyId, out PartyManager? kept) && kept!.Party.Members.ContainsKey(Leader), Is.True);
        Assert.That(channel.Requests, Is.Empty);

        PartySearchResponse again = Unlist(listingId, Leader);
        Assert.That((again.Error, again.ErrorCategory), Is.EqualTo(((int) PartySearchError.s_partysearch_err_server_not_find_recruit, 1)));
    }

    // Invites nobody answered go with the next one.
    [Test]
    public void ExpiredInvites_GoWithTheNext() {
        int partyId = Create();
        Assert.That(lookup.TryGet(partyId, out PartyManager? manager), Is.True);
        var pending = (ConcurrentDictionary<long, (string, DateTime)>) typeof(PartyManager).GetField("pendingInvites", Any)!.GetValue(manager)!;
        for (long id = 1; id <= 20; id++) {
            pending[id] = ("Leader", DateTime.Now.AddSeconds(-1));
        }

        Assert.That(Invite(partyId, Leader, Guest).Error, Is.Zero);

        Assert.That(pending.Keys, Is.EqualTo(new[] { Guest }));
    }

    // A channel reads the party while the leader leaves: it waits for the step, so its answer never names a leader who is
    // no member.
    [Test]
    public void PartyInfo_WaitsForTheRunningStep() {
        int partyId = Create();
        foreach (long member in new[] { Guest, Third }) {
            Assert.That(Invite(partyId, Leader, member).Error, Is.Zero);
            Assert.That(Respond(partyId, member, PartyInviteResponse.Accept).Error, Is.Zero);
        }
        Assert.That(lookup.TryGet(partyId, out PartyManager? manager), Is.True);

        PartyInfo? read = null;
        var reader = new System.Threading.Thread(() => read = world.PartyInfo(new PartyInfoRequest { PartyId = partyId }, null!).GetAwaiter().GetResult().Party);
        lookup.DungeonMatchStep(() => {
            manager!.FindNewLeader(Leader);
            reader.Start();
            System.Threading.SpinWait.SpinUntil(() => (reader.ThreadState & (System.Threading.ThreadState.WaitSleepJoin | System.Threading.ThreadState.Stopped)) != 0, 5000);
            Assert.That(manager.Leave(Leader), Is.EqualTo(PartyError.none));
        });
        Assert.That(reader.Join(5000), Is.True);

        Assert.That(read!.Members.Select(member => member.CharacterId), Is.EquivalentTo(new[] { Guest, Third }));
        Assert.That(read.Members.Any(member => member.CharacterId == read.LeaderCharacterId), Is.True);
    }

    // The joined party ends while the join's channel calls are made, before the answer: the joiner is told there is no
    // party. Before, the answer held the ended party, and the joiner's channel set it.
    [TestCase(false)]
    [TestCase(true)]
    public void Join_OfAPartyThatEndsBeforeTheAnswer_IsNotFound(bool listing) {
        int partyId = Create();
        if (listing) {
            Assert.That(world.PartySearch(new PartySearchRequest {
                PartyId = partyId,
                Create = new PartySearchRequest.Types.Create { Name = "open", Size = 4, NoApproval = true, RequestorId = Leader },
            }, null!).GetAwaiter().GetResult().Error, Is.Zero);
        } else {
            Assert.That(Invite(partyId, Leader, Guest).Error, Is.Zero);
        }
        channel.OnParty = request => {
            if (request.AddMember != null) {
                lookup.Disband(partyId);
            }
        };

        PartyResponse joined = listing ? JoinListing(partyId, Guest) : Respond(partyId, Guest, PartyInviteResponse.Accept);

        Assert.That((joined.Error, joined.Party), Is.EqualTo(((int) PartyError.s_party_err_not_found, (PartyInfo?) null)));
    }

    private PartyResponse JoinListing(int partyId, long characterId) {
        Assert.That(partySearch.TryGetByPartyId(partyId, out PartySearchManager? listing), Is.True);
        return Call(characterId, request => request.JoinByPartySearch = new PartyRequest.Types.JoinByPartySearch {
            PartyId = partyId,
            PartySearchId = listing!.PartySearch.Id,
        });
    }

    private void OnChannel(long characterId, int channelId) {
        Assert.That(playerLookup.TryGet(characterId, out PlayerInfo? info), Is.True);
        info!.Channel = (short) channelId;
    }

    // A joiner on another channel, alone in an own party with a listing: the members on both channels hear the new
    // member, and the own party goes without a "party disbanded" for the joiner.
    [Test]
    public void ListingJoin_FromAPartyOfOneOnAnotherChannel() {
        OnChannel(Guest, 2);
        OnChannel(Third, 2);
        int partyId = Create();
        Assert.That(Invite(partyId, Leader, Third).Error, Is.Zero);
        Assert.That(Respond(partyId, Third, PartyInviteResponse.Accept).Error, Is.Zero);
        Assert.That(world.PartySearch(new PartySearchRequest {
            PartyId = partyId,
            Create = new PartySearchRequest.Types.Create { Name = "open", Size = 4, NoApproval = true, RequestorId = Leader },
        }, null!).GetAwaiter().GetResult().Error, Is.Zero);
        int own = Call(Guest, request => request.Create = new PartyRequest.Types.Create()).Party.Id;
        Assert.That(world.PartySearch(new PartySearchRequest {
            PartyId = own,
            Create = new PartySearchRequest.Types.Create { Name = "own", Size = 4, RequestorId = Guest },
        }, null!).GetAwaiter().GetResult().Error, Is.Zero);
        otherChannel.Requests.Clear();

        PartyResponse joined = JoinListing(partyId, Guest);

        Assert.That(joined.Error, Is.Zero);
        Assert.That(joined.Party.Members.Select(member => member.CharacterId), Is.EquivalentTo(new[] { Leader, Guest, Third }));
        Assert.That(channel.Requests.Single(request => request.AddMember != null).ReceiverIds, Is.EqualTo(new[] { Leader }));
        ChannelPartyRequest told = otherChannel.Requests.Single(request => request.AddMember != null);
        Assert.That((told.ReceiverIds.Single(), told.AddMember.CharacterId), Is.EqualTo((Third, Guest)));
        Assert.That(otherChannel.Requests.Any(request => request.Disband is { Notify: true }), Is.False);
        Assert.That(lookup.TryGet(own, out _), Is.False);
        Assert.That(partySearch.TryGetByPartyId(own, out _), Is.False);
    }

    // The leader accepts a request (the normal invite by name) of a joiner who kept an own party: it is replaced then.
    [Test]
    public void ListingJoin_WithApproval_ReplacesThePartyAtTheAccept() {
        int own = Call(Guest, request => request.Create = new PartyRequest.Types.Create()).Party.Id;
        int partyId = Create();
        Assert.That(List(partyId).Error, Is.Zero);

        PartyResponse asked = JoinListing(partyId, Guest);
        Assert.That((asked.Error, asked.LeaderName), Is.EqualTo(((int) PartyError.s_party_request_invite, "Leader")));
        Assert.That(lookup.TryGet(own, out _), Is.True);

        Assert.That(Invite(partyId, Leader, Guest).Error, Is.Zero);
        Assert.That(lookup.TryGet(own, out _), Is.True);
        Assert.That(Respond(partyId, Guest, PartyInviteResponse.Accept).Error, Is.Zero);
        Assert.That(lookup.TryGet(own, out _), Is.False);
    }

    // The leader goes while the join waits for its step: alone, the party is gone and the join is refused; in a party
    // of three a member takes over and the join is made (a party of two ends when one leaves). The refused joiner keeps
    // the own party.
    [TestCase(false)]
    [TestCase(true)]
    public void ListingJoin_WhileTheLeaderLeaves(bool withMembers) {
        int own = Call(Guest, request => request.Create = new PartyRequest.Types.Create()).Party.Id;
        int partyId = Create();
        if (withMembers) {
            foreach (long member in new[] { Third, Fourth }) {
                Assert.That(Invite(partyId, Leader, member).Error, Is.Zero);
                Assert.That(Respond(partyId, member, PartyInviteResponse.Accept).Error, Is.Zero);
            }
        }
        Assert.That(lookup.TryGet(partyId, out PartyManager? manager), Is.True);
        manager!.Party.Search = new Maple2.Model.Game.Party.PartySearch(77, "open", 4) { LeaderName = "leader", PartyId = partyId, NoApproval = true };

        PartyResponse? joined = null;
        var join = new System.Threading.Thread(() => joined = Call(Guest, request => request.JoinByPartySearch = new PartyRequest.Types.JoinByPartySearch {
            PartyId = partyId,
            PartySearchId = 77,
        }));
        lookup.DungeonMatchStep(() => {
            join.Start();
            System.Threading.SpinWait.SpinUntil(() => (join.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, 5000);
            OnChannel(Leader, -1);
            Assert.That(manager.Leave(Leader), Is.EqualTo(PartyError.none));
        });
        Assert.That(join.Join(5000), Is.True);

        int now = lookup.TryGetByCharacter(Guest, out PartyManager? held) ? held!.Party.Id : 0;
        if (withMembers) {
            Assert.That((joined!.Error, now), Is.EqualTo((0, partyId)));
            Assert.That(joined.Party.LeaderCharacterId, Is.AnyOf(Third, Fourth));
        } else {
            Assert.That((joined!.Error, now), Is.EqualTo(((int) PartyError.s_party_err_not_found, own)));
        }
    }
}
