using System.Text.Json;
using Maple2.Database.Extensions;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using DbGemstone = Maple2.Database.Model.ItemGemstone;
using DbSocket = Maple2.Database.Model.ItemSocket;
using DbTransfer = Maple2.Database.Model.ItemTransfer;

namespace Maple2.File.Ingest.ItemValues;

// The item data values an item copy is made with, of one ingest: the row's property and limit blocks.
public sealed record ItemValueRow(ItemMetadataProperty Property, ItemMetadataLimit Limit);

// A saved item copy as the game database holds it: the JSON columns as stored text (null for SQL NULL). Shop: the
// personal shop entry whose Item column holds the copy (character-shop-item-data), null for a row of the item table.
// GlamorForges: the copy's remaining glamour forges (extractions); null for a shop copy whose JSON leaves the member
// out (0).
public sealed record StoredItem(long Uid, int ItemId, long OwnerId, int Rarity, ItemGroup Group, int Amount,
    string? Transfer, string? Socket, string? Binding, ShopEntry? Shop = null, int? GlamorForges = null);

// The key of a personal shop entry (with the copy's OwnerId).
public sealed record ShopEntry(int ShopId, int ShopItemId);

// A copy the migration rewrites: its stored and its new transfer and socket columns. TransferChanged: the flag or
// trades change; SocketTransferChanged: only the no-socket-transfer bit of the transfer block changes, with the sockets.
public sealed record ItemChange(StoredItem Item, TransferFlag Flag, int Trades, TransferFlag NewFlag, int NewTrades,
    string? NewTransfer, string? NewSocket, bool TransferChanged, bool SocketChanged, bool SocketTransferChanged);

// A copy of an item that gained a glamour forge count with the re-ingest that still holds none: it takes NewCount.
public sealed record GlamorChange(StoredItem Item, int NewCount);

// A copy the migration leaves as it is (Result.Left), or a copy it only notes (Result.Logged: over-cap, job-limit,
// socketed-gem; the copy may still be changed), with the reason.
public sealed record ItemLeft(string Reason, StoredItem Item, string Detail);

// The saved-item migration of the played-client item values (FORK.md, item values): which copies of the items whose
// transfer rule, trades or sockets changed with the re-ingest still hold what the old row made them with, and what
// the new row makes. A copy is made with its transfer flag, trades and sockets (Item constructor,
// ItemStatsCalculator.CreateSockets) and keeps them, so copies made before the re-ingest keep the old ones.
public static class ItemValuesPlan {
    // Rarities an item is made at (0 none, 1-6).
    private const int MaxRarity = 6;

    public const string Bound = "bound";
    public const string Changed = "changed";
    public const string NoTransfer = "no-transfer";
    public const string SocketUsed = "socket-used";
    public const string SocketRandom = "socket-random";
    public const string OverCap = "over-cap";
    public const string JobLimit = "job-limit";
    public const string SocketedGem = "socketed-gem";

    public sealed class Result {
        public readonly List<ItemChange> Changes = [];
        public readonly List<ItemLeft> Left = [];
        public readonly List<ItemLeft> Logged = [];
        public int Checked;
    }

    // The transfer flag the server made a copy with before the bind-on-equip and bind-on-trade rule and the tradable
    // rule followed the client: Item.TransferFlagOf with types 3 and 5 taking the bind-on-loot branch, and a tradable
    // row at or past its trade rarity 0 or limited trade.
    public static TransferFlag OldTransferFlagOf(ItemValueRow row, int rarity) {
        bool zeroTrades = row.Property.TradableCount <= 0;
        bool belowRarity = rarity < row.Limit.TradeMaxRarity;
        switch (row.Limit.TransferType) {
            case TransferType.Tradable:
                if (belowRarity) {
                    return TransferFlag.Trade | TransferFlag.Split;
                }
                return zeroTrades ? TransferFlag.None : TransferFlag.LimitTrade;
            case TransferType.Untradeable:
                return zeroTrades ? TransferFlag.None : TransferFlag.LimitTrade;
            case TransferType.BindOnLoot:
            case TransferType.BindOnEquip:
            case TransferType.BindOnUse:
            case TransferType.BindOnTrade:
            case TransferType.BindPet:
                var result = TransferFlag.Bind;
                if (zeroTrades) {
                    if (belowRarity) {
                        result |= TransferFlag.Trade | TransferFlag.Split;
                    }
                } else {
                    result |= TransferFlag.LimitTrade;
                }
                return result;
            case TransferType.BlackMarketOnly:
                return TransferFlag.Trade;
            default:
                return TransferFlag.None;
        }
    }

