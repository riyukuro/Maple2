using System.Diagnostics.CodeAnalysis;
using Grpc.Core;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Server.Channel.Service;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Service;

public partial class ChannelService {
    public override Task<PartyResponse> Party(PartyRequest request, ServerCallContext context) {
        switch (request.PartyCase) {
            case PartyRequest.PartyOneofCase.Invite:
                return Task.FromResult(PartyInvite(request.PartyId, request.ReceiverIds, request.Invite));
            case PartyRequest.PartyOneofCase.InviteReply:
                return Task.FromResult(PartyInviteReply(request.ReceiverIds, request.InviteReply));
            case PartyRequest.PartyOneofCase.AddMember:
                return Task.FromResult(AddPartyMember(request.PartyId, request.ReceiverIds, request.AddMember));
            case PartyRequest.PartyOneofCase.RemoveMember:
                return Task.FromResult(RemovePartyMember(request.PartyId, request.ReceiverIds, request.RemoveMember));
            case PartyRequest.PartyOneofCase.UpdateLeader:
                return Task.FromResult(UpdatePartyLeader(request.PartyId, request.ReceiverIds, request.UpdateLeader));
            case PartyRequest.PartyOneofCase.Disband:
                return Task.FromResult(Disband(request.PartyId, request.ReceiverIds, request.Disband));
            case PartyRequest.PartyOneofCase.StartReadyCheck:
                return Task.FromResult(StartReadyCheck(request.PartyId, request.ReceiverIds, request.StartReadyCheck));
            case PartyRequest.PartyOneofCase.VoteReply:
                return Task.FromResult(ReadyCheckReply(request.ReceiverIds, request.VoteReply));
            case PartyRequest.PartyOneofCase.EndVote:
                return Task.FromResult(EndVote(request.ReceiverIds, request.EndVote));
            case PartyRequest.PartyOneofCase.ExpiredVote:
                return Task.FromResult(ExpiredVote(request.ReceiverIds, request.ExpiredVote));
            case PartyRequest.PartyOneofCase.StartVoteKick:
                return Task.FromResult(StartVoteKick(request.ReceiverIds, request.PartyId, request.StartVoteKick));
            case PartyRequest.PartyOneofCase.SetDungeon:
                return Task.FromResult(SetDungeon(request.ReceiverIds, request.SetDungeon));
            case PartyRequest.PartyOneofCase.DungeonMatch:
                return Task.FromResult(DungeonMatch(request.PartyId, request.ReceiverIds, request.DungeonMatch));
            case PartyRequest.PartyOneofCase.LoadParty:
                return Task.FromResult(LoadParty(request.PartyId, request.ReceiverIds));
            case PartyRequest.PartyOneofCase.Recall:
                return Task.FromResult(Recall(request.PartyId, request.ReceiverIds, request.Recall));
            case PartyRequest.PartyOneofCase.DungeonRecruit:
                return Task.FromResult(DungeonRecruit(request.PartyId, request.ReceiverIds, request.DungeonRecruit));
            case PartyRequest.PartyOneofCase.JoinRequest:
                return Task.FromResult(JoinRequest(request.ReceiverIds, request.JoinRequest));
            default:
                return Task.FromResult(new PartyResponse { Error = (int) PartyError.s_party_err_not_found });
        }
    }

    // RoomDungeon 15/16 (r63): World picked the receivers; the client drops a notice from a blocked leader.
    private PartyResponse DungeonRecruit(int partyId, IEnumerable<long> receiverIds, PartyRequest.Types.DungeonRecruit recruit) {
        ByteWriter notice = recruit.Kind == (int) DungeonRecruitKind.Member
            ? DungeonHelpPacket.Member(recruit.NeedHelpers, recruit.NeedMembers, partyId, recruit.LeaderName, recruit.LeaderAccountId, recruit.LeaderId, recruit.RoomId, recruit.Members)
            : DungeonHelpPacket.Helper(partyId, recruit.LeaderName, recruit.LeaderAccountId, recruit.LeaderId, recruit.RoomId, recruit.Members);
        foreach (long characterId in receiverIds) {
            if (server.GetSession(characterId, out GameSession? session)) {
                session.Send(notice);
            }
        }
        return new PartyResponse();
    }

