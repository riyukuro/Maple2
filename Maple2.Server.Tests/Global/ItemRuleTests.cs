using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Formulas;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Maple2.Tools;
using Maple2.Tools.Extensions;
using GameLua = Maple2.Server.Game.LuaFunctions.Lua;

namespace Maple2.Server.Tests.Global;

// The item windows' rules and packets where the global client (CLIENT_VERSION=12) differs from KMS2.
public class ItemRuleTests {
    private const int FragmentId = 40100001;
    private const int GearId = 11300001;
    private TestGameSession test = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp() {
        if (!ClientVersion.IsGms2) Assert.Ignore("CLIENT_VERSION=12 needed");
    }

    private static ItemMetadata Material(int id, ItemTag tag) {
        ItemMetadata metadata = TestGameSession.Metadata(id, type: 2, slotMax: 30000);
        return metadata with { Property = metadata.Property with { Tag = tag } };
    }

    private void Store(params (int Id, ItemTag Tag, int Amount)[] materials) {
        foreach ((int id, ItemTag tag, int amount) in materials.Where(material => material.Amount > 0)) {
            test.Store(Material(id, tag), amount: amount);
        }
    }

    private static int Held(GameSession session, ItemTag tag) => session.Item.Inventory.Find(tag).Sum(item => item.Amount);

    private string[] Sent(SendOp op) => test.TakeSent().Where(packet => TestGameSession.Op(packet) == op).Select(Convert.ToHexString).ToArray();

    private static string Hex(ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    // CItemDataTable::InitItemTags of the global client: the tags of KMS2 from air_taxi on are four higher, as the server
    // counts them, and the five newest ones are unknown.
    [TestCase(ItemTag.None, 0)]
    [TestCase(ItemTag.DungeonRewardTicketC, 9)]
    [TestCase(ItemTag.DungeonRewardTypeA, 10)]
    [TestCase(ItemTag.DungeonRewardTypeD, 13)]
    [TestCase(ItemTag.air_taxi, 14)]
    [TestCase(ItemTag.MetaCell, 96)]
    [TestCase(ItemTag.CrystalPiece, 100)]
    [TestCase(ItemTag.Onix, 101)]
    [TestCase(ItemTag.ChaosOnix, 102)]
    [TestCase(ItemTag.LockItemOptionPet, 108)]
    [TestCase(ItemTag.WeddingHallCoupon_Grade3, 218)]
    [TestCase(ItemTag.PetEXP, 0)]
    [TestCase(ItemTag.GuildStorageItemOnlyToMe, 0)]
    [TestCase(ItemTag.Eragonix, 0)]
    [TestCase((ItemTag) (-1), 0)]
    public void TagNumber(ItemTag tag, int expected) {
        Assert.That(ItemTagMap.ToClient(tag), Is.EqualTo(expected));
    }

    #region Fragments
    // Lacking crystal fragments have no price in mesos: the windows of the global client count the fragments held.
    [Test]
    public void LackingFragments_HaveNoMesoPrice() {
        Assert.Multiple(() => {
            Assert.That(ItemEnchantRules.CrystalFragmentShortfallFee(500, 0), Is.Zero);
            Assert.That(ItemRemakeRules.FragmentFee(500, 120), Is.EqualTo((500, 0L)));
            Assert.That(ItemRemakeRules.FragmentFee(500, 0), Is.EqualTo((500, 0L)));
            Assert.That(LimitBreakRules.Fee(1_171_000, 2000), Is.EqualTo((0, 1_171_000L)));
        });
    }

    private Item gear = null!;

    private GameSession EnchantLogin(int fragments) {
        test = new TestGameSession();
        ItemMetadata metadata = TestGameSession.Metadata(11400001, EquipSlot.CL, type: 1);
        gear = test.Store(metadata with { Limit = metadata.Limit with { Level = 50 } });
        Store((40100002, ItemTag.Onix, 30000), (40100003, ItemTag.ChaosOnix, 30000), (FragmentId, ItemTag.CrystalPiece, fragments));
        test.SetServerTable(new EnchantOptionTable(new Dictionary<int, EnchantOptionMetadata>()));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { enchantSuccessBroadcastingLevel = 15 });
        GameSession session = test.Start();
        gear = session.Item.Inventory.Get(gear.Uid)!;
        gear.Rarity = 4;
        session.Currency.Meso = 100_000_000;
        test.TakeSent();
        return session;
    }

