using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;

namespace Maple2.Server.World.Containers;

public class PartySearchLookup : IDisposable {
    private readonly ChannelClientLookup channelClients;

    private readonly ConcurrentDictionary<long, PartySearchManager> partySearches;
    private long nextPartySearchId;

    public PartySearchLookup(ChannelClientLookup channelClients) {
        this.channelClients = channelClients;

        partySearches = new ConcurrentDictionary<long, PartySearchManager>();
    }

    public void Dispose() {
        foreach (PartySearchManager manager in partySearches.Values) {
            manager.Dispose();
        }
    }

    public bool TryGet(long listingId, [NotNullWhen(true)] out PartySearchManager? listing) {
        return partySearches.TryGetValue(listingId, out listing);
    }

    public bool TryGetByPartyId(int partyId, [NotNullWhen(true)] out PartySearchManager? listing) {
        listing = null;
        foreach (PartySearchManager manager in partySearches.Values) {
            if (manager.PartySearch.PartyId == partyId) {
                listing = manager;
                return true;
            }
        }
        return false;
    }

    // shown: the listings of the search's earlier pages. The client adds each page under the ones before it
    // (uipartysearchdialog.cpp, cleared at page 1 only), so a page is the next listings it has not got: cut at a fixed
    // place, a listing that came or went meanwhile showed another one twice or not at all. Without them (a page asked
    // for by itself) the page is cut at its place.
    public ICollection<PartySearch> FetchEntries(PartySearchSort sortBy, string searchString, int page, ICollection<long>? shown = null) {
        ICollection<PartySearch> entries = new List<PartySearch>();
        foreach (PartySearchManager manager in partySearches.Values) {
            if (!string.IsNullOrEmpty(searchString) && !manager.PartySearch.Name.Contains(searchString, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            if (manager.PartySearch.MemberCount >= manager.PartySearch.Size) {
                continue;
            }

            entries.Add(manager.PartySearch);
        }

        // Sort entries; listings that are equal in it by their id (a later listing has a higher one), as the table they
        // come from has no order.
        switch (sortBy) {
            case PartySearchSort.Newest:
                entries = entries.OrderByDescending(entry => entry.CreationTime).ThenByDescending(entry => entry.Id).ToList();
                break;
            case PartySearchSort.Oldest:
                entries = entries.OrderBy(entry => entry.CreationTime).ThenBy(entry => entry.Id).ToList();
                break;
            case PartySearchSort.LeastMembers:
                entries = entries.OrderBy(entry => entry.MemberCount).ThenBy(entry => entry.Id).ToList();
                break;
            case PartySearchSort.MostMembers:
                entries = entries.OrderByDescending(entry => entry.MemberCount).ThenBy(entry => entry.Id).ToList();
                break;
        }

        if (page > 1 && shown is { Count: > 0 }) {
            HashSet<long> known = shown.ToHashSet();
            return entries.Where(entry => !known.Contains(entry.Id)).Take(Constant.PartyFinderListingsPageCount).ToList();
        }

        // Get entries by page
        int offset = (Math.Clamp(page, 1, PartySearchRules.MaxPage) - 1) * Constant.PartyFinderListingsPageCount;
        return entries.Skip(offset).Take(Constant.PartyFinderListingsPageCount).ToList();
    }

    public PartySearchError Create(Party party, string name, bool noApproval, int size, out long listingId) {
        listingId = 0;
        // One listing per party: the client's cancel (PartySearch 1) names no listing, so a second one would be
        // left in the list with no way to remove it.
        if (party.Search != null || TryGetByPartyId(party.Id, out _)) {
            return PartySearchError.s_partysearch_err_server_already_register;
        }
        listingId = Interlocked.Increment(ref nextPartySearchId);

        party.Search = new PartySearch(listingId, name, size) {
            PartyId = party.Id,
            NoApproval = noApproval,
            LeaderAccountId = party.LeaderAccountId,
            LeaderCharacterId = party.LeaderCharacterId,
            LeaderName = party.LeaderName,
            MemberCount = party.Members.Count,
        };

        var manager = new PartySearchManager(party.Search, party) {
            ChannelClients = channelClients,
        };

        if (!partySearches.TryAdd(listingId, manager)) {
            return PartySearchError.s_partysearch_err_server_db;
        }

        return PartySearchError.none;
    }

    public PartySearchError Remove(long listingId) {
        if (!partySearches.TryRemove(listingId, out PartySearchManager? manager)) {
            return PartySearchError.s_partysearch_err_server_db;
        }

        manager.Remove();
        return PartySearchError.none;
    }
}
