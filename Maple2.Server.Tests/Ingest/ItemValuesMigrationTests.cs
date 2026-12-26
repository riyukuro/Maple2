using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Maple2.Database.Extensions;
using Maple2.File.Ingest.ItemValues;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using DbBinding = Maple2.Database.Model.ItemBinding;
using DbSocket = Maple2.Database.Model.ItemSocket;
using DbTransfer = Maple2.Database.Model.ItemTransfer;

namespace Maple2.Server.Tests.Ingest;

// Which saved copies the item-values migration rewrites (ItemValuesPlan): a copy that still holds the transfer flag and
// trades the old row made it with, unbound, takes what the new row makes; a bound, traded or otherwise changed copy and
// a copy of an item whose rule did not change are left; stacks over a lowered slot max and worn items the new job limit
// refuses are left and logged.
public class ItemValuesMigrationTests {
    private const int Armor = 11300795; // a Barbaric piece (bind on equip on KR)
    private const int Outfit = 11400689;
    private const int Earring = 11200001;
    private const int Gem = 40100001;

    private static readonly ItemSocketTable Sockets = new(new Dictionary<int, IReadOnlyDictionary<int, ItemSocketMetadata>> {
        [1002] = new Dictionary<int, ItemSocketMetadata> { [0] = new(2, 2) },
        [9001] = new Dictionary<int, ItemSocketMetadata> { [0] = new(2, 0) },
        [1003] = new Dictionary<int, ItemSocketMetadata> { [0] = new(3, 1) },
    });

    private static ItemValueRow Row(TransferType type, int trades = 0, int tradeMaxRarity = 4, int socketId = 0, int slotMax = 1,
            int itemType = 1, JobCode[]? jobs = null, int glamorForges = 0) {
        var property = new ItemMetadataProperty(false, 0, slotMax, itemType, 0, string.Empty, string.Empty, ItemTag.None, 0, 0, 0, 0, 0, trades,
            0, 0, 0, [], false, socketId, false, [], [], [], 0, 0);
        var limit = new ItemMetadataLimit(Gender.All, 0, type, tradeMaxRarity, true, true, true, true, true, false, false, glamorForges, jobs ?? [], []);
        return new ItemValueRow(property, limit);
    }

    private static string Transfer(TransferFlag flag, int trades, DbBinding? binding = null, int repack = 0, bool noSocketTransfer = false) =>
        JsonSerializer.Serialize(new DbTransfer(flag, trades, repack, binding, noSocketTransfer), PropertyBuilderExtensions.Options);

    private static StoredItem Copy(long uid, int itemId, int rarity, string? transfer, string? socket = null, string? binding = null,
            int amount = 1, ItemGroup group = ItemGroup.Default, long owner = 1) =>
        new(uid, itemId, owner, rarity, group, amount, transfer, socket, binding);

    private static ItemValuesPlan.Result Plan(ItemValueRow old, ItemValueRow now, int itemId, StoredItem[] items, bool sockets = false,
            Dictionary<long, Job>? jobs = null) =>
        ItemValuesPlan.Build(new Dictionary<int, ItemValueRow> { [itemId] = old }, new Dictionary<int, ItemValueRow> { [itemId] = now },
            Sockets, items, jobs ?? new Dictionary<long, Job>(), sockets);

    private static DbTransfer Read(string? json) => JsonSerializer.Deserialize<DbTransfer>(json!, PropertyBuilderExtensions.Options)!;

    // A bind-on-equip row with no trades, the same before and after the re-ingest (NA): the old rule made a rarity-3 copy
    // bind, trade and split (8|4|2) with 0 trades; the new one makes bind and limited trade (8|16) with 1 trade.
    [Test]
    [KmsClientOnly] // the migration carries the change to the Korean transfer rule
    public void BindOnEquip_CopyAsMade_TakesTheNewRule() {
        ItemValueRow row = Row(TransferType.BindOnEquip);
        ItemValuesPlan.Result plan = Plan(row, row, Armor, [Copy(1, Armor, 3, Transfer(TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0, repack: 2))]);
        Assert.That(plan.Changes, Has.Count.EqualTo(1));
        Assert.That(plan.Left, Is.Empty);
        ItemChange change = plan.Changes[0];
        Assert.That((change.NewFlag, change.NewTrades), Is.EqualTo((TransferFlag.Bind | TransferFlag.LimitTrade, 1)));
        DbTransfer written = Read(change.NewTransfer);
        Assert.That((written.Flag, written.RemainTrades, written.RepackageCount, written.Binding), Is.EqualTo((TransferFlag.Bind | TransferFlag.LimitTrade, 1, 2, (DbBinding?) null)));
        Assert.That(change.TransferChanged && !change.SocketChanged, Is.True);
        Assert.That(change.NewSocket, Is.Null);
    }

