using System.Collections.Concurrent;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Serilog;

namespace Maple2.Server.World.Containers;

public class BlackMarketLookup : IDisposable {
    private readonly GameStorage gameStorage;
    private readonly TableMetadataStorage tableMetadata;

    private readonly ConcurrentDictionary<long, BlackMarketListing> listings;

    // How often a search checks the listings held here against the stored ones.
    internal static TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    private long nextCheck;

    public BlackMarketLookup(GameStorage gameStorage, TableMetadataStorage tableMetadata) {
        this.gameStorage = gameStorage;
        this.tableMetadata = tableMetadata;
        listings = new ConcurrentDictionary<long, BlackMarketListing>();

        // Load all listings from the database.
        using GameStorage.Request db = gameStorage.Context();
        List<BlackMarketListing> allListings = db.GetAllBlackMarketListings().ToList();
        foreach (BlackMarketListing listing in allListings) {
            listings.TryAdd(listing.Id, listing);
        }
        nextCheck = Environment.TickCount64 + (long) CheckInterval.TotalMilliseconds;
    }

    // Takes in what a Game server stored and this one was not told of (its call failed or came too late): a new listing
    // was missing from the search, and a sold or taken back one stayed in it, until the next start. Asked by a search,
    // at most once in CheckInterval; one search checks, the others go on.
    private void CheckStored() {
        long due = Interlocked.Read(ref nextCheck);
        long now = Environment.TickCount64;
        if (now < due || Interlocked.CompareExchange(ref nextCheck, now + (long) CheckInterval.TotalMilliseconds, due) != due) {
            return;
        }
        try {
            HashSet<long> stored;
            using (GameStorage.Request db = gameStorage.Context()) {
                stored = db.GetBlackMarketListingIds();
            }
            // Each one that differs is read again: it may have been listed or sold since the ids were read.
            foreach (long listingId in stored.Where(id => !listings.ContainsKey(id)).Concat(listings.Keys.Where(id => !stored.Contains(id))).ToList()) {
                Purchase(listingId);
            }
        } catch (Exception ex) {
            Log.Logger.Error(ex, "Black market listings not checked, the search goes on with those held");
        }
    }

    public ICollection<long> Search(string[] categories, int minLevel, int maxLevel, JobFilterFlag jobFilterFlag, int rarity, int minEnchantLevel, int maxEnchantLevel, int minSocketCount,
                                    int maxSocketCount, string name, int startPage, BlackMarketSort sortBy, Dictionary<BasicAttribute, BasicOption> basicOptions, Dictionary<SpecialAttribute, SpecialOption> specialOptions) {
        CheckStored();
        IList<BlackMarketListing> results = new List<BlackMarketListing>();
        string letters = ItemNameTable.Letters(name);

        foreach (BlackMarketListing listing in listings.Values) {
            if (listing.ExpiryTime < DateTime.UtcNow.ToEpochSeconds()) {
                continue;
            }

            if (!categories.Contains(listing.Item.Metadata.Property.BlackMarketCategory)) {
                continue;
            }

            // By the name the player's client shows, as the Meret Market's search.
            if (letters.Length > 0 && !tableMetadata.ItemNameTable.HasText(listing.Item.Metadata, letters)) {
                continue;
            }

            if (listing.Item.Metadata.Limit.Level < minLevel || listing.Item.Metadata.Limit.Level > maxLevel) {
                continue;
            }

            if (listing.Item.Metadata.Limit.JobRecommends.Length != 0 &&
                !listing.Item.Metadata.Limit.JobRecommends.Contains(JobCode.None) &&
                (jobFilterFlag & listing.Item.Metadata.Limit.JobRecommends.FilterFlags()) == JobFilterFlag.None) {
                continue;
            }

            if (rarity > 0 && listing.Item.Rarity < rarity) {
                continue;
            }

            if (minEnchantLevel > 0 && (listing.Item.Enchant?.Enchants ?? 0) < minEnchantLevel) {
                continue;
            }

            if (maxEnchantLevel > 0 && (listing.Item.Enchant?.Enchants ?? 0) > maxEnchantLevel) {
                continue;
            }

            if (minSocketCount > 0 && (listing.Item.Socket?.Sockets.Length ?? 0) < minSocketCount) {
                continue;
            }

            if (maxSocketCount > 0 && (listing.Item.Socket?.Sockets.Length ?? 0) > maxSocketCount) {
                continue;
            }

            if (listing.Item.Stats != null && !ItemStatCheck(listing.Item.Stats, basicOptions, specialOptions)) {
                continue;
            }

            results.Add(listing);
        }

        // Sort
        results = sortBy switch {
            BlackMarketSort.PriceAscending => results.OrderBy(listing => listing.Price).ToList(),
            BlackMarketSort.PriceDescending => results.OrderByDescending(listing => listing.Price).ToList(),
            BlackMarketSort.LevelAscending => results.OrderBy(listing => listing.Item.Metadata.Limit.Level).ToList(),
            BlackMarketSort.LevelDescending => results.OrderByDescending(listing => listing.Item.Metadata.Limit.Level).ToList(),
            _ => results,
        };

        // Paging
        const int itemsPerPage = 7;
        const int numPages = 10;
        int offset = startPage * itemsPerPage - itemsPerPage;
        return results
            .Skip(offset)
            .Take(numPages * itemsPerPage + Math.Min(0, offset))
            .Select(listing => listing.Id)
            .ToList();
    }