    // The trades the server made a copy with before: the row's tradableCount.
    public static int OldTradesOf(ItemValueRow row) => row.Property.TradableCount;

    // The flag and trades a copy is made with now (Item.TransferFlagOf, Item.TradesOf).
    public static (TransferFlag Flag, int Trades) NewTransferOf(int itemId, ItemValueRow row, int rarity) {
        ItemMetadata metadata = MetadataOf(itemId, row);
        return (Item.TransferFlagOf(metadata, rarity), Item.TradesOf(metadata));
    }

    public static (TransferFlag Flag, int Trades) OldTransferOf(ItemValueRow row, int rarity) =>
        (OldTransferFlagOf(row, rarity), OldTradesOf(row));

    // Whether the old and the new row make a copy with another flag or trades at some rarity.
    public static bool TransferRuleChanged(int itemId, ItemValueRow old, ItemValueRow now) {
        for (int rarity = 0; rarity <= MaxRarity; rarity++) {
            if (OldTransferOf(old, rarity) != NewTransferOf(itemId, now, rarity)) {
                return true;
            }
        }
        return false;
    }

    // The sockets a copy is made with (ItemStatsCalculator.CreateSockets with the item's own socket id): none, the
    // itemsocket row's max and initial open count, or, for an earring, necklace or ring without a socket id, a random
    // open count (not known afterwards).
    public readonly record struct SocketShape(bool Random, bool None, byte MaxSlots, byte OpenSlots) {
        public static readonly SocketShape NoSockets = new(false, true, 0, 0);
        public override string ToString() => Random ? "random" : None ? "none" : $"{OpenSlots}/{MaxSlots}";
    }

    public static SocketShape SocketShapeOf(int itemId, ItemValueRow row, int rarity, ItemSocketTable table) {
        if (row.Property.Type != 1) {
            return SocketShape.NoSockets;
        }
        int socketId = row.Property.SocketId;
        if (socketId != 0) {
            ItemSocketMetadata? socket = SocketRow(table, socketId, rarity);
            return socket == null ? SocketShape.NoSockets
                : new SocketShape(false, false, socket.MaxCount, Math.Min(socket.InitialCount, socket.MaxCount));
        }
        var type = new ItemType(itemId);
        return type.IsEarring || type.IsNecklace || type.IsRing ? new SocketShape(true, false, 0, 0) : SocketShape.NoSockets;
    }

    // The socket transfer a copy is made with (ItemStatsCalculator.SocketTransferAtCreation with the item's own id).
    public static bool SocketTransferOf(ItemValueRow row, int rarity, ItemSocketTable table) {
        int socketId = row.Property.SocketId;
        ItemSocketMetadata? socket = socketId == 0 ? null : SocketRow(table, socketId, rarity);
        return ItemSocketRules.TableAllowsTransfer(socketId, socket?.MaxCount, socket?.InitialCount);
    }

    private static ItemSocketMetadata? SocketRow(ItemSocketTable table, int socketId, int rarity) {
        if (table.Entries.TryGetValue(socketId, out IReadOnlyDictionary<int, ItemSocketMetadata>? rows)) {
            if (rows.TryGetValue(rarity, out ItemSocketMetadata? row) || rows.TryGetValue(0, out row)) {
                return row;
            }
        }
        return null;
    }