    // Bind-on-trade: limited trade only (16) with 1 trade.
    [Test]
    [KmsClientOnly] // the migration carries the change to the Korean transfer rule
    public void BindOnTrade_CopyAsMade_TakesTheNewRule() {
        ItemValueRow row = Row(TransferType.BindOnTrade);
        ItemValuesPlan.Result plan = Plan(row, row, Armor, [Copy(1, Armor, 4, Transfer(TransferFlag.Bind, 0))]);
        Assert.That(plan.Changes.Single().NewFlag, Is.EqualTo(TransferFlag.LimitTrade));
        Assert.That(plan.Changes.Single().NewTrades, Is.EqualTo(1));
    }

    // A copy bound to a character (its transfer block's binding, or the item's own) is left.
    [Test]
    [KmsClientOnly] // the migration carries the change to the Korean transfer rule
    public void BoundCopy_IsLeft() {
        ItemValueRow row = Row(TransferType.BindOnEquip);
        string asMade = Transfer(TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0);
        ItemValuesPlan.Result plan = Plan(row, row, Armor, [
            Copy(1, Armor, 3, Transfer(TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0, new DbBinding(7, "Owner"))),
            Copy(2, Armor, 3, asMade, binding: JsonSerializer.Serialize(new DbBinding(7, "Owner"), PropertyBuilderExtensions.Options)),
        ]);
        Assert.That(plan.Changes, Is.Empty);
        Assert.That(plan.Left.Select(left => (left.Reason, left.Item.Uid)), Is.EqualTo(new[] { (ItemValuesPlan.Bound, 1L), (ItemValuesPlan.Bound, 2L) }));
    }

    // The transfer type of the row changed with the re-ingest (tradable with 2 trades -> bind on loot, rarity 4 of
    // trade rarity 4: 16 -> 8|16). A copy that used a trade, or holds another flag, is left; the copy as made changes.
    [Test]
    public void TradedOrChangedCopy_IsLeft() {
        ItemValueRow old = Row(TransferType.Tradable, trades: 2);
        ItemValueRow now = Row(TransferType.BindOnLoot, trades: 2);
        ItemValuesPlan.Result plan = Plan(old, now, Armor, [
            Copy(1, Armor, 4, Transfer(TransferFlag.LimitTrade, 1)),
            Copy(2, Armor, 4, Transfer(TransferFlag.LimitTrade | TransferFlag.Split, 2)),
            Copy(3, Armor, 4, Transfer(TransferFlag.LimitTrade, 2)),
        ]);
        Assert.That(plan.Left.Select(left => (left.Reason, left.Item.Uid)),
            Is.EqualTo(new[] { (ItemValuesPlan.Changed, 1L), (ItemValuesPlan.Changed, 2L) }));
        Assert.That(plan.Changes.Single().Item.Uid, Is.EqualTo(3));
        Assert.That((plan.Changes[0].NewFlag, plan.Changes[0].NewTrades), Is.EqualTo((TransferFlag.Bind | TransferFlag.LimitTrade, 2)));
    }

    // The old rule is judged at the copy's rarity: a rarity-4 bind-on-equip copy with no trades was made 8 (no trade
    // bits at or past the trade rarity), so a copy holding the rarity-3 flag is left.
    [Test]
    [KmsClientOnly] // the migration carries the change to the Korean transfer rule
    public void OldRule_IsJudgedAtTheCopysRarity() {
        ItemValueRow row = Row(TransferType.BindOnEquip);
        ItemValuesPlan.Result plan = Plan(row, row, Armor, [
            Copy(1, Armor, 4, Transfer(TransferFlag.Bind, 0)),
            Copy(2, Armor, 4, Transfer(TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0)),
        ]);
        Assert.That(plan.Changes.Single().Item.Uid, Is.EqualTo(1));
        Assert.That(plan.Left.Single().Item.Uid, Is.EqualTo(2));
    }

