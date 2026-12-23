using Grpc.Core;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Game.PacketHandlers;

public class PartyHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Party;

    private enum Command : byte {
        Invite = 1,
        InviteResponse = 2,
        Leave = 3,
        Kick = 4,
        SetLeader = 17,
        SearchPartyJoin = 23,
        SummonParty = 29,
        DungeonMatch = 32,
        PartySearch = 33,
        CancelPartySearch = 34,
        VoteKick = 45,
        ReadyCheck = 46,
        VoteReply = 48,
        Unknown39 = 39,
        DungeonMemberConfirm = 43,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required WorldClient World { private get; init; }
    public required ServerTableMetadataStorage ServerTableMetadata { private get; init; }
    private ConstantsTable Constants => ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Invite:
                HandleInvite(session, packet);
                return;
            case Command.InviteResponse:
                HandleInviteResponse(session, packet);
                return;
            case Command.Leave:
                HandleLeave(session, packet);
                return;
            case Command.Kick:
                HandleKick(session, packet);
                return;
            case Command.SetLeader:
                HandleSetLeader(session, packet);
                return;
            case Command.SearchPartyJoin:
                HandleMatchPartyJoin(session, packet);
                return;
            case Command.SummonParty:
                HandleSummonParty(session);
                return;
            case Command.DungeonMatch:
                HandleDungeonMatch(session, packet);
                return;
            case Command.PartySearch:
                HandlePartySearch(session, packet);
                return;
            case Command.CancelPartySearch:
                HandleCancelPartySearch(session, packet);
                return;
            case Command.VoteKick:
                HandleVoteKick(session, packet);
                return;
            case Command.ReadyCheck:
                HandleReadyCheck(session);
                return;
            case Command.VoteReply:
                HandleVoteReply(session, packet);
                return;
            case Command.Unknown39:
                HandleJoinDungeonRecruit(session, packet, helper: true);
                return;
            case Command.DungeonMemberConfirm:
                HandleJoinDungeonRecruit(session, packet, helper: false);
                return;
        }

    }

    private void HandleInvite(GameSession session, IByteReader packet) {
        string playerName = packet.ReadUnicodeString();

        if (string.Equals(playerName, session.PlayerName, StringComparison.OrdinalIgnoreCase)) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_myself));
            return;
        }
        if (CharacterLimits.RefuseInvite(session, Environment.TickCount64)) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_cannot_invite));
            return;
        }

        if (session.Party.Party != null && session.Party.Party.LeaderCharacterId != session.CharacterId) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_not_chief));
            return;
        }
        // The client leaves this to the server and has only the text ("...at a dungeon boss").
        if (FightsDungeonBoss(session)) {
            session.Send(PartyPacket.Error(PartyError.s_party_invite_boss_room));
            return;
        }

        long characterId;
        using (GameStorage.Request db = session.GameStorage.Context()) {
            characterId = db.GetCharacterId(playerName);
        }
        if (characterId == 0) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_cannot_invite));
            return;
        }

        // A player with no party gets one with the invite, and is told of it (Load) once the invite is out: an invite
        // that was refused at once, or that became a request to the leader of a party, leaves no party behind.
        PartyInfo? made = null;
        if (session.Party.Party == null) {
            PartyResponse? response = TryParty(session, new PartyRequest {
                RequestorId = session.CharacterId,
                Create = new PartyRequest.Types.Create { },
            });
            if (response == null) {
                return;
            }

            var error = (PartyError) response.Error;
            if (error != PartyError.none) {
                session.Send(PartyPacket.Error(error));
                return;
            }
            made = response.Party;
        }

        PartyResponse? invited = TryParty(session, new PartyRequest {
            RequestorId = session.CharacterId,
            Invite = new PartyRequest.Types.Invite {
                PartyId = made?.Id ?? session.Party.Id,
                ReceiverId = characterId,
            },
        });
        if (invited is { Error: (int) PartyError.none }) {
            if (made != null) {
                session.Party.SetParty(invited.Party ?? made, joinNotify: true);
            }
            return;
        }

        if (made != null && !LeaveMadeParty(session, made.Id)) {
            // The World still holds the party: the player is told of it, so it can be used or left.
            session.Party.SetParty(made, joinNotify: true);
        }
        if (invited != null) {
            session.Send(PartyPacket.Error((PartyError) invited.Error, playerName));
        }
    }

    // Ends on the World a party made for an invite that did not go out; the player was not told of it.
    private bool LeaveMadeParty(GameSession session, int partyId) {
        try {
            World.Party(new PartyRequest {
                RequestorId = session.CharacterId,
                Leave = new PartyRequest.Types.Leave {
                    PartyId = partyId,
                },
            });
            return true;
        } catch (RpcException ex) {
            Logger.Error(ex, "Leaving the party made for a refused invite failed for {CharacterId}", session.CharacterId);
            return false;
        }
    }

    // A design lab room is its owner's test room: its owner invites and kicks there at any time.
    private static bool FightsDungeonBoss(GameSession session) =>
        session.Field is DungeonFieldManager { DesignLabOwner: 0 } room && room.FightsBoss();

    // The party of one that a join replaced on the World goes without a packet: the client's Load of the joined party
    // replaces it (OnPartyInfo).
    private static void SetJoinedParty(GameSession session, PartyInfo joined) {
        if (session.Party.Party != null && session.Party.Party.Id != joined.Id) {
            session.Party.RemoveParty();
        }
        session.Party.SetParty(joined, joinNotify: true);
    }

    private void HandleInviteResponse(GameSession session, IByteReader packet) {
        string name = packet.ReadUnicodeString();
        PartyInviteResponse response = (PartyInviteResponse) packet.ReadByte();
        int partyId = packet.ReadInt();
        // The number is shown to the inviter's whole party as a party error, so only the client's own answers go on.
        if (!Enum.IsDefined(response)) {
            Logger.Debug("Party invite answer {Response} of {CharacterId} is none the client sends", (byte) response, session.CharacterId);
            return;
        }
        session.Party.InviteAnswered(partyId);

        // A party of one (a search or recruit party, or a party whose others left) may answer: the client shows the
        // invite in any party (CPartyManager::OnPartyInvite) and World replaces that party on an accept. Any party may
        // decline: a player who took another invite meanwhile still answers this one, and the inviter hears it.
        if (response == PartyInviteResponse.Accept && session.Party.Party is { Members.Count: > 1 }) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_already));
            return;
        }

        PartyResponse? partyResponse = TryParty(session, new PartyRequest {
            RequestorId = session.CharacterId,
            RespondInvite = new PartyRequest.Types.RespondInvite {
                PartyId = partyId,
                Reply = (int) response,
            },
        });
        if (partyResponse == null) {
            return;
        }
        var error = (PartyError) partyResponse.Error;
        if (error != PartyError.none) {
            session.Send(PartyPacket.Error(error));
            return;
        }

        if (response == PartyInviteResponse.Accept) {
            SetJoinedParty(session, partyResponse.Party);
        }
    }

    private void HandleLeave(GameSession session, IByteReader packet) {
        if (session.Party.Party is not { } party) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_not_found));
            return;
        }

        PartyResponse? response = TryParty(session, new PartyRequest {
            RequestorId = session.CharacterId,
            Leave = new PartyRequest.Types.Leave {
                PartyId = party.Id,
            },
        });
        if (response == null) {
            return;
        }
        if (response.Error == (int) PartyError.s_party_err_not_found && session.Party.Id == party.Id) {
            // The World has no such party, or not with this player in it (a restarted World holds none): what is left
            // of it here goes too, or the player could neither leave it nor join another.
            session.Party.Disband(notify: true);
            return;
        }
        SendError(session, response);
    }

    private void HandleKick(GameSession session, IByteReader packet) {
        long targetCharacterId = packet.ReadLong();
        if (session.Party.Party == null) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_not_found));
            return;
        }

        // Refused as the invite is. A kick vote that passes is not: its other refusals speak of votes in a boss fight.
        if (session.Party.Party.LeaderCharacterId == session.CharacterId && FightsDungeonBoss(session)) {
            session.Send(PartyPacket.Error(PartyError.s_party_expel_boss_room));
            return;
        }

        PartyResponse? response = TryParty(session, new PartyRequest {
            RequestorId = session.CharacterId,
            Kick = new PartyRequest.Types.Kick {
                PartyId = session.Party.Id,
                ReceiverId = targetCharacterId,
            },
        });
        if (response == null) {
            return;
        }

        ApplyDesignLabKick(session, response.Error, targetCharacterId);
        SendError(session, response);
    }

    // The owner's kick from the party window while in its own design lab room is a kick from the room too: the member
    // may not come back this run, even when invited again (DesignLabGuests). It is hooked here, on the kick's answer,
    // because only the leader's own kick gets no error back, and a kick that leaves two members disbands the party
    // with no member removal sent. Runs on the room's field thread before its next tick, so the guest goes as kicked.
    internal static void ApplyDesignLabKick(GameSession session, int error, long targetCharacterId) {
        if (error == (int) PartyError.none
            && session.Field is { DesignLabGuests: { } guests } labField
            && labField.DesignLabOwner == session.CharacterId) {
            guests.Kick(targetCharacterId);
        }
    }

    private void HandleSetLeader(GameSession session, IByteReader packet) {
        string targetName = packet.ReadUnicodeString();
        if (session.Party.Party == null) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_not_found));
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        long targetCharacterId = db.GetCharacterId(targetName);
        if (targetCharacterId == 0) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_not_exist));
            return;
        }

        PartyResponse? response = TryParty(session, new PartyRequest {
            RequestorId = session.CharacterId,
            UpdateLeader = new PartyRequest.Types.UpdateLeader {
                PartyId = session.Party.Id,
                CharacterId = targetCharacterId,
            },
        });
        if (response == null) {
            return;
        }
        SendError(session, response);
    }

    // A World server that cannot be reached: the exception would end the session (Session.StartInternal), so it is
    // logged and the player is told that the server was not found (the party itself may be there).
    private PartyResponse? TryParty(GameSession session, PartyRequest request) {
        try {
            return World.Party(request);
        } catch (RpcException ex) {
            Logger.Error(ex, "Party {Case} for {CharacterId}: the World server did not answer", request.PartyCase, session.CharacterId);
            session.Send(PartyManager.WorldDown());
            return null;
        }
    }

    // World refuses a party command with an error code (not leader, not found, ...); KMS2 shows it to the player.
    private static void SendError(GameSession session, PartyResponse response) {
        var error = (PartyError) response.Error;
        if (error != PartyError.none) {
            session.Send(PartyPacket.Error(error));
        }
    }

    private void HandleMatchPartyJoin(GameSession session, IByteReader packet) {
        int partyId = packet.ReadInt();
        string leaderName = packet.ReadUnicodeString();
        long partySearchId = packet.ReadLong();

        // Alone in an own party (a listing of one, or an invite no one took) the client offers the join, and World
        // replaces that party once it is made.
        if (session.Party.Party is { Members.Count: > 1 }) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_already));
            return;
        }
        // To a listing with approval each join puts a line in the leader's messenger, as an invite does. Type 1: 0 would
        // end the wait of a register that is under way.
        if (CharacterLimits.RefuseInvite(session, Environment.TickCount64)) {
            session.Send(PartySearchPacket.Error(PartySearchError.s_partysearch_err_server_lastaction, 1));
            return;
        }

        PartyResponse? response = TryParty(session, new PartyRequest {
            RequestorId = session.CharacterId,
            JoinByPartySearch = new PartyRequest.Types.JoinByPartySearch {
                PartyId = partyId,
                PartySearchId = partySearchId,
            },
        });
        if (response == null) {
            return;
        }

        // 0x20 (a listing with approval): "You requested to join {0}'s party." with the leader's name.
        if (response.Error != (int) PartyError.none) {
            session.Send(PartyPacket.Error((PartyError) response.Error, response.LeaderName));
            return;
        }

        SetJoinedParty(session, response.Party);
    }

    // UIMessenger::FUN_141a17bc0 (uimessenger.cpp:2502, join as a dungeon helper) and
    // UIMessenger::OnDungeonMemberConfirm (uimessenger.cpp:2520, join as a member): party id and dungeon room id from
    // the confirm box of a recruiting notice's chat link (DungeonHelp 0x0109). Both join as an ordinary member, held
    // to the room's limits; the party does not keep which link was used (r63, FORK.md). Before its box the client
    // checks (UIMessenger::FUN_141a16cc0 / FUN_141a172a0, uimessenger.cpp:2365-2392 / :2405-2427): not in a party,
    // the enter state of the room under 10 (else ShowEnterLimitMessage, the message FieldEntrance 2 shows), and for
    // the helper link only, the helper reward claimable (CanClaimHelperReward, else s_party_join_only_dungeon_expert,
    // a text with no string code, so a refused helper gets no reply). Each link joins only a recruit of its own kind
    // (the helper notice shows only the helper link, the member notice only the member link, uimessenger.cpp:3018-3066),
    // so the World is told which link was used.
    private void HandleJoinDungeonRecruit(GameSession session, IByteReader packet, bool helper) {
        int partyId = packet.ReadInt();
        int roomId = packet.ReadInt();

        if (session.Party.Party is { Members.Count: > 1 }) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_already));
            return;
        }
        DungeonEnterLimit? limit = DungeonRoomRules.EnterBlockingLimit(session.Player.Value.Character.DungeonEnterLimits, roomId);
        if (limit != null) {
            session.Send(FieldEntrancePacket.Error(roomId, limit.Value));
            return;
        }
        if (helper && !DungeonRoomRules.CanClaimHelperReward(
                session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(roomId, out DungeonRoomMetadata? room) ? room : null,
                session.Dungeon.Records.TryGetValue(roomId, out DungeonRecord? record) ? record : null)) {
            Logger.Debug("Helper join refused for {CharacterId}: no helper reward for dungeon {DungeonId}", session.CharacterId, roomId);
            return;
        }

        PartyResponse? response = TryParty(session, new PartyRequest {
            RequestorId = session.CharacterId,
            JoinDungeonRecruit = new PartyRequest.Types.JoinDungeonRecruit {
                PartyId = partyId,
                RoomId = roomId,
                Helper = helper,
            },
        });
        if (response == null) {
            return;
        }

        if (response.Error != (int) PartyError.none) {
            session.Send(PartyPacket.Error((PartyError) response.Error));
            return;
        }

        SetJoinedParty(session, response.Party);
    }

    // StateRecall with no scroll: the player agreed to pay PartyRecallMerat merets instead.
    private void HandleSummonParty(GameSession session) {
        int price = Constants.PartyRecallMerat;
        // Taken before the recall goes out, shown after it as before; given back when the recall is not sent.
        if (!session.Currency.TryTakeMeret(price, notify: false)) {
            return;
        }
        if (!session.Party.Recall()) {
            session.Currency.ReturnMeret(price);
            return;
        }

        session.Currency.NotifyMeretTaken(price);
    }

    // Party 32: the dungeon match search (PartyDungeonMatch.ReadSearch). World runs the matchmaker (the user's
    // rules, FORK.md); Game picks the rooms the search may use. With no picked room the client asks for the
    // recommended rooms (DungeonRoomTable::GetMatchRooms of the lowest member's level and gear score). Both senders
    // (UIDungeonSearchPage and UIDungeonControlCenter::SendPartyMode32, uidungeonsearchdialog.cpp:450,
    // uidungeoncategory.cpp:630) write kind 1; another kind is searched as kind 0, which no room passes.
    private void HandleDungeonMatch(GameSession session, IByteReader packet) {
        PartyDungeonMatchRequest? request = PartyDungeonMatch.ReadSearch(packet);
        if (request == null) {
            return;
        }
        (short level, int gearScore) = LowestMember(session);
        IReadOnlyDictionary<int, DungeonRoomMetadata> table = session.TableMetadata.DungeonRoomTable.Entries;
        bool picked = request.Value.RoomIds.Count > 0;
        byte kind = request.Value.Kind == 1 ? (byte) 1 : (byte) 0;
        List<DungeonRoomMetadata?> candidates = picked
            ? request.Value.RoomIds.Distinct().Select(id => table.GetValueOrDefault(id)).ToList()
            : kind == 1
                ? DungeonMatchRules.MatchRooms(table.Values, level, gearScore, Constants.DungeonMatchRecommendPickCount).ToList<DungeonRoomMetadata?>()
                : [];
        SearchDungeonMatch(session, kind, picked, candidates, level);
    }

    // Party 33: the party search for one dungeon room (PartyDungeonMatch.ReadPartySearch), under the match kind of
    // the room's group type, the kind the room dialog's cancel (34) and IsMatchSearching use.
    private void HandlePartySearch(GameSession session, IByteReader packet) {
        int? roomId = PartyDungeonMatch.ReadPartySearch(packet);
        if (roomId == null) {
            return;
        }
        session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(roomId.Value, out DungeonRoomMetadata? room);
        byte kind = room == null ? (byte) 0 : DungeonMatchRules.KindOf(room.GroupType);
        (short level, _) = LowestMember(session);
        SearchDungeonMatch(session, kind, true, [DungeonMatchRules.PartySearchRoom(room)], level);
    }

    // The rooms are checked (DungeonMatchRules.RoomError) and a refused search gets DungeonMatch 0 with the client's
    // error (SearchError). The leader and offline checks stay on World, which answers them with Party 40 and 41, the
    // same isNotChief and hasOfflineUser texts (partymanager.cpp:1409). The cooldown errors 8 and 9 are not sent:
    // they are for the [Comradery] buff, which this server never gives (FORK.md).
    private void SearchDungeonMatch(GameSession session, byte kind, bool picked, List<DungeonRoomMetadata?> candidates, short level) {
        if (DungeonMatchRules.InsideDungeon(MemberDungeonIds(session))) {
            session.Send(DungeonMatchPacket.Error(DungeonMatchError.s_dungeonMatch_error_insideDungeonUser));
            return;
        }

        int members = session.Party.Party?.Members.Count ?? 1;
        // Every member's enter state, as the client tests the party's entry (CanEnterDungeonRoom,
        // partymanager.cpp:561): the requester's own live state, then each other member's from the party's member info.
        var limits = new List<IReadOnlyDictionary<int, DungeonEnterLimit>> { session.Player.Value.Character.DungeonEnterLimits };
        if (session.Party.Party != null) {
            limits.AddRange(session.Party.Party.Members.Values
                .Where(member => member.CharacterId != session.CharacterId)
                .OrderBy(member => member.JoinTime)
                .Select(member => (IReadOnlyDictionary<int, DungeonEnterLimit>) member.Info.DungeonEnterLimits));
        }
        var accepted = new List<DungeonRoomMetadata>();
        var refused = new List<(DungeonMatchError Error, int MaxUsers)>();
        foreach (DungeonRoomMetadata? room in candidates) {
            // A limitEnter room without a count left is not entered either (CreateDungeonRoom's cooldown error).
            bool closed = room != null && (session.Dungeon.ClosedError(room) != null || !session.Dungeon.HasEnterCountLeft(room));
            DungeonEnterLimit? limit = room != null ? DungeonRoomRules.PartyBlockingLimit(limits, room.Id) : null;
            DungeonMatchError error = DungeonMatchRules.RoomError(room, kind, level, members, closed, limit);
            if (error == DungeonMatchError.ok) {
                accepted.Add(room!);
            } else {
                refused.Add((error, room?.Limit.MaxUserCount ?? 0));
            }
        }

        (DungeonMatchError searchError, int param) = DungeonMatchRules.SearchError(picked, candidates.Count, accepted.Count, refused);
        if (searchError != DungeonMatchError.ok) {
            session.Send(DungeonMatchPacket.Error(searchError, param));
            return;
        }
        RequestDungeonMatch(session, kind, accepted);
    }

    // The dungeon ids of the party members' fields (or the player's alone), using the caller's live field/character
    // dungeon id rather than a cached self snapshot.
    private static IEnumerable<int> MemberDungeonIds(GameSession session) {
        int ownDungeonId = session.Field?.DungeonId ?? session.Player.Value.Character.DungeonId;
        if (session.Party.Party != null) {
            return session.Party.Party.Members.Values
                .Select(member => member.CharacterId == session.CharacterId ? ownDungeonId : member.Info.DungeonId)
                .ToArray();
        }
        return [ownDungeonId];
    }

    // Party 34: cancel the search; the byte is the match kind. Any member can send it; World takes the leader's
    // (rule 2: the party goes with the members found so far when they are enough) and answers others with error 40.
    private void HandleCancelPartySearch(GameSession session, IByteReader packet) {
        byte kind = packet.ReadByte();
        if (session.Party.Party == null) {
            return;
        }

        PartyResponse? response = TryParty(session, new PartyRequest {
            RequestorId = session.CharacterId,
            CancelDungeonMatch = new PartyRequest.Types.CancelDungeonMatch {
                PartyId = session.Party.Id,
                Kind = kind,
            },
        });
        if (response != null && response.Error != (int) PartyError.none) {
            session.Send(PartyPacket.Error((PartyError) response.Error));
        }
    }

    private void RequestDungeonMatch(GameSession session, byte kind, List<DungeonRoomMetadata> rooms) {
        if (kind == 0 || rooms.Count == 0) {
            return;
        }

        var match = new PartyRequest.Types.DungeonMatch { Kind = kind };
        match.Rooms.AddRange(rooms.Select(room => new PartyRequest.Types.DungeonMatch.Types.Room {
            Id = room.Id,
            MinUsers = room.Limit.MinUserCount,
            MaxUsers = room.Limit.MaxUserCount,
            ChangeMaxUsers = room.Limit.ChangeMaxUsers,
        }));

        PartyResponse? response = TryParty(session, new PartyRequest {
            RequestorId = session.CharacterId,
            DungeonMatch = match,
        });
        if (response == null) {
            return;
        }
        // World tells every member, a joiner or mover too, once it has loaded the party (LoadParty, DungeonMatch,
        // SetDungeon).
        if (response.Error != (int) PartyError.none) {
            session.Send(PartyPacket.Error((PartyError) response.Error));
        }
    }

    // The lowest level and gear score among the party's online members (or the player alone): the client's
    // GetAvailableRooms, whose GetMinMemberLevel and GetMinMemberGearScore skip offline members
    // (partymanager.cpp:860-888). Uses the caller's live level and gear score rather than a cached self snapshot.
    private static (short Level, int GearScore) LowestMember(GameSession session) {
        short ownLevel = session.Player.Value.Character.Level;
        int ownGearScore = session.Stats.Values.GearScore;
        if (session.Party.Party != null) {
            (short Level, int GearScore)[] stats = session.Party.Party.Members.Values
                .Where(member => member.CharacterId == session.CharacterId || member.Info.Online)
                .Select(member => member.CharacterId == session.CharacterId
                    ? (ownLevel, ownGearScore)
                    : (member.Info.Level, member.Info.GearScore))
                .ToArray();
            if (stats.Length > 0) {
                return (stats.Min(item => item.Level), stats.Min(item => item.GearScore));
            }
        }
        return (ownLevel, ownGearScore);
    }

    // The party list offers the vote kick (popup menu 0xcc) only while PartyVoteKick (id 224, 0xe0) is on
    // (UIPopUpMenu, uipartydialog.cpp:2940 and 2951); off, the request is dropped.
    public const string VoteKickFeature = "PartyVoteKick";

    private void HandleVoteKick(GameSession session, IByteReader packet) {
        long targetCharacterId = packet.ReadLong();
        if (!session.ServerTableMetadata.FeatureTable.IsOn(VoteKickFeature)) {
            return;
        }
        if (session.Party.Party == null) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_not_found));
            return;
        }

        if (targetCharacterId == session.CharacterId) {
            return;
        }

        if (session.Party.GetMember(targetCharacterId) == null) {
            return;
        }

        if (session.Party.Party.LastVoteTime.FromEpochSeconds().AddSeconds(Constants.PartyVoteReadyDurationSeconds) >
            DateTime.Now && session.Party.Party.Vote != null) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_already_vote));
            return;
        }

        if (session.Party.Party.Members.Values.Count(member => member.Info.Online) < 2 ||
            session.Party.Party.Members.Count < 4) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_vote_need_more_people));
            return;
        }

        PartyResponse? response = TryParty(session, new PartyRequest {
            RequestorId = session.CharacterId,
            VoteKick = new PartyRequest.Types.VoteKick {
                PartyId = session.Party.Id,
                TargetUserId = targetCharacterId,
            },
        });
        if (response == null) {
            return;
        }
        var error = (PartyError) response.Error;
        if (error != PartyError.none) {
            session.Send(PartyPacket.Error(error));
        }
    }

    private void HandleReadyCheck(GameSession session) {
        if (session.Party.Party == null) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_not_found));
            return;
        }

        if (session.Party.Party?.LeaderCharacterId != session.CharacterId) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_not_chief));
            return;
        }

        if (session.Party.Party.LastVoteTime.FromEpochSeconds().AddSeconds(Constants.PartyVoteReadyDurationSeconds) >
            DateTime.Now && session.Party.Party.Vote != null) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_already_vote));
            return;
        }

        // The client sends a ready check from the leader with no member count (popup menu 200), and no party error
        // text is meant for a lone leader: World runs it, and with only the leader online it ends at once.
        PartyResponse? response = TryParty(session, new PartyRequest {
            RequestorId = session.CharacterId,
            ReadyCheck = new PartyRequest.Types.ReadyCheck {
                PartyId = session.Party.Id,
            },
        });
        if (response == null) {
            return;
        }

        var error = (PartyError) response.Error;
        if (error != PartyError.none) {
            session.Send(PartyPacket.Error(error));
        }
    }

    private void HandleVoteReply(GameSession session, IByteReader packet) {
        int voteId = packet.ReadInt();
        bool isReady = packet.ReadBool();

        if (session.Party.Party == null) {
            session.Send(PartyPacket.Error(PartyError.s_party_err_not_found));
            return;
        }

        PartyResponse? response = TryParty(session, new PartyRequest {
            RequestorId = session.CharacterId,
            VoteReply = new PartyRequest.Types.VoteReply {
                PartyId = session.Party.Id,
                Reply = isReady,
                VoteId = voteId,
            },
        });
        if (response == null) {
            return;
        }

        var error = (PartyError) response.Error;
        if (error != PartyError.none) {
            session.Send(PartyPacket.Error(error));
        }
    }
}