    // ItemUseHandler.JobAllowed (ItemLimit::IsJobAllowed): whether the limit lets the job wear the item.
    public static bool JobAllowed(ItemMetadataLimit limit, JobCode job) {
        if (job == JobCode.None || limit.DisableJobLimits?.Contains(job) == true) {
            return false;
        }
        if (job == JobCode.Newbie) {
            job = JobCode.Knight;
        }
        return limit.JobLimits.Length == 0 || limit.JobLimits.Any(entry => entry is JobCode.None or JobCode.Newbie || entry == job);
    }

    // The plan for every stored copy. old: the rows before the re-ingest (the snapshot); now: the rows after it.
    // ownerJobs: the job of each character (for worn items). sockets: also give new sockets.
    public static Result Build(IReadOnlyDictionary<int, ItemValueRow> old, IReadOnlyDictionary<int, ItemValueRow> now,
            ItemSocketTable table, IEnumerable<StoredItem> items, IReadOnlyDictionary<long, Job> ownerJobs, bool sockets) {
        var result = new Result();
        var transferChanged = new Dictionary<int, bool>();
        bool RuleChanged(int itemId) {
            if (!transferChanged.TryGetValue(itemId, out bool changed)) {
                changed = old.TryGetValue(itemId, out ItemValueRow? before) && now.TryGetValue(itemId, out ItemValueRow? after)
                    && TransferRuleChanged(itemId, before, after);
                transferChanged[itemId] = changed;
            }
            return changed;
        }

        foreach (StoredItem item in items) {
            result.Checked++;
            DbSocket? socket = IsNull(item.Socket) ? null : JsonSerializer.Deserialize<DbSocket>(item.Socket!, PropertyBuilderExtensions.Options);
            // Gems in a socket keep their own transfer block; they are not rewritten.
            foreach (DbGemstone? gem in socket?.Sockets ?? []) {
                if (gem != null && RuleChanged(gem.ItemId)) {
                    result.Logged.Add(new ItemLeft(SocketedGem, item, $"gem {gem.ItemId}"));
                }
            }
            if (!old.TryGetValue(item.ItemId, out ItemValueRow? before) || !now.TryGetValue(item.ItemId, out ItemValueRow? after)) {
                continue;
            }

            if (after.Property.SlotMax < before.Property.SlotMax && item.Amount > after.Property.SlotMax) {
                result.Logged.Add(new ItemLeft(OverCap, item, $"amount {item.Amount}, slot max {before.Property.SlotMax} -> {after.Property.SlotMax}"));
            }
            if (item.Group is ItemGroup.Gear or ItemGroup.Outfit or ItemGroup.Outfit2 && ownerJobs.TryGetValue(item.OwnerId, out Job job)) {
                JobCode code = job.Code();
                if (JobAllowed(before.Limit, code) && !JobAllowed(after.Limit, code)) {
                    result.Logged.Add(new ItemLeft(JobLimit, item, $"worn by {job}, limit {string.Join(",", after.Limit.JobLimits)}"));
                }
            }

            DbTransfer? transfer = IsNull(item.Transfer) ? null : JsonSerializer.Deserialize<DbTransfer>(item.Transfer!, PropertyBuilderExtensions.Options);
            DbTransfer? newTransfer = transfer;
            (TransferFlag Flag, int Trades) stored = transfer == null ? default : (transfer.Flag, transfer.RemainTrades);
            (TransferFlag Flag, int Trades) made = stored;
            bool transferDone = false;
            if (RuleChanged(item.ItemId)) {
                (TransferFlag Flag, int Trades) oldMade = OldTransferOf(before, item.Rarity);
                made = NewTransferOf(item.ItemId, after, item.Rarity);
                if (oldMade != made) {
                    if (transfer == null) {
                        result.Left.Add(new ItemLeft(NoTransfer, item, "no transfer block"));
                    } else if (stored == made || after.Limit.TransferType == TransferType.Tradable && stored.Flag == made.Flag) {
                        // Already as the new row makes it (a run before, or made since): nothing to do. A tradable
                        // copy keeps whatever count it holds, the wire sends 4 at any count.
                    } else if (transfer.Binding != null || !IsNull(item.Binding)) {
                        result.Left.Add(new ItemLeft(Bound, item, $"flag {(int) stored.Flag}, trades {stored.Trades}"));
                    } else if (MoveTarget(after, stored, oldMade, made) is not { } target) {
                        result.Left.Add(new ItemLeft(Changed, item, $"flag {(int) stored.Flag}, trades {stored.Trades}; old row made {(int) oldMade.Flag}, {oldMade.Trades}"));
                    } else if (!stored.Flag.HasFlag(TransferFlag.Trade) && target.Flag.HasFlag(TransferFlag.Trade) && stored.Trades == 0
                               && SocketUnlocked(socket, SocketShapeOf(item.ItemId, before, item.Rarity, table))) {
                        // A socket scroll with a trade deduction leaves a copy with 0 trades and without the trade bit,
                        // which is also what the old row made at a trade rarity without trades (0, 0) and what a
                        // used-up limited copy holds (16, 0): with its sockets unlocked the copy stays as it is.
                        result.Left.Add(new ItemLeft(Changed, item, $"flag {(int) stored.Flag}, trades {stored.Trades}; sockets unlocked ({Describe(socket)}), a deduction scroll may have made it untradeable"));
                    } else {
                        made = target;
                        newTransfer = transfer with { Flag = target.Flag, RemainTrades = target.Trades };
                        transferDone = true;
                    }
                }
            }

            bool socketDone = false;
            bool socketTransferDone = false;
            DbSocket? newSocket = socket;
            if (sockets && before.Property.SocketId != after.Property.SocketId) {
                SocketShape oldShape = SocketShapeOf(item.ItemId, before, item.Rarity, table);
                SocketShape newShape = SocketShapeOf(item.ItemId, after, item.Rarity, table);
                if (oldShape != newShape) {
                    if (!oldShape.Random && !newShape.Random && AsMade(socket, newShape)) {
                        // Already as the new row makes it.
                    } else if (oldShape.Random || newShape.Random) {
                        result.Left.Add(new ItemLeft(SocketRandom, item, $"sockets {oldShape} -> {newShape}"));
                    } else if (!AsMade(socket, oldShape)) {
                        result.Left.Add(new ItemLeft(SocketUsed, item, $"stored {Describe(socket)}, old row made {oldShape}"));
                    } else {
                        newSocket = newShape.None ? null : new DbSocket(newShape.MaxSlots, new DbGemstone[newShape.OpenSlots]);
                        socketDone = true;
                        // The socket transfer the row gives a new copy, when the copy still has the old row's.
                        bool oldSocketTransfer = SocketTransferOf(before, item.Rarity, table);
                        bool newSocketTransfer = SocketTransferOf(after, item.Rarity, table);
                        DbTransfer? current = newTransfer;
                        if (current != null && oldSocketTransfer != newSocketTransfer && current.NoSocketTransfer == !oldSocketTransfer
                            && current.Binding == null && IsNull(item.Binding)) {
                            newTransfer = current with { NoSocketTransfer = !newSocketTransfer };
                            socketTransferDone = true;
                        }
                    }
                }
            }

            if (!transferDone && !socketDone) {
                continue;
            }
            result.Changes.Add(new ItemChange(item, stored.Flag, stored.Trades,
                transferDone ? made.Flag : stored.Flag, transferDone ? made.Trades : stored.Trades,
                transferDone || socketTransferDone ? JsonSerializer.Serialize(newTransfer, PropertyBuilderExtensions.Options) : item.Transfer,
                socketDone ? (newSocket == null ? null : JsonSerializer.Serialize(newSocket, PropertyBuilderExtensions.Options)) : item.Socket,
                transferDone, socketDone, socketTransferDone));
        }
        return result;
    }