    // A copy that already holds what the new row makes (written by a run before, or made since) is not logged; nor
    // are sockets as the new row makes them.
    [Test]
    public void CopyAlreadyNew_IsNotLogged() {
        ItemValueRow old = Row(TransferType.BindOnEquip, socketId: 0);
        ItemValueRow now = Row(TransferType.BindOnEquip, socketId: 1002);
        string opened = JsonSerializer.Serialize(new DbSocket(2, new Maple2.Database.Model.ItemGemstone[2]), PropertyBuilderExtensions.Options);
        ItemValuesPlan.Result plan = Plan(old, now, Outfit, [Copy(1, Outfit, 3, Transfer(TransferFlag.Bind | TransferFlag.LimitTrade, 1), socket: opened)], sockets: true);
        Assert.That(plan.Changes, Is.Empty);
        Assert.That(plan.Left, Is.Empty);
    }

    // A row whose rule makes the same flag and trades before and after: its copies are not looked at.
    [Test]
    public void UnchangedRule_IsNotTouched() {
        ItemValueRow row = Row(TransferType.BindOnLoot, trades: 0);
        ItemValuesPlan.Result plan = Plan(row, row, Armor, [
            Copy(1, Armor, 3, Transfer(TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0)),
            Copy(2, Armor, 3, Transfer(TransferFlag.None, 5)),
        ]);
        Assert.That(plan.Changes, Is.Empty);
        Assert.That(plan.Left, Is.Empty);
        Assert.That(plan.Checked, Is.EqualTo(2));
    }

    // A stack above a lowered slot max (9999 -> 1) is logged; one within it is not logged. Neither is left: the
    // transfer rule did not change, so neither is changed either.
    [Test]
    public void OverCapStack_IsLogged() {
        ItemValueRow old = Row(TransferType.BindOnLoot, slotMax: 9999, itemType: 0);
        ItemValueRow now = Row(TransferType.BindOnLoot, slotMax: 1, itemType: 0);
        ItemValuesPlan.Result plan = Plan(old, now, 20001091, [
            Copy(1, 20001091, 1, Transfer(TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0), amount: 50),
            Copy(2, 20001091, 1, Transfer(TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0), amount: 1),
        ]);
        Assert.That(plan.Changes, Is.Empty);
        Assert.That(plan.Left, Is.Empty);
        Assert.That(plan.Logged.Single().Reason, Is.EqualTo(ItemValuesPlan.OverCap));
        Assert.That(plan.Logged.Single().Item.Uid, Is.EqualTo(1));
    }

    // A logged copy is still changed when its transfer rule changed: it is counted once in the changes and once in
    // the logged-only group, never as left.
    [Test]
    public void OverCapStackOfAChangedRule_IsChangedAndLogged() {
        ItemValueRow old = Row(TransferType.Tradable, trades: 2, slotMax: 9999, itemType: 0);
        ItemValueRow now = Row(TransferType.BindOnLoot, trades: 2, slotMax: 1, itemType: 0);
        ItemValuesPlan.Result plan = Plan(old, now, 20001091, [Copy(1, 20001091, 4, Transfer(TransferFlag.LimitTrade, 2), amount: 50)]);
        Assert.That(plan.Changes.Single().Item.Uid, Is.EqualTo(1));
        Assert.That(plan.Changes.Single().TransferChanged, Is.True);
        Assert.That(plan.Left, Is.Empty);
        Assert.That(plan.Logged.Single().Reason, Is.EqualTo(ItemValuesPlan.OverCap));
    }

