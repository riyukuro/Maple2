using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game.Club;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;
using ClubResponse = Maple2.Server.World.Service.ClubResponse;

namespace Maple2.Server.Game.PacketHandlers;

public class ClubHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Club;

    private enum Command : byte {
        Create = 1,
        StagedInvite = 3,
        Invite = 6,
        RespondInvite = 8,
        Leave = 10,
        ChangeLeader = 12,
        Buff = 13,
        Rename = 14,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required WorldClient World { private get; init; }
    public required BanWordStorage BanWordStorage { private get; init; }
    public required ServerTableMetadataStorage ServerTableMetadata { private get; init; }
    private ConstantsTable Constants => ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    // With Club off (feature 0x56) the client drops every Club packet the server sends (CClubClientManager::OnClub,
    // clubcli.cpp:794), so no club request can be answered; the server takes none (a club made then would be one its
    // members never see).
    public const string Feature = "Club";

    public override void Handle(GameSession session, IByteReader packet) {
        if (!session.ServerTableMetadata.FeatureTable.IsOn(Feature)) {
            return;
        }
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Create:
                HandleCreate(session, packet);
                break;
            case Command.StagedInvite:
                HandleStagedInvite(session, packet);
                break;
            case Command.Invite:
                HandleInvite(session, packet);
                break;
            case Command.RespondInvite:
                HandleRespondInvite(session, packet);
                break;
            case Command.Leave:
                HandleLeave(session, packet);
                break;
            case Command.Buff:
                HandleBuff(session, packet);
                break;
            case Command.Rename:
                HandleRename(session, packet);
                break;
            case Command.ChangeLeader:
                HandleChangeLeader(session, packet);
                break;
        }
    }

    // Every mode but the create let an RpcException out of the handler, which ends the session (Session.StartInternal):
    // a World server that could not be reached threw the player out. The caller now gets the client's unknown error
    // as the create does; the request may or may not have reached the World.
    private ClubResponse? TryClub(GameSession session, ClubRequest request) {
        try {
            return World.Club(request);
        } catch (RpcException ex) {
            Logger.Error(ex, "Club {Case} failed for {CharacterId}", request.ClubCase, session.CharacterId);
            return null;
        }
    }

    private void HandleCreate(GameSession session, IByteReader packet) {
        string clubName = packet.ReadUnicodeString();
        // Each party member is asked.
        if (CharacterLimits.RefuseInvite(session, Environment.TickCount64)) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_unknown));
            return;
        }

        if (string.IsNullOrWhiteSpace(clubName)) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_name_value));
            return;
        }
        if (clubName.Length < Constants.ClubNameLengthMin || clubName.Length > Constants.ClubNameLengthMax) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_name_value));
            return;
        }

        if (BanWordStorage.ContainsBannedWord(clubName, BanTextChecks.Text)) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_name_value));
            return;
        }

        if (!NameValidator.ValidClubName(clubName)) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_name_value));
            return;
        }

        // Clubs can only be created by party leaders. The client refuses a create out of a party or by a member
        // with s_club_err_create_no_party (CClubClientManager::FUN_140b15c10, clubcli.cpp:905-914; string 0x36c of its
        // club table, shown as a plain message, no alert); no club error code shows that text (OnClubError,
        // clubcli.cpp:1430), so it is a Message notice.
        Party? party = session.Party?.Party;
        if (party is null || party.LeaderCharacterId != session.Player.Value.Character.Id) {
            session.Send(NoticePacket.Notice(NoticePacket.Flags.Message, StringCode.s_club_err_create_no_party));
            return;
        }

        try {
            var request = new ClubRequest {
                RequestorId = session.CharacterId,
                Create = new ClubRequest.Types.Create {
                    ClubName = clubName,
                },
            };
            ClubResponse response = World.Club(request);
            var error = (ClubError) response.Error;
            if (error != ClubError.none) {
                session.Send(ClubPacket.Error(error));
            }
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to create guild: {Name}", clubName);
            session.Send(ClubPacket.Error(ClubError.s_club_err_unknown));
        }
    }

    private void HandleStagedInvite(GameSession session, IByteReader packet) {
        long clubId = packet.ReadLong();
        var reply = packet.Read<Maple2.Model.Enum.ClubResponse>();

        ClubResponse? response = TryClub(session, new ClubRequest {
            NewClubInvite = new ClubRequest.Types.NewClubInvite {
                ClubId = clubId,
                ReceiverId = session.CharacterId,
                Reply = (int) reply,
            },
        });
        if (response == null) {
            session.Send(ClubPacket.StagedInviteResult(clubId, ClubError.s_club_err_unknown));
            return;
        }

        // The replier gets Club 4 for its own reply: a refused reply carries the error code, a decline result 0 (the
        // client drops the club). An accept needs no answer: Club 1 comes once every member has accepted.
        var error = (ClubError) response.Error;
        // The World has ended the staged club (its deadline, or a World restart) and this channel did not hear of it:
        // kept here, it would count against the limit of clubs until the next login.
        if (error == ClubError.s_club_err_null_club && session.Clubs.TryGetValue(clubId, out ClubManager? ended)
                                                    && ended.Club.State == Maple2.Model.Enum.ClubState.Staged) {
            ended.RemoveClub();
        }
        if (error != ClubError.none || reply != Maple2.Model.Enum.ClubResponse.Accept) {
            session.Send(ClubPacket.StagedInviteResult(clubId, error));
        }
    }

    private void HandleInvite(GameSession session, IByteReader packet) {
        long clubId = packet.ReadLong();
        string name = packet.ReadUnicodeString();
        if (CharacterLimits.RefuseInvite(session, Environment.TickCount64)) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_unknown));
            return;
        }

        if (!session.Clubs.TryGetValue(clubId, out ClubManager? club) || club.Club == null) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_null_club));
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        long characterid = db.GetCharacterId(name);
        if (characterid == 0) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_null_invite_member));
            return;
        }

        ClubResponse? response = TryClub(session, new ClubRequest {
            RequestorId = session.CharacterId,
            Invite = new ClubRequest.Types.Invite {
                ClubId = clubId,
                ReceiverId = characterid,
            },
        });
        if (response == null) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_unknown));
            return;
        }

        if (response.Error != 0) {
            session.Send(ClubPacket.Error((ClubError) response.Error));
            return;
        }

        session.Send(ClubPacket.Invited(club.Id, name));
    }

    private void HandleRespondInvite(GameSession session, IByteReader packet) {
        (long clubId, string clubName, string inviterName, string invitee, bool accept) = ClubRules.ReadInviteReply(packet);

        if (session.PlayerName != invitee) {
            return;
        }

        // The client sends an accept with no club-count test (clubcli.cpp:1383-1392). Over the limit the accept goes to
        // the World as a decline, so the invite is used up there too, and the caller still gets mode 8 below, the only
        // packet that drops the listed invite (clubcli.cpp:1125), before the error.
        bool blockedByLimit = ClubRules.ReplyBlockedByLimit(accept, session.Clubs.Count, Constant.ClubMaxCount);

        ClubResponse? response = TryClub(session, new ClubRequest {
            RequestorId = session.CharacterId,
            RespondInvite = new ClubRequest.Types.RespondInvite {
                ClubId = clubId,
                Accept = accept && !blockedByLimit,
            },
        });

        session.ClubInvites.Remove(clubId);
        // Mode 8 is the only packet the client drops a listed invite on (clubcli.cpp:1125), on decline
        // as on accept. Without it the invite stays listed and the next invite to the same club stops
        // the client (clubcli.cpp:914). The World has used up the invite on an error too.
        session.Send(ClubPacket.AcceptInvite(new ClubInvite {
            ClubId = clubId,
            Name = clubName,
            LeaderName = inviterName,
            Invitee = invitee,
        }));

        if (blockedByLimit) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_full_club_member));
            return;
        }

        // With the World not reached the invite is dropped all the same (mode 8 above): kept listed, the next invite
        // to the club would stop the client.
        if (response == null) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_unknown));
            return;
        }
        if (response.Error != 0) {
            session.Send(ClubPacket.Error((ClubError) response.Error));
            return;
        }

        if (accept) {
            var club = ClubManager.Create(response.Club, session);
            if (club == null) {
                Logger.Error("Failed to join club: {Name}", clubName);
                return;
            }

            if (session.Clubs.TryAdd(response.Club.Id, club)) {
                session.Send(ClubPacket.Join(club.Club.Members[session.CharacterId], club.Club.Name));
                club.Load();
                session.CountClubJoins(club);
            }
        }
    }

    private void HandleLeave(GameSession session, IByteReader packet) {
        long clubId = packet.ReadLong();

        if (!session.Clubs.ContainsKey(clubId)) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_null_club));
            return;
        }

        ClubResponse? response = TryClub(session, new ClubRequest {
            RequestorId = session.CharacterId,
            Leave = new ClubRequest.Types.Leave {
                ClubId = clubId,
            },
        });

        if (response == null) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_unknown));
        } else if (response.Error != 0) {
            session.Send(ClubPacket.Error((ClubError) response.Error));
        }
    }

    // The leader picks the club buff in the club window (client CClubCli, clubcli.cpp:496-520). The buff
    // is stored and shown to the members; nothing applies its effect yet.
    private void HandleBuff(GameSession session, IByteReader packet) {
        (long clubId, int buffId, int buffLevel) = ClubRules.ReadBuff(packet);

        if (!session.Clubs.TryGetValue(clubId, out ClubManager? manager)) {
            return;
        }
        if (manager.Club.LeaderId != session.CharacterId) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_no_master));
            return;
        }
        if (!ClubRules.BuffAllowed(ClubManager.BuffRows(session), buffId, buffLevel, manager.Club.BuffId, manager.Club.BuffLevel)) {
            return;
        }

        ClubResponse? response = TryClub(session, new ClubRequest {
            RequestorId = session.CharacterId,
            Buff = new ClubRequest.Types.Buff {
                ClubId = clubId,
                BuffId = buffId,
                BuffLevel = buffLevel,
            },
        });

        if (response == null) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_unknown));
        } else if (response.Error != 0) {
            session.Send(ClubPacket.Error((ClubError) response.Error));
        }
    }

    // The leader hands the club to the member picked in the member list (client CClubCli::SendClubMode12).
    private void HandleChangeLeader(GameSession session, IByteReader packet) {
        long clubId = packet.ReadLong();
        string name = packet.ReadUnicodeString();

        if (!session.Clubs.ContainsKey(clubId)) {
            return;
        }
        if (name.Length == 0 || name.Length > Maple2.Model.Metadata.Constant.CharacterNameLengthMax) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_null_member));
            return;
        }

        ClubResponse? response = TryClub(session, new ClubRequest {
            RequestorId = session.CharacterId,
            ChangeLeader = new ClubRequest.Types.ChangeLeader {
                ClubId = clubId,
                Name = name,
            },
        });

        if (response == null) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_unknown));
        } else if (response.Error != 0) {
            session.Send(ClubPacket.Error((ClubError) response.Error));
        }
    }

    private void HandleRename(GameSession session, IByteReader packet) {
        long clubId = packet.ReadLong();
        string newName = packet.ReadUnicodeString();

        if (string.IsNullOrWhiteSpace(newName)) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_name_value));
            return;
        }
        if (newName.Length < Constants.ClubNameLengthMin || newName.Length > Constants.ClubNameLengthMax) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_name_value));
            return;
        }

        if (BanWordStorage.ContainsBannedWord(newName, BanTextChecks.Text)) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_name_value));
            return;
        }

        if (!NameValidator.ValidClubName(newName)) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_name_value));
            return;
        }

        if (!session.Clubs.ContainsKey(clubId)) {
            return;
        }

        ClubResponse? response = TryClub(session, new ClubRequest {
            RequestorId = session.CharacterId,
            Rename = new ClubRequest.Types.Rename {
                ClubId = clubId,
                Name = newName,
            },
        });

        if (response == null) {
            session.Send(ClubPacket.Error(ClubError.s_club_err_unknown));
        } else if (response.Error != 0) {
            session.Send(ClubPacket.Error((ClubError) response.Error));
        }
    }
}