    // The flag and trades a stored unbound copy moves to, or null when it stays (logged as changed). A copy as the old
    // row made it takes the new row's. A tradable copy (type 0) the old row made LimitTrade keeps its count whatever
    // it is, and an untradeable one (type 1) with LimitTrade drops it: the wire sends the rule by type, 4 and 0, at
    // any count (the old server's trade deduction and a used-up trade left such copies at another count).
    private static (TransferFlag Flag, int Trades)? MoveTarget(ItemValueRow after,
            (TransferFlag Flag, int Trades) stored, (TransferFlag Flag, int Trades) oldMade, (TransferFlag Flag, int Trades) made) {
        if (stored == oldMade) {
            return made;
        }
        switch (after.Limit.TransferType) {
            case TransferType.Tradable when stored.Flag == TransferFlag.LimitTrade:
                return (made.Flag, stored.Trades);
            case TransferType.Untradeable when stored.Flag == TransferFlag.LimitTrade:
                return made;
            default:
                return null;
        }
    }

    // Whether a copy's stored sockets show an unlock past the row's open count (an unlocked socket is how a scroll
    // with a trade deduction leaves a copy), or sockets a row of none makes no copy with. A random open count
    // (earring, necklace, ring without a socket id) is not known afterwards: the copy counts as not unlocked.
    private static bool SocketUnlocked(DbSocket? socket, SocketShape shape) {
        if (socket == null || shape.Random) {
            return false;
        }
        return shape.None || socket.Sockets.Length > shape.OpenSlots;
    }

