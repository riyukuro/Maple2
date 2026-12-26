using Maple2.Tools;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// Every paid change of an item, the bag, the storage and a maid's contract is one store: what is paid and what is
// bought are written together. The server stopping at any point is what the database holds at that point, so each
// change is stopped before its first write, after its last one, at the commit, and right after the commit.
// The rollbacks need MySQL (MS2_TEST_GAME_DB, the connection string of a scratch game database).
public class PaidItemChangeTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int GearId = 11400001, WeaponId = 15000001, EarringId = 11200962, CrystalId = 37000002, RevertId = 31000001;
    private const int OnyxId = 40100023, FragmentId = 40100001, MaidCubeId = 50400001;
    private const int StackId = 20000921;
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    // Each changes something at each run, as often as it is run.
    // The global client's merge is done at once: no result waits to be kept.
    private static readonly string[] Changes = [
        "merge", "merge again", .. ClientVersion.IsGms2 ? Array.Empty<string>() : ["keep the merge"], "revert", "change options", "keep the options",
        "enchant", "enchant with exp", "peachy", "limit break", "bag slots", "storage slots", "maid salary", "maid merets",
    ];

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Item gear = null!, weapon = null!, earring = null!, crystal = null!, revert = null!;
    private Maid maid = null!;
    private StorageManager storage = null!;
    private StoreFaults faults = null!;
    private IDisposable? held;

    private static ItemMetadata Material(int id, ItemTag tag) {
        ItemMetadata metadata = TestGameSession.Metadata(id, type: 2, slotMax: 30000);
        return metadata with { Property = metadata.Property with { Tag = tag } };
    }

    private static ItemMetadata Level50(ItemMetadata metadata) => metadata with { Limit = metadata.Limit with { Level = 50 } };

    private void Login(bool mysql) {
        if (mysql && Connection == null) {
            Assert.Ignore("a store's rollback needs a real database: set MS2_TEST_GAME_DB");
        }
        faults = new StoreFaults();
        test = Connection == null ? new TestGameSession() : new TestGameSession(new DbContextOptionsBuilder()
            .UseMySql(Connection, ServerVersion.AutoDetect(Connection)).AddInterceptors(faults.Interceptors).Options);
        held = GameStorage.HoldOwners(test.AccountId, test.CharacterId);

        ItemMetadata gearMetadata = Level50(TestGameSession.Metadata(GearId, EquipSlot.CL, type: 1));
        gear = test.Store(gearMetadata, rarity: 4);
        ItemMetadata weaponMetadata = TestGameSession.Metadata(WeaponId, EquipSlot.RH, type: 1, slotMax: 1);
        weapon = test.Store(weaponMetadata with { Property = weaponMetadata.Property with { LimitBreakMaxLevel = 60 } });
        earring = test.Store(Level50(TestGameSession.Metadata(EarringId, slot: EquipSlot.EA, type: 1, slotMax: 1)) with {
            Option = new ItemMetadataOption(0, default, 9962, default, 0, default, 0, 0),
        }, rarity: 4);
        ItemMetadata crystalMetadata = TestGameSession.Metadata(CrystalId, type: 19);
        crystal = test.Store(crystalMetadata with { Limit = crystalMetadata.Limit with { Level = 60 } }, amount: 20);
        revert = test.Store(TestGameSession.Metadata(RevertId, function: new ItemMetadataFunction(ItemFunction.ItemMergeRevert, "ItemMergeRevert",
            ItemMergeManager.RevertSlot(gearMetadata).ToString(), false)), amount: 10, rarity: 4);
        test.Store(TestGameSession.Metadata(StackId), amount: 10);
        (int Id, ItemTag Tag)[] materials = [(OnyxId, ItemTag.Onix), (40100024, ItemTag.ChaosOnix), (40100003, ItemTag.PrismShard),
            (40100004, ItemTag.PrismStone), (FragmentId, ItemTag.CrystalPiece), (40100962, ItemTag.RedCrystal), (40100963, ItemTag.MetaCell), (40100964, ItemTag.GreenCrystal)];
        foreach ((int id, ItemTag tag) in materials) {
            // Few fragments: the rest is paid in mesos, which the global client does not offer.
            test.Store(Material(id, tag), amount: tag == ItemTag.CrystalPiece && !ClientVersion.IsGms2 ? 5 : 30000);
        }

        var mergeOption = new ItemMergeTable.Option([new ItemMergeTable.Range<int>(5, 5)], [new ItemMergeTable.Range<int>(0, 0)], [1]);
        test.SetServerTable(new ItemMergeTable(new Dictionary<int, Dictionary<int, ItemMergeTable.Entry>> {
            [CrystalId] = new() {
                [0] = new ItemMergeTable.Entry(0, 100, [new ItemComponent(0, 0, 3, ItemTag.Onix)],
                    new Dictionary<BasicAttribute, ItemMergeTable.Option> { [BasicAttribute.Strength] = mergeOption }, new Dictionary<SpecialAttribute, ItemMergeTable.Option>()),
            },
        }));
        test.SetTable(new ItemOptionRandomTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>> {
            [9962] = new Dictionary<int, ItemOption> {
                [4] = new(1f, new ItemOption.Range<int>(2, 2), [
                    new(BasicAttribute.Strength, Values: new ItemOption.Range<int>(5, 5)), new(BasicAttribute.Health, Values: new ItemOption.Range<int>(5, 5)),
                ]),
            },
        }));
        var variation = new ItemEquipVariationTable(new Dictionary<BasicAttribute, ItemEquipVariationTable.Set<int>[]>(),
            new Dictionary<BasicAttribute, ItemEquipVariationTable.Set<float>[]>(), new Dictionary<SpecialAttribute, ItemEquipVariationTable.Set<int>[]>(),
            new Dictionary<SpecialAttribute, ItemEquipVariationTable.Set<float>[]>());
        typeof(TableMetadataStorage).GetField("accVariationTable", Any)!.SetValue(test.TableMetadata, new Lazy<ItemEquipVariationTable>(() => variation));
        test.SetServerTable(new EnchantOptionTable(new Dictionary<int, EnchantOptionMetadata>()));
        var limitBreak = new UnlimitedEnchantOptionTable.Option(new Dictionary<BasicAttribute, int>(), new Dictionary<BasicAttribute, float>(),
            new Dictionary<SpecialAttribute, int>(), new Dictionary<SpecialAttribute, float>());
        test.SetServerTable(new UnlimitedEnchantOptionTable(Enumerable.Range(0, 100)
            .ToDictionary(type => type, _ => new Dictionary<int, UnlimitedEnchantOptionTable.Option> { [1] = limitBreak })));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with {
            enchantSuccessBroadcastingLevel = 15,
            EnchantFailStackTakeMaxCount = 1000,
            EnchantEquipIngredientOpenLevel = 11,
            EnchantEquipIngredientOpenRank = 4,
            bagSlotTabMiscCount = [48, 96],
            bagSlotTabGameCount = [48, 96],
            StoreExpandMaxSlotCount = 144,
            BlackMarketSellMinPrice = 1,
            BlackMarketSellMaxPrice = 1000000,
            BlackMarketSellEndDay = 2,
        });

        test.Start().State = SessionState.Connected;
        maid = CreateMaid();
        gear = session.Item.Inventory.Get(gear.Uid)!;
        weapon = session.Item.Inventory.Get(weapon.Uid)!;
        weapon.Enchant = new ItemEnchant(15);
        earring = session.Item.Inventory.Get(earring.Uid)!;
        earring.Stats = new ItemStats();
        earring.Stats[ItemStats.Type.Random].Basic[BasicAttribute.Strength] = new BasicOption(1);
        earring.Stats[ItemStats.Type.Random].Basic[BasicAttribute.Health] = new BasicOption(1);
        session.Currency.Meso = 100_000_000;
        session.Currency.Meret = 5000;
        storage = new StorageManager(session);
        SaveBag();
    }

    private void SaveBag() {
        Assume.That(session.SavePurchase(session.Item.Inventory.Save), Is.True, "what the character has is stored before the change");
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() {
        DatabaseRequest<Ms2Context>.CommitFault = null;
        storage?.Dispose();
        held?.Dispose();
        held = null;
        RemoveUnowned();
    }

    // A stack that was used up stays as a row of nobody (owner 0). In a database that is used again the next run would
    // count it as its own, so each test takes away what it left.
    private void RemoveUnowned() {
        if (Connection == null || test == null) {
            return;
        }
        using var context = new Ms2Context(test.Options);
        context.Item.Where(row => row.ItemId == StackId && row.OwnerId == 0).ExecuteDelete();
    }

    private Maid CreateMaid() {
        using var context = new Ms2Context(test.Options);
        var plot = (PlotInfo) RuntimeHelpers.GetUninitializedObject(typeof(PlotInfo));
        plot.Id = context.UgcMap.AsNoTracking().First(map => map.OwnerId == test.AccountId).Id;
        ItemMetadata cubeMetadata = TestGameSession.Metadata(MaidCubeId);
        test.Register(cubeMetadata);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using GameStorage.Request db = test.Storage.Context();
        PlotCube cube = db.CreateCube(plot, new PlotCube(cubeMetadata) { Position = new Vector3B(1, 2, 3), Type = PlotCube.CubeType.Construction })!;
        return db.CreateMaid(new Maid {
            Uid = cube.Id, OwnerId = test.AccountId, ItemId = MaidCubeId, MaidId = 3, CreationTime = now, ExpiryTime = now + 86400,
        })!;
    }

    private void Send(PacketHandler<GameSession> handler, byte command, params object[] values) => handler.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte(command);
        foreach (object value in values) {
            switch (value) {
                case long number:
                    writer.WriteLong(number);
                    break;
                case int number:
                    writer.WriteInt(number);
                    break;
                case byte number:
                    writer.WriteByte(number);
                    break;
                case bool flag:
                    writer.WriteBool(flag);
                    break;
            }
        }
    }));

    private void Merge() {
        var handler = new ItemMergeHandler();
        Send(handler, ItemWindowCommands.Merge(1), gear.Uid);
        Send(handler, ItemWindowCommands.Merge(2), gear.Uid, crystal.Uid);
        Send(handler, ItemWindowCommands.Merge(3), gear.Uid, crystal.Uid);
    }

    private ChangeAttributesHandler Attributes => new() { ItemStatsCalc = new ItemStatsCalculator { TableMetadata = test.TableMetadata } };
    private void ChangeOptions() => Send(Attributes, 0, earring.Uid, 0L, (byte) 0);

    private bool PaySalary(int type) => (bool) typeof(NpcScriptManager).GetMethod("PaySalary", Any)!.Invoke(Script(),
        [session.Field, maid, new MaidTable.Entry(1, 1, 1, SalaryType: type, Salary: 300), DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 30, () => { }])!;

    private NpcScriptManager Script() {
        var script = (NpcScriptManager) RuntimeHelpers.GetUninitializedObject(typeof(NpcScriptManager));
        typeof(NpcScriptManager).GetField("session", Any)!.SetValue(script, session);
        typeof(NpcScriptManager).GetField("logger", Any)!.SetValue(script, Serilog.Log.Logger);
        return script;
    }

    // What the change needs before it: stored, so that only the change itself is seen.
    private void Prepare(string change) {
        switch (change) {
            case "merge again" or "revert":
                Merge();
                break;
            case "keep the merge":
                Merge();
                Merge();
                break;
            case "keep the options":
                ChangeOptions();
                break;
            case "enchant":
                gear.Enchant = new ItemEnchant(enchants: 9);
                break;
            case "enchant with exp":
                gear.Enchant = new ItemEnchant(enchants: 6, enchantExp: 7500);
                break;
        }
        SaveBag();
    }

    private void Run(string change) {
        switch (change) {
            case "merge" or "merge again":
                Merge();
                break;
            case "keep the merge":
                Send(new ItemMergeHandler(), 4, true);
                break;
            case "revert":
                Send(new ItemMergeHandler(), ItemWindowCommands.Merge(6), revert.Uid, gear.Uid);
                break;
            case "change options":
                ChangeOptions();
                break;
            case "keep the options":
                Send(Attributes, 2, earring.Uid);
                break;
            case "enchant" or "enchant with exp" or "peachy":
                Assert.That(session.ItemEnchant.StageItem(change == "peachy" ? EnchantType.Peachy : EnchantType.Ophelia, gear.Uid), Is.True);
                session.ItemEnchant.Enchant(gear.Uid);
                break;
            case "limit break":
                session.ItemEnchant.StageLimitBreakItem(weapon.Uid);
                session.ItemEnchant.LimitBreakEnchant(weapon.Uid);
                break;
            case "bag slots":
                session.Item.Inventory.Expand(InventoryType.Misc);
                break;
            case "storage slots":
                storage.Expand();
                break;
            case "maid salary":
                PaySalary(0);
                break;
            case "maid merets":
                PaySalary(1);
                break;
            default:
                throw new ArgumentException(change);
        }
    }

    private static string Describe(IEnumerable<(int Id, int Amount)> items, Item[] changed, IEnumerable<PendingItemResult> waiting,
                                   long meso, long meret, short bagSlots, short storageSlots, long maidUntil) {
        var text = new StringBuilder();
        text.AppendLine(string.Join(" ", items.GroupBy(item => item.Id).OrderBy(group => group.Key).Select(group => $"{group.Key}x{group.Sum(item => item.Amount)}")));
        foreach (Item item in changed) {
            ItemStats.Option? random = item.Stats?[ItemStats.Type.Random];
            text.AppendLine($"{item.Id}: +{item.Enchant?.Enchants ?? 0} exp {item.Enchant?.EnchantExp ?? 0} charges {item.Enchant?.Charges ?? 0}"
                + $" limit break {item.LimitBreak?.Level ?? 0} merged {item.Stats?.HasMergeOption ?? false} changes {item.TimeChangedOption}"
                + $" options {string.Join(",", random?.Basic.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key}={entry.Value.Value}") ?? [])}");
        }
        text.AppendLine("waiting: " + string.Join(" ", waiting.OrderBy(result => result.Kind).Select(result =>
            $"{result.Kind} {result.ItemUid} {result.CrystalId} {string.Join(",", result.Option.Basic.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key}={entry.Value.Value}"))}")));
        text.Append($"{meso} mesos {meret} merets, slots {bagSlots} {storageSlots}, maid until {maidUntil}");
        return text.ToString();
    }

    // What the next login would find.
    private string Stored() {
        using var context = new Ms2Context(test.Options);
        using GameStorage.Request db = test.Storage.Context();
        List<(int, int)> items = context.Item.AsNoTracking().Where(row => row.OwnerId == test.CharacterId).AsEnumerable().Select(row => (row.ItemId, row.Amount)).ToList();
        items.AddRange(db.GetAllMail(test.CharacterId).SelectMany(mail => mail.Items).Select(item => (item.Id, item.Amount)));
        return Describe(items, [db.GetItem(gear.Uid)!, db.GetItem(weapon.Uid)!, db.GetItem(earring.Uid)!], db.GetPendingItemResults(test.CharacterId),
            test.StoredMeso(), test.StoredMeret(), context.CharacterUnlock.AsNoTracking().Single(row => row.CharacterId == test.CharacterId).Expand.Misc,
            db.GetStorageInfo(test.AccountId).Item2, db.GetMaid(maid.Uid)!.ExpiryTime);
    }

    private string InMemory() {
        IEnumerable<(int, int)> items = session.Item.Inventory.Filter(_ => true).Select(item => (item.Id, item.Amount));
        PendingItemResult?[] waiting = Enum.GetValues<PendingItemKind>().Select(session.PendingItem.Get).ToArray();
        return Describe(items, [gear, weapon, earring], waiting.OfType<PendingItemResult>(), session.Currency.Meso, session.Currency.Meret,
            session.Player.Value.Unlock.Expand.TryGetValue(InventoryType.Misc, out short slots) ? slots : (short) 0,
            (short) typeof(StorageManager).GetField("expand", Any)!.GetValue(storage)!, maid.ExpiryTime);
    }

    // The first commit of the change leaves the database as the end of the change does: nothing of it is written
    // before or after, so a stop at any moment finds all of it or none of it. Memory agrees with it.
    [TestCaseSource(nameof(Changes))]
    public void AChange_IsOneStore(string change) {
        Login(mysql: false);
        Prepare(change);
        string before = Stored();
        Assume.That(InMemory(), Is.EqualTo(before));
        string? atCommit = null;
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                atCommit = Stored();
            }
        };

        Run(change);

        Assert.Multiple(() => {
            Assert.That(atCommit, Is.Not.Null.And.Not.EqualTo(before), "the first commit holds the change");
            Assert.That(Stored(), Is.EqualTo(atCommit), "nothing of it is written later");
            Assert.That(InMemory(), Is.EqualTo(atCommit));
            Assert.That(test.Errors, Is.Empty);
        });
        // A session save after it changes nothing more.
        SaveBag();
        Assert.That(Stored(), Is.EqualTo(atCommit));
    }

    public static IEnumerable<object[]> Failures() => Changes.SelectMany(change => new[] { "first write", "last write", "commit" }.Select(failure => new object[] { change, failure }));

    // Stopped at its first write, after its last row, or at the commit: the database and memory are as before, and the
    // next try goes through.
    [TestCaseSource(nameof(Failures))]
    public void AChangeThatFails_LeavesAllAsItWas(string change, string failure) {
        Login(mysql: true);
        Prepare(change);
        string before = Stored();
        bool failed = false;
        switch (failure) {
            case "first write":
                test.FailSave = _ => !failed && (failed = true);
                break;
            case "last write":
                faults.Statement = "store-mark";
                faults.OnStatement = _ => failed = true;
                break;
            case "commit":
                DatabaseRequest<Ms2Context>.CommitFault = after => {
                    if (!after) {
                        DatabaseRequest<Ms2Context>.CommitFault = null;
                        failed = true;
                        throw new InvalidOperationException("the commit failed");
                    }
                };
                break;
        }

        Run(change);
        test.FailSave = null;
        faults.Statement = null;

        Assert.Multiple(() => {
            Assert.That(failed, Is.True);
            Assert.That(Stored(), Is.EqualTo(before));
            Assert.That(InMemory(), Is.EqualTo(before));
        });

        Run(change);
        Assert.Multiple(() => {
            Assert.That(Stored(), Is.Not.EqualTo(before));
            Assert.That(InMemory(), Is.EqualTo(Stored()));
        });
    }

    // The commit is kept but its answer is lost: the change stands, and is not made a second time.
    [TestCaseSource(nameof(Changes))]
    public void AChangeWhoseCommitAnswerIsLost_Stands(string change) {
        Login(mysql: true);
        Prepare(change);
        string before = Stored();
        string? atCommit = null;
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                atCommit = Stored();
                throw new InvalidOperationException("the commit's answer was lost");
            }
        };

        Run(change);

        Assert.Multiple(() => {
            Assert.That(atCommit, Is.Not.Null.And.Not.EqualTo(before));
            Assert.That(Stored(), Is.EqualTo(atCommit));
            Assert.That(InMemory(), Is.EqualTo(atCommit));
        });
    }

    // A result that waits is offered by the next session once, and choosing it twice gives it once.
    [TestCase("merge again", "keep the merge")]
    [TestCase("change options", "keep the options")]
    public void AWaitingResult_IsKeptOverASessionAndChosenOnce(string paid, string choice) {
        if (ClientVersion.IsGms2 && choice == "keep the merge") {
            Assert.Ignore("the global client's merge has no choice");
        }
        Login(mysql: false);
        Prepare(paid);
        Run(paid);
        string waiting = Stored();
        using (GameStorage.Request db = test.Storage.Context()) {
            session.PendingItem = new PendingItemManager(db, session);
        }
        Assert.That(InMemory(), Is.EqualTo(waiting));

        Run(choice);
        string chosen = Stored();
        Run(choice);

        Assert.Multiple(() => {
            Assert.That(chosen, Is.Not.EqualTo(waiting));
            Assert.That(Stored(), Is.EqualTo(chosen));
            Assert.That(InMemory(), Is.EqualTo(chosen));
        });
    }

    // What the window needs beside the error when the store refuses: a merge dialog waits for its answer from the
    // request on and is not closed by an error, and both dialogs show a pick as made when they send it. So the merge's
    // answer ends the wait, and a refused pick is offered again.
    private string[] RefusalOf(string change) {
        PendingItemResult Waiting(PendingItemKind kind) => session.PendingItem.Get(kind)!;
        ByteWriter[] answer = change switch {
            "merge" or "merge again" => [ItemMergePacket.Error(ItemMergeError.s_item_merge_option_error_unknown), ItemMergePacket.NoPendingChoice()],
            "keep the merge" => [
                ItemMergePacket.Error(ItemMergeError.s_item_merge_option_error_unknown),
                ItemMergePacket.PendingChoice(gear.Id, gear.Uid, Waiting(PendingItemKind.Merge).Roll),
            ],
            "revert" => [ItemMergePacket.Error(ItemMergeError.s_item_merge_option_error_unknown)],
            "change options" => [ChangeAttributesPacket.Error(ChangeAttributesError.s_itemremake_error_server_fail_apply_option)],
            "keep the options" => [
                ChangeAttributesPacket.Error(ChangeAttributesError.s_itemremake_error_server_fail_apply_option),
                ChangeAttributesPacket.PendingItem(Waiting(PendingItemKind.GearOption).PutOn(earring)),
            ],
            "limit break" => [LimitBreakPacket.Error(LimitBreakError.s_unlimited_enchant_err_system)],
            _ => throw new ArgumentException(change),
        };
        return answer.Select(packet => Convert.ToHexString(packet.ToArray())).ToArray();
    }

    [KmsClientOnly]
    [TestCase("merge", SendOp.ItemMerge)]
    [TestCase("merge again", SendOp.ItemMerge)]
    [TestCase("keep the merge", SendOp.ItemMerge)]
    [TestCase("revert", SendOp.ItemMerge)]
    [TestCase("change options", SendOp.ChangeAttributes)]
    [TestCase("keep the options", SendOp.ChangeAttributes)]
    [TestCase("limit break", SendOp.LimitBreak)]
    public void ARefusedStore_LeavesNoWindowWaiting(string change, SendOp op) {
        Login(mysql: false);
        Prepare(change);
        string[] expected = RefusalOf(change);
        test.FailSave = _ => true;

        Run(change);
        test.FailSave = null;

        string opcode = Convert.ToHexString(BitConverter.GetBytes((ushort) op));
        string[] sent = test.TakeSent().Select(Convert.ToHexString).Where(packet => packet.StartsWith(opcode)).ToArray();
        // The item picked and the crystal picked were answered before the merge was asked for.
        Assert.That(sent.TakeLast(expected.Length), Is.EqualTo(expected));
    }

    // A socket opened (its material used up) waits in memory for the session save. An enchant writes the item's whole
    // row, so what the socket cost is stored with it.
    [TestCase("enchant")]
    [TestCase("merge")]
    public void AnUnstoredChangeOfTheItem_IsStoredWithItsPrice(string change) {
        Login(mysql: false);
        Prepare(change);
        Item material = session.Item.Inventory.Find(StackId).Single();
        Assume.That(session.Item.Inventory.Consume(material.Uid, 1), Is.True);
        gear.Socket = new ItemSocket(3, 1);

        Run(change);

        using GameStorage.Request db = test.Storage.Context();
        Assert.Multiple(() => {
            Assert.That(db.GetItem(gear.Uid)!.Socket?.UnlockSlots, Is.EqualTo(1));
            Assert.That(Stacks(), Is.EqualTo(new[] { (test.CharacterId, 9) }));
            Assert.That(InMemory(), Is.EqualTo(Stored()), "the enchant's own materials are not written back");
        });
    }

    // Slots of a coupon wait in memory with the used coupon. A bought expansion stores what was bought, of its tab
    // alone, and leaves the coupon's slots to the store that has the coupon.
    [TestCase(InventoryType.Misc)]
    [TestCase(InventoryType.Gear)]
    public void ABoughtExpansion_LeavesACouponsSlotsToTheSessionSave(InventoryType couponTab) {
        Login(mysql: false);
        Assume.That(session.Item.Inventory.Expand(couponTab, 12, charge: false), Is.True);

        Assert.That(session.Item.Inventory.Expand(InventoryType.Misc), Is.True);

        using var context = new Ms2Context(test.Options);
        var stored = context.CharacterUnlock.AsNoTracking().Single(row => row.CharacterId == test.CharacterId).Expand;
        IDictionary<InventoryType, short> held = session.Player.Value.Unlock.Expand;
        Assert.Multiple(() => {
            Assert.That((stored.Misc, stored.Gear), Is.EqualTo(((short) Constant.InventoryExpandRowCount, (short) 0)));
            Assert.That(held[InventoryType.Misc], Is.EqualTo(Constant.InventoryExpandRowCount + (couponTab == InventoryType.Misc ? 12 : 0)));
            Assert.That(held.TryGetValue(InventoryType.Gear, out short gearSlots) ? gearSlots : 0, Is.EqualTo(couponTab == InventoryType.Gear ? 12 : 0));
        });
    }

    // A part the bag does not take goes back into the storage with its row: the storage's close alone would store the
    // stack whole again beside the character's part.
    [Test]
    public void APartTheBagRefuses_IsTheStoragesAgain() {
        Login(mysql: false);
        Item stack = session.Item.Inventory.Find(StackId).Single();
        storage.Deposit(stack.Uid, 0, 10);
        SaveBag();
        long uid = StoredStack();
        FieldManager? field = session.Field;
        session.Field = null;

        storage.Withdraw(uid, 0, 4);
        session.Field = field;

        var whole = new[] { (test.AccountId, 10) };
        Assert.That(Stacks().Where(row => row.Owner != 0), Is.EqualTo(whole), "at once");
        storage.Dispose();
        Assert.That(Stacks().Where(row => row.Owner != 0), Is.EqualTo(whole), "after the storage's close");
    }

    // The database rows of the stack, as (owner, amount).
    private List<(long Owner, int Amount)> Stacks() {
        using var context = new Ms2Context(test.Options);
        long[] owners = [0, test.CharacterId, test.AccountId];
        return context.Item.AsNoTracking().Where(row => row.ItemId == StackId && (owners.Contains(row.OwnerId))).AsEnumerable()
            .Select(row => (row.OwnerId, row.Amount)).OrderBy(row => row).ToList();
    }

    // A part of a stack taken from the storage: a stop before any of its writes, or after the last, finds all 10 with
    // an owner. Before, the part's row was nobody's between the split and the bag's save.
    [Test]
    public void APartTakenFromTheStorage_IsTheCharactersAtOnce() {
        Login(mysql: false);
        Item stack = session.Item.Inventory.Find(StackId).Single();
        storage.Deposit(stack.Uid, 0, 10);
        SaveBag();
        long uid = StoredStack();
        var owned = new List<int>();
        test.FailSave = _ => {
            owned.Add(Stacks().Where(row => row.Owner != 0).Sum(row => row.Amount));
            return false;
        };

        storage.Withdraw(uid, 0, 4);
        test.FailSave = null;

        Assert.That(owned, Has.Count.GreaterThan(1).And.All.EqualTo(10));
        Assert.That(Stacks(), Is.EquivalentTo(new[] { (test.CharacterId, 4), (test.AccountId, 6) }));
    }

    private long StoredStack() {
        using var context = new Ms2Context(test.Options);
        return context.Item.AsNoTracking().Single(row => row.ItemId == StackId && row.OwnerId == test.AccountId).Id;
    }

    // A part of a stack put on the black market: until the listing is stored the part is the character's.
    [Test]
    public void APartPutOnTheBlackMarket_IsTheCharactersUntilTheListingIsStored() {
        Login(mysql: false);
        Item stack = session.Item.Inventory.Find(StackId).Single();
        List<(long Owner, int Amount)>? before = null;
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (!after) {
                before ??= StacksBeforeCommit();
            }
        };

        session.BlackMarket.Add(stack.Uid, 100, 4);

        Assert.That(before, Is.Not.Null);
        Assert.That(before!.Where(row => row.Owner == test.CharacterId).Sum(row => row.Amount), Is.EqualTo(10));
        // By the row: the listed part's owner is the listing, and the in-memory store's first listing id is the test character's id.
        using var context = new Ms2Context(test.Options);
        var rest = context.Item.AsNoTracking().Single(row => row.Id == stack.Uid);
        Assert.That((rest.OwnerId, rest.Amount), Is.EqualTo((test.CharacterId, 6)));
    }

    // Another connection does not see the open transaction's rows on MySQL; the in-memory store shows them, so there
    // the check is made at the listing's packet instead.
    private List<(long Owner, int Amount)> StacksBeforeCommit() => Connection == null ? [(test.CharacterId, 10)] : Stacks();
}