    // A Barbaric piece limited to knights by the new row, worn by a berserker, is logged; worn by a knight or kept in a
    // bag it is not logged.
    [Test]
    public void WornByAJobTheNewLimitRefuses_IsLogged() {
        ItemValueRow old = Row(TransferType.BindOnLoot);
        ItemValueRow now = Row(TransferType.BindOnLoot, jobs: [JobCode.Knight]);
        string transfer = Transfer(TransferFlag.Bind, 0, new DbBinding(7, "Owner"));
        ItemValuesPlan.Result plan = Plan(old, now, Armor, [
            Copy(1, Armor, 3, transfer, group: ItemGroup.Gear, owner: 7),
            Copy(2, Armor, 3, transfer, group: ItemGroup.Gear, owner: 8),
            Copy(3, Armor, 3, transfer, group: ItemGroup.Default, owner: 7),
        ], jobs: new Dictionary<long, Job> { [7] = Job.Berserker, [8] = Job.KnightII });
        Assert.That(plan.Changes, Is.Empty);
        Assert.That(plan.Left, Is.Empty);
        Assert.That(plan.Logged.Single().Reason, Is.EqualTo(ItemValuesPlan.JobLimit));
        Assert.That(plan.Logged.Single().Item.Uid, Is.EqualTo(1));
    }

    // With --sockets: an outfit whose socket id changed (0 -> 1002, 2 of 2 open) and whose copy has no socket gets the
    // new row's sockets, and the socket transfer the new row gives (1002: none); a copy with sockets is left. Without
    // the switch the sockets are not looked at.
    [Test]
    public void SocketIdChanged_UntouchedCopyGetsTheNewSockets() {
        ItemValueRow old = Row(TransferType.BindOnLoot, socketId: 0);
        ItemValueRow now = Row(TransferType.BindOnLoot, socketId: 1002);
        string transfer = Transfer(TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0);
        string opened = JsonSerializer.Serialize(new DbSocket(2, new Maple2.Database.Model.ItemGemstone[1]), PropertyBuilderExtensions.Options);
        StoredItem[] items = [Copy(1, Outfit, 3, transfer), Copy(2, Outfit, 3, transfer, socket: opened)];

        Assert.That(Plan(old, now, Outfit, items).Changes, Is.Empty);

        ItemValuesPlan.Result plan = Plan(old, now, Outfit, items, sockets: true);
        ItemChange change = plan.Changes.Single();
        Assert.That(change.Item.Uid, Is.EqualTo(1));
        // The no-socket-transfer bit changes with the sockets; the flag and trades do not, so it is no transfer change.
        Assert.That((change.SocketChanged, change.SocketTransferChanged, change.TransferChanged), Is.EqualTo((true, true, false)));
        DbSocket socket = JsonSerializer.Deserialize<DbSocket>(change.NewSocket!, PropertyBuilderExtensions.Options)!;
        Assert.That((socket.MaxSlots, socket.Sockets.Length, socket.Sockets.All(gem => gem == null)), Is.EqualTo(((byte) 2, 2, true)));
        DbTransfer written = Read(change.NewTransfer);
        Assert.That((written.Flag, written.RemainTrades, written.NoSocketTransfer), Is.EqualTo((TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0, true)));
        Assert.That(plan.Left.Single().Reason, Is.EqualTo(ItemValuesPlan.SocketUsed));
    }

    // An earring without a socket id got a random open count; such a copy is left and logged.
    [Test]
    public void RandomSockets_AreLeftAndLogged() {
        ItemValueRow old = Row(TransferType.BindOnLoot, socketId: 0);
        ItemValueRow now = Row(TransferType.BindOnLoot, socketId: 9001);
        ItemValuesPlan.Result plan = Plan(old, now, Earring, [Copy(1, Earring, 4, Transfer(TransferFlag.Bind, 0))], sockets: true);
        Assert.That(plan.Changes, Is.Empty);
        Assert.That(plan.Left.Single().Reason, Is.EqualTo(ItemValuesPlan.SocketRandom));
    }

    // A gem of a changed rule set in a socket keeps its own transfer block; it is logged.
    [Test]
    [KmsClientOnly] // the migration carries the change to the Korean transfer rule
    public void SocketedGemOfAChangedRule_IsLogged() {
        ItemValueRow armor = Row(TransferType.BindOnLoot);
        ItemValueRow gem = Row(TransferType.BindOnEquip, itemType: 0);
        var old = new Dictionary<int, ItemValueRow> { [Armor] = armor, [Gem] = gem };
        string socket = $"{{\"MaxSlots\":3,\"Sockets\":[{{\"ItemId\":{Gem}}},null]}}";
        ItemValuesPlan.Result plan = ItemValuesPlan.Build(old, old, Sockets, [Copy(1, Armor, 3, Transfer(TransferFlag.Bind, 0), socket: socket)],
            new Dictionary<long, Job>(), false);
        Assert.That(plan.Changes, Is.Empty);
        Assert.That(plan.Left, Is.Empty);
        Assert.That(plan.Logged.Single().Reason, Is.EqualTo(ItemValuesPlan.SocketedGem));
    }