    // The items whose row had no glamour forge count before the re-ingest and has one after (the played client's
    // extraction table lists them; the pack's did not), with the new count. A copy is made with its row's count
    // (Item constructor) and an extraction takes one off (ItemExtractionHandler), so a copy made before holds 0 and
    // was never extracted from: the server refused it. A copy made after holds the new count.
    public static Dictionary<int, int> GainedGlamorForges(IReadOnlyDictionary<int, ItemValueRow> old, IReadOnlyDictionary<int, ItemValueRow> now) =>
        now.Where(entry => entry.Value.Limit.GlamorForgeCount > 0 && old.TryGetValue(entry.Key, out ItemValueRow? before)
                           && before.Limit.GlamorForgeCount == 0)
            .ToDictionary(entry => entry.Key, entry => entry.Value.Limit.GlamorForgeCount);

    // The copies of those items that hold 0 glamour forges: they take the new count. A copy holding more is left (it
    // cannot be one the old row made).
    public static List<GlamorChange> GlamorChanges(IReadOnlyDictionary<int, ItemValueRow> old, IReadOnlyDictionary<int, ItemValueRow> now,
            IEnumerable<StoredItem> items) {
        Dictionary<int, int> gained = GainedGlamorForges(old, now);
        return items.Where(item => (item.GlamorForges ?? 0) == 0 && gained.ContainsKey(item.ItemId))
            .Select(item => new GlamorChange(item, gained[item.ItemId])).ToList();
    }

    // Whether stored sockets are as the row made them: none, or the row's slots, none opened since and no gem in one.
    public static bool AsMade(string? stored, SocketShape shape) =>
        AsMade(IsNull(stored) ? null : JsonSerializer.Deserialize<DbSocket>(stored!, PropertyBuilderExtensions.Options), shape);

    private static bool AsMade(DbSocket? socket, SocketShape shape) {
        if (shape.None) {
            return socket == null;
        }
        return socket != null && socket.MaxSlots == shape.MaxSlots && socket.Sockets.Length == shape.OpenSlots
               && socket.Sockets.All(gem => gem == null);
    }

    private static string Describe(DbSocket? socket) =>
        socket == null ? "none" : $"{socket.Sockets.Length}/{socket.MaxSlots}, gems {socket.Sockets.Count(gem => gem != null)}";

    public static bool IsNull(string? json) => json == null || json == "null";

    private static ItemMetadata MetadataOf(int itemId, ItemValueRow row) =>
        new(itemId, null, [], string.Empty, [], new ItemMetadataLife(0, 0), row.Property, new ItemMetadataCustomize(0, 0), row.Limit,
            null, null, [], null, null, null, null);
}
