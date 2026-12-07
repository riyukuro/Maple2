using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game.Party;
using Maple2.Server.World.Containers;

namespace Maple2.Server.World.Service;

public partial class WorldService {
    public override Task<PartySearchInfoResponse> PartySearchInfo(PartySearchInfoRequest request, ServerCallContext context) {
        if (!(request.Id != 0 && partySearchLookup.TryGet(request.Id, out PartySearchManager? manager)) && !(request.PartyId != 0 && partySearchLookup.TryGetByPartyId(request.PartyId, out manager))) {
            return Task.FromResult(new PartySearchInfoResponse());
        }

        return Task.FromResult(new PartySearchInfoResponse { PartySearch = ToPartySearchInfo(manager.PartySearch) });
    }

    public override Task<PartySearchResponse> PartySearch(PartySearchRequest request, ServerCallContext context) {
        switch (request.PartySearchCase) {
            case PartySearchRequest.PartySearchOneofCase.Create:
                return Task.FromResult(Create(request.PartyId, request.Create));
            case PartySearchRequest.PartySearchOneofCase.Fetch:
                return Task.FromResult(Fetch(request.Fetch));
            case PartySearchRequest.PartySearchOneofCase.Remove:
                return Task.FromResult(Remove(request.Id, request.Remove));
            default:
                return Task.FromResult(new PartySearchResponse { Error = (int) PartyError.none });
        }
    }

    // A party step, as a disband and a dungeon match move are: the party is still there when its listing is added,
    // so a disband either sees the listing and removes it or comes first and this refuses (before, a disband between
    // the check and the add left a listing of a party that was gone). The channel calls follow the step.
    private PartySearchResponse Create(int partyId, PartySearchRequest.Types.Create create) => partyLookup.DungeonMatchStep(() => {
        if (!partyLookup.TryGet(partyId, out PartyManager? party)) {
            return new PartySearchResponse { Error = (int) PartySearchError.s_partysearch_err_server_db };
        }

        PartySearchError error = partySearchLookup.Create(party.Party, create.Name, create.NoApproval, create.Size, out long partySearchId);

        if (error != PartySearchError.none) {
            return new PartySearchResponse { Error = (int) error };
        }

        if (!partySearchLookup.TryGet(partySearchId, out PartySearchManager? manager)) {
            return new PartySearchResponse { Error = (int) PartySearchError.s_partysearch_err_server_db };
        }

        manager.Set(create.RequestorId);
        return new PartySearchResponse { Error = (int) PartySearchError.none };
    });

    private PartySearchResponse Fetch(PartySearchRequest.Types.Fetch fetch) {
        ICollection<PartySearch> entries = partySearchLookup.FetchEntries((PartySearchSort) fetch.SortBy, fetch.SearchString, fetch.Page);
        return new PartySearchResponse { PartySearches = { entries.Select(ToPartySearchInfo).ToList() } };
    }

    private PartySearchResponse Remove(long listingId, PartySearchRequest.Types.Remove remove) {
        PartySearchError error = partyLookup.DungeonMatchStep(() => partySearchLookup.Remove(listingId));

        if (error == PartySearchError.none) {
            return new PartySearchResponse { Error = (int) PartySearchError.none };
        }

        return new PartySearchResponse { Error = (int) error };
    }

    internal static PartySearchInfo ToPartySearchInfo(PartySearch partySearch) {
        return new PartySearchInfo {
            Id = partySearch.Id,
            PartyId = partySearch.PartyId,
            CreationTime = partySearch.CreationTime,
            LeaderAccountId = partySearch.LeaderAccountId,
            LeaderCharacterId = partySearch.LeaderCharacterId,
            LeaderName = partySearch.LeaderName,
            MemberCount = partySearch.MemberCount,
            Name = partySearch.Name,
            NoApproval = partySearch.NoApproval,
            Size = partySearch.Size,
        };
    }
}