    private bool ItemStatCheck(ItemStats stats, Dictionary<BasicAttribute, BasicOption> basicOptions, Dictionary<SpecialAttribute, SpecialOption> specialOptions) {
        foreach (KeyValuePair<BasicAttribute, BasicOption> basicOption in basicOptions) {
            float rate = 0f;
            int value = 0;

            foreach (ItemStats.Type type in Enum.GetValues(typeof(ItemStats.Type))) {
                if (stats[type].Basic.TryGetValue(basicOption.Key, out BasicOption option)) {
                    value += option.Value;
                }
            }

            if (value < basicOption.Value.Value) {
                return false;
            }
        }

        foreach (KeyValuePair<SpecialAttribute, SpecialOption> specialOption in specialOptions) {
            int value = 0;

            foreach (ItemStats.Type type in Enum.GetValues(typeof(ItemStats.Type))) {
                if (stats[type].Special.TryGetValue(specialOption.Key, out SpecialOption option)) {
                    value += option.Value;
                }
            }

            if (value < specialOption.Value.Value) {
                return false;
            }
        }

        return true;
    }

    public BlackMarketError Add(long listingId) {
        using GameStorage.Request db = gameStorage.Context();
        BlackMarketListing? listing = db.GetBlackMarketListing(listingId);
        if (listing == null) {
            return BlackMarketError.s_blackmarket_error_fail_register;
        }

        listings.TryAdd(listingId, listing);
        return BlackMarketError.none;
    }

    public BlackMarketError Remove(long listingId) {
        if (!listings.TryRemove(listingId, out _)) {
            return BlackMarketError.s_blackmarket_error_close;
        }

        using GameStorage.Request db = gameStorage.Context();
        if (!db.DeleteBlackMarketListing(listingId)) {
            return BlackMarketError.s_blackmarket_error_close;
        }

        return BlackMarketError.none;
    }

    // Reads the listing again: a new count, or gone.
    public BlackMarketError Purchase(long listingId) {
        using GameStorage.Request db = gameStorage.Context();

        BlackMarketListing? listing = db.GetBlackMarketListing(listingId);

        if (listing == null) {
            listings.TryRemove(listingId, out _);
            return BlackMarketError.none;
        }

        listings[listingId] = listing;
        return BlackMarketError.none;
    }

    // Nothing is written back: the copies here are only for the search, and may be behind the rows (a buy whose
    // report did not arrive), so saving them could undo a sale.
    public void Dispose() { }
}
