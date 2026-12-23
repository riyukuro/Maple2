using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;

namespace Maple2.Server.Tests.Game;

// The party requests the client sends (Party, 0x0058 bytes): what the player is told when the request cannot go
// (the client's own party error texts) and what the world is asked when it can.
public class PartyHandlerTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private PartyHandler handler = null!;
    private readonly List<PartyRequest> asked = [];

    [SetUp]
    public void SetUp() {
        asked.Clear();
        test = new TestGameSession();
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata>()));
        test.Start();
        session.Party = new PartyManager(test.World, session);
        handler = new PartyHandler { World = test.World, ServerTableMetadata = test.ServerTableMetadata };
        test.World.PartyWorld = request => {
            asked.Add(request);
            return new PartyResponse();
        };
        test.TakeSent();
    }

    // The player stands in a party of members' count members; leaderIsSelf tells who leads.
    private Maple2.Model.Game.Party.Party Join(int members, bool leaderIsSelf, int partyId = 5) {
        PartyMember Member(long characterId) => new() {
            PartyId = partyId,
            Info = new PlayerInfo(new CharacterInfo(characterId + 1000, characterId, $"member{characterId}", "", "", Gender.Male, Job.Newbie, 20),
                "", new AchievementInfo(), []) { Channel = 1 },
        };
        session.Player.Value.Character.Level = 20;
        PartyMember me = Member(session.CharacterId);
        PartyMember leader = leaderIsSelf ? me : Member(session.CharacterId + 1);
        var party = new Maple2.Model.Game.Party.Party(partyId, leader);
        party.Members[me.CharacterId] = me;
        party.Members[leader.CharacterId] = leader;
        for (int i = 2; party.Members.Count < members; i++) {
            PartyMember extra = Member(session.CharacterId + i);
            party.Members[extra.CharacterId] = extra;
        }
        typeof(PartyManager).GetField("<Party>k__BackingField", Any)!.SetValue(session.Party, party);
        return party;
    }

    private void Send(byte command, System.Action<Maple2.PacketLib.Tools.ByteWriter>? body = null) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            body?.Invoke(writer);
        }));
    }

    // The error codes of the Party packets sent since the last call (Party packet command 0 is the error).
    private List<PartyError> Errors() => test.TakeSent()
        .Where(packet => TestGameSession.Op(packet) == SendOp.Party && packet[2] == 0)
        .Select(packet => (PartyError) packet[3]).ToList();

    [Test]
    public void Invite_YourselfIsRefused() {
        Send(1, writer => writer.WriteUnicodeString(session.Player.Value.Character.Name));

        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_myself }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void Invite_OnlyTheLeaderMayInvite() {
        Join(2, leaderIsSelf: false);

        Send(1, writer => writer.WriteUnicodeString("someone"));

        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_not_chief }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void Invite_UnknownNameCannotBeInvited() {
        Join(2, leaderIsSelf: true);

        Send(1, writer => writer.WriteUnicodeString("nobody"));

        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_cannot_invite }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void Invite_WithoutAPartyOfAnUnknownNameMakesNone() {
        Send(1, writer => writer.WriteUnicodeString("nobody"));

        Assert.That(asked, Is.Empty);
        Assert.That(session.Party.Party, Is.Null);
        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_cannot_invite }));
    }

    // Both joins from a party of one: the World replaces it, and the player gets the joined party's Load alone, no
    // "party disbanded" before it. Before, the game server refused as already in a party.
    [TestCase(true)]
    [TestCase(false)]
    public void Join_FromAPartyOfOneLoadsTheJoinedParty(bool finder) {
        Join(1, leaderIsSelf: true);
        long leaderId = session.CharacterId + 100;
        test.World.AddPlayer(leaderId + 1000, leaderId, "Leader");
        test.World.AddPlayer(session.AccountId, session.CharacterId, session.PlayerName);
        test.World.PartyWorld = request => {
            asked.Add(request);
            var info = new PartyInfo { Id = 9, LeaderAccountId = leaderId + 1000, LeaderCharacterId = leaderId, LeaderName = "Leader" };
            info.Members.Add(new PartyInfo.Types.Member { CharacterId = leaderId, JoinTime = 1 });
            info.Members.Add(new PartyInfo.Types.Member { CharacterId = session.CharacterId, JoinTime = 2 });
            return new PartyResponse { Party = info };
        };

        SendJoin(finder);

        Assert.That(asked, Has.Count.EqualTo(1));
        Assert.That(session.Party.Id, Is.EqualTo(9));
        Assert.That(session.Party.Party!.Members.Keys, Is.EquivalentTo(new[] { leaderId, session.CharacterId }));
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Party).Select(packet => packet[2]), Is.EqualTo(new byte[] { 9 }));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Join_RefusedKeepsThePartyOfOne(bool finder) {
        Join(1, leaderIsSelf: true);
        test.World.PartyWorld = request => {
            asked.Add(request);
            return new PartyResponse { Error = (int) PartyError.s_party_err_full_limit_player };
        };

        SendJoin(finder);

        Assert.That(asked, Has.Count.EqualTo(1));
        Assert.That(session.Party.Id, Is.EqualTo(5));
        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_full_limit_player }));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Join_FromAPartyWithOthersIsRefused(bool finder) {
        Join(2, leaderIsSelf: true);

        SendJoin(finder);

        Assert.That(asked, Is.Empty);
        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_already }));
    }

    // The party finder's Join (0x17) or the recruit notice's member link (43).
    private void SendJoin(bool finder) {
        if (finder) {
            Send(23, writer => {
                writer.WriteInt(9);
                writer.WriteUnicodeString("Leader");
                writer.WriteLong(77);
            });
        } else {
            Send(43, writer => {
                writer.WriteInt(9);
                writer.WriteInt(23050003);
            });
        }
    }

    [Test]
    public void InviteResponse_InAPartyAlreadyIsRefused() {
        Join(2, leaderIsSelf: true);

        Send(2, writer => {
            writer.WriteUnicodeString("leader");
            writer.WriteByte(0);
            writer.WriteInt(9);
        });

        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_already }));
        Assert.That(asked, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void InviteResponse_TheWorldGetsTheAnswerAndItsErrorIsShown(bool error) {
        test.World.PartyWorld = request => {
            asked.Add(request);
            return new PartyResponse { Error = error ? (int) PartyError.s_party_err_already : 0, Party = new PartyInfo { Id = 9 } };
        };

        Send(2, writer => {
            writer.WriteUnicodeString("leader");
            writer.WriteByte(1);
            writer.WriteInt(9);
        });

        PartyRequest.Types.RespondInvite respond = asked.Single().RespondInvite;
        Assert.That(respond.PartyId, Is.EqualTo(9));
        Assert.That(respond.Reply, Is.EqualTo(1));
        // A refusal is shown as is; an acceptance whose party has no leader to load is not found.
        Assert.That(Errors(), Is.EqualTo(new[] { error ? PartyError.s_party_err_already : PartyError.s_party_err_not_found }));
    }

    [TestCase((byte) 3)]
    [TestCase((byte) 17)]
    public void LeaveAndSetLeader_WithoutAPartyAreNotFound(byte command) {
        Send(command, writer => writer.WriteUnicodeString("x"));

        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_not_found }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void Kick_WithoutAPartyIsNotFound() {
        Send(4, writer => writer.WriteLong(77));

        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_not_found }));
    }

    [Test]
    public void Leave_AsksTheWorldAndShowsItsError() {
        Join(3, leaderIsSelf: false, partyId: 7);
        test.World.PartyWorld = request => {
            asked.Add(request);
            return new PartyResponse { Error = (int) PartyError.s_party_err_not_chief };
        };

        Send(3);

        Assert.That(asked.Single().Leave.PartyId, Is.EqualTo(7));
        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_not_chief }));
    }

    [Test]
    public void Kick_AsksTheWorldForTheTarget() {
        Join(3, leaderIsSelf: true, partyId: 7);

        Send(4, writer => writer.WriteLong(77));

        PartyRequest.Types.Kick kick = asked.Single().Kick;
        Assert.That(kick.PartyId, Is.EqualTo(7));
        Assert.That(kick.ReceiverId, Is.EqualTo(77));
        Assert.That(Errors(), Is.Empty);
    }

    [Test]
    public void SetLeader_UnknownNameIsNotExist() {
        Join(3, leaderIsSelf: true);

        Send(17, writer => writer.WriteUnicodeString("nobody"));

        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_not_exist }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void VoteKick_FeatureOffIsDropped() {
        test.SetFeaturesOff(PartyHandler.VoteKickFeature);
        Join(4, leaderIsSelf: true);

        Send(45, writer => writer.WriteLong(session.CharacterId + 2));

        Assert.That(Errors(), Is.Empty);
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void VoteKick_WithoutAPartyIsNotFound() {
        Send(45, writer => writer.WriteLong(77));

        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_not_found }));
    }

    [Test]
    public void VoteKick_YourselfOrAStrangerIsDropped() {
        Join(4, leaderIsSelf: true);

        Send(45, writer => writer.WriteLong(session.CharacterId));
        Send(45, writer => writer.WriteLong(99999));

        Assert.That(Errors(), Is.Empty);
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void VoteKick_NeedsFourMembers() {
        Join(3, leaderIsSelf: true);

        Send(45, writer => writer.WriteLong(session.CharacterId + 2));

        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_vote_need_more_people }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void VoteKick_OfAFullPartyAsksTheWorld() {
        Join(4, leaderIsSelf: true, partyId: 7);

        Send(45, writer => writer.WriteLong(session.CharacterId + 2));

        PartyRequest.Types.VoteKick vote = asked.Single().VoteKick;
        Assert.That(vote.PartyId, Is.EqualTo(7));
        Assert.That(vote.TargetUserId, Is.EqualTo(session.CharacterId + 2));
    }

    [Test]
    public void VoteKick_WhileAVoteRunsIsRefused() {
        Maple2.Model.Game.Party.Party party = Join(4, leaderIsSelf: true);
        party.LastVoteTime = System.DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        party.Vote = (PartyVote) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PartyVote));

        Send(45, writer => writer.WriteLong(session.CharacterId + 2));

        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_already_vote }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void ReadyCheck_WithoutAPartyOrAsAMemberIsRefused() {
        Send(46);
        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_not_found }));

        Join(2, leaderIsSelf: false);
        Send(46);
        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_not_chief }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void ReadyCheck_TheLeaderAsksTheWorld() {
        Join(2, leaderIsSelf: true, partyId: 7);

        Send(46);

        Assert.That(asked.Single().ReadyCheck.PartyId, Is.EqualTo(7));
        Assert.That(Errors(), Is.Empty);
    }

    [Test]
    public void VoteReply_WithoutAPartyIsNotFoundAndWithOneGoesToTheWorld() {
        Send(48, writer => {
            writer.WriteInt(3);
            writer.WriteBool(true);
        });
        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_not_found }));

        Join(2, leaderIsSelf: false, partyId: 7);
        Send(48, writer => {
            writer.WriteInt(3);
            writer.WriteBool(true);
        });

        PartyRequest.Types.VoteReply reply = asked.Single().VoteReply;
        Assert.That(reply.PartyId, Is.EqualTo(7));
        Assert.That(reply.VoteId, Is.EqualTo(3));
        Assert.That(reply.Reply, Is.True);
    }

    [Test]
    public void CancelPartySearch_NeedsAPartyAndSendsTheKind() {
        Send(34, writer => writer.WriteByte(2));
        Assert.That(asked, Is.Empty);

        Join(2, leaderIsSelf: false, partyId: 7);
        Send(34, writer => writer.WriteByte(2));

        PartyRequest.Types.CancelDungeonMatch cancel = asked.Single().CancelDungeonMatch;
        Assert.That(cancel.PartyId, Is.EqualTo(7));
        Assert.That(cancel.Kind, Is.EqualTo(2));
    }

    [TestCase((byte) 39)]
    [TestCase((byte) 43)]
    public void JoinDungeonRecruit_InAPartyAlreadyIsRefused(byte command) {
        Join(2, leaderIsSelf: true);

        Send(command, writer => {
            writer.WriteInt(9);
            writer.WriteInt(23050003);
        });

        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_already }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void JoinDungeonRecruit_AsAMemberAsksTheWorldWithTheRoom() {
        test.World.PartyWorld = request => {
            asked.Add(request);
            return new PartyResponse { Party = new PartyInfo { Id = 9 } };
        };
        Send(43, writer => {
            writer.WriteInt(9);
            writer.WriteInt(23050003);
        });

        PartyRequest.Types.JoinDungeonRecruit join = asked.Single().JoinDungeonRecruit;
        Assert.That(join.PartyId, Is.EqualTo(9));
        Assert.That(join.RoomId, Is.EqualTo(23050003));
        Assert.That(join.Helper, Is.False);
    }

    [Test]
    public void JoinDungeonRecruit_AsAHelperWithoutTheRewardIsDropped() {
        Send(39, writer => {
            writer.WriteInt(9);
            writer.WriteInt(23050003);
        });

        Assert.That(asked, Is.Empty);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void SummonParty_WithoutTheMeretsDoesNothing() {
        Join(2, leaderIsSelf: true);

        Send(29);

        Assert.That(test.TakeSent(), Is.Empty);
        Assert.That(asked, Is.Empty);
    }

    // The dungeon match errors (DungeonMatch command 0: error byte, int param) sent since the last call.
    private List<(DungeonMatchError Error, int Param)> MatchErrors() => test.TakeSent()
        .Where(packet => TestGameSession.Op(packet) == SendOp.DungeonMatch && packet[2] == 0)
        .Select(packet => ((DungeonMatchError) packet[3], System.BitConverter.ToInt32(packet, 4))).ToList();

    private static DungeonRoomMetadata Room(int id, DungeonGroupType group, int maxUsers = 4, int minLevel = 0,
                                            bool randomMatch = false, int gearScore = 0) {
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(id, 2000000 + id);
        return room with {
            GroupType = group,
            UseRandomMatch = randomMatch,
            Limit = room.Limit with { MaxUserCount = maxUsers, MinLevel = minLevel, GearScore = gearScore },
        };
    }

    private void Rooms(params DungeonRoomMetadata[] rooms) =>
        test.SetTable(new DungeonRoomTable(rooms.ToDictionary(room => room.Id)));

    // Party 32: byte kind, int count, the room ids, bool rewarded.
    private void Search(byte kind, params int[] roomIds) => Send(32, writer => {
        writer.WriteByte(kind);
        writer.WriteInt(roomIds.Length);
        foreach (int id in roomIds) {
            writer.WriteInt(id);
        }
        writer.WriteBool(false);
    });

    [Test]
    public void DungeonMatch_PickedRoomsGoToTheWorldOnce() {
        Rooms(Room(101, DungeonGroupType.normal, maxUsers: 4), Room(102, DungeonGroupType.raid, maxUsers: 10));

        Search(1, 101, 102, 101);

        PartyRequest.Types.DungeonMatch match = asked.Single().DungeonMatch;
        Assert.That(match.Kind, Is.EqualTo(1));
        Assert.That(match.Rooms.Select(room => (room.Id, room.MinUsers, room.MaxUsers)),
            Is.EqualTo(new[] { (101, 1, 4), (102, 1, 10) }));
        Assert.That(MatchErrors(), Is.Empty);
    }

    [Test]
    public void DungeonMatch_WithNoPickedRoomSearchesTheRecommendedNormalRooms() {
        Rooms(Room(101, DungeonGroupType.normal), Room(102, DungeonGroupType.raid), Room(103, DungeonGroupType.@event),
            Room(104, DungeonGroupType.normal, minLevel: 99));

        Search(1);

        Assert.That(asked.Single().DungeonMatch.Rooms.Select(room => room.Id), Is.EquivalentTo(new[] { 101, 102 }));
    }

    [TestCase((byte) 1)]
    [TestCase((byte) 3)]
    public void DungeonMatch_WithNoRoomToRecommendIsNotFound(byte kind) {
        Rooms(Room(103, DungeonGroupType.@event));

        Search(kind);

        Assert.That(MatchErrors(), Is.EqualTo(new[] { (DungeonMatchError.s_dungeonMatch_error_notFoundDungeon, 0) }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void DungeonMatch_RecommendedRoomsAllTooSmallGiveTheLargestCount() {
        Join(4, leaderIsSelf: true);
        Rooms(Room(101, DungeonGroupType.normal, maxUsers: 2), Room(102, DungeonGroupType.normal, maxUsers: 3));

        Search(1);

        Assert.That(MatchErrors(), Is.EqualTo(new[] { (DungeonMatchError.s_dungeonMatch_error_overMaxRegisterUser, 3) }));
        Assert.That(asked, Is.Empty);
    }

    [TestCase(103, Description = "a room of another kind")]
    [TestCase(999, Description = "a room the table lacks")]
    public void DungeonMatch_APickedRoomThatCannotBeEnteredIsRefused(int roomId) {
        Rooms(Room(101, DungeonGroupType.normal), Room(103, DungeonGroupType.@event));

        Search(1, roomId);

        Assert.That(MatchErrors(), Is.EqualTo(new[] { (DungeonMatchError.s_dungeonMatch_error_containCouldNotEnter, 0) }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void DungeonMatch_OneRefusedAmongSeveralPickedRefusesTheSearch() {
        Rooms(Room(101, DungeonGroupType.normal), Room(102, DungeonGroupType.normal, minLevel: 99));

        Search(1, 101, 102);

        Assert.That(MatchErrors(), Is.EqualTo(new[] { (DungeonMatchError.s_dungeonMatch_error_containCouldNotEnter, 0) }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void DungeonMatch_UnderTheRoomLevelLacksTheRequirement() {
        Join(2, leaderIsSelf: true);
        Rooms(Room(101, DungeonGroupType.normal, minLevel: 21));

        Search(1, 101);

        Assert.That(MatchErrors(), Is.EqualTo(new[] { (DungeonMatchError.s_dungeonMatch_error_lackRequire, 0) }));
        Assert.That(asked, Is.Empty);
    }

    // The client sends Party 32 with kind 1 only; a picked room under another kind is a room that cannot be entered.
    [TestCase((byte) 3, DungeonGroupType.@event)]
    [TestCase((byte) 4, DungeonGroupType.lapenta)]
    public void DungeonMatch_AnotherKindWithAPickedRoomIsRefused(byte kind, DungeonGroupType group) {
        Rooms(Room(103, group));

        Search(kind, 103);

        Assert.That(MatchErrors(), Is.EqualTo(new[] { (DungeonMatchError.s_dungeonMatch_error_containCouldNotEnter, 0) }));
        Assert.That(asked, Is.Empty);
    }

    // A limitEnter room without a count left cannot be entered, so it is not searched (Party 32 and 33).
    [TestCase((byte) 32)]
    [TestCase((byte) 33)]
    public void DungeonMatch_ALimitEnterRoomWithNoCountLeftIsRefused(byte command) {
        DungeonRoomMetadata room = Room(101, DungeonGroupType.normal, randomMatch: true);
        Rooms(room with { LimitEnter = true, Reward = room.Reward with { Count = 1 } });
        session.Dungeon.Records[101] = new Maple2.Model.Game.Dungeon.DungeonRecord(101) {
            UnionClears = 1, UnionCooldownTimestamp = System.DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600,
        };

        if (command == 32) {
            Search(1, 101);
        } else {
            Send(33, writer => writer.WriteInt(101));
        }

        Assert.That(MatchErrors(), Is.EqualTo(new[] { (DungeonMatchError.s_dungeonMatch_error_containCouldNotEnter, 0) }));
        Assert.That(asked, Is.Empty);
    }

    // An offline member's level does not count: the client's GetMinMemberLevel and GetMinMemberGearScore skip
    // offline members (partymanager.cpp:860-888).
    [Test]
    public void DungeonMatch_AnOfflineMembersLevelDoesNotCount() {
        Maple2.Model.Game.Party.Party party = Join(2, leaderIsSelf: true);
        PlayerInfo offline = party.Members.Values.First(member => member.CharacterId != session.CharacterId).Info;
        offline.Level = 1;
        offline.Channel = -1;
        Rooms(Room(101, DungeonGroupType.normal, minLevel: 20));

        Search(1, 101);

        Assert.That(MatchErrors(), Is.Empty);
        Assert.That(asked.Single().DungeonMatch.Rooms.Select(room => room.Id), Is.EqualTo(new[] { 101 }));
    }

    // An online member's level still counts.
    [Test]
    public void DungeonMatch_AnOnlineMembersLevelCounts() {
        Maple2.Model.Game.Party.Party party = Join(2, leaderIsSelf: true);
        party.Members.Values.First(member => member.CharacterId != session.CharacterId).Info.Level = 1;
        Rooms(Room(101, DungeonGroupType.normal, minLevel: 20));

        Search(1, 101);

        Assert.That(MatchErrors(), Is.EqualTo(new[] { (DungeonMatchError.s_dungeonMatch_error_lackRequire, 0) }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void DungeonMatch_ABlockingEnterStateLacksTheRequirement() {
        Rooms(Room(101, DungeonGroupType.normal));
        session.Player.Value.Character.DungeonEnterLimits[101] = DungeonEnterLimit.Gearscore;

        Search(1, 101);

        Assert.That(MatchErrors(), Is.EqualTo(new[] { (DungeonMatchError.s_dungeonMatch_error_lackRequire, 0) }));
        Assert.That(asked, Is.Empty);
    }

    // Another member's enter state of 10 or more refuses the party's search as the requester's own does
    // (CPartyManager::CanEnterDungeonRoom tests every member, partymanager.cpp:561).
    [Test]
    public void DungeonMatch_AMembersBlockingEnterStateLacksTheRequirement() {
        Maple2.Model.Game.Party.Party party = Join(2, leaderIsSelf: true);
        party.Members.Values.First(member => member.CharacterId != session.CharacterId).Info.DungeonEnterLimits[101] = DungeonEnterLimit.Gearscore;
        Rooms(Room(101, DungeonGroupType.normal));

        Search(1, 101);

        Assert.That(MatchErrors(), Is.EqualTo(new[] { (DungeonMatchError.s_dungeonMatch_error_lackRequire, 0) }));
        Assert.That(asked, Is.Empty);
    }

    // A member's state under 10 (a rookie or veteran) does not refuse it.
    [Test]
    public void DungeonMatch_AMembersRookieStateSearches() {
        Maple2.Model.Game.Party.Party party = Join(2, leaderIsSelf: true);
        party.Members.Values.First(member => member.CharacterId != session.CharacterId).Info.DungeonEnterLimits[101] = DungeonEnterLimit.Rookie;
        Rooms(Room(101, DungeonGroupType.normal));

        Search(1, 101);

        Assert.That(asked.Single().DungeonMatch.Rooms.Select(room => room.Id), Is.EqualTo(new[] { 101 }));
    }

    [Test]
    public void DungeonMatch_APartyOverTheRoomSizeGetsTheSmallestCount() {
        Join(4, leaderIsSelf: true);
        Rooms(Room(101, DungeonGroupType.normal, maxUsers: 3), Room(102, DungeonGroupType.normal, maxUsers: 2));

        Search(1, 101, 102);

        Assert.That(MatchErrors(), Is.EqualTo(new[] { (DungeonMatchError.s_dungeonMatch_error_overMaxRegisterUser, 2) }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void DungeonMatch_AMemberInsideADungeonStopsTheSearch() {
        Maple2.Model.Game.Party.Party party = Join(2, leaderIsSelf: true);
        party.Members.Values.First(member => member.CharacterId != session.CharacterId).Info.DungeonId = 7;
        Rooms(Room(101, DungeonGroupType.normal));

        Search(1, 101);

        Assert.That(MatchErrors(), Is.EqualTo(new[] { (DungeonMatchError.s_dungeonMatch_error_insideDungeonUser, 0) }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void DungeonMatch_TheWorldsRefusalIsAPartyError() {
        Rooms(Room(101, DungeonGroupType.normal));
        test.World.PartyWorld = request => {
            asked.Add(request);
            return new PartyResponse { Error = (int) PartyError.s_party_err_not_chief };
        };

        Search(1, 101);

        Assert.That(asked, Has.Count.EqualTo(1));
        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_not_chief }));
    }

    [Test]
    public void DungeonMatch_ATruncatedSearchIsDropped() {
        Send(32, writer => writer.WriteByte(1));

        Assert.That(asked, Is.Empty);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    [TestCase(DungeonGroupType.normal, (byte) 1)]
    [TestCase(DungeonGroupType.worldBossDungeon, (byte) 2)]
    [TestCase(DungeonGroupType.@event, (byte) 3)]
    [TestCase(DungeonGroupType.lapenta, (byte) 4)]
    public void PartySearch_SearchesTheRoomUnderItsGroupsKind(DungeonGroupType group, byte kind) {
        Rooms(Room(101, group, randomMatch: true));

        Send(33, writer => writer.WriteInt(101));

        PartyRequest.Types.DungeonMatch match = asked.Single().DungeonMatch;
        Assert.That(match.Kind, Is.EqualTo(kind));
        Assert.That(match.Rooms.Single().Id, Is.EqualTo(101));
    }

    [TestCase(101, Description = "a room without random match")]
    [TestCase(999, Description = "a room the table lacks")]
    public void PartySearch_OfARoomWithoutThePartySearchIsRefused(int roomId) {
        Rooms(Room(101, DungeonGroupType.normal, randomMatch: false));

        Send(33, writer => writer.WriteInt(roomId));

        Assert.That(MatchErrors(), Is.EqualTo(new[] { (DungeonMatchError.s_dungeonMatch_error_containCouldNotEnter, 0) }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void PartySearch_ATruncatedRequestIsDropped() {
        Send(33, writer => writer.WriteShort(1));

        Assert.That(asked, Is.Empty);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    private void JoinListing() => Send(23, writer => {
        writer.WriteInt(9);
        writer.WriteUnicodeString("Leader");
        writer.WriteLong(77);
    });

    [Test]
    public void SearchPartyJoin_InAPartyAlreadyIsRefused() {
        Join(2, leaderIsSelf: false);

        JoinListing();

        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_already }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void SearchPartyJoin_TheWorldsAnswerCarriesTheLeadersName() {
        test.World.PartyWorld = request => {
            asked.Add(request);
            return new PartyResponse { Error = 0x20, LeaderName = "Leader" };
        };

        JoinListing();

        PartyRequest.Types.JoinByPartySearch join = asked.Single().JoinByPartySearch;
        Assert.That((join.PartyId, join.PartySearchId), Is.EqualTo((9, 77L)));
        Assert.That(test.TakeSent().Select(System.Convert.ToHexString),
            Is.EqualTo(new[] { System.Convert.ToHexString(PartyPacket.Error((PartyError) 0x20, "Leader").ToArray()) }));
        Assert.That(session.Party.Party, Is.Null);
    }

    [Test]
    public void SearchPartyJoin_AcceptedLoadsTheParty() {
        const long leaderId = 4242;
        test.World.AddPlayer(session.AccountId, session.CharacterId, session.PlayerName);
        test.World.AddPlayer(leaderId + 1000, leaderId, "Leader");
        test.World.PartyWorld = request => {
            asked.Add(request);
            return new PartyResponse {
                Party = new PartyInfo {
                    Id = 9, LeaderCharacterId = leaderId, LeaderAccountId = leaderId + 1000, LeaderName = "Leader",
                    Members = { new PartyInfo.Types.Member { CharacterId = leaderId }, new PartyInfo.Types.Member { CharacterId = session.CharacterId } },
                },
            };
        };

        JoinListing();

        Assert.That(session.Party.Id, Is.EqualTo(9));
        Assert.That(session.Party.Party!.Members.Keys, Is.EquivalentTo(new[] { leaderId, session.CharacterId }));
        Assert.That(Errors(), Is.Empty);
    }

    [Test]
    public void JoinDungeonRecruit_ABlockingEnterStateShowsTheEntranceLimit() {
        session.Player.Value.Character.DungeonEnterLimits[23050003] = DungeonEnterLimit.MinLevel;

        Send(43, writer => {
            writer.WriteInt(9);
            writer.WriteInt(23050003);
        });

        Assert.That(test.TakeSent().Select(System.Convert.ToHexString),
            Is.EqualTo(new[] { System.Convert.ToHexString(FieldEntrancePacket.Error(23050003, DungeonEnterLimit.MinLevel).ToArray()) }));
        Assert.That(asked, Is.Empty);
    }

    [Test]
    public void JoinDungeonRecruit_TheWorldsRefusalIsShown() {
        test.World.PartyWorld = request => {
            asked.Add(request);
            return new PartyResponse { Error = (int) PartyError.s_party_err_full };
        };

        Send(43, writer => {
            writer.WriteInt(9);
            writer.WriteInt(23050003);
        });

        Assert.That(Errors(), Is.EqualTo(new[] { PartyError.s_party_err_full }));
        Assert.That(session.Party.Party, Is.Null);
    }

    [Test]
    public void SummonParty_ARecallThatCannotGoReturnsTheMerets() {
        Join(2, leaderIsSelf: true);
        // A field whose cash call row forbids the recall.
        FieldInfo metadata = typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("Metadata")!;
        metadata.SetValue(session.Field, session.Field!.Metadata with { CashCall = new MapMetadataCashCall(false, false, false, false, false) });
        session.Currency.ChangeMeret(10_000, reportSpent: false);
        test.TakeSent();

        Send(29);

        Assert.That(session.Currency.Meret, Is.EqualTo(10_000));
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Party), Is.Empty);
    }
}