    // The party finder's join to a listing with approval: Party 0x2c to the leader (OnPartyInviteSent,
    // partymanager.cpp:1434), whose messenger line links to the normal invite by name.
    private PartyResponse JoinRequest(IEnumerable<long> receiverIds, PartyRequest.Types.JoinRequest join) {
        foreach (long characterId in receiverIds) {
            if (server.GetSession(characterId, out GameSession? session)) {
                session.Send(PartyPacket.JoinRequest(join.Name));
            }
        }
        return new PartyResponse();
    }

    private PartyResponse PartyInvite(int partyId, IEnumerable<long> receiverIds, PartyRequest.Types.Invite invite) {
        foreach (long receiverId in receiverIds) {
            if (!server.GetSession(receiverId, out GameSession? session)) {
                return new PartyResponse { Error = (int) PartyError.s_party_err_alreadyInvite };
            }
            if (session.Party == null || session.Buddy == null) {
                // It still loads (a map change to another server): it can show no invite yet.
                return new PartyResponse { Error = (int) PartyError.s_party_err_cannot_invite };
            }
            if (session.Buddy.IsBlocked(invite.SenderId)) {
                return new PartyResponse { Error = (int) PartyError.s_party_err_cannot_invite };
            }
            // Check if the receiver is already in a party, and if it has more than 1 member
            if (session.Party.Party != null && session.Party.Party.Members.Count > 1) {
                if (session.Party.Party.LeaderCharacterId == receiverId) {
                    session.Send(PartyPacket.JoinRequest(invite.SenderName));
                    return new PartyResponse { Error = (int) PartyError.s_party_request_invite };
                }
                return new PartyResponse { Error = (int) PartyError.s_party_err_cannot_invite };
            }
            // A party of one is kept until the invite is accepted (World replaces it then); a decline keeps it.
            session.Party.Invited(partyId);
            session.Send(PartyPacket.Invite(partyId, invite.SenderName));
        }

        return new PartyResponse();
    }

    private PartyResponse PartyInviteReply(IEnumerable<long> receiverIds, PartyRequest.Types.InviteReply reply) {
        foreach (long characterId in receiverIds) {
            if (!server.GetSession(characterId, out GameSession? session)) {
                continue;
            }

            session.Send(PartyPacket.Error((PartyError) reply.Reply, reply.Name));
        }

        return new PartyResponse();
    }

    private PartyResponse AddPartyMember(int partyId, IEnumerable<long> receiverIds, PartyRequest.Types.AddMember add) {
        if (!playerInfos.GetOrFetch(add.CharacterId, out PlayerInfo? info)) {
            return new PartyResponse { Error = (int) PartyError.s_party_err_cannot_invite };
        }

        foreach (long characterId in receiverIds) {
            if (!TryGetMember(characterId, partyId, out GameSession? session)) {
                continue;
            }

            session.Party.AddMember(new PartyMember {
                PartyId = partyId,
                Info = info.Clone(),
                JoinTime = add.JoinTime,
            });
        }

        return new PartyResponse();
    }

    // A receiver's session, when it is here and in this party. A change for a party the session has left already (a
    // matchmaker move, rv44 MINOR 1) is skipped, and so is one that comes before the session has the party: it reads
    // the party again then (PartyManager.IsIn). One receiver that still loads has no party manager; it was not looked
    // for, and the members after it in the list were not told.
    private bool TryGetMember(long characterId, int partyId, [NotNullWhen(true)] out GameSession? session) =>
        server.GetSession(characterId, out session) && PartyManager.IsIn(session, partyId);

    private PartyResponse RemovePartyMember(int partyId, IEnumerable<long> receiverIds, PartyRequest.Types.RemoveMember remove) {
        foreach (long characterId in receiverIds) {
            if (!TryGetMember(characterId, partyId, out GameSession? session)) {
                continue;
            }

            bool isSelf = characterId == remove.CharacterId;
            session.Party.RemoveMember(remove.CharacterId, remove.IsKicked, isSelf);
            if (isSelf) {
                session.Party.RemoveParty();
            }
        }

        return new PartyResponse();
    }

    private PartyResponse UpdatePartyLeader(int partyId, IEnumerable<long> receiverIds, PartyRequest.Types.UpdateLeader update) {
        foreach (long characterId in receiverIds) {
            if (!TryGetMember(characterId, partyId, out GameSession? session)) {
                continue;
            }

            session.Party.UpdateLeader(update.CharacterId);
        }

        return new PartyResponse();
    }