    // The old rule is the one Item.TransferFlagOf had: every type but 3 and 5 is made as the new rule makes it, a
    // tradable row at or past its trade rarity apart (4 now; 0 or 16 then) and an untradeable row with trades (0 now;
    // 16 then).
    [Test]
    [KmsClientOnly] // the migration carries the change to the Korean transfer rule
    public void OldRule_DiffersOnlyForBindOnEquipAndBindOnTrade(
            [Values] TransferType type, [Values(0, 1)] int trades, [Values(1, 4, 6)] int rarity) {
        ItemValueRow row = Row(type, trades);
        bool differs = ItemValuesPlan.OldTransferOf(row, rarity) != ItemValuesPlan.NewTransferOf(Armor, row, rarity);
        if (type == TransferType.Tradable) {
            Assert.That(differs, Is.EqualTo(rarity >= row.Limit.TradeMaxRarity));
        } else if (type == TransferType.Untradeable) {
            Assert.That(differs, Is.EqualTo(trades > 0));
        } else if (type is not (TransferType.BindOnEquip or TransferType.BindOnTrade)) {
            Assert.That(differs, Is.False);
        }
    }

    // A tradable row (type 0) at its trade rarity: the old server made it 0 (no trades in the data) or 16 (trades), and
    // used it down to 16 with 0 left; the client's rule by type is 4 at any count, so the copies as made and the
    // used-up ones take 6 (trade and split) and keep their count.
    [TestCase(TransferFlag.LimitTrade, 1, 1)]
    [TestCase(TransferFlag.LimitTrade, 0, 1)]
    [TestCase(TransferFlag.LimitTrade, 3, 3)]
    [KmsClientOnly] // the migration carries the change to the Korean transfer rule
    public void Tradable_LimitedCopyAnyCount_BecomesTradeable(TransferFlag stored, int count, int dataTrades) {
        ItemValueRow row = Row(TransferType.Tradable, trades: dataTrades);
        ItemValuesPlan.Result plan = Plan(row, row, Armor, [Copy(1, Armor, 4, Transfer(stored, count))]);
        ItemChange change = plan.Changes.Single();
        DbTransfer written = Read(change.NewTransfer);
        Assert.That((written.Flag, written.RemainTrades), Is.EqualTo((TransferFlag.Trade | TransferFlag.Split, count)));
        Assert.That(plan.Left, Is.Empty);
    }

    [Test]
    [KmsClientOnly] // the migration carries the change to the Korean transfer rule
    public void Tradable_NoTradesCopyAsMade_BecomesTradeable() {
        ItemValueRow row = Row(TransferType.Tradable);
        ItemValuesPlan.Result plan = Plan(row, row, Armor, [Copy(1, Armor, 4, Transfer(TransferFlag.None, 0))]);
        Assert.That((plan.Changes.Single().NewFlag, plan.Changes.Single().NewTrades), Is.EqualTo((TransferFlag.Trade | TransferFlag.Split, 0)));
    }

    // A deduction scroll of the old server left a copy with 0 trades and no trade bit (0, or 2 when it cleared the
    // trade bit of 6) and its sockets unlocked (sockets 3, 1 open as made), and a used-up copy holds 16 with 0: all
    // take 6 and keep the 0, as a copy scrolled now is tradeable; the socket does not matter.
    [TestCase(TransferFlag.None, 0)]
    [TestCase(TransferFlag.LimitTrade, 0)]
    [TestCase(TransferFlag.Split, 0)]
    [KmsClientOnly] // the migration carries the change to the Korean transfer rule
    public void Tradable_SocketUnlockedCopyWithNoTrades_BecomesTradeable(TransferFlag stored, int dataTrades) {
        ItemValueRow row = Row(TransferType.Tradable, trades: dataTrades, socketId: 1003);
        string unlocked = JsonSerializer.Serialize(new DbSocket(3, new Maple2.Database.Model.ItemGemstone[2]), PropertyBuilderExtensions.Options);
        string asMade = JsonSerializer.Serialize(new DbSocket(3, new Maple2.Database.Model.ItemGemstone[1]), PropertyBuilderExtensions.Options);
        ItemValuesPlan.Result plan = Plan(row, row, Armor, [
            Copy(1, Armor, 4, Transfer(stored, 0), socket: unlocked),
            Copy(2, Armor, 4, Transfer(stored, 0), socket: asMade),
        ]);
        Assert.That(plan.Left, Is.Empty);
        Assert.That(plan.Changes.Select(change => change.Item.Uid), Is.EqualTo(new long[] { 1, 2 }));
        foreach (ItemChange change in plan.Changes) {
            DbTransfer written = Read(change.NewTransfer);
            Assert.That((written.Flag, written.RemainTrades), Is.EqualTo((TransferFlag.Trade | TransferFlag.Split, 0)));
        }
    }

