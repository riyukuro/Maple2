using Maple2.Database.Extensions;
using Maple2.Database.Model;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using BlackMarketListing = Maple2.Model.Game.BlackMarketListing;
using Item = Maple2.Model.Game.Item;
using MesoListing = Maple2.Model.Game.MesoListing;
using PremiumMarketItem = Maple2.Model.Game.PremiumMarketItem;
using SoldUgcMarketItem = Maple2.Model.Game.SoldUgcMarketItem;
using UgcMarketItem = Maple2.Model.Game.UgcMarketItem;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        // TODO: Should this filter out your own listings?
        public ICollection<MesoListing> SearchMesoListings(int pageSize, long minAmount = 0, long maxAmount = long.MaxValue) {
            return Context.MesoMarket.Where(listing => listing.ExpiryTime > DateTime.Now)
                .Where(listing => listing.Amount >= minAmount)
                .Where(listing => listing.Amount <= maxAmount)
                .OrderBy(listing => listing.Price)
                .Take(pageSize)
                .AsEnumerable()
                .Select<Model.MesoListing, MesoListing>(listing => listing)
                .ToList();
        }

        public ICollection<MesoListing> GetMyMesoListingsByAccountId(long accountId) {
            return Context.MesoMarket.Where(listing => listing.AccountId == accountId)
                .AsEnumerable()
                .Select<Model.MesoListing, MesoListing>(listing => listing)
                .ToList();
        }

        public ICollection<MesoListing> GetMyMesoListingsByCharacterId(long characterId) {
            return Context.MesoMarket.Where(listing => listing.CharacterId == characterId)
                .AsEnumerable()
                .Select<Model.MesoListing, MesoListing>(listing => listing)
                .ToList();
        }

        // The amount and price of the last sold listings.
        public IList<(long Amount, long Price)> GetSoldMesoListings(int count) {
            return Context.MesoMarketSold.OrderByDescending(listing => listing.SoldTime)
                .ThenByDescending(listing => listing.Id)
                .Take(count)
                .Select(listing => new { listing.Amount, listing.Price })
                .AsEnumerable()
                .Select(listing => (listing.Amount, listing.Price))
                .ToList();
        }

        public MesoListing? GetMesoListing(long listingId) {
            return Context.MesoMarket.Find(listingId);
        }

        public MesoListing? CreateMesoListing(MesoListing listing) {
            Model.MesoListing model = listing;
            Context.MesoMarket.Add(model);

            return Context.TrySaveChanges() ? model : null;
        }

        // A sale in one transaction: the listing moves to the sold table and both mails are made, or nothing
        // changes (the listing is gone, another buyer or its owner was first, or a save failed). The listing's
        // row is deleted first, so the request that loses a race stops before it has written anything. Inside a
        // transaction the request already holds (a purchase save that stores the buyer's wallet with the sale), the
        // sale is part of it: it commits or rolls back with the wallet. gone: the listing was not there to sell (not
        // found, or its delete found it deleted meanwhile: a race lost), not a failed save.
        public (Maple2.Model.Game.Mail Buyer, Maple2.Model.Game.Mail Seller)? SellMesoListing(long listingId, Maple2.Model.Game.Mail buyerMail, Maple2.Model.Game.Mail sellerMail,
                                                                                         out bool gone) {
            gone = false;
            Model.MesoListing? listing = Context.MesoMarket.Find(listingId);
            if (listing == null) {
                gone = true;
                return null;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            buyerMail.SetDefaultExpiry(game.serverTableMetadata.ConstantsTable.MailExpiryDays, now);
            sellerMail.SetDefaultExpiry(game.serverTableMetadata.ConstantsTable.MailExpiryDays, now);
            Model.Mail buyer = buyerMail!;
            Model.Mail seller = sellerMail!;
            buyer.Id = 0;
            seller.Id = 0;

            SoldMesoListing soldListing = listing;
            using IDbContextTransaction? transaction = Context.Database.CurrentTransaction == null ? Context.Database.BeginTransaction() : null;
            Context.MesoMarket.Remove(listing);
            try {
                Context.SaveChanges();
            } catch (DbUpdateConcurrencyException) {
                gone = true; // deleted by another request since the Find
                return null; // the transaction is rolled back when it is disposed
            } catch (Exception ex) {
                Console.WriteLine($"> Failed {Context.ContextId}");
                Console.WriteLine(ex);
                return null;
            }
            Context.MesoMarketSold.Add(soldListing);
            Context.Mail.Add(buyer);
            Context.Mail.Add(seller);
            if (!Context.TrySaveChanges()) {
                return null;
            }
            transaction?.Commit();
            return (buyer!, seller!);
        }

        public bool DeleteMesoListing(long listingId, bool sold = false) {
            Model.MesoListing? listing = Context.MesoMarket.Find(listingId);
            if (listing == null) {
                return false;
            }

            if (sold) {
                SoldMesoListing soldListing = listing;
                Context.MesoMarket.Remove(listing);
                Context.MesoMarketSold.Add(soldListing);
                return Context.TrySaveChanges();
            }

            Context.MesoMarket.Remove(listing);
            return Context.TrySaveChanges();
        }

        public IDictionary<long, UgcMarketItem> GetUgcListingsByAccountId(long accountId) {
            return Context.UgcMarketItem.Where(listing => listing.AccountId == accountId)
                .AsEnumerable()
                .Select(ToMarketEntry)
                .Where(x => x is not null)
                .ToDictionary(entry => entry!.Id, entry => entry!);
        }

        /// <summary>
        ///  Get active UGC listings by character Id
        /// </summary>
        public IList<UgcMarketItem> GetUgcListingsByCharacterId(long characterId) {
            return Context.UgcMarketItem.Where(listing => listing.CharacterId == characterId && listing.ListingEndTime > DateTime.Now)
                .AsEnumerable()
                .Select(ToMarketEntry)
                .Where(x => x is not null)
                .ToList()!;
        }

        public IDictionary<long, SoldUgcMarketItem> GetMySoldUgcListings(long accountId) {
            return Context.SoldUgcMarketItem.Where(listing => listing.AccountId == accountId)
                .AsEnumerable()
                .Select<Model.SoldUgcMarketItem, SoldUgcMarketItem>(listing => listing)
                .ToDictionary(entry => entry.Id, entry => entry);
        }

        public UgcMarketItem? CreateUgcMarketItem(UgcMarketItem item) {
            Model.UgcMarketItem model = item;
            Context.UgcMarketItem.Add(model);

            return Context.TrySaveChanges() ? ToMarketEntry(model) : null;
        }

        // A listing is saved from the seller's copy, which is as old as the seller's login. The sales count belongs
        // to the buyers (AddUgcMarketSale), so a save leaves the stored count as it is. The free relist is written
        // only once it is spent, so no copy gives it back; a copy that has not seen a relist (free or paid) the
        // stored row has (its FreeRelistUsed is false, the row's true) is older than that relist, and saving its
        // state, kind and end time would take the relisted listing off sale again, so it is not saved.
        public bool SaveUgcMarketItems(ICollection<UgcMarketItem> items) {
            List<Model.UgcMarketItem> models = items.Select<UgcMarketItem, Model.UgcMarketItem>(item => item).ToList();
            return Step(() => {
                HashSet<long> stale = CopiesBeforeRelist(models);
                foreach (Model.UgcMarketItem model in models) {
                    if (stale.Contains(model.Id)) {
                        continue;
                    }
                    Update(model);
                }

                return Context.TrySaveChanges();
            });
        }

        // False for a copy older than the listing's relist (see SaveUgcMarketItems): nothing is written.
        public bool SaveUgcMarketItem(UgcMarketItem item) {
            if (CopiesBeforeRelist([item]).Count > 0) {
                return false;
            }
            Update(item);
            return Context.TrySaveChanges();
        }

        private void Update(Model.UgcMarketItem model) {
            Context.UgcMarketItem.Update(model);
            Context.Entry(model).Property(listing => listing.SalesCount).IsModified = false;
            Context.Entry(model).Property(listing => listing.FreeRelistUsed).IsModified = model.FreeRelistUsed;
        }

        // The listings of these copies whose stored free relist is spent while the copy's is not.
        private HashSet<long> CopiesBeforeRelist(ICollection<Model.UgcMarketItem> items) {
            List<long> ids = items.Where(item => !item.FreeRelistUsed).Select(item => item.Id).ToList();
            if (ids.Count == 0) {
                return [];
            }
            return Context.UgcMarketItem.AsNoTracking()
                .Where(listing => ids.Contains(listing.Id) && listing.FreeRelistUsed)
                .Select(listing => listing.Id)
                .ToHashSet();
        }

        // The free first relist (MeretMarket 19): the account's listing goes on sale again until listingEnd and its
        // free relist is spent, in one conditional write. Only a stored listing that expired by time with the free
        // relist unused changes, so a second request, or one from an older copy, changes nothing and gets false.
        public bool FreeRelistUgcMarketItem(long id, long accountId, long listingEnd) {
            DateTime end = listingEnd.FromEpochSeconds();
            DateTime noPromotion = 0L.FromEpochSeconds(); // as a stopped listing stores it
            try {
                if (Context.Database.IsRelational()) {
                    return Context.UgcMarketItem
                        .Where(listing => listing.Id == id && listing.AccountId == accountId
                            && listing.Status == UgcMarketListingStatus.Expired
                            && listing.RelistKind == UgcMarketItem.FreeRelistKind && !listing.FreeRelistUsed)
                        .ExecuteUpdate(update => update
                            .SetProperty(listing => listing.Status, UgcMarketListingStatus.Active)
                            .SetProperty(listing => listing.ListingEndTime, end)
                            .SetProperty(listing => listing.PromotionEndTime, noPromotion)
                            .SetProperty(listing => listing.RelistKind, (byte) 0)
                            .SetProperty(listing => listing.FreeRelistUsed, true)) == 1;
                }

                Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
                Model.UgcMarketItem? model = Context.UgcMarketItem.Find(id);
                if (model == null || model.AccountId != accountId || model.Status != UgcMarketListingStatus.Expired
                    || model.RelistKind != UgcMarketItem.FreeRelistKind || model.FreeRelistUsed) {
                    return false;
                }
                model.Status = UgcMarketListingStatus.Active;
                model.ListingEndTime = end;
                model.PromotionEndTime = noPromotion;
                model.RelistKind = 0;
                model.FreeRelistUsed = true;
                return Context.TrySaveChanges();
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed the free relist of UGC market item {Id}", id);
                return false;
            }
        }

        // One sale of the listing: one more on the stored count and the seller's sale entry, written together, so
        // a sale that cannot be stored leaves the count as it was.
        public SoldUgcMarketItem? AddUgcMarketSale(long id, SoldUgcMarketItem sold) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.UgcMarketItem? listing = Context.UgcMarketItem.Find(id);
            if (listing == null) {
                return null;
            }

            listing.SalesCount++;
            Model.SoldUgcMarketItem model = sold;
            Context.SoldUgcMarketItem.Add(model);
            if (Context.TrySaveChanges()) {
                return model;
            }

            // Neither is written; nothing of the sale is left for a later save of this context.
            listing.SalesCount--;
            Context.Entry(listing).State = EntityState.Unchanged;
            Context.Entry(model).State = EntityState.Detached;
            return null;
        }

        // The stored sales count of each of the account's listings.
        public IDictionary<long, int> GetUgcSalesCounts(long accountId) {
            return Context.UgcMarketItem.Where(listing => listing.AccountId == accountId)
                .Select(listing => new { listing.Id, listing.SalesCount })
                .AsEnumerable()
                .ToDictionary(listing => listing.Id, listing => listing.SalesCount);
        }

        public bool DeleteUgcMarketItem(long id) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.UgcMarketItem? listing = Context.UgcMarketItem.Find(id);
            if (listing == null) {
                return false;
            }

            Context.UgcMarketItem.Remove(listing);
            return SaveChanges();
        }

        public SoldUgcMarketItem? CreateSoldUgcMarketItem(SoldUgcMarketItem item) {
            Model.SoldUgcMarketItem model = item;
            Context.SoldUgcMarketItem.Add(model);

            return Context.TrySaveChanges() ? model : null;
        }

        public bool SaveSoldUgcMarketItems(ICollection<SoldUgcMarketItem> items) {
            List<Model.SoldUgcMarketItem> models = items.Select<SoldUgcMarketItem, Model.SoldUgcMarketItem>(item => item).ToList();
            return Step(() => {
                Context.SoldUgcMarketItem.UpdateRange(models);
                return Context.TrySaveChanges();
            });
        }

        public bool DeleteSoldUgcMarketItem(long id) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.SoldUgcMarketItem? item = Context.SoldUgcMarketItem.Find(id);
            if (item == null) {
                return false;
            }

            Context.SoldUgcMarketItem.Remove(item);
            return SaveChanges();
        }

        // The account's sales of the ids that are still stored are deleted; an id already gone is no failure (a
        // removal stored by another save meanwhile). False only when the delete was not written.
        public bool DeleteSoldUgcMarketItems(long accountId, ICollection<long> ids) => Step(() => DeleteSold(accountId, ids));

        private bool DeleteSold(long accountId, ICollection<long> ids) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            List<Model.SoldUgcMarketItem> stored = Context.SoldUgcMarketItem
                .Where(item => item.AccountId == accountId && ids.Contains(item.Id))
                .ToList();
            if (stored.Count == 0) {
                return true;
            }

            Context.SoldUgcMarketItem.RemoveRange(stored);
            return SaveChanges();
        }

        // The listings a market search finds, before the item's own filters: still running, of the tabs (all without
        // any) and, with a text, with it in the name, the description or a tag (UgcMarketItem.HasText). A row that
        // cannot be shown (ToMarketEntry) is left out.
        private IQueryable<Model.UgcMarketItem> FindUgcMarketItems(string? text, int[] tabIds) {
            IQueryable<Model.UgcMarketItem> items;
            if (!Context.Database.IsRelational()) {
                // The JSON columns need MySQL; an in-memory store reads the rows.
                items = Context.UgcMarketItem.AsEnumerable()
                    .Where(row => ToMarketEntry(row) is { } entry && (text == null || entry.HasText(text)))
                    .AsQueryable();
            } else if (text == null) {
                items = Context.UgcMarketItem
                    .FromSql($"SELECT * FROM `ugc-market-item` WHERE JSON_TYPE(Look) = 'OBJECT' AND JSON_TYPE(Blueprint) = 'OBJECT'");
            } else {
                // Without case but otherwise letter by letter, as HasText: hence LOWER and the binary collation. The tags
                // are compared inside their JSON (its escapes are lower case already); an EXISTS over JSON_TABLE is
                // no way to do it, as MySQL 8.0 finds nothing with some query plans.
                string tag = $"%{text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
                items = Context.UgcMarketItem.FromSql($"""
                    SELECT * FROM `ugc-market-item` WHERE JSON_TYPE(Look) = 'OBJECT' AND JSON_TYPE(Blueprint) = 'OBJECT' AND (
                    INSTR(LOWER(JSON_UNQUOTE(IF(COALESCE(JSON_EXTRACT(MusicScore, '$.ItemUid'), 0) <> 0,
                        JSON_EXTRACT(MusicScore, '$.Title'), JSON_EXTRACT(Look, '$.Name')))) COLLATE utf8mb4_bin, LOWER({text}) COLLATE utf8mb4_bin) > 0
                    OR INSTR(LOWER(Description) COLLATE utf8mb4_bin, LOWER({text}) COLLATE utf8mb4_bin) > 0
                    OR JSON_SEARCH(LOWER(CAST(Tags AS CHAR)), 'one', LOWER({tag})) IS NOT NULL)
                    """);
            }

            items = items.Where(item => item.ListingEndTime > DateTime.Now);
            return tabIds.Length == 0 ? items : items.Where(item => tabIds.Contains(item.TabId));
        }

        // How many listings a search finds of each item.
        public List<(ItemMetadata Item, int Count)> CountUgcMarketItems(string? text, int[] tabIds) {
            var counts = FindUgcMarketItems(text, tabIds)
                .GroupBy(item => item.ItemId)
                .Select(group => new { ItemId = group.Key, Count = group.Count() })
                .ToList();

            var result = new List<(ItemMetadata, int)>();
            foreach (var count in counts) {
                if (game.TryGetItemMetadata(count.ItemId, out ItemMetadata? metadata)) {
                    result.Add((metadata, count.Count));
                }
            }
            return result;
        }

        // A part of a search's listings in the order of the sort, equal ones by the group of their item and then by
        // id. Only listings of the items in itemGroups. Each has only what the order goes by (id, item, price, sales,
        // time); GetUgcMarketItems reads the listings themselves.
        public List<UgcMarketItem> GetUgcMarketOrder(string? text, int[] tabIds, IReadOnlyList<int[]> itemGroups, MeretMarketSort sort, int skip, int take) {
            int[] itemIds = itemGroups.SelectMany(group => group).ToArray();
            if (itemIds.Length == 0 || take <= 0) {
                return [];
            }

            IQueryable<Model.UgcMarketItem> items = FindUgcMarketItems(text, tabIds).Where(item => itemIds.Contains(item.ItemId));
            IOrderedQueryable<Model.UgcMarketItem>? ordered = sort switch {
                MeretMarketSort.MostRecent => items.OrderByDescending(item => item.CreationTime),
                MeretMarketSort.PriceHighest => items.OrderByDescending(item => item.Price),
                MeretMarketSort.PriceLowest => items.OrderBy(item => item.Price),
                MeretMarketSort.MostPopularPremium or MeretMarketSort.MostPopularUgc or MeretMarketSort.TopSeller =>
                    items.OrderByDescending(item => item.SalesCount),
                _ => null,
            };
            foreach (int[] group in itemGroups.SkipLast(1)) {
                ordered = ordered == null
                    ? items.OrderByDescending(item => group.Contains(item.ItemId))
                    : ordered.ThenByDescending(item => group.Contains(item.ItemId));
            }
            ordered = ordered == null ? items.OrderBy(item => item.Id) : ordered.ThenBy(item => item.Id);

            var rows = ordered.Skip(skip).Take(take)
                .Select(item => new { item.Id, item.ItemId, item.Price, item.SalesCount, item.CreationTime })
                .ToList();
            var result = new List<UgcMarketItem>();
            foreach (var row in rows) {
                if (game.TryGetItemMetadata(row.ItemId, out ItemMetadata? metadata)) {
                    result.Add(new UgcMarketItem(metadata) {
                        Id = row.Id,
                        Price = row.Price,
                        SalesCount = row.SalesCount,
                        CreationTime = row.CreationTime.ToEpochSeconds(),
                        Status = UgcMarketListingStatus.Active,
                        ListingEndTime = 0,
                        PromotionEndTime = 0,
                        SellerAccountId = 0,
                        SellerCharacterId = 0,
                        SellerCharacterName = string.Empty,
                        Description = string.Empty,
                        Tags = [],
                        Look = new Maple2.Model.Game.UgcItemLook(),
                        Blueprint = new Maple2.Model.Game.ItemBlueprint(),
                    });
                }
            }
            return result;
        }

        // The listings of these ids; one that is gone or cannot be shown is left out.
        public Dictionary<long, UgcMarketItem> GetUgcMarketItems(long[] ids) {
            if (ids.Length == 0) {
                return [];
            }
            return ToMarketEntries(Context.UgcMarketItem.Where(item => ids.Contains(item.Id))).ToDictionary(item => item.Id);
        }

        private List<UgcMarketItem> ToMarketEntries(IQueryable<Model.UgcMarketItem> items) =>
            items.AsEnumerable().Select(ToMarketEntry).OfType<UgcMarketItem>().ToList();

        public ICollection<UgcMarketItem> GetUgcMarketPromotedItems() {
            List<UgcMarketItem> items = ToMarketEntries(Context.UgcMarketItem
                .Where(item => item.PromotionEndTime > DateTime.Now)
                .OrderBy(item => EF.Functions.Random())
                .Take(12));

            foreach (UgcMarketItem item in items) {
                item.Category = UgcMarketHomeCategory.Promoted;
            }
            return items;
        }

        public ICollection<UgcMarketItem> GetUgcMarketNewItems() {
            List<UgcMarketItem> items = ToMarketEntries(Context.UgcMarketItem
                .Where(item => item.ListingEndTime > DateTime.Now)
                .OrderByDescending(item => item.CreationTime)
                .Take(6));

            foreach (UgcMarketItem item in items) {
                item.Category = UgcMarketHomeCategory.New;
            }
            return items;
        }

        // One query for one blueprint: is a live listing selling it? The blueprint is a JSON column.
        public bool IsUgcMarketBlueprintListed(long blueprintUid) {
            // The JSON lookup needs MySQL; an in-memory store reads the rows.
            if (!Context.Database.IsRelational()) {
                return Context.UgcMarketItem.AsEnumerable()
                    .Any(item => item.Blueprint?.BlueprintUid == blueprintUid && item.ListingEndTime > DateTime.Now);
            }
            return Context.UgcMarketItem
                .FromSql($"SELECT * FROM `ugc-market-item` WHERE JSON_EXTRACT(Blueprint, '$.BlueprintUid') = {blueprintUid}")
                .Any(item => item.ListingEndTime > DateTime.Now);
        }

        public UgcMarketItem? GetUgcMarketItem(long id) {
            Model.UgcMarketItem? item = Context.UgcMarketItem.Find(id);
            return ToMarketEntry(item);
        }

        // A row whose look or blueprint column is null (only a hand-made row; a listing made in game always
        // has both) cannot be written to the client, so it is left out.
        private UgcMarketItem? ToMarketEntry(Model.UgcMarketItem? model) {
            if (model?.Look == null || model.Blueprint == null) {
                return null;
            }
            model.Tags ??= [];
            model.Description ??= string.Empty;
            model.CharacterName ??= string.Empty;

            return game.TryGetItemMetadata(model.ItemId, out ItemMetadata? metadata) ? model.Convert(metadata) : null;
        }

        public bool CreateSoldMeretMarketItem(PremiumMarketItem item, long characterId) {
            SoldMeretMarketItem model = item;
            model.CharacterId = characterId;
            Context.SoldMeretMarketItem.Add(model);
            return Context.TrySaveChanges();
        }

        // The listing row and the item's move to it are one transaction: when either fails the caller mails the item
        // and the deposit back, and a listing row left behind would load at World start and could still be bought.
        // Inside a transaction already open (a purchase save, with the deposit) they join it: the caller's store
        // commits or rolls back the whole.
        public BlackMarketListing? CreateBlackMarketingListing(BlackMarketListing listing) {
            Model.BlackMarketListing model = listing;
            model.Id = 0;
            bool own = !IsTransaction;
            if (own) {
                BeginTransaction();
            }
            Context.BlackMarketListing.Add(model);
            if (!SaveChanges()) {
                if (own) {
                    Rollback();
                }
                return null;
            }

            BlackMarketListing? created = ToBlackMarketingListing(model);
            if (created == null || !SaveItems(created.Id, created.Item)) {
                if (own) {
                    Rollback();
                }
                return null;
            }
            if (!own) {
                return created;
            }
            return Commit() ? created : null;
        }

        public IEnumerable<BlackMarketListing> GetBlackMarketListings(long characterId) {
            Model.BlackMarketListing[] models = Context.BlackMarketListing.Where(listing => listing.CharacterId == characterId)
                .AsEnumerable()
                .ToArray();


            foreach (Model.BlackMarketListing model in models) {
                BlackMarketListing? listing = ToBlackMarketingListing(model);
                if (listing != null) {
                    yield return listing;
                }
            }
        }

        public int CountBlackMarketListings(long characterId) {
            return Context.BlackMarketListing.Count(listing => listing.CharacterId == characterId);
        }

        public BlackMarketListing? GetBlackMarketListing(long listingId) {
            Model.BlackMarketListing? model = Context.BlackMarketListing.Find(listingId);
            return ToBlackMarketingListing(model);
        }

        // In the order of the ids (a search's are sorted by the World server, BlackMarketLookup.Search), which the query
        // does not keep. A listing that is gone by now is left out.
        public IEnumerable<BlackMarketListing> GetBlackMarketListings(params long[] listingIds) {
            Dictionary<long, Model.BlackMarketListing> models = Context.BlackMarketListing.Where(listing => listingIds.Contains(listing.Id))
                .ToDictionary(listing => listing.Id);

            foreach (long listingId in listingIds) {
                BlackMarketListing? listing = ToBlackMarketingListing(models.GetValueOrDefault(listingId));
                if (listing != null) {
                    yield return listing;
                }
            }
        }

        public IEnumerable<BlackMarketListing> GetAllBlackMarketListings() {
            Model.BlackMarketListing[] models = Context.BlackMarketListing
                .AsEnumerable()
                .ToArray();

            foreach (Model.BlackMarketListing model in models) {
                BlackMarketListing? listing = ToBlackMarketingListing(model);
                if (listing != null) {
                    yield return listing;
                }
            }
        }

        // The ids alone, for a check of what World's search holds.
        public HashSet<long> GetBlackMarketListingIds() {
            return Context.BlackMarketListing.Select(listing => listing.Id).ToHashSet();
        }

        public bool DeleteBlackMarketListing(long listingId) {
            Model.BlackMarketListing? listing = Context.BlackMarketListing.Find(listingId);
            if (listing == null) {
                return false;
            }

            Context.BlackMarketListing.Remove(listing);
            return Context.TrySaveChanges();
        }

        public bool SaveBlackMarketListing(BlackMarketListing listing) {
            Model.BlackMarketListing model = listing;

            Context.BlackMarketListing.Update(model);
            return Context.TrySaveChanges();
        }

        // One buy or take-back at a time in this process; the conditional row change below covers other channels.
        private static readonly object BlackMarketLock = new();

        // Tests only: runs with the listing id once a buy's rows are written, before its answer is shaped.
        internal static Action<long>? OnBuyStored;

        // Buys quantity of a listing at price and mails it to the buyer, all in one transaction: the listing's
        // count is lowered only while it still holds quantity at that price, so of two buyers racing on the last
        // of a listing one gets it and the other gets null (gone: the listing no longer exists). The whole stack
        // moves to the mail and the listing row is deleted when nothing is left; else the stack is split.
        // sellerMail makes the seller's mail from the listing as it is after the buy; it is stored in the same
        // transaction, so a buy whose seller mail cannot be made or saved changes nothing.
        // Returns the listing as it is after the buy; mail is the stored mail holding the bought item. failed is set
        // when the buy threw or a write failed (logged here), so a caller can tell that from a refusal (the listing no
        // longer holds the count at that price). Inside a transaction the request already holds (a purchase save that
        // stores the buyer's wallet with the buy), the buy is part of it and commits or rolls back with the wallet.
        public BlackMarketListing? BuyBlackMarketListing(long listingId, int quantity, long price, Maple2.Model.Game.Mail buyerMail,
                                                         Func<BlackMarketListing, Maple2.Model.Game.Mail>? sellerMail,
                                                         out Maple2.Model.Game.Mail? mail, out Maple2.Model.Game.Mail? sellerStored, out bool gone,
                                                         out bool failed) {
            mail = null;
            sellerStored = null;
            gone = false;
            failed = false;
            if (quantity <= 0) {
                return null;
            }

            // The context does not track queries by default; the rows changed below are loaded tracked.
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            Model.BlackMarketListing? model;
            Model.Item? itemModel;
            Model.Item soldModel;
            Model.Mail mailModel;
            Model.Mail? sellerModel = null;
            long written = 0; // the listed item's row: forgotten by item objects once the transaction ends (ForgetRows)
            lock (BlackMarketLock) {
                try {
                    using IDbContextTransaction? transaction = Context.Database.CurrentTransaction == null ? Context.Database.BeginTransaction() : null;
                    if (Context.Database.IsRelational()) {
                        int rows = Context.BlackMarketListing
                            .Where(row => row.Id == listingId && row.Quantity >= quantity && row.Price == price)
                            .ExecuteUpdate(update => update.SetProperty(row => row.Quantity, row => row.Quantity - quantity));
                        model = rows == 1 ? Context.BlackMarketListing.Find(listingId) : null;
                    } else {
                        model = Context.BlackMarketListing.Find(listingId);
                        if (model != null && model.Quantity >= quantity && model.Price == price) {
                            model.Quantity -= quantity;
                        } else {
                            model = null;
                        }
                    }
                    if (model == null) {
                        gone = !Context.BlackMarketListing.Any(row => row.Id == listingId);
                        return null;
                    }

                    itemModel = Context.Item.Find(model.ItemUid);
                    Item? listed = itemModel == null ? null : ToItem(itemModel);
                    if (itemModel == null || listed == null) {
                        Context.ChangeTracker.Clear();
                        Logger.LogError("Black market listing {ListingId} has no item row {ItemUid}", listingId, model.ItemUid);
                        failed = true;
                        return null; // the transaction is rolled back when it is disposed
                    }

                    // Both mails are made before the first save: a seller mail that cannot be made stops the buy
                    // while nothing is written.
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    if (sellerMail != null) {
                        Maple2.Model.Game.Mail seller = sellerMail(model.Convert(listed));
                        seller.SetDefaultExpiry(game.serverTableMetadata.ConstantsTable.MailExpiryDays, now);
                        sellerModel = seller!;
                        sellerModel.Id = 0;
                        Context.Mail.Add(sellerModel);
                    }
                    buyerMail.SetDefaultExpiry(game.serverTableMetadata.ConstantsTable.MailExpiryDays, now);
                    mailModel = buyerMail!;
                    mailModel.Id = 0;
                    Context.Mail.Add(mailModel);
                    Context.SaveChanges();

                    written = itemModel.Id;
                    ForgetRows([written]);
                    // The bought item has used up one of its trades (TradeRules.Traded).
                    if (model.Quantity == 0) {
                        itemModel.OwnerId = mailModel.Id;
                        itemModel.Transfer = TradeRules.Traded(listed.Transfer);
                        soldModel = itemModel;
                        Context.BlackMarketListing.Remove(model);
                    } else {
                        Item sold = listed.Clone();
                        sold.Amount = quantity;
                        sold.Transfer = TradeRules.Traded(sold.Transfer);
                        soldModel = sold;
                        soldModel.OwnerId = mailModel.Id;
                        soldModel.Id = 0;
                        Context.Item.Add(soldModel);
                        itemModel.Amount = model.Quantity;
                    }
                    Context.SaveChanges();
                    transaction?.Commit();
                } catch (Exception ex) {
                    Context.ChangeTracker.Clear();
                    Logger.LogError(ex, "Failed to buy {Quantity} of black market listing {ListingId}", quantity, listingId);
                    failed = true;
                    return null;
                } finally {
                    long row = written;
                    ForgetRows([row]);
                    // In a held transaction the rows are kept only at its commit: a save between this write and the
                    // commit may keep the values the commit then overwrites, so they are forgotten again at its end
                    // (as WriteForgetting does).
                    if (IsTransaction && row != 0) {
                        AfterEnd(() => ForgetRows([row]), () => ForgetRows([row]));
                    }
                }
            }

            // The buy's rows are written (and committed, unless a transaction the request holds commits them). What
            // follows only shapes the answer, outside the catch above; in a held transaction a throw here rolls the
            // buy back with it.
            OnBuyStored?.Invoke(listingId);
            Maple2.Model.Game.Mail created = mailModel!;
            created.Items.Add(ToItem(soldModel)!);
            mail = created;
            if (sellerModel != null) {
                sellerStored = sellerModel!;
            }
            return model.Convert(ToItem(itemModel)!);
        }

        // Takes a listing off the market for its seller, in one transaction: the row is deleted, and only then
        // is the item read, so what a buyer took just before is not handed back as well; returnMail makes the
        // mail from the listing with the count that is left, and the item moves to that mail. A mail that cannot
        // be made or saved leaves the listing as it was. Null when the listing is gone or not characterId's.
        // The returned count is what is left of the item; mail is the stored mail holding it.
        public BlackMarketListing? TakeBlackMarketListing(long listingId, long characterId,
                                                          Func<BlackMarketListing, Maple2.Model.Game.Mail> returnMail,
                                                          out Maple2.Model.Game.Mail? mail) {
            mail = null;
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            BlackMarketListing listing;
            Model.Mail mailModel;
            Item? item;
            long written = 0; // as in BuyBlackMarket
            lock (BlackMarketLock) {
                try {
                    Model.BlackMarketListing? model = Context.BlackMarketListing.AsNoTracking()
                        .FirstOrDefault(row => row.Id == listingId && row.CharacterId == characterId);
                    if (model == null) {
                        return null;
                    }

                    using IDbContextTransaction transaction = Context.Database.BeginTransaction();
                    bool relational = Context.Database.IsRelational();
                    if (relational && Context.BlackMarketListing.Where(row => row.Id == listingId && row.CharacterId == characterId).ExecuteDelete() != 1) {
                        return null;
                    }

                    Model.Item? itemModel = Context.Item.Find(model.ItemUid);
                    item = itemModel == null ? null : ToItem(itemModel);
                    if (itemModel == null || item == null) {
                        Context.ChangeTracker.Clear();
                        return null; // the transaction is rolled back when it is disposed
                    }

                    model.Quantity = item.Amount;
                    listing = model.Convert(item);
                    Maple2.Model.Game.Mail made = returnMail(listing);
                    made.SetDefaultExpiry(game.serverTableMetadata.ConstantsTable.MailExpiryDays, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    mailModel = made!;
                    mailModel.Id = 0;
                    if (!relational) {
                        // The store of the tests has no transaction: the row goes in the same save as the mail.
                        Context.BlackMarketListing.Remove(model);
                    }
                    Context.Mail.Add(mailModel);
                    Context.SaveChanges();

                    written = itemModel.Id;
                    ForgetRows([written]);
                    itemModel.OwnerId = mailModel.Id;
                    Context.SaveChanges();
                    transaction.Commit();
                } catch (Exception ex) {
                    Context.ChangeTracker.Clear();
                    Logger.LogError(ex, "Failed to take black market listing {ListingId} off the market", listingId);
                    return null;
                } finally {
                    ForgetRows([written]);
                }
            }

            Maple2.Model.Game.Mail created = mailModel!;
            created.Items.Add(item);
            mail = created;
            return listing;
        }

        // Mails the seller the deposit of a listing that stays on the market (World refused it and it could not be
        // taken back), and sets the listing's deposit to 0 in the same transaction, so a later cancel after expiry
        // does not pay it twice. Answers the mail, or null when nothing was refunded.
        public Maple2.Model.Game.Mail? RefundBlackMarketDeposit(long listingId, long characterId, Func<long, Maple2.Model.Game.Mail> refundMail) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            lock (BlackMarketLock) {
                try {
                    using IDbContextTransaction transaction = Context.Database.BeginTransaction();
                    Model.BlackMarketListing? model = Context.BlackMarketListing
                        .FirstOrDefault(row => row.Id == listingId && row.CharacterId == characterId);
                    if (model == null || model.Deposit <= 0) {
                        return null;
                    }

                    Maple2.Model.Game.Mail made = refundMail(model.Deposit);
                    made.SetDefaultExpiry(game.serverTableMetadata.ConstantsTable.MailExpiryDays, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    Model.Mail mailModel = made;
                    mailModel.Id = 0;
                    model.Deposit = 0;
                    Context.Mail.Add(mailModel);
                    Context.SaveChanges();
                    transaction.Commit();
                    return mailModel;
                } catch (Exception ex) {
                    Context.ChangeTracker.Clear();
                    Logger.LogError(ex, "Failed to refund the deposit of black market listing {ListingId}", listingId);
                    return null;
                }
            }
        }

        private BlackMarketListing? ToBlackMarketingListing(Model.BlackMarketListing? model) {
            if (model == null) {
                return null;
            }

            Model.Item? itemModel = Context.Item.Find(model.ItemUid);
            if (itemModel == null) {
                return null;
            }

            Item? item = ToItem(itemModel);
            return item == null ? null : model.Convert(item);
        }
    }
}
