using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Sync;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;
using Maple2.Tools.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ChannelPartyRequest = Maple2.Server.Channel.Service.PartyRequest;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A party invite between two sessions that share one character table. The handlers and the channel service are the
// server's; the world's party state (one party, its members, who is told) is scripted here.
public class PartyTwoSessionTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int PartyId = 5;
    private const byte Error = 0;
    private const byte Joined = 2;
    private const byte Load = 9;
    private const byte Invited = 11;

    private TestGameSession inviterTest = null!;
    private TestGameSession guestTest = null!;
    private PartyHandler inviterHandler = null!;
    private PartyHandler guestHandler = null!;
    private ChannelService channel = null!;
    private PartyInfo party = null!;
    private bool worldDown;
    private readonly System.Collections.Generic.List<int> left = [];
    private GameSession inviter => inviterTest.Session;
    private GameSession guest => guestTest.Session;

    [SetUp]
    public void Login() {
        worldDown = false;
        left.Clear();
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        inviterTest = new TestGameSession(options);
        guestTest = new TestGameSession(options);
        foreach (TestGameSession test in new[] { inviterTest, guestTest }) {
            test.AddMap(TestGameSession.Map(2000023));
            test.Start();
            test.EnterMap(TestGameSession.Map(2000023));
        }

        var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
        var sessions = new ConcurrentDictionary<long, GameSession>();
        sessions[inviter.CharacterId] = inviter;
        sessions[guest.CharacterId] = guest;
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, sessions);
        // Both sessions are on one game server; its player info comes from the inviter's world.
        channel = new ChannelService(server, inviter.PlayerInfo, inviterTest.Storage, null!, null!, null!);

        foreach (TestGameSession test in new[] { inviterTest, guestTest }) {
            test.World.AddPlayer(inviter.AccountId, inviter.CharacterId, inviter.PlayerName);
            test.World.AddPlayer(guest.AccountId, guest.CharacterId, guest.PlayerName);
            test.World.PartyWorld = World;
            GameSession session = test.Session;
            using (GameStorage.Request db = test.Storage.Context()) {
                session.Buddy = new BuddyManager(db, session);
            }
            session.Party = new PartyManager(test.World, session);
            test.TakeSent();
        }
        inviterHandler = new PartyHandler { World = inviterTest.World, ServerTableMetadata = inviterTest.ServerTableMetadata };
        guestHandler = new PartyHandler { World = guestTest.World, ServerTableMetadata = guestTest.ServerTableMetadata };
    }

    // What the world does with the three requests of an invite.
    private PartyResponse World(PartyRequest request) {
        if (worldDown) {
            throw new RpcException(new Status(StatusCode.Unavailable, "down"));
        }
        switch (request.PartyCase) {
            case PartyRequest.PartyOneofCase.Create:
                party = new PartyInfo {
                    Id = PartyId,
                    LeaderAccountId = inviter.AccountId,
                    LeaderCharacterId = request.RequestorId,
                    LeaderName = inviter.PlayerName,
                    CreationTime = 1000,
                };
                party.Members.Add(new PartyInfo.Types.Member { CharacterId = request.RequestorId, JoinTime = 1000 });
                return new PartyResponse { Party = party };
            case PartyRequest.PartyOneofCase.Invite:
                var invite = new ChannelPartyRequest {
                    PartyId = request.Invite.PartyId,
                    Invite = new ChannelPartyRequest.Types.Invite { SenderId = inviter.CharacterId, SenderName = inviter.PlayerName },
                };
                invite.ReceiverIds.Add(request.Invite.ReceiverId);
                return new PartyResponse {
                    PartyId = request.Invite.PartyId,
                    Error = channel.Party(invite, null!).GetAwaiter().GetResult().Error,
                };
            case PartyRequest.PartyOneofCase.Leave:
                left.Add(request.Leave.PartyId);
                return new PartyResponse { PartyId = request.Leave.PartyId };
            case PartyRequest.PartyOneofCase.RespondInvite:
                if (request.RespondInvite.Reply != (int) PartyInviteResponse.Accept) {
                    return new PartyResponse { PartyId = PartyId };
                }
                var add = new ChannelPartyRequest {
                    PartyId = PartyId,
                    AddMember = new ChannelPartyRequest.Types.AddMember { CharacterId = request.RequestorId, JoinTime = 2000 },
                };
                add.ReceiverIds.Add(party.Members.Select(member => member.CharacterId));
                channel.Party(add, null!).GetAwaiter().GetResult();
                party.Members.Add(new PartyInfo.Types.Member { CharacterId = request.RequestorId, JoinTime = 2000 });
                return new PartyResponse { Party = party };
            default:
                return new PartyResponse { Error = (int) PartyError.s_party_err_not_found };
        }
    }

    private void Invite(string name) {
        inviterHandler.Handle(inviter, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteUnicodeString(name);
        }));
    }

    private void Reply(PartyInviteResponse reply) {
        guestHandler.Handle(guest, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteUnicodeString(inviter.PlayerName);
            writer.WriteByte((byte) reply);
            writer.WriteInt(PartyId);
        }));
    }

    private static byte[][] Party(TestGameSession test) {
        return test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Party).Select(TestGameSession.NoClock).ToArray();
    }

    // The sent packets and the expected ones are compared without the time of writing in a member's info: the
    // expected packet is built after the send, and the second can change in between.
    private static string Hex(Maple2.PacketLib.Tools.ByteWriter packet) => Convert.ToHexString(TestGameSession.NoClock(packet.ToArray()));

    // A session made again (map change through migration, channel change, relog) loads its party from World. A party
    // with a finder listing sends it in the Load's last row, which the client keeps as its own listing
    // (OnPartyInfo, partymanager.cpp:1131-1135): the owner's button stays "Cancel Recruitment".
    [Test]
    public void LoadedParty_SendsItsListingInTheLoad() {
        var info = new PartyInfo {
            Id = PartyId,
            LeaderAccountId = inviter.AccountId,
            LeaderCharacterId = inviter.CharacterId,
            LeaderName = inviter.PlayerName,
            CreationTime = 1000,
            PartySearch = new PartySearchInfo {
                Id = 7,
                PartyId = PartyId,
                Name = "come",
                Size = 10,
                MemberCount = 1,
                NoApproval = false,
                LeaderAccountId = inviter.AccountId,
                LeaderCharacterId = inviter.CharacterId,
                LeaderName = inviter.PlayerName,
                CreationTime = 1000,
            },
        };
        info.Members.Add(new PartyInfo.Types.Member { CharacterId = inviter.CharacterId, JoinTime = 1000 });

        Assert.That(inviter.Party.SetParty(info), Is.True);

        Assert.That(inviter.Party.Party!.Search, Is.Not.Null);
        Assert.That(inviter.Party.Party.Search!.Id, Is.EqualTo(7));
        byte[][] sent = Party(inviterTest);
        Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(PartyPacket.Load(inviter.Party.Party, false)),
        }));
        var listing = new Maple2.PacketLib.Tools.ByteWriter();
        listing.WriteBool(true);
        listing.WriteClass<Maple2.Model.Game.Party.PartySearch>(inviter.Party.Party.Search);
        Assert.That(Convert.ToHexString(sent[0]), Does.EndWith(Convert.ToHexString(listing.ToArray())), "the listing row ends the Load");
    }

    [Test]
    public void Invite_ReachesTheGuestAndAcceptJoinsBoth() {
        Assume.That(inviter.CharacterId, Is.Not.EqualTo(guest.CharacterId));

        Invite(guest.PlayerName);

        // The inviter is alone in a new party; the guest is asked.
        Assert.That(inviter.Party.Party, Is.Not.Null);
        Assert.That(inviter.Party.Party!.Members.Keys, Is.EqualTo(new[] { inviter.CharacterId }));
        // One Load, with the join byte set.
        Assert.That(Party(inviterTest).Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(PartyPacket.Load(inviter.Party.Party, true)),
        }));
        Assert.That(Party(guestTest).Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(PartyPacket.Invite(PartyId, inviter.PlayerName)),
        }));
        Assert.That(guest.Party.Party, Is.Null);

        Reply(PartyInviteResponse.Accept);

        Assert.That(guest.Party.Party, Is.Not.Null);
        Assert.That(guest.Party.Party!.Members.Keys, Is.EquivalentTo(new[] { inviter.CharacterId, guest.CharacterId }));
        Assert.That(guest.Party.Party.LeaderCharacterId, Is.EqualTo(inviter.CharacterId));
        Assert.That(guest.Player.Value.Character.PartyId, Is.EqualTo(PartyId));
        // The guest gets the party once, with the join notice.
        Assert.That(Party(guestTest).Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(PartyPacket.Load(guest.Party.Party, true)),
        }));
        // The inviter is told of the new member.
        Assert.That(inviter.Party.Party.Members.Keys, Is.EquivalentTo(new[] { inviter.CharacterId, guest.CharacterId }));
        Assert.That(Party(inviterTest).Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(PartyPacket.Joined(inviter.Party.Party.Members[guest.CharacterId])),
        }));
    }

    // A vote kick in a party of two: with PartyVoteKick on it is refused for too few members; off, the client has no
    // vote kick and the request is dropped without an answer.
    [TestCase(true)]
    [TestCase(false)]
    public void VoteKick_FollowsTheFeature(bool featureOn) {
        Invite(guest.PlayerName);
        Reply(PartyInviteResponse.Accept);
        Party(inviterTest);
        if (!featureOn) {
            inviterTest.SetFeaturesOff(PartyHandler.VoteKickFeature);
        }

        inviterHandler.Handle(inviter, TestGameSession.Packet(writer => {
            writer.WriteByte(45);
            writer.WriteLong(guest.CharacterId);
        }));

        Assert.That(Party(inviterTest).Select(Convert.ToHexString), Is.EqualTo(featureOn
            ? new[] { Hex(PartyPacket.Error(PartyError.s_party_err_vote_need_more_people)) }
            : Array.Empty<string>()));
    }

    // A member who dies is named to the party once, in Party 18 after the stats: byte 0 on a first death, 1 under a
    // metal tombstone. Staying dead, more hp updates and the revive send no second one.
    [TestCase(DeathState.FirstDeath, "00")]
    [TestCase(DeathState.Metal, "01")]
    public void MemberDeath_SendsTheTombstoneNoticeOnce(DeathState state, string flag) {
        Invite(guest.PlayerName);
        Reply(PartyInviteResponse.Accept);
        Party(inviterTest);
        Maple2.Model.Game.Party.PartyMember member = inviter.Party.Party!.Members[guest.CharacterId];
        MethodInfo sync = typeof(PartyManager).GetMethod("SyncUpdate", Any)!;
        void Update(UpdateField type, DeathState death) {
            Maple2.Model.Game.PlayerInfo info = member.Info.Clone();
            info.DeathState = death;
            sync.Invoke(inviter.Party, [System.Threading.CancellationToken.None, guest.CharacterId, type, info]);
        }

        Update(UpdateField.Death, state);
        string notice = "5300" + "12" + Convert.ToHexString(BitConverter.GetBytes(guest.CharacterId)) + flag;
        Assert.That(Party(inviterTest).Select(Convert.ToHexString).ToArray(), Is.EqualTo(new[] {
            Hex(PartyPacket.UpdateStats(member)),
            notice,
        }));

        Update(UpdateField.Health, state);
        Update(UpdateField.Death, state);
        Update(UpdateField.Death, DeathState.Alive);
        Assert.That(Party(inviterTest).Select(packet => packet[2]), Has.None.EqualTo((byte) 18));

        Update(UpdateField.Health | UpdateField.Death, state);
        Assert.That(Party(inviterTest).Select(Convert.ToHexString), Does.Contain(notice));
    }

    // A member killed in the field: the actor's death goes to the world as player updates; the world compares each
    // with its record and hands the changed fields to the game server, where the party listens.
    [Test]
    public void MemberKilledInTheField_TellsThePartyOnce() {
        Invite(guest.PlayerName);
        Reply(PartyInviteResponse.Accept);
        Party(inviterTest);
        Assert.That(inviter.PlayerInfo.GetOrFetch(guest.CharacterId, out Maple2.Model.Game.PlayerInfo? fetched), Is.True);
        Maple2.Model.Game.PlayerInfo record = fetched!.Clone();
        void World() {
            // One sync step of the world: every queued update is applied, then one notice names all changed fields.
            UpdateField changed = UpdateField.None;
            foreach (PlayerUpdateRequest request in guestTest.World.PlayerUpdates.Where(update => update.CharacterId == guest.CharacterId)) {
                var update = new PlayerInfoUpdateEvent(record, request);
                if (update.Type == UpdateField.None) {
                    continue;
                }
                record.Apply(update);
                changed |= update.Type;
            }
            guestTest.World.PlayerUpdates.Clear();
            if (changed == UpdateField.None) {
                return;
            }
            var notify = new PlayerUpdateRequest { AccountId = record.AccountId, CharacterId = record.CharacterId };
            notify.SetFields(changed, record);
            channel.UpdatePlayer(notify, null!).GetAwaiter().GetResult();
        }
        MethodInfo setDead = typeof(Maple2.Server.Game.Model.FieldPlayer).GetProperty("IsDead")!.GetSetMethod(true)!;

        typeof(ConfigManager).GetField("session", Any)!.SetValue(guest.Config, guest);
        setDead.Invoke(guest.Player, [true]);
        guestTest.World.PlayerUpdates.Add(new PlayerUpdateRequest {
            AccountId = guest.AccountId,
            CharacterId = guest.CharacterId,
            Health = new HealthUpdate { CurrentHp = 0, TotalHp = record.TotalHp + 10 },
            Async = true,
        });
        World();

        Assert.That(guest.Player.IsDead, Is.True);
        string notice = "5300" + "12" + Convert.ToHexString(BitConverter.GetBytes(guest.CharacterId)) + "00";
        Assert.That(Party(inviterTest).Select(Convert.ToHexString).Count(packet => packet == notice), Is.EqualTo(1));
    }

    // The dungeon info line (Party 14) follows a member update only when the member's dungeon limits differ from the
    // ones held: not on an hp update, not on an equal table in a new dictionary, once on a changed limit or a new dungeon.
    [Test]
    public void MemberUpdate_SendsDungeonInfoOnlyOnChangedLimits() {
        Invite(guest.PlayerName);
        Reply(PartyInviteResponse.Accept);
        Party(inviterTest);
        Maple2.Model.Game.Party.PartyMember member = inviter.Party.Party!.Members[guest.CharacterId];
        MethodInfo sync = typeof(PartyManager).GetMethod("SyncUpdate", Any)!;
        int DungeonInfos(UpdateField type, params (int Id, DungeonEnterLimit Limit)[] limits) {
            Maple2.Model.Game.PlayerInfo info = member.Info.Clone();
            info.DungeonEnterLimits = limits.ToDictionary(limit => limit.Id, limit => limit.Limit);
            sync.Invoke(inviter.Party, [System.Threading.CancellationToken.None, guest.CharacterId, type, info]);
            return Party(inviterTest).Count(packet => packet[2] == 14);
        }

        Assert.That(DungeonInfos(UpdateField.Health), Is.EqualTo(0));
        Assert.That(DungeonInfos(UpdateField.Dungeon, (1, DungeonEnterLimit.Rookie)), Is.EqualTo(1));
        Assert.That(DungeonInfos(UpdateField.Dungeon, (1, DungeonEnterLimit.Rookie)), Is.EqualTo(0));
        Assert.That(DungeonInfos(UpdateField.Health | UpdateField.Dungeon, (1, DungeonEnterLimit.Rookie)), Is.EqualTo(0));
        Assert.That(DungeonInfos(UpdateField.Dungeon, (1, DungeonEnterLimit.MinLevel)), Is.EqualTo(1));
        Assert.That(DungeonInfos(UpdateField.Dungeon, (1, DungeonEnterLimit.MinLevel), (2, DungeonEnterLimit.Rookie)), Is.EqualTo(1));
        Assert.That(DungeonInfos(UpdateField.Dungeon, (2, DungeonEnterLimit.Rookie), (1, DungeonEnterLimit.MinLevel)), Is.EqualTo(0));
        Assert.That(DungeonInfos(UpdateField.Health), Is.EqualTo(0));
    }

    [TestCase(DeathState.Alive, DeathState.FirstDeath, true)]
    [TestCase(DeathState.Alive, DeathState.Metal, true)]
    [TestCase(DeathState.FirstDeath, DeathState.Metal, false)]
    [TestCase(DeathState.Metal, DeathState.Alive, false)]
    [TestCase(DeathState.Alive, DeathState.Alive, false)]
    public void DiedNow_IsTheStepFromAliveToDead(DeathState before, DeathState after, bool expected) {
        Assert.That(PartyManager.DiedNow(before, after), Is.EqualTo(expected));
    }

    [Test]
    public void Invite_RefusedLeavesTheGuestWithoutAParty() {
        Assume.That(inviter.CharacterId, Is.Not.EqualTo(guest.CharacterId));
        Invite(guest.PlayerName);
        Party(inviterTest);
        Party(guestTest);

        Reply(PartyInviteResponse.RejectInvite);

        Assert.That(guest.Party.Party, Is.Null);
        Assert.That(Party(guestTest), Is.Empty);
        Assert.That(inviter.Party.Party!.Members.Keys, Is.EqualTo(new[] { inviter.CharacterId }));
        Assert.That(Party(inviterTest), Is.Empty);
    }

    // A guest in a party of one (a search or recruit party) keeps it while an invite is open and after a decline;
    // an accept replaces it with the inviter's party (OnPartyInvite answers from a party of one, OnPartyInfo
    // replaces the party on the Load). Before, the invite's arrival dropped the guest's party without a packet.
    [TestCase(PartyInviteResponse.RejectInvite)]
    [TestCase(PartyInviteResponse.Accept)]
    public void Invite_ToAPartyOfOne_KeepsItUntilAccepted(PartyInviteResponse reply) {
        Assume.That(inviter.CharacterId, Is.Not.EqualTo(guest.CharacterId));
        const int OwnPartyId = 7;
        var own = new PartyInfo { Id = OwnPartyId, LeaderAccountId = guest.AccountId, LeaderCharacterId = guest.CharacterId, LeaderName = guest.PlayerName };
        own.Members.Add(new PartyInfo.Types.Member { CharacterId = guest.CharacterId, JoinTime = 1000 });
        Assert.That(guest.Party.SetParty(own), Is.True);

        Invite(guest.PlayerName);
        Assert.That(guest.Party.Party?.Id, Is.EqualTo(OwnPartyId));

        Reply(reply);

        if (reply == PartyInviteResponse.Accept) {
            Assert.That(guest.Party.Party?.Id, Is.EqualTo(PartyId));
            Assert.That(guest.Party.Party!.Members.Keys, Is.EquivalentTo(new[] { inviter.CharacterId, guest.CharacterId }));
        } else {
            Assert.That(guest.Party.Party?.Id, Is.EqualTo(OwnPartyId));
        }
    }

    // The World server sends a listing to each channel's members of the party; a member not on this channel any
    // more (a channel move) is skipped, and the leader after them still gets the listing and PartySearch Add.
    // Before, the first such receiver ended the loop: the leader's client kept its register pending.
    [Test]
    public void PartySearch_SkipsAReceiverNotHere() {
        Invite(guest.PlayerName);
        Assert.That(inviter.Party.Party?.Id, Is.EqualTo(PartyId));
        const long Gone = 987654321;
        var set = new PartySearchRequest {
            PartyId = PartyId,
            Id = 3,
            Set = new PartySearchRequest.Types.Set {
                RequestorId = inviter.CharacterId,
                PartySearch = new PartySearchInfo { Id = 3, PartyId = PartyId, Name = "come", Size = 4, LeaderCharacterId = inviter.CharacterId },
            },
        };
        set.ReceiverIds.Add(new[] { Gone, guest.CharacterId, inviter.CharacterId });

        channel.PartySearch(set, null!).GetAwaiter().GetResult();

        Assert.That(inviter.Party.Party!.Search?.Id, Is.EqualTo(3));

        var remove = new PartySearchRequest { PartyId = PartyId, Id = 3, Remove = new PartySearchRequest.Types.Remove() };
        remove.ReceiverIds.Add(new[] { Gone, guest.CharacterId, inviter.CharacterId });
        channel.PartySearch(remove, null!).GetAwaiter().GetResult();

        Assert.That(inviter.Party.Party!.Search, Is.Null);
    }

    private const long ThirdId = 987650;

    private void Tell(Action<ChannelPartyRequest> fill, int partyId = PartyId, params long[] receivers) {
        var request = new ChannelPartyRequest { PartyId = partyId };
        request.ReceiverIds.Add(receivers.Length > 0 ? receivers : [guest.CharacterId]);
        fill(request);
        channel.Party(request, null!).GetAwaiter().GetResult();
    }

    // The guest's accept, with the World telling the guest of a change before it answers: the answer is older than it.
    private void AcceptWhile(Action change, Func<PartyInfo?> held) {
        Invite(guest.PlayerName);
        Party(inviterTest);
        Party(guestTest);
        guestTest.World.PartyInfoWorld = _ => new PartyInfoResponse { Party = held() };
        guestTest.World.PartyWorld = request => {
            PartyResponse response = World(request).Clone();
            change();
            return response;
        };
        Reply(PartyInviteResponse.Accept);
    }

    // The leader leaves right after the accept, before the guest's session has the party. Before, the disband was dropped
    // and the guest stayed in a party the World did not have, which could not be left either.
    [Test]
    public void Accept_PartyEndedBeforeTheAnswer_LeavesNoParty() {
        AcceptWhile(() => Tell(request => request.Disband = new ChannelPartyRequest.Types.Disband { Notify = true }), () => null);

        Assert.That(guest.Party.Party, Is.Null);
        Assert.That(guest.Player.Value.Character.PartyId, Is.Zero);
        Assert.That(Party(guestTest).Last()[2], Is.EqualTo(7));
    }

    // A third player joins, or the lead changes, before the guest's session has the party.
    [TestCase(true)]
    [TestCase(false)]
    public void Accept_PartyChangedBeforeTheAnswer_IsLoadedAgain(bool join) {
        guestTest.World.AddPlayer(ThirdId + 1000, ThirdId, "third");
        inviterTest.World.AddPlayer(ThirdId + 1000, ThirdId, "third"); // the channel reads players with this one
        AcceptWhile(() => {
            if (join) {
                Tell(request => request.AddMember = new ChannelPartyRequest.Types.AddMember { CharacterId = ThirdId, JoinTime = 3000 });
            } else {
                Tell(request => request.UpdateLeader = new ChannelPartyRequest.Types.UpdateLeader { CharacterId = guest.CharacterId });
            }
        }, () => {
            PartyInfo now = party.Clone();
            if (join) {
                now.Members.Add(new PartyInfo.Types.Member { CharacterId = ThirdId, JoinTime = 3000 });
            } else {
                now.LeaderCharacterId = guest.CharacterId;
            }
            return now;
        });

        Assert.That(guest.Party.Party!.Members.ContainsKey(ThirdId), Is.EqualTo(join));
        Assert.That(guest.Party.Party.LeaderCharacterId, Is.EqualTo(join ? inviter.CharacterId : guest.CharacterId));
        // The last thing the client gets is the whole party.
        Assert.That(Convert.ToHexString(Party(guestTest).Last()), Is.EqualTo(Hex(PartyPacket.Load(guest.Party.Party, false))));
    }

    // The World moved the guest on into another party (a searching party that joined a larger one) before the answer.
    [Test]
    public void Accept_MovedOnBeforeTheAnswer_EndsInTheOtherParty() {
        const int OtherPartyId = 9;
        PartyInfo Other() {
            PartyInfo other = party.Clone();
            other.Id = OtherPartyId;
            return other;
        }
        AcceptWhile(() => Tell(request => request.LoadParty = new ChannelPartyRequest.Types.LoadParty(), OtherPartyId), Other);

        Assert.That(guest.Party.Party?.Id, Is.EqualTo(OtherPartyId));
        Assert.That(guest.Player.Value.Character.PartyId, Is.EqualTo(OtherPartyId));
    }

    // Nothing changed meanwhile: one Load, and the World is not asked again.
    [Test]
    public void Accept_WithNoChange_AsksTheWorldNoMore() {
        int asked = 0;
        AcceptWhile(() => { }, () => {
            asked++;
            return party;
        });

        Assert.That(asked, Is.Zero);
        Assert.That(Party(guestTest).Select(packet => packet[2]), Is.EqualTo(new[] { Load }));
    }

    // Changes of another party than the session's: a member who joined there, or its new leader, is not taken in here.
    [Test]
    public void ChangesOfAnotherParty_AreNotTakenIn() {
        Invite(guest.PlayerName);
        Reply(PartyInviteResponse.Accept);
        Party(guestTest);
        guestTest.World.AddPlayer(ThirdId + 1000, ThirdId, "third");
        inviterTest.World.AddPlayer(ThirdId + 1000, ThirdId, "third");

        Tell(request => request.AddMember = new ChannelPartyRequest.Types.AddMember { CharacterId = ThirdId, JoinTime = 3000 }, partyId: 8);
        Tell(request => request.UpdateLeader = new ChannelPartyRequest.Types.UpdateLeader { CharacterId = guest.CharacterId }, partyId: 8);
        Tell(request => request.StartReadyCheck = new ChannelPartyRequest.Types.StartReadyCheck { CharacterId = guest.CharacterId, VoteId = 1 }, partyId: 8);

        Assert.That(guest.Party.Party!.Members.Keys, Is.EquivalentTo(new[] { inviter.CharacterId, guest.CharacterId }));
        Assert.That(guest.Party.Party.LeaderCharacterId, Is.EqualTo(inviter.CharacterId));
        Assert.That(guest.Party.Party.Vote, Is.Null);
        Assert.That(Party(guestTest), Is.Empty);
    }

    // A member still loading (a map change to this server) has no party manager yet. The members after them in the list
    // are told all the same, and the loading one reads the party once it is in. Before, the call threw at the first.
    [Test]
    public void AMemberStillLoading_DoesNotHoldTheOthers() {
        Invite(guest.PlayerName);
        Reply(PartyInviteResponse.Accept);
        Party(inviterTest);
        inviterTest.World.AddPlayer(ThirdId + 1000, ThirdId, "third");
        PartyManager loaded = guest.Party;
        guest.Party = null!;

        Assert.DoesNotThrow(() => {
            Tell(request => request.AddMember = new ChannelPartyRequest.Types.AddMember { CharacterId = ThirdId, JoinTime = 3000 },
                receivers: [guest.CharacterId, inviter.CharacterId]);
            Tell(request => request.LoadParty = new ChannelPartyRequest.Types.LoadParty(), 9);
            Tell(request => request.Invite = new ChannelPartyRequest.Types.Invite { SenderId = inviter.CharacterId, SenderName = inviter.PlayerName }, 9);
        });

        Assert.That(inviter.Party.Party!.Members.ContainsKey(ThirdId), Is.True);
        guest.Party = loaded;
        PartyInfo now = party.Clone();
        now.Members.Add(new PartyInfo.Types.Member { CharacterId = ThirdId, JoinTime = 3000 });
        guestTest.World.AddPlayer(ThirdId + 1000, ThirdId, "third");
        guestTest.World.PartyInfoWorld = _ => new PartyInfoResponse { Party = now };
        guest.Party.CatchUp();
        Assert.That(guest.Party.Party!.Members.ContainsKey(ThirdId), Is.True);
    }

    // A party the World does not have (it was restarted): a leave ends it here. Before, the leave was refused as "not
    // found" each time and the player could join no other.
    [Test]
    public void Leave_OfAPartyTheWorldDoesNotHave_EndsIt() {
        Invite(guest.PlayerName);
        Reply(PartyInviteResponse.Accept);
        Party(guestTest);
        guestTest.World.PartyWorld = _ => new PartyResponse { Error = (int) PartyError.s_party_err_not_found };

        guestHandler.Handle(guest, TestGameSession.Packet(writer => writer.WriteByte(3)));

        Assert.That(guest.Party.Party, Is.Null);
        Assert.That(Party(guestTest).Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(PartyPacket.Disband()) }));
    }

    // The answer's number is shown to the inviter's party as a party error: the client's own five go to the World, any
    // other is dropped.
    [TestCase(9, true)]
    [TestCase(12, true)]
    [TestCase(20, true)]
    [TestCase(21, true)]
    [TestCase(0, false)]
    [TestCase(5, false)]
    [TestCase(200, false)]
    public void Reply_OnlyTheClientsAnswersGoOn(byte reply, bool goesOn) {
        Invite(guest.PlayerName);
        var replies = new System.Collections.Generic.List<int>();
        guestTest.World.PartyWorld = request => {
            replies.Add(request.RespondInvite.Reply);
            return new PartyResponse { PartyId = PartyId };
        };

        Reply((PartyInviteResponse) reply);

        Assert.That(replies, Is.EqualTo(goesOn ? new int[] { reply } : []));
    }

    // Two invites were open and the guest took one: the other's inviter hears the decline that follows.
    [Test]
    public void Decline_FromAPartyWithOthers_GoesOn() {
        Invite(guest.PlayerName);
        Reply(PartyInviteResponse.Accept);
        Party(guestTest);
        int? declined = null;
        guestTest.World.PartyWorld = request => {
            declined = request.RespondInvite.Reply;
            return new PartyResponse { PartyId = PartyId };
        };

        Reply(PartyInviteResponse.RejectTimeout);

        Assert.That(declined, Is.EqualTo((int) PartyInviteResponse.RejectTimeout));
        Assert.That(Party(guestTest), Is.Empty);
    }

    [Test]
    public void Invite_OfTheOwnNameIsRefused() {
        Invite(inviter.PlayerName);

        Assert.That(Party(inviterTest).Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(PartyPacket.Error(PartyError.s_party_err_myself)),
        }));
        Assert.That(inviter.Party.Party, Is.Null);
    }

    [Test]
    public void Invite_OfANameNobodyHasIsRefused() {
        Invite("nobody");

        Assert.That(Party(inviterTest).Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(PartyPacket.Error(PartyError.s_party_err_cannot_invite)),
        }));
        Assert.That(inviter.Party.Party, Is.Null);
        Assert.That(Party(guestTest), Is.Empty);
    }

    // The guest leads a party of two: the leader is asked to take the inviter in, who gets no own party of it. Before,
    // the inviter was left in a party of one with no sign of it, which then refused the joins it asked for.
    [Test]
    public void Invite_ThatBecameARequest_LeavesNoParty() {
        const int OtherPartyId = 7;
        long memberId = guest.CharacterId + 100;
        guestTest.World.AddPlayer(memberId + 1000, memberId, "member");
        var other = new PartyInfo { Id = OtherPartyId, LeaderAccountId = guest.AccountId, LeaderCharacterId = guest.CharacterId, LeaderName = guest.PlayerName };
        other.Members.Add(new PartyInfo.Types.Member { CharacterId = guest.CharacterId, JoinTime = 1000 });
        other.Members.Add(new PartyInfo.Types.Member { CharacterId = memberId, JoinTime = 1000 });
        Assert.That(guest.Party.SetParty(other), Is.True);
        Party(guestTest);

        Invite(guest.PlayerName);

        Assert.That(Party(guestTest).Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(PartyPacket.JoinRequest(inviter.PlayerName)) }));
        Assert.That(Party(inviterTest).Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(PartyPacket.Error(PartyError.s_party_request_invite, guest.PlayerName)),
        }));
        Assert.That(inviter.Party.Party, Is.Null);
        Assert.That(left, Is.EqualTo(new[] { PartyId }));
    }

    // The World refused the invite and could not be told to end the party made for it: the player sees that party and
    // can use or leave it.
    [Test]
    public void Invite_RefusedWhoseLeaveFails_ShowsTheParty() {
        inviterTest.World.PartyWorld = request => request.PartyCase switch {
            PartyRequest.PartyOneofCase.Create => World(request),
            PartyRequest.PartyOneofCase.Invite => new PartyResponse { Error = (int) PartyError.s_party_err_cannot_invite },
            _ => throw new RpcException(new Status(StatusCode.Unavailable, "down")),
        };

        Invite(guest.PlayerName);

        Assert.That(inviter.Party.Party?.Id, Is.EqualTo(PartyId));
        Assert.That(Party(inviterTest).Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(PartyPacket.Load(inviter.Party.Party!, true)),
            Hex(PartyPacket.Error(PartyError.s_party_err_cannot_invite, guest.PlayerName)),
        }));
    }

    // A refused invite of a player who already had the party of one leaves that party alone.
    [Test]
    public void Invite_RefusedKeepsAnOwnPartyOfOne() {
        Invite(guest.PlayerName);
        Reply(PartyInviteResponse.RejectInvite);
        Party(inviterTest);
        inviterTest.World.PartyWorld = request => request.PartyCase == PartyRequest.PartyOneofCase.Invite
            ? new PartyResponse { Error = (int) PartyError.s_party_err_alreadyInvite }
            : World(request);

        Invite(guest.PlayerName);

        Assert.That(inviter.Party.Party?.Id, Is.EqualTo(PartyId));
        Assert.That(left, Is.Empty);
        Assert.That(Party(inviterTest).Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(PartyPacket.Error(PartyError.s_party_err_alreadyInvite, guest.PlayerName)),
        }));
    }

    // The guest holds an open invite until it is answered.
    [TestCase(PartyInviteResponse.RejectInvite)]
    [TestCase(PartyInviteResponse.Accept)]
    public void Invite_IsOpenUntilAnswered(PartyInviteResponse reply) {
        Assert.That(guest.Party.HasInvite, Is.False);
        Invite(guest.PlayerName);
        Assert.That(guest.Party.HasInvite, Is.True);

        Reply(reply);

        Assert.That(guest.Party.HasInvite, Is.False);
    }

    [Test]
    public void Invite_OfAPlayerInAFullerPartyIsRefused() {
        Assume.That(inviter.CharacterId, Is.Not.EqualTo(guest.CharacterId));
        Invite(guest.PlayerName);
        Reply(PartyInviteResponse.Accept);
        Party(inviterTest);
        Party(guestTest);

        // The guest, now a member and not the leader, is invited again.
        Invite(guest.PlayerName);

        Assert.That(Party(guestTest), Is.Empty);
        Assert.That(Party(inviterTest).Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(PartyPacket.Error(PartyError.s_party_err_cannot_invite, guest.PlayerName)),
        }));
    }

    // What the player reads of a World that does not answer: the server-not-found notice, and no party error (it said
    // that the party was not found, of a party that was fine).
    private static void AssertServerNotFound(TestGameSession test) {
        byte[][] sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) is SendOp.Party or SendOp.Notice).ToArray();
        Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(PartyManager.WorldDown().ToArray()) }));
    }

    // World down: each party command answers that the server was not found and the session stays (the exception would
    // have ended it). The party the session holds is left as it was.
    [Test]
    public void WorldDown_InviteThatCreates_AnswersServerNotFound() {
        worldDown = true;

        Assert.DoesNotThrow(() => Invite(guest.PlayerName));

        Assert.That(inviter.Party.Party, Is.Null);
        AssertServerNotFound(inviterTest);
    }

    // The party was made and the guest asked, but the World gave no information on its leader (the inviter): the
    // inviter is told that the server did not answer, and the party is read again a little later.
    [Test]
    public void Invite_ThatCannotSetTheParty_ReadsItAgain() {
        var asked = new System.Collections.Generic.List<PartyRequest.PartyOneofCase>();
        inviterTest.World.PartyWorld = request => {
            asked.Add(request.PartyCase);
            PartyResponse response = World(request);
            inviterTest.World.PlayerInfoWorld = _ => throw new RpcException(new Status(StatusCode.Unavailable, "down"));
            return response;
        };

        Invite(guest.PlayerName);

        Assert.That(asked, Is.EqualTo(new[] { PartyRequest.PartyOneofCase.Create, PartyRequest.PartyOneofCase.Invite }));
        Assert.That(inviter.Party.Party, Is.Null);
        AssertServerNotFound(inviterTest);
        Assert.That(inviter.Party.ReloadPending, Is.True);
        Assert.That(Party(guestTest), Has.Length.EqualTo(1));
    }

    [Test]
    public void WorldDown_InviteAnswer_AnswersServerNotFound() {
        Invite(guest.PlayerName);
        guestTest.TakeSent();
        worldDown = true;

        Assert.DoesNotThrow(() => Reply(PartyInviteResponse.Accept));

        Assert.That(guest.Party.Party, Is.Null);
        AssertServerNotFound(guestTest);
    }

    [TestCase("leave")]
    [TestCase("kick")]
    [TestCase("leader")]
    [TestCase("ready")]
    public void WorldDown_PartyCommand_AnswersServerNotFound(string command) {
        Invite(guest.PlayerName);
        Reply(PartyInviteResponse.Accept);
        inviterTest.TakeSent();
        worldDown = true;

        Assert.DoesNotThrow(() => inviterHandler.Handle(inviter, TestGameSession.Packet(writer => {
            switch (command) {
                case "leave":
                    writer.WriteByte(3);
                    break;
                case "kick":
                    writer.WriteByte(4);
                    writer.WriteLong(guest.CharacterId);
                    break;
                case "leader":
                    writer.WriteByte(17);
                    writer.WriteUnicodeString(guest.PlayerName);
                    break;
                case "ready":
                    writer.WriteByte(46);
                    break;
            }
        })));

        Assert.That(inviter.Party.Party, Is.Not.Null);
        Assert.That(inviter.Party.Party!.LeaderCharacterId, Is.EqualTo(inviter.CharacterId));
        Assert.That(inviter.Party.Party.Members.Keys, Is.EquivalentTo(new[] { inviter.CharacterId, guest.CharacterId }));
        AssertServerNotFound(inviterTest);
    }
}