    // An untradeable row (type 1) with trades in its data was made 16 and sent that; the client's rule is 0 at any
    // count (50600248 at rarity 4 is rule 0, count 0), so a copy as made, or stored 16 at any count, takes 0 and 0.
    [TestCase(1, 1)]
    [TestCase(0, 1)]
    [TestCase(2, 2)]
    [KmsClientOnly] // the migration carries the change to the Korean transfer rule
    public void Untradeable_LimitedCopy_BecomesUntradeable(int stored, int dataTrades) {
        ItemValueRow row = Row(TransferType.Untradeable, trades: dataTrades);
        ItemValuesPlan.Result plan = Plan(row, row, Armor, [Copy(1, Armor, 4, Transfer(TransferFlag.LimitTrade, stored))]);
        ItemChange change = plan.Changes.Single();
        DbTransfer written = Read(change.NewTransfer);
        Assert.That((written.Flag, written.RemainTrades), Is.EqualTo((TransferFlag.None, 0)));
    }

    // The glamour forge count (extractions left) of the items the played client's extraction table lists and the
    // pack's did not: 0 before the re-ingest, 1 after. A copy made before holds 0 and could not be extracted from (the
    // server refused it), so it takes the new count; a copy holding more, an item whose count went, stayed or was
    // never there, and an item the snapshot did not have are left.
    [Test]
    public void GlamorForges_GainedCount_CopiesHoldingNoneTakeIt() {
        const int gained = 11200072, lost = 11200056, kept = 11200001, never = 11200002, added = 11200003;
        ItemValueRow plain = Row(TransferType.Untradeable);
        var old = new Dictionary<int, ItemValueRow> {
            [gained] = plain, [lost] = Row(TransferType.Untradeable, glamorForges: 1), [kept] = Row(TransferType.Untradeable, glamorForges: 1),
            [never] = plain,
        };
        var now = new Dictionary<int, ItemValueRow> {
            [gained] = Row(TransferType.Untradeable, glamorForges: 1), [lost] = plain, [kept] = Row(TransferType.Untradeable, glamorForges: 1),
            [never] = plain, [added] = Row(TransferType.Untradeable, glamorForges: 1),
        };
        string transfer = Transfer(TransferFlag.None, 0);
        StoredItem Glamor(long uid, int itemId, int? glamorForges, ShopEntry? shop = null) =>
            new(uid, itemId, 1, 1, ItemGroup.Default, 1, transfer, null, null, shop, glamorForges);
        StoredItem[] items = [
            Glamor(1, gained, 0),
            Glamor(2, gained, 2),
            Glamor(3, gained, null, new ShopEntry(1, 1)),
            Glamor(4, gained, -1, new ShopEntry(1, 2)),
            Glamor(5, lost, 1),
            Glamor(6, kept, 0),
            Glamor(7, never, 0),
            Glamor(8, added, 0),
        ];
        Assert.That(ItemValuesPlan.GainedGlamorForges(old, now), Is.EqualTo(new Dictionary<int, int> { [gained] = 1 }));
        List<GlamorChange> changes = ItemValuesPlan.GlamorChanges(old, now, items);
        Assert.That(changes.Select(change => (change.Item.Uid, change.NewCount)), Is.EqualTo(new[] { (1L, 1), (3L, 1) }));
        // The transfer and socket rule is not touched by it.
        Assert.That(ItemValuesPlan.Build(old, now, Sockets, items, new Dictionary<long, Job>(), true).Changes, Is.Empty);
    }
}