    private PartyResponse Disband(int partyId, IEnumerable<long> receiverIds, PartyRequest.Types.Disband disband) {
        foreach (long characterId in receiverIds) {
            if (!TryGetMember(characterId, partyId, out GameSession? session)) {
                continue;
            }

            session.Party.Disband(disband.Notify);
        }

        return new PartyResponse();
    }

    private PartyResponse LoadParty(int partyId, IEnumerable<long> receiverIds) {
        foreach (long characterId in receiverIds) {
            if (!server.GetSession(characterId, out GameSession? session)) {
                continue;
            }

            if (session.Party == null) {
                // It still loads: it reads its party once it is in (CatchUp).
                Interlocked.Exchange(ref session.PartyChangeMissed, 1);
                continue;
            }
            session.Party.LoadMoved(partyId);
        }

        return new PartyResponse();
    }

    private PartyResponse StartReadyCheck(int partyId, IEnumerable<long> receiverIds, PartyRequest.Types.StartReadyCheck startReadyCheck) {
        foreach (long characterId in receiverIds) {
            if (!TryGetMember(characterId, partyId, out GameSession? session)) {
                continue;
            }

            session.Party.StartReadyCheck(startReadyCheck.CharacterId, startReadyCheck.VoteId);
        }

        return new PartyResponse();
    }

    private PartyResponse ReadyCheckReply(IEnumerable<long> receiverIds, PartyRequest.Types.VoteReply reply) {
        foreach (long characterId in receiverIds) {
            if (!TryGetMember(characterId, reply.PartyId, out GameSession? session)) {
                continue;
            }

            session.Party.ReadyCheckReply(reply.CharacterId, reply.Reply);
        }

        return new PartyResponse();
    }

    private PartyResponse EndVote(IEnumerable<long> receiverIds, PartyRequest.Types.EndVote endVote) {
        foreach (long characterId in receiverIds) {
            if (!TryGetMember(characterId, endVote.PartyId, out GameSession? session)) {
                continue;
            }

            session.Party.EndVote();
        }

        return new PartyResponse();
    }

    private PartyResponse ExpiredVote(IEnumerable<long> receiverIds, PartyRequest.Types.ExpiredVote expiredVote) {
        foreach (long characterId in receiverIds) {
            if (!TryGetMember(characterId, expiredVote.PartyId, out GameSession? session)) {
                continue;
            }

            session.Party.ExpiredVote();
        }

        return new PartyResponse();
    }

    private PartyResponse StartVoteKick(IEnumerable<long> receiverIds, int partyId, PartyRequest.Types.StartVoteKick startVoteKick) {
        foreach (long characterId in receiverIds) {
            if (!TryGetMember(characterId, partyId, out GameSession? session)) {
                continue;
            }

            session.Party.StartVoteKick(startVoteKick.CharacterId, startVoteKick.TargetId, startVoteKick.ReceiverIds, startVoteKick.VoteId);
        }

        return new PartyResponse();
    }

    private PartyResponse SetDungeon(IEnumerable<long> receiverIds, PartyRequest.Types.SetDungeon setDungeon) {
        foreach (long characterId in receiverIds) {
            if (!TryGetMember(characterId, setDungeon.PartyId, out GameSession? session)) {
                continue;
            }

            session.Party.SetDungeon(setDungeon.DungeonId, setDungeon.DungeonRoomId, setDungeon.Set, setDungeon.Matched, setDungeon.RunEnded);
        }

        return new PartyResponse();
    }

    private PartyResponse DungeonMatch(int partyId, IEnumerable<long> receiverIds, PartyRequest.Types.DungeonMatch match) {
        foreach (long characterId in receiverIds) {
            if (!TryGetMember(characterId, partyId, out GameSession? session)) {
                continue;
            }
            session.Party.SetDungeonMatch((byte) match.Kind, match.Registered);
        }

        return new PartyResponse();
    }

    private PartyResponse Recall(int partyId, IEnumerable<long> receiverIds, PartyRequest.Types.Recall recall) {
        foreach (long characterId in receiverIds) {
            if (characterId == recall.CharacterId || !TryGetMember(characterId, partyId, out GameSession? session)) {
                continue;
            }

            session.OfferRecall(RecallScrollType.Party, new PendingRecall(recall.CharacterId, recall.Name, recall.MapId, recall.EndTime));
        }

        return new PartyResponse();
    }
}