    [TestCase(EnchantType.Ophelia)]
    [TestCase(EnchantType.Peachy)]
    public void Enchant_OneFragmentShortTakesNothing(EnchantType type) {
        GameSession session = EnchantLogin(0);
        List<IngredientInfo> price = type == EnchantType.Ophelia ? [.. Enchant.GetEnchantCost(gear)] : [.. Enchant.GetPeachyCost(gear, 0)];
        int need = price.Single(cost => cost.Tag == ItemTag.CrystalPiece).Amount;
        Assert.That(need, Is.GreaterThan(1));

        session = EnchantLogin(need - 1);
        Assert.That(session.ItemEnchant.StageItem(type, gear.Uid), Is.True);
        test.TakeSent();

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.False);

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(100_000_000));
            Assert.That(Held(session, ItemTag.CrystalPiece), Is.EqualTo(need - 1));
            Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(30000));
            Assert.That(gear.Enchant?.Enchants ?? 0, Is.Zero);
        });
    }

    [Test]
    public void Enchant_AllFragmentsHeldTakesThemAndNoMeso() {
        GameSession session = EnchantLogin(30000);
        int need = Enchant.GetEnchantCost(gear).Single(cost => cost.Tag == ItemTag.CrystalPiece).Amount;
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);

        Assert.That(Held(session, ItemTag.CrystalPiece), Is.EqualTo(30000 - need));
        Assert.That(session.Currency.Meso, Is.EqualTo(100_000_000));
    }

    private GameSession RemakeLogin(int fragments) {
        test = new TestGameSession();
        ItemMetadata metadata = TestGameSession.Metadata(GearId, EquipSlot.CL);
        gear = test.Store(metadata, rarity: 4);
        Store((FragmentId, ItemTag.CrystalPiece, fragments), (40100002, ItemTag.RedCrystal, 9999), (40100003, ItemTag.MetaCell, 9999), (40100004, ItemTag.GreenCrystal, 9999));
        GameSession session = test.Start();
        gear = session.Item.Inventory.Get(gear.Uid)!;
        session.Currency.Meso = 100_000_000;
        test.TakeSent();
        return session;
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ChangeOfAttributes_AsksForAllTheFragments(bool enough) {
        RemakeLogin(0);
        int need = ChangeAttributesHandler.GetIngredients(gear).Single(info => info.Tag == ItemTag.CrystalPiece).Amount;
        Assert.That(need, Is.GreaterThan(1));
        int held = enough ? need : need - 1;
        GameSession session = RemakeLogin(held);

        Assert.That(ChangeAttributesHandler.PayChange(session, gear, ChangeAttributesHandler.GetIngredients(gear), null), Is.EqualTo(enough));

        string[] answers = Sent(SendOp.ChangeAttributes);
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(100_000_000));
            Assert.That(Held(session, ItemTag.CrystalPiece), Is.EqualTo(enough ? 0 : held));
            if (!enough) {
                Assert.That(Held(session, ItemTag.MetaCell), Is.EqualTo(9999));
                Assert.That(answers, Is.EqualTo(new[] { Hex(ChangeAttributesPacket.Error(ChangeAttributesError.s_itemremake_error_server_lack_price)) }));
            }
        });
    }

    // A level 0 item of rarity 1 asks for 200 fragments and two copies of itself.
    [TestCase(199, false)]
    [TestCase(200, true)]
    public void SocketUnlock_AsksForAllTheFragments(int fragments, bool unlocked) {
        test = new TestGameSession();
        ItemMetadata metadata = TestGameSession.Metadata(11200001, type: 1);
        Item[] items = Enumerable.Range(0, 3).Select(_ => test.Store(metadata)).ToArray();
        Store((FragmentId, ItemTag.CrystalPiece, fragments));
        GameSession session = test.Start();
        items = items.Select(item => session.Item.Inventory.Get(item.Uid)!).ToArray();
        foreach (Item item in items) {
            item.Socket = new ItemSocket(3, 1);
        }
        session.Currency.Meso = 100_000_000;
        test.TakeSent();

        new ItemSocketHandler { ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(items[0].Uid);
            writer.WriteByte(2);
            writer.WriteLong(items[1].Uid);
            writer.WriteLong(items[2].Uid);
        }));

        string[] answers = Sent(SendOp.ItemSocketSystem);
        Assert.Multiple(() => {
            Assert.That(items[0].Socket!.UnlockSlots, Is.EqualTo(unlocked ? 2 : 1));
            Assert.That(session.Currency.Meso, Is.EqualTo(100_000_000));
            Assert.That(Held(session, ItemTag.CrystalPiece), Is.EqualTo(unlocked ? 0 : fragments));
            Assert.That(session.Item.Inventory.Get(items[1].Uid) == null, Is.EqualTo(unlocked));
            if (!unlocked) {
                Assert.That(answers, Is.EqualTo(new[] { Hex(ItemSocketPacket.Error(error: ItemSocketError.s_itemsocketsystem_error_lack_price)) }));
            }
        });
    }
    #endregion

    #region Limit break
    private GameSession LimitBreakLogin(long meso) {
        test = new TestGameSession();
        var option = new UnlimitedEnchantOptionTable.Option(new Dictionary<BasicAttribute, int>(), new Dictionary<BasicAttribute, float>(),
            new Dictionary<SpecialAttribute, int>(), new Dictionary<SpecialAttribute, float>());
        test.SetServerTable(new UnlimitedEnchantOptionTable(Enumerable.Range(0, 100)
            .ToDictionary(type => type, _ => new Dictionary<int, UnlimitedEnchantOptionTable.Option> { [1] = option })));
        ItemMetadata metadata = TestGameSession.Metadata(15000001, EquipSlot.RH, type: 1, slotMax: 1);
        gear = test.Store(metadata with { Property = metadata.Property with { LimitBreakMaxLevel = 60 } });
        Store((40100002, ItemTag.ChaosOnix, 60), (40100003, ItemTag.Onix, 3600), (40100004, ItemTag.PrismShard, 70), (40100005, ItemTag.PrismStone, 5),
            (FragmentId, ItemTag.CrystalPiece, 2000));
        GameSession session = test.Start();
        gear = session.Item.Inventory.Get(gear.Uid)!;
        gear.Enchant = new ItemEnchant(15);
        session.Currency.Meso = meso;
        test.TakeSent();
        return session;
    }

    private int LimitBreak(GameSession session, byte command) {
        IByteReader request = TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            writer.WriteLong(gear.Uid);
        });
        new LimitBreakHandler().Handle(session, request);
        return request.Available;
    }

    // A server that has the UnlimitedEnchant feature off (table/feature.xml) refuses the window's requests.
    [TestCase((byte) 0)]
    [TestCase((byte) 1)]
    public void LimitBreak_FeatureOffIsRefused(byte command) {
        GameSession session = LimitBreakLogin(2_000_000);
        test.SetFeaturesOff(LimitBreakHandler.Feature);

        LimitBreak(session, command);

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(LimitBreakPacket.Error(LimitBreakError.s_unlimited_enchant_err_invalid_item)) }));
        Assert.That(session.Currency.Meso, Is.EqualTo(2_000_000));
        Assert.That(gear.LimitBreak?.Level ?? 0, Is.Zero);
    }

    // The preview names the whole fee in mesos behind the uid and the four materials: no fragments.
    [Test]
    public void LimitBreak_PreviewThenOneUpgrade() {
        GameSession session = LimitBreakLogin(3_000_000);

        Assert.That(LimitBreak(session, 0), Is.Zero, "read to the end");
        var preview = new ByteReader(test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.LimitBreak), sizeof(ushort));
        Assert.That(preview.ReadByte(), Is.Zero);
        Assert.That(preview.ReadLong(), Is.EqualTo(gear.Uid));
        long fee = preview.ReadLong();
        Assert.That(fee, Is.EqualTo(1_171_000));
        int count = preview.ReadByte();
        int[] tags = new int[count];
        for (int i = 0; i < count; i++) {
            Assert.That(preview.ReadInt(), Is.Zero);
            tags[i] = preview.ReadInt();
            preview.ReadInt();
        }
        Assert.That(tags, Is.EqualTo(new[] { ItemTag.ChaosOnix, ItemTag.Onix, ItemTag.PrismShard, ItemTag.PrismStone }.Select(tag => ItemTagMap.ToClient(tag))));

        Assert.That(LimitBreak(session, 1), Is.Zero, "read to the end");
        LimitBreak(session, 1); // sent twice

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(3_000_000 - fee));
            Assert.That(Held(session, ItemTag.CrystalPiece), Is.EqualTo(2000));
            Assert.That(Held(session, ItemTag.ChaosOnix), Is.EqualTo(6));
            Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(90));
            Assert.That(gear.LimitBreak!.Level, Is.EqualTo(1));
        });
    }
    #endregion

    #region Merge
    private Item crystal = null!;

    private GameSession MergeLogin() {
        test = new TestGameSession();
        ItemMetadata metadata = TestGameSession.Metadata(11400001, EquipSlot.CL, type: 1);
        gear = test.Store(metadata with { Limit = metadata.Limit with { Level = 50 } });
        ItemMetadata crystalMetadata = TestGameSession.Metadata(37000002, type: 19);
        crystal = test.Store(crystalMetadata with { Limit = crystalMetadata.Limit with { Level = 60 } }, amount: 5);
        Store((40100002, ItemTag.Onix, 30));
        var option = new ItemMergeTable.Option([new ItemMergeTable.Range<int>(5, 5)], [new ItemMergeTable.Range<int>(0, 0)], [1]);
        test.SetServerTable(new ItemMergeTable(new Dictionary<int, Dictionary<int, ItemMergeTable.Entry>> {
            [37000002] = new() {
                [0] = new ItemMergeTable.Entry(0, 100, [new ItemComponent(0, 0, 3, ItemTag.Onix)],
                    new Dictionary<BasicAttribute, ItemMergeTable.Option> { [BasicAttribute.Strength] = option }, new Dictionary<SpecialAttribute, ItemMergeTable.Option>()),
            },
        }));
        GameSession session = test.Start();
        gear = session.Item.Inventory.Get(gear.Uid)!;
        session.Currency.Meso = 1000;
        test.TakeSent();
        return session;
    }

    private static int Merge(GameSession session, byte command, params long[] values) {
        IByteReader request = TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            foreach (long value in values) {
                writer.WriteLong(value);
            }
        });
        new ItemMergeHandler().Handle(session, request);
        return request.Available;
    }

    // The global client asks no question between the old and the new option: the second merge replaces the first at
    // once. A request sent twice is paid once.
    [Test]
    public void Merge_ReplacesTheOptionAtOnceAndIsPaidOnce() {
        GameSession session = MergeLogin();
        for (int merge = 1; merge <= 2; merge++) {
            Assert.That(Merge(session, 0, gear.Uid), Is.Zero);
            Assert.That(Merge(session, 1, gear.Uid, crystal.Uid), Is.Zero);
            test.TakeSent();

            Assert.That(Merge(session, 2, gear.Uid, crystal.Uid), Is.Zero);
            Item merged = session.Item.Inventory.Get(gear.Uid)!;
            Assert.That(Sent(SendOp.ItemMerge), Is.EqualTo(new[] { Hex(ItemMergePacket.Empower(merged)) }), $"merge {merge}");
            Merge(session, 2, gear.Uid, crystal.Uid);

            Assert.That(merged.Stats!.HasMergeOption, Is.True);
            Assert.That(session.Currency.Meso, Is.EqualTo(1000 - 100 * merge));
            Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(30 - 3 * merge));
            Assert.That(session.Item.Inventory.Get(crystal.Uid)!.Amount, Is.EqualTo(5 - merge));
        }
        Assert.That(test.Errors, Is.Empty);
    }

    // 4: revert item and gear; 5 (the GM window's choice): two numbers.
    [TestCase((byte) 4)]
    [TestCase((byte) 5)]
    public void Merge_TheOtherRequestsAreReadToTheEnd(byte command) {
        GameSession session = MergeLogin();
        Assert.That(Merge(session, command, 1, gear.Uid), Is.Zero);
        Assert.That(gear.Stats?.HasMergeOption ?? false, Is.False);
        Assert.That(session.Currency.Meso, Is.EqualTo(1000));
    }

    // CItemMergeOptionProxy::Read: the count of steps, then of each the price, its number, the materials, a list of
    // numbers, and the options with the range of the value before the range of the rate.
    [Test]
    public void Merge_PreviewKeepsValueAndRateApart() {
        var value = new ItemMergeTable.Option([new(11, 20), new(21, 30)], [new(0, 0), new(0, 0)], [1, 1]);
        var rate = new ItemMergeTable.Option([new(0, 0), new(0, 0)], [new(11, 20), new(21, 30)], [1, 1]);
        var entry = new ItemMergeTable.Entry(1, 100, [new ItemComponent(0, 0, 3, ItemTag.Onix)],
            new Dictionary<BasicAttribute, ItemMergeTable.Option> { [BasicAttribute.Strength] = value, [BasicAttribute.Piercing] = rate },
            new Dictionary<SpecialAttribute, ItemMergeTable.Option> { [SpecialAttribute.BossNpcDamage] = rate });

        var packet = new ByteReader(ItemMergePacket.Select(entry, 2).ToArray(), sizeof(ushort));

        Assert.That(packet.ReadByte(), Is.EqualTo(1));
        Assert.That(packet.ReadInt(), Is.EqualTo(1), "steps");
        Assert.That(packet.ReadLong(), Is.EqualTo(200));
        Assert.That(packet.ReadInt(), Is.EqualTo(1), "the step");
        Assert.That(packet.ReadByte(), Is.EqualTo(1));
        Assert.That(new[] { packet.ReadInt(), packet.ReadInt(), packet.ReadInt() }, Is.EqualTo(new[] { 0, ItemTagMap.ToClient(ItemTag.Onix), 6 }));
        Assert.That(packet.ReadInt(), Is.Zero);
        Assert.That(packet.ReadInt(), Is.EqualTo(2));
        Assert.That(Range(packet), Is.EqualTo(((short) BasicAttribute.Strength.ClientStat(), 11, 30, 0f, 0f)));
        Assert.That(Range(packet), Is.EqualTo(((short) BasicAttribute.Piercing.ClientStat(), 0, 0, 0.011f, 0.03f)));
        Assert.That(packet.ReadInt(), Is.EqualTo(1));
        Assert.That(Range(packet), Is.EqualTo(((short) SpecialAttribute.BossNpcDamage, 0, 0, 0.011f, 0.03f)));
        Assert.That(packet.Available, Is.Zero);
    }

    private static (short, int, int, float, float) Range(ByteReader packet) => (packet.ReadShort(), packet.ReadInt(), packet.ReadInt(), packet.ReadFloat(), packet.ReadFloat());
    #endregion

    #region Change of attributes
    // 0 names the item (and what it keeps), 2 the item whose new options are taken, 5 and 6 are the GM's.
    [Test]
    public void ChangeOfAttributes_TakeRequestIsReadToTheEnd() {
        GameSession session = RemakeLogin(0);
        IByteReader request = TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteLong(gear.Uid);
        });

        new ChangeAttributesHandler { ItemStatsCalc = new ItemStatsCalculator { TableMetadata = test.TableMetadata } }.Handle(session, request);

        Assert.That(request.Available, Is.Zero);
        Assert.That(Sent(SendOp.ChangeAttributes), Has.Length.EqualTo(1), "nothing was rolled: one refusal");
    }
    #endregion

    #region Enchant packets
    private static Item Weapon() => new(TestGameSession.Metadata(GearId), 4) { Uid = 8001 };

    private static readonly Dictionary<BasicAttribute, BasicOption> s_deltas = new() {
        [BasicAttribute.Strength] = new BasicOption(7),
        [BasicAttribute.MinWeaponAtk] = new BasicOption(0.05f),
    };

    private static byte[] Stream(Item item) {
        var writer = new ByteWriter();
        writer.WriteClass<Item>(item);
        return writer.ToArray();
    }

    private static void ReadDeltas(ByteReader packet) {
        Assert.That(packet.ReadInt(), Is.EqualTo(2));
        Assert.That((packet.ReadShort(), packet.ReadInt(), packet.ReadFloat()), Is.EqualTo(((short) BasicAttribute.Strength.ClientStat(), 7, 0f)));
        Assert.That((packet.ReadShort(), packet.ReadInt(), packet.ReadFloat()), Is.EqualTo(((short) BasicAttribute.MinWeaponAtk.ClientStat(), 0, 0.05f)));
    }

    [Test]
    public void Enchant_StageCarriesValueAndRate() {
        var rates = new EnchantRates { Success = 40, Fodder = 10, Charge = 5 };
        var packet = new ByteReader(ItemEnchantPacket.StageItem(EnchantType.Ophelia, Weapon(), [new IngredientInfo(ItemTag.Onix, 3)], s_deltas, rates, 2).ToArray(), sizeof(ushort));

        Assert.That(packet.ReadByte(), Is.EqualTo(5));
        Assert.That(packet.ReadShort(), Is.EqualTo((short) EnchantType.Ophelia));
        Assert.That(packet.ReadLong(), Is.EqualTo(8001));
        Assert.That(packet.ReadByte(), Is.EqualTo(1));
        Assert.That(new[] { packet.ReadInt(), packet.ReadInt(), packet.ReadInt() }, Is.EqualTo(new[] { 0, ItemTagMap.ToClient(ItemTag.Onix), 3 }));
        Assert.That(packet.ReadShort(), Is.EqualTo((short) EnchantFailType.None));
        ReadDeltas(packet);
        Assert.That(new[] { packet.ReadFloat(), packet.ReadFloat(), packet.ReadFloat(), packet.ReadFloat(), packet.ReadFloat() }, Is.EqualTo(new[] { 40f, 0f, 0f, 10f, 5f }));
        Assert.That(new[] { packet.ReadLong(), packet.ReadLong() }, Is.EqualTo(new[] { 0L, 0L }));
        Assert.That(packet.ReadByte(), Is.EqualTo(1));
        Assert.That((packet.ReadInt(), packet.ReadShort(), packet.ReadInt()), Is.EqualTo((GearId, (short) 4, 2)));
        Assert.That(packet.Available, Is.Zero);
    }

    [Test]
    public void Enchant_ResultsCarryTheItemThenValueAndRate() {
        byte[] item = Stream(Weapon());

        var success = new ByteReader(ItemEnchantPacket.Success(Weapon(), s_deltas).ToArray(), sizeof(ushort));
        Assert.That((success.ReadByte(), success.ReadLong()), Is.EqualTo(((byte) 10, 8001L)));
        Assert.That(success.ReadBytes(item.Length), Is.EqualTo(item));
        ReadDeltas(success);
        Assert.That(success.Available, Is.Zero);

        var failure = new ByteReader(ItemEnchantPacket.Failure(Weapon(), 9).ToArray(), sizeof(ushort));
        Assert.That((failure.ReadByte(), failure.ReadLong()), Is.EqualTo(((byte) 11, 8001L)));
        Assert.That(failure.ReadBytes(item.Length), Is.EqualTo(item));
        Assert.That((failure.ReadInt(), failure.ReadInt(), failure.ReadLong(), failure.ReadInt()), Is.EqualTo((0, 0, 0L, 9)));
        Assert.That(failure.Available, Is.Zero);
    }
    #endregion

    // The upgrade window of the global client has no sale: the counts of the table are taken under a running event.
    // The global item data has no rank, and every gem's options are listed for grade 4 only.
    [TestCase(40200001, 13, 4)]
    [TestCase(40300001, 14, 1)]
    [TestCase(GearId, 1, 1)]
    public void DefaultRarity_GemIsOfTheGemGrade(int itemId, int type, int rarity) {
        Assert.That(Item.DefaultRarity(TestGameSession.Metadata(itemId, type: type)), Is.EqualTo(rarity));
    }

    [Test]
    public void LapenshardUpgrade_NoSale() {
        const int ShardId = 41000001, NextId = 41000002;
        test = new TestGameSession();
        test.AddEvent(7300, GameEventType.SaleLapenshardUpgradeRGB, new EventRate(5000));
        Item shards = test.Store(TestGameSession.Metadata(ShardId, type: 21), amount: 9);
        Store((40100002, ItemTag.RedCrystal, 50), (40300001, ItemTag.DustBlue, 50));
        test.Register(TestGameSession.Metadata(NextId, type: 21));
        test.SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [ShardId] = new(1, 1, NextId, 4, [
                new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 20),
                new LapenshardUpgradeTable.Ingredient(ItemTag.DustBlue, 10),
            ], 1000),
        }));
        GameSession session = test.Start();
        session.Currency.Meso = 5000;
        IByteReader request = TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(ShardId);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(4);
        });

        new LapenshardHandler { TableMetadata = test.TableMetadata, ItemMetadata = session.ItemMetadata }.Handle(session, request);

        Assert.Multiple(() => {
            Assert.That(request.Available, Is.Zero);
            Assert.That(Held(session, ItemTag.RedCrystal), Is.EqualTo(30));
            Assert.That(Held(session, ItemTag.DustBlue), Is.EqualTo(40));
            Assert.That(session.Currency.Meso, Is.EqualTo(4000));
            Assert.That(session.Item.Inventory.Find(NextId).Sum(item => item.Amount), Is.EqualTo(1));
        });
    }

    // calcItemLevel of the global client's script, by its outputs: gear score, rarity, kind (the id's digits) and
    // enchants to the level without the enchant and the enchant's part.
    [TestCase(0, 4, 14, 10, 0, 0)]
    [TestCase(10, 1, 31, 0, 100, 0)]
    [TestCase(10, 3, 13, 10, 23, 10)]
    [TestCase(52, 1, 51, 9, 520, 150)]
    [TestCase(50, 4, 51, 0, 1149, 0)]
    [TestCase(55, 5, 56, 15, 2472, 4944)]
    [TestCase(57, 6, 33, 15, 9587, 19174)]
    [TestCase(67, 4, 14, 0, 2673, 0)]
    [TestCase(80, 4, 14, 10, 8811, 4405)]
    [TestCase(70, 5, 14, 10, 6387, 3193)]
    [TestCase(80, 6, 22, 15, 58131, 116262)]
    [TestCase(90, 5, 19, 12, 35134, 29513)]
    [TestCase(75, 1, 31, 12, 750, 787)]
    [TestCase(85, 2, 41, 12, 855, 897)]
    [TestCase(80, 4, 2, 10, 0, 0)] // no share for this kind: the script fails
    [TestCase(20, 1, 35, 0, 0, 0)]
    [TestCase(100, 4, 14, 10, 0, 0)] // past the end of the script's table
    [TestCase(100, 3, 14, 0, 323, 0)]
    public void ItemLevel_IsTheGlobalScripts(int gearScore, int rarity, int kind, int enchants, int level, int enchantLevel) {
        Assert.That(GearScoreRules.GlobalItemLevel(gearScore, rarity, kind, enchants, limitBreakLevel: 0), Is.EqualTo((level + enchantLevel, enchantLevel)));
    }

    // calcOHItemAdditionalLevel of the global client's script, by its outputs.
    [TestCase(0, 0, 0)]
    [TestCase(0, 5, 2)]
    [TestCase(1000, 1000, 1000)]
    [TestCase(1000, 1400, 1285)]
    [TestCase(1400, 1000, 1285)]
    [TestCase(1000, 20000, 10000)]
    [TestCase(105, 116, 116)]
    public void PairLevel_IsTheGlobalScripts(int first, int second, int expected) {
        Assert.That(GearScoreRules.GlobalPairLevel(first, second), Is.EqualTo(expected));
    }

    // The sum of the global client (pc.cpp): the right hand's level and kind (one-hand or not), the left hand's, the sum
    // with 100 for the other slots.
    [TestCase(1000, false, 0, false, 1100)] // a two-hand weapon, or a sword alone
    [TestCase(1000, false, 700, false, 1100)] // the shield adds nothing
    [TestCase(1000, true, 0, false, 600)] // a single dagger counts half
    [TestCase(1000, true, 700, false, 600)] // the left hand of another kind counts 0
    [TestCase(1000, true, 1000, true, 1100)]
    [TestCase(1000, true, 1400, true, 1385)]
    [TestCase(0, false, 1000, true, 600)] // the left dagger alone
    [TestCase(1000, false, 1400, true, 1100)]
    public void GearScore_IsTheGlobalClientsSum(int right, bool rightOneHand, int left, bool leftOneHand, int expected) {
        Assert.That(GearScoreRules.GlobalTotal([
            new GearScoreRules.Worn(1, rightOneHand, right, 0),
            new GearScoreRules.Worn(2, leftOneHand, left, 0),
            new GearScoreRules.Worn(0, false, 60, 0),
            new GearScoreRules.Worn(0, false, 40, 0),
        ]), Is.EqualTo(expected));
    }

    // CItem::UpdateItemLevel of the global client: the item's own rarity (not the data's rank), the
    // limit break's part on top, and a one-hand weapon by the first slot name of its data.
    [Test]
    public void GearScore_ReadsTheItemsRarityAndFirstSlot() {
        ItemMetadata Gear(int id, EquipSlot slot, int gearScore, int type = 1) {
            ItemMetadata data = TestGameSession.Metadata(id, slot, type: type, slotMax: 1);
            return data with { Property = data.Property with { GearScore = gearScore, Rank = 6 } };
        }
        var coat = new Item(Gear(11400001, EquipSlot.CL, 80), rarity: 4) { Enchant = new ItemEnchant(enchants: 10) };
        var broken = new Item(Gear(11400001, EquipSlot.CL, 80), rarity: 4) { LimitBreak = new ItemLimitBreak(1, new Dictionary<BasicAttribute, BasicOption>(), new Dictionary<SpecialAttribute, SpecialOption>()) };
        var dagger = new Item(Gear(13100001, EquipSlot.OH, 10), rarity: 1);
        var rightOnly = new Item(Gear(13100002, EquipSlot.RH, 10), rarity: 1);
        var other = new Item(Gear(11400001, EquipSlot.CL, 80, type: 0), rarity: 4);

        Assert.Multiple(() => {
            Assert.That(StatsManager.GlobalGearScore(coat), Is.EqualTo(new GearScoreRules.Worn(0, false, 8811 + 4405, 4405)));
            Assert.That(StatsManager.GlobalGearScore(broken).EnchantLevel, Is.EqualTo(GearScoreRules.LimitBreakLevel(1)));
            Assert.That(StatsManager.GlobalGearScore(broken).Level, Is.EqualTo(8811 + GearScoreRules.LimitBreakLevel(1)));
            Assert.That(StatsManager.GlobalGearScore(dagger).Paired, Is.True);
            Assert.That(StatsManager.GlobalGearScore(rightOnly).Paired, Is.False);
            Assert.That(StatsManager.GlobalGearScore(other).Level, Is.Zero);
        });
    }

    // The global client's script gives nothing back of a dismantled merat skin's socket unlock cost, and no reward.
    [Test]
    public void MeratSkin_GivesNoRefundAndNoReward([Values(0, 1, 2, 3, 4, 5, 99)] int skinType, [Values(1, 3, 4, 6)] int rarity) {
        Assert.Multiple(() => {
            Assert.That(GameLua.CalcMeratSkinItemBreakRefundPercent(), Is.Zero);
            Assert.That(GameLua.CalcMeratSkinItemBreakReward(50, rarity, 990, skinType).Item2, Is.Zero);
        });
    }
}
