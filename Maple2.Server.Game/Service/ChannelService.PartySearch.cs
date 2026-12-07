using Grpc.Core;
using Maple2.Model.Error;
using Maple2.Model.Game.Party;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Service;

public partial class ChannelService {
    public override Task<PartySearchResponse> PartySearch(PartySearchRequest request, ServerCallContext context) {
        switch (request.PartySearchCase) {
            case PartySearchRequest.PartySearchOneofCase.Set:
                return Task.FromResult(Set(request.PartyId, request.ReceiverIds, request.Set));
            case PartySearchRequest.PartySearchOneofCase.Remove:
                return Task.FromResult(Remove(request.PartyId, request.ReceiverIds, request.Remove));
            default:
                return Task.FromResult(new PartySearchResponse { Error = (int) PartySearchError.s_partysearch_err_server_db });
        }
    }

    // A receiver who is not here (moving channel) or not in the party any more is skipped and the World gets the
    // error; the others still get the listing (before, the first such receiver ended the loop, and the leader after
    // it never got PartySearch Add). Remove does the same.
    private PartySearchResponse Set(int partyId, IEnumerable<long> receiverIds, PartySearchRequest.Types.Set set) {
        PartySearchError error = PartySearchError.none;
        foreach (long receiverId in receiverIds) {
            if (!server.GetSession(receiverId, out GameSession? session) || partyId != session.Party.Party?.Id) {
                error = PartySearchError.s_partysearch_err_server_db;
                continue;
            }

            PartySearchInfo info = set.PartySearch;
            session.Party.SetPartySearch(new PartySearch(info.Id, info.Name, info.Size) {
                PartyId = partyId,
                LeaderAccountId = info.LeaderAccountId,
                LeaderCharacterId = info.LeaderCharacterId,
                LeaderName = info.LeaderName,
                MemberCount = info.MemberCount,
                NoApproval = info.NoApproval,
            });

            if (session.Party.Party.Search == null) {
                error = PartySearchError.s_partysearch_err_server_db;
                continue;
            }

            if (receiverId == set.RequestorId) {
                session.Send(PartySearchPacket.Add(session.Party.Party.Search));
            }
        }

        return new PartySearchResponse { Error = (int) error };
    }

    private PartySearchResponse Remove(int partyId, IEnumerable<long> receiverIds, PartySearchRequest.Types.Remove remove) {
        PartySearchError error = PartySearchError.none;
        foreach (long receiverId in receiverIds) {
            if (!server.GetSession(receiverId, out GameSession? session) || partyId != session.Party.Party?.Id) {
                error = PartySearchError.s_partysearch_err_server_db;
                continue;
            }

            session.Party.SetPartySearch(null);
        }
        return new PartySearchResponse { Error = (int) error };
    }
}

