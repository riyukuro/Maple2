using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// What a pet's attribute change, fusion and evolve points take, and in which order: KMS2 sends the meso update
// before the bag updates.
public class PetPaymentHandlerTests {
    private const int PetId = 60000001;
    private TestGameSession test = null!;
    private Item pet = null!;

    private static ItemMetadata Tagged(int id, ItemTag tag) {
        ItemMetadata metadata = TestGameSession.Metadata(id, type: 4, slotMax: 9999);
        return metadata with { Property = metadata.Property with { Tag = tag } };
    }

    private static ItemMetadata PetItem(int itemId = PetId, int petId = PetId) {
        ItemMetadata metadata = TestGameSession.Metadata(itemId, type: 11, slotMax: 1);
        return metadata with { Property = metadata.Property with { PetId = petId } };
    }

    // The events the next Login gives the server: the session takes them as it starts.
    private readonly List<(int Id, SaleRemake Sale, bool Over)> sales = [];
    private readonly List<(int Rate, int StartedDaysAgo, bool Over)> crystalSales = [];

    private GameSession Login(long meso, int fragments = 0, int stones = 5, int cells = 100, int pets = 1, (int Rate, bool Over)[]? events = null,
                              int itemId = PetId, int petId = PetId) {
        test = new TestGameSession();
        int eventId = 7100;
        foreach ((int rate, bool over) in events ?? []) {
            test.AddEvent(eventId++, GameEventType.PetComposeSale, new EventRate(rate),
                over ? DateTime.Now.AddDays(-9) : null, over ? DateTime.Now.AddDays(-2) : null);
        }
        foreach ((int id, SaleRemake sale, bool over) in sales) {
            test.AddEvent(id, GameEventType.SaleRemake, sale, over ? DateTime.Now.AddDays(-9) : null, over ? DateTime.Now.AddDays(-2) : null);
        }
        sales.Clear();
        foreach ((int rate, int days, bool over) in crystalSales) {
            test.AddEvent(eventId++, GameEventType.SalePetCrystal, new EventRate(rate), DateTime.Now.AddDays(-days), over ? DateTime.Now.AddDays(-1) : null);
        }
        crystalSales.Clear();
        test.RegisterPet(petId);
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { PetMaxLevel = 50 });
        test.SetTable(new PetEvolutionTable(new Dictionary<int, PetEvolutionTable.Entry> { [0] = new(0, [10, 10, 10, 10]) }));
        test.SetTable(new PetExpTable(Enumerable.Range(1, 50).ToDictionary(level => level, _ => new long[] { 1_000_000, 1_000_000, 1_000_000, 1_000_000 })));
        long[] uids = Enumerable.Range(0, pets).Select(_ => test.Store(PetItem(itemId, petId)).Uid).ToArray();
        if (fragments > 0) {
            test.Store(Tagged(40100001, ItemTag.CrystalPiece), fragments);
        }
        if (stones > 0) {
            test.Store(Tagged(40100002, ItemTag.RedCrystal), stones);
        }
        if (cells > 0) {
            test.Store(Tagged(40100003, ItemTag.MetaCell), cells);
        }
        GameSession session = test.Start();
        session.Currency.Meso = meso;
        pet = session.Item.Inventory.Get(uids[0])!;
        Fodders = uids.Skip(1).Select(uid => session.Item.Inventory.Get(uid)!).ToArray();
        test.TakeSent();
        return session;
    }

    private Item[] Fodders = [];

    private static long Owned(GameSession session, ItemTag tag) => session.Item.Inventory.Find(tag).Sum(item => (long) item.Amount);

    // A gear item in the bag: a change is stored with the item, which the character must hold.
    private Item AddGear(GameSession session) {
        ItemMetadata metadata = TestGameSession.Metadata(11300001, EquipSlot.CL);
        test.Register(metadata);
        Assert.That(session.Item.Inventory.Add(new Item(metadata, rarity: 4), commit: true), Is.True);
        test.TakeSent();
        return session.Item.Inventory.Find(11300001).Single();
    }

    private bool Pay(GameSession session) => ChangeAttributesHandler.PayChange(session, pet, ChangeAttributesHandler.GetIngredients(pet), null);

    private bool PayOnSale(GameSession session) => ChangeAttributesHandler.PayChange(session, pet,
        ChangeAttributesHandler.SaleIngredients(session, pet, ChangeAttributesHandler.GetIngredients(pet)), null);

    // Under a running change of attributes sale the change takes the lowered counts; the constants name no limit,
    // so the client's 0.5 holds the rate.
    [TestCase(5000, 3, 100, 50)] // 5 stones: 2.5 cut to 2
    [TestCase(3000, 2, 80, 30)] // 3.5 cut to 3
    [TestCase(9000, 3, 100, 50)] // held to the half
    public void PetChange_UnderASale_TakesTheLoweredCounts(int rate, int stonesLeft, int fragmentsLeft, int cellsLeft) {
        sales.Add((7001, new SaleRemake(rate, 0), false));
        GameSession session = Login(meso: 50000, fragments: 150);

        Assert.That(PayOnSale(session), Is.True);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(session.Currency.Meso, Is.EqualTo(50000));
        Assert.That(Owned(session, ItemTag.RedCrystal), Is.EqualTo(stonesLeft));
        Assert.That(Owned(session, ItemTag.CrystalPiece), Is.EqualTo(fragmentsLeft));
        Assert.That(Owned(session, ItemTag.MetaCell), Is.EqualTo(cellsLeft));
    }

    // The pet fee attribute (173) in thousandths is a rate like the sale's; the higher of the two counts, and the
    // item fee attribute (169) is not a pet's.
    [TestCase(0, 300, 0, 2, 80, 30)] // 30% by the attribute alone
    [TestCase(3000, 400, 0, 2, 90, 40)] // the attribute above the sale: 5 * 0.6 = 3
    [TestCase(5000, 300, 0, 3, 100, 50)] // the sale above the attribute
    [TestCase(0, 900, 0, 3, 100, 50)] // held to the half
    [TestCase(0, 0, 500, 0, 50, 0)] // the item attribute: nothing off a pet
    public void PetChange_TakesTheHigherOfTheSaleAndTheFeeAttribute(int rate, int petFee, int itemFee, int stonesLeft, int fragmentsLeft, int cellsLeft) {
        if (rate > 0) {
            sales.Add((7001, new SaleRemake(rate, 0), false));
        }
        GameSession session = Login(meso: 50000, fragments: 150);
        session.Stats.Values[SpecialAttribute.ReducePetRemakeOptionFee].AddTotal(petFee);
        session.Stats.Values[SpecialAttribute.ReduceRemakeOptionFee].AddTotal(itemFee);

        Assert.That(PayOnSale(session), Is.True);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(Owned(session, ItemTag.RedCrystal), Is.EqualTo(stonesLeft));
        Assert.That(Owned(session, ItemTag.CrystalPiece), Is.EqualTo(fragmentsLeft));
        Assert.That(Owned(session, ItemTag.MetaCell), Is.EqualTo(cellsLeft));
    }

    // A running SalePetCrystal event lowers the fragments alone, before the other discount and without its limit.
    [TestCase(3000, 0, 0, 80, 0)] // 100 * 0.7
    [TestCase(9000, 0, 0, 140, 0)] // no limit of a half
    [TestCase(10000, 0, 0, 150, 0)] // none taken
    [TestCase(20000, 0, 0, 150, 0)]
    [TestCase(3000, 5000, 3, 115, 50)] // 70, then half of it
    public void PetChange_UnderACrystalSale_TakesFewerFragments(int rate, int remakeRate, int stonesLeft, int fragmentsLeft, int cellsLeft) {
        crystalSales.Add((rate, 3, false));
        if (remakeRate > 0) {
            sales.Add((7001, new SaleRemake(remakeRate, 0), false));
        }
        GameSession session = Login(meso: 50000, fragments: 150);

        Assert.That(PayOnSale(session), Is.True);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(session.Currency.Meso, Is.EqualTo(50000));
        Assert.That(Owned(session, ItemTag.RedCrystal), Is.EqualTo(stonesLeft));
        Assert.That(Owned(session, ItemTag.CrystalPiece), Is.EqualTo(fragmentsLeft));
        Assert.That(Owned(session, ItemTag.MetaCell), Is.EqualTo(cellsLeft));
    }

    // Of two running events the Korean client takes the highest rate, the global client the one that started last; one
    // that is over counts in neither.
    [Test]
    public void PetChange_UnderTwoCrystalSales_TakesTheClientsRate() {
        crystalSales.AddRange([(3000, 5, false), (1000, 3, false), (9000, 9, true)]);
        GameSession session = Login(meso: 50000, fragments: 150);

        Assert.That(PayOnSale(session), Is.True);

        Assert.That(Owned(session, ItemTag.CrystalPiece), Is.EqualTo(ClientVersion.IsGms2 ? 60 : 80));
    }

    // The event is a pet's: the price of gear stays.
    [Test]
    public void GearChange_IsNotLoweredByACrystalSale() {
        crystalSales.Add((5000, 3, false));
        GameSession session = Login(meso: 50000);
        Item gear = AddGear(session);
        List<IngredientInfo> full = ChangeAttributesHandler.GetIngredients(gear);

        Assert.That(ChangeAttributesHandler.SaleIngredients(session, gear, full).Select(info => (info.Tag, info.Amount)),
            Is.EqualTo(full.Select(info => (info.Tag, info.Amount))));
    }

    [Test]
    public void PetChange_TakesTheFullCounts_WhenTheSaleIsOverOrOfAnotherClass() {
        sales.Add((7001, new SaleRemake(5000, 0), true));
        sales.Add((7002, new SaleRemake(5000, 1), false));
        GameSession session = Login(meso: 50000, fragments: 150);

        Assert.That(PayOnSale(session), Is.True);

        Assert.That(Owned(session, ItemTag.RedCrystal), Is.EqualTo(0));
        Assert.That(Owned(session, ItemTag.CrystalPiece), Is.EqualTo(50));
        Assert.That(Owned(session, ItemTag.MetaCell), Is.EqualTo(0));
    }

    // A rarity 1 pet's first change: 5 stones, 100 fragments, 100 cells.
    [Test]
    public void PetChange_WithAllFragmentsTakesNoMeso() {
        GameSession session = Login(meso: 50000, fragments: 150);

        Assert.That(Pay(session), Is.True);

        Assert.That(test.TakeSentOps(), Has.None.EqualTo(SendOp.Meso));
        Assert.That(session.Currency.Meso, Is.EqualTo(50000));
        Assert.That(Owned(session, ItemTag.CrystalPiece), Is.EqualTo(50));
        Assert.That(Owned(session, ItemTag.RedCrystal), Is.EqualTo(0));
        Assert.That(Owned(session, ItemTag.MetaCell), Is.EqualTo(0));
    }

    // A paid change binds a pet with a binding rule to the character (the pet page's ask,
    // tabcontentspetremakeoption.cpp:952-965), and a refused one leaves it unbound. Before, the pet stayed unbound.
    [Test]
    public void PetChange_BindsThePet() {
        GameSession session = Login(meso: 50000, fragments: 150);
        pet.Transfer = new ItemTransfer(TransferFlag.Bind);
        Assert.That(Pay(session), Is.True);
        Assert.That(pet.Transfer.Binding?.CharacterId, Is.EqualTo(test.CharacterId));

        session = Login(meso: 0, fragments: 30);
        pet.Transfer = new ItemTransfer(TransferFlag.Bind);
        Assert.That(Pay(session), Is.False);
        Assert.That(pet.Transfer.Binding, Is.Null);
    }

    // The global client has no price in mesos for fragments: Global/ItemRuleTests.
    [KmsClientOnly]
    [TestCase(30, 70000)]
    [TestCase(0, 100000)]
    public void PetChange_PaysLackingFragmentsInMesoFirst(int fragments, long fee) {
        GameSession session = Login(meso: 100000, fragments: fragments);

        Assert.That(Pay(session), Is.True);

        List<SendOp> ops = test.TakeSentOps();
        Assert.That(ops[0], Is.EqualTo(SendOp.Meso));
        Assert.That(ops.Skip(1), Is.All.EqualTo(SendOp.ItemInventory));
        Assert.That(session.Currency.Meso, Is.EqualTo(100000 - fee));
        Assert.That(Owned(session, ItemTag.CrystalPiece), Is.EqualTo(0));
        Assert.That(Owned(session, ItemTag.RedCrystal), Is.EqualTo(0));
    }

    [TestCase(69999, 5, 100)] // the meso lacks
    [TestCase(100000, 4, 100)] // a stone lacks: only fragments have a meso price
    [TestCase(100000, 5, 99)]
    public void PetChange_RefusedTakesNothing(long meso, int stones, int cells) {
        GameSession session = Login(meso: meso, fragments: 30, stones: stones, cells: cells);

        Assert.That(Pay(session), Is.False);

        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.ChangeAttributes }));
        Assert.That(session.Currency.Meso, Is.EqualTo(meso));
        Assert.That(Owned(session, ItemTag.CrystalPiece), Is.EqualTo(30));
        Assert.That(Owned(session, ItemTag.RedCrystal), Is.EqualTo(stones));
        Assert.That(Owned(session, ItemTag.MetaCell), Is.EqualTo(cells));
    }

    // A gear change pays lacking fragments in meso as a pet change does
    // (UIItemRemakeOptionDialog::CanPayRemakePrice, itemremakeoptiondialog.cpp:797-800).
    // The global client has no price in mesos for fragments: Global/ItemRuleTests.
    [KmsClientOnly]
    [Test]
    public void GearChange_LackingFragmentsArePaidInMeso() {
        GameSession session = Login(meso: 10_000_000, fragments: 1, stones: 999, cells: 999);
        Item gear = AddGear(session);
        List<IngredientInfo> price = ChangeAttributesHandler.GetIngredients(gear);
        int need = price.Single(info => info.Tag == ItemTag.CrystalPiece).Amount;
        Assert.That(need, Is.GreaterThan(1));

        Assert.That(ChangeAttributesHandler.PayChange(session, gear, price, null), Is.True);

        Assert.That(test.TakeSentOps().First(), Is.EqualTo(SendOp.Meso));
        Assert.That(session.Currency.Meso, Is.EqualTo(10_000_000 - (need - 1) * 1000L));
        Assert.That(Owned(session, ItemTag.CrystalPiece), Is.EqualTo(0));
    }

    // No fragment at all: the whole count is paid in meso and no refusal is sent.
    // The global client has no price in mesos for fragments: Global/ItemRuleTests.
    [KmsClientOnly]
    [Test]
    public void GearChange_WithoutAnyFragmentIsPaidInMeso() {
        GameSession session = Login(meso: 10_000_000, fragments: 0, stones: 999, cells: 999);
        Item gear = AddGear(session);
        List<IngredientInfo> price = ChangeAttributesHandler.GetIngredients(gear);
        int need = price.Single(info => info.Tag == ItemTag.CrystalPiece).Amount;

        Assert.That(ChangeAttributesHandler.PayChange(session, gear, price, null), Is.True);

        List<SendOp> sent = test.TakeSentOps();
        Assert.That(sent.First(), Is.EqualTo(SendOp.Meso));
        Assert.That(sent, Does.Not.Contain(SendOp.ChangeAttributes));
        Assert.That(session.Currency.Meso, Is.EqualTo(10_000_000 - need * 1000L));
        Assert.That(Owned(session, ItemTag.CrystalPiece), Is.EqualTo(0));
    }

    [Test]
    public void GearChange_RefusedWhenTheMesoLacks() {
        GameSession session = Login(meso: 999, fragments: 0, stones: 999, cells: 999);
        Item gear = AddGear(session);

        Assert.That(ChangeAttributesHandler.PayChange(session, gear, ChangeAttributesHandler.GetIngredients(gear), null), Is.False);

        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.ChangeAttributes }));
        Assert.That(session.Currency.Meso, Is.EqualTo(999));
        Assert.That(Owned(session, ItemTag.RedCrystal), Is.EqualTo(999));
    }

    // A locked stack is not counted: the price check refuses before the meso is taken. Before, the check counted it,
    // the meso for the lacking fragments went, and Consume (which takes no locked item) then refused.
    [Test]
    public void GearChange_LockedMaterialsAreNotCounted_TheMesoStays() {
        GameSession session = Login(meso: 10_000_000, fragments: 0, stones: 999, cells: 999);
        Item gear = AddGear(session);
        List<IngredientInfo> price = ChangeAttributesHandler.GetIngredients(gear);
        ItemTag[] others = price.Select(info => info.Tag).Where(tag => tag != ItemTag.CrystalPiece).ToArray();
        Assert.That(others, Is.Not.Empty);
        foreach (ItemTag tag in others) {
            foreach (Item material in session.Item.Inventory.Find(tag)) {
                material.IsLocked = true;
            }
        }

        Assert.That(ChangeAttributesHandler.PayChange(session, gear, price, null), Is.False);

        Assert.That(session.Currency.Meso, Is.EqualTo(10_000_000));
    }

    // The materials leave between the fee and their take (another thread uses them while the meso packet goes out):
    // the change is given up and the fee comes back. Before, the fee was kept with nothing changed.
    // The global client has no price in mesos for fragments: Global/ItemRuleTests.
    [KmsClientOnly]
    [Test]
    public void GearChange_MaterialsGoneAfterTheFee_TheFeeComesBack() {
        GameSession session = Login(meso: 10_000_000, fragments: 0, stones: 999, cells: 999);
        Item gear = AddGear(session);
        List<IngredientInfo> price = ChangeAttributesHandler.GetIngredients(gear);
        ItemTag[] others = price.Select(info => info.Tag).Where(tag => tag != ItemTag.CrystalPiece).ToArray();
        Assert.That(others, Is.Not.Empty);
        bool used = false;
        test.OnSend = packet => {
            if (used || TestGameSession.Op(packet) != SendOp.Meso) {
                return;
            }
            used = true;
            foreach (ItemTag tag in others) {
                foreach (Item material in session.Item.Inventory.Find(tag).ToList()) {
                    session.Item.Inventory.Consume(material.Uid, material.Amount);
                }
            }
        };

        Assert.That(ChangeAttributesHandler.PayChange(session, gear, price, null), Is.False);

        Assert.That(used, Is.True);
        Assert.That(session.Currency.Meso, Is.EqualTo(10_000_000));
        Assert.That(gear.TimeChangedOption, Is.EqualTo(0));
    }

    private Item AddLockItem(GameSession session) {
        test.Register(Tagged(40100004, ItemTag.LockItemOptionPet));
        Item created = session.Field!.ItemDrop.CreateItem(40100004)!;
        Assert.That(session.Item.Inventory.Add(created, commit: true), Is.True);
        return session.Item.Inventory.Find(40100004).Single();
    }

    // An expired lock item cannot be consumed: the change is refused before the fee and the materials are taken.
    // Before, both went and the lock item's consume then refused.
    [Test]
    public void GearChange_ExpiredLockItem_TakesNothing() {
        GameSession session = Login(meso: 10_000_000, fragments: 0, stones: 999, cells: 999);
        Item lockItem = AddLockItem(session);
        lockItem.ExpiryTime = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();
        Item gear = AddGear(session);
        test.TakeSent();

        Assert.That(ChangeAttributesHandler.PayChange(session, gear, ChangeAttributesHandler.GetIngredients(gear), lockItem), Is.False);

        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.ChangeAttributes }));
        Assert.That(session.Currency.Meso, Is.EqualTo(10_000_000));
        Assert.That(Owned(session, ItemTag.RedCrystal), Is.EqualTo(999));
    }

    // The lock item leaves while the meso packet goes out (another thread): the fee comes back and no material is
    // taken. Before, the fee and the materials were kept with nothing changed.
    // The global client has no price in mesos for fragments: Global/ItemRuleTests.
    [KmsClientOnly]
    [Test]
    public void GearChange_LockItemGoneAfterTheFee_TakesNothing() {
        GameSession session = Login(meso: 10_000_000, fragments: 0, stones: 999, cells: 999);
        Item lockItem = AddLockItem(session);
        Item gear = AddGear(session);
        test.TakeSent();
        bool used = false;
        test.OnSend = packet => {
            if (used || TestGameSession.Op(packet) != SendOp.Meso) {
                return;
            }
            used = session.Item.Inventory.Consume(lockItem.Uid);
        };

        Assert.That(ChangeAttributesHandler.PayChange(session, gear, ChangeAttributesHandler.GetIngredients(gear), lockItem), Is.False);
        test.OnSend = null;

        Assert.That(used, Is.True);
        Assert.That(session.Currency.Meso, Is.EqualTo(10_000_000));
        Assert.That(Owned(session, ItemTag.RedCrystal), Is.EqualTo(999));
    }

    // Evolve points: 2 fodders of rarity 1 cost 20,000 each.
    [Test]
    public void EvolvePoints_TakesTheMesoThenTheFodders() {
        GameSession session = Login(meso: 50000, pets: 3);
        pet.Pet!.Level = 50;

        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(18);
            writer.WriteLong(pet.Uid);
            writer.WriteShort(2);
            writer.WriteLong(Fodders[0].Uid);
            writer.WriteLong(Fodders[1].Uid);
        }));

        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.Meso, SendOp.ItemInventory, SendOp.ItemInventory, SendOp.ResponsePet }));
        Assert.That(session.Currency.Meso, Is.EqualTo(10000));
        Assert.That(pet.Pet.EvolvePoints, Is.EqualTo(2));
        Assert.That(session.Item.Inventory.Get(Fodders[0].Uid), Is.Null);
    }

    // The points gained count for pet_evolution_point_by_rank of the pet's rarity (23100387 "with a normal pet":
    // code 1); a trophy of another rarity counts nothing.
    [Test]
    public void EvolvePoints_CountsThePointsGainedByThePetsRarity() {
        GameSession session = Login(meso: 50000, pets: 3);
        pet.Pet!.Level = 50;
        pet.Pet.EvolvePoints = 3;
        test.AddAchievement(
            TestGameSession.Trophy(23100387, ConditionType.pet_evolution_point_by_rank, [1, 10], codes: [pet.Rarity]),
            TestGameSession.Trophy(23100388, ConditionType.pet_evolution_point_by_rank, [1, 10], codes: [pet.Rarity + 1]));

        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(18);
            writer.WriteLong(pet.Uid);
            writer.WriteShort(2);
            writer.WriteLong(Fodders[0].Uid);
            writer.WriteLong(Fodders[1].Uid);
        }));

        Assert.That(pet.Pet.EvolvePoints, Is.EqualTo(5));
        Assert.That(test.TrophyCounter(23100387), Is.EqualTo(2));
        Assert.That(test.TrophyCounter(23100388), Is.Null);
    }

    // An evolution counts for pet_evolution_by_rank of the rarity reached (23100383 "Evolve normal pets to rare": code 2).
    [Test]
    public void Evolve_CountsTheRarityReached() {
        GameSession session = Login(meso: 0);
        pet.Pet!.Level = 50;
        pet.Pet.EvolvePoints = 10;
        int rarity = pet.Rarity;
        test.AddAchievement(
            TestGameSession.Trophy(23100383, ConditionType.pet_evolution_by_rank, [1, 3], codes: [rarity + 1]),
            TestGameSession.Trophy(23100384, ConditionType.pet_evolution_by_rank, [1, 3], codes: [rarity + 2]));

        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(17);
            writer.WriteLong(pet.Uid);
        }));

        Assert.That(pet.Rarity, Is.EqualTo(rarity + 1));
        Assert.That(test.TrophyCounter(23100383), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(23100384), Is.Null);
    }

    private void Evolve(GameSession session) {
        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(17);
            writer.WriteLong(pet.Uid);
        }));
    }

    // The evolved pet's row is stored at once: its rarity, level and spent points. Before, the evolution was made in
    // memory only, so a stop before the next session save gave it back.
    [Test]
    public void Evolve_IsStoredAtOnce() {
        GameSession session = Login(meso: 0);
        pet.Pet!.Level = 50;
        pet.Pet.EvolvePoints = 10;
        int rarity = pet.Rarity;

        Evolve(session);

        Assert.That(test.Errors, Is.Empty);
        Assume.That(pet.Rarity, Is.EqualTo(rarity + 1));
        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        Item stored = db.GetItem(pet.Uid)!;
        Assert.That(stored.Rarity, Is.EqualTo(rarity + 1));
        Assert.That((stored.Pet!.Level, stored.Pet.Exp, stored.Pet.EvolvePoints), Is.EqualTo((pet.Pet.Level, 0L, 0)));
    }

    // An evolution whose store fails changes nothing: the pet keeps its rarity, stats and points.
    [Test]
    public void Evolve_NotStored_KeepsThePet() {
        GameSession session = Login(meso: 0);
        pet.Pet!.Level = 50;
        pet.Pet.EvolvePoints = 10;
        int rarity = pet.Rarity;
        ItemStats? stats = pet.Stats;
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any();

        Evolve(session);
        test.FailSave = null;

        Assert.That(pet.Rarity, Is.EqualTo(rarity));
        Assert.That(pet.Stats, Is.SameAs(stats));
        Assert.That((pet.Pet.Level, pet.Pet.EvolvePoints), Is.EqualTo(((short) 50, 10)));
    }

    // The pet album keeps each pet's best grade: the evolved grade goes in at once (mode 8 sends the entry), not
    // at the pet's next summon.
    [Test]
    public void Evolve_RaisesTheAlbumGrade() {
        GameSession session = Login(meso: 0);
        pet.Pet!.Level = 50;
        pet.Pet.EvolvePoints = 10;
        int rarity = pet.Rarity;
        session.Player.Value.Unlock.Pets[pet.Id] = (short) rarity;

        Evolve(session);

        Assert.That(session.Player.Value.Unlock.Pets[pet.Id], Is.EqualTo((short) (rarity + 1)));
    }

    // The album is keyed by the pet id, not the item id (the client's album reads CPetManager's counts by the pet
    // data id, tabcontentspetcollect.cpp:208, 374-380); in the KR data 245 of 522 pet items have another pet id,
    // e.g. item 61020001, pet 61000001. Before, the evolved grade went in under the item id, and mode 8 sent that.
    [Test]
    public void Evolve_PetIdNotItemId_RaisesThePetsAlbumEntry() {
        GameSession session = Login(meso: 0, itemId: 61020001, petId: 61000001);
        pet.Pet!.Level = 50;
        pet.Pet.EvolvePoints = 10;
        int rarity = pet.Rarity;
        session.Player.Value.Unlock.Pets[61000001] = (short) rarity;

        Evolve(session);

        Assert.That(test.Errors, Is.Empty);
        Assume.That(pet.Rarity, Is.EqualTo(rarity + 1));
        Assert.That(session.Player.Value.Unlock.Pets[61000001], Is.EqualTo((short) (rarity + 1)));
        Assert.That(session.Player.Value.Unlock.Pets.ContainsKey(61020001), Is.False);
        Assert.That(test.TakeSent().Select(Convert.ToHexString),
            Does.Contain(Convert.ToHexString(PetPacket.AddCollection(61000001, (short) (rarity + 1)).ToArray())));
    }

    // An evolved pet new to the album is a pet collected, as at its first summon (PetManager): pet_collect with the
    // grade reached and pet_first_collect with the pet id. Before, the album took it with no count, and the pet's
    // first summon then found it in the album and counted nothing.
    [Test]
    public void Evolve_PetNewToTheAlbum_CountsItCollected() {
        GameSession session = Login(meso: 0, itemId: 61020001, petId: 61000001);
        pet.Pet!.Level = 50;
        pet.Pet.EvolvePoints = 10;
        int rarity = pet.Rarity;
        Quest quest = test.StartQuest(TestGameSession.QuestData(91000001) with {
            Conditions = [
                new ConditionMetadata(ConditionType.pet_collect, 5, null, new ConditionMetadata.Parameters(Integers: [rarity + 1])),
                new ConditionMetadata(ConditionType.pet_first_collect, 1, new ConditionMetadata.Parameters(Integers: [61000001]), null),
            ],
        });

        Evolve(session);

        Assert.That(test.Errors, Is.Empty);
        Assume.That(pet.Rarity, Is.EqualTo(rarity + 1));
        Assert.That(session.Player.Value.Unlock.Pets[61000001], Is.EqualTo((short) (rarity + 1)));
        Assert.That((quest.Conditions[0].Counter, quest.Conditions[1].Counter), Is.EqualTo((1, 1)));
    }

    // The pet window has no evolution tab with PetEvolution01 off and no compose tab with PetBattle off
    // (uipetsystemdialog.cpp:339/369): nothing changes and nothing is paid.
    [Test]
    public void EvolveAndFusion_WithTheirFeatureOff_DoNothing() {
        GameSession session = Login(meso: 10_000_000, pets: 2);
        pet.Pet!.Level = 50;
        pet.Pet.EvolvePoints = 10;
        int rarity = pet.Rarity;
        test.SetFeaturesOff(PetHandler.EvolutionFeature, PetHandler.ComposeFeature);
        test.TakeSent();

        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(17);
            writer.WriteLong(pet.Uid);
        }));
        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteLong(pet.Uid);
            writer.WriteShort(1);
            writer.WriteLong(Fodders[0].Uid);
            writer.WriteInt(1);
        }));

        Assert.Multiple(() => {
            Assert.That(pet.Rarity, Is.EqualTo(rarity));
            Assert.That(session.Currency.Meso, Is.EqualTo(10_000_000));
            Assert.That(session.Item.Inventory.Get(Fodders[0].Uid), Is.Not.Null);
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    [Test]
    public void Fusion_TakesTheMesoThenTheFodder() {
        GameSession session = Login(meso: 10_000_000, pets: 2);

        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteLong(pet.Uid);
            writer.WriteShort(1);
            writer.WriteLong(Fodders[0].Uid);
            writer.WriteInt(1);
        }));

        List<SendOp> ops = test.TakeSentOps();
        Assert.That(string.Join(",", ops), Does.StartWith("Meso,ItemInventory"));
        Assert.That(ops, Does.Contain(SendOp.ResponsePet));
        Assert.That(session.Currency.Meso, Is.LessThan(10_000_000));
        Assert.That(session.Item.Inventory.Get(Fodders[0].Uid), Is.Null);
    }

    // What a store left in the database: the wallet's mesos, a row's owner and the pet's level, exp and points.
    private long StoredMeso() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Character.AsNoTracking().Single(row => row.Id == test.CharacterId).Currency.Meso;
    }

    private (short Level, long Exp, int Points) StoredPet() {
        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        ItemPet stored = db.GetItem(pet.Uid)!.Pet!;
        return (stored.Level, stored.Exp, stored.EvolvePoints);
    }

    // The fusion's take and its result are stored together at once: the wallet, the fodder's row (owner 0) and the
    // pet's row with its new exp. Before, all of it waited for the session's next save, so a stop before it gave the
    // mesos and the fodder back.
    [Test]
    public void Fusion_IsStoredAtOnce() {
        GameSession session = Login(meso: 10_000_000, pets: 2);

        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteLong(pet.Uid);
            writer.WriteShort(1);
            writer.WriteLong(Fodders[0].Uid);
            writer.WriteInt(1);
        }));

        Assert.That(test.Errors, Is.Empty);
        Assume.That(session.Currency.Meso, Is.LessThan(10_000_000));
        Assume.That(pet.Pet!.Exp + pet.Pet.Level, Is.GreaterThan(1));
        Assert.That(StoredMeso(), Is.EqualTo(session.Currency.Meso));
        Assert.That(test.Row(Fodders[0].Uid)!.OwnerId, Is.EqualTo(0));
        Assert.That(StoredPet(), Is.EqualTo((pet.Pet.Level, pet.Pet.Exp, pet.Pet.EvolvePoints)));
    }

    // The day's fusion count is stored with the fusion (it caps the pet fodders' bonus exp). Before, it was set in
    // memory only, so a stop before the next session save gave the day's count back.
    [Test]
    public void Fusion_StoresTheDaysCountWithIt() {
        GameSession session = Login(meso: 10_000_000, pets: 2);

        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteLong(pet.Uid);
            writer.WriteShort(1);
            writer.WriteLong(Fodders[0].Uid);
            writer.WriteInt(1);
        }));

        Assume.That(session.Player.Value.Character.PetFusionCount, Is.EqualTo(1));
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        Maple2.Database.Model.Cooldown stored = context.Character.AsNoTracking().Single(row => row.Id == test.CharacterId).Cooldown;
        Assert.That(stored.PetFusionCount, Is.EqualTo(1));
        Assert.That(stored.PetFusionTime, Is.EqualTo(session.Player.Value.Character.PetFusionTime));
    }

    // A fusion whose store fails takes nothing: the mesos are given back, the fodder stays and the pet keeps its exp.
    [Test]
    public void Fusion_NotStored_TakesNothing() {
        GameSession session = Login(meso: 10_000_000, pets: 2);
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any();

        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteLong(pet.Uid);
            writer.WriteShort(1);
            writer.WriteLong(Fodders[0].Uid);
            writer.WriteInt(1);
        }));
        test.FailSave = null;

        Assert.That(session.Currency.Meso, Is.EqualTo(10_000_000));
        Assert.That(session.Item.Inventory.Get(Fodders[0].Uid), Is.Not.Null);
        Assert.That((pet.Pet!.Level, pet.Pet.Exp), Is.EqualTo(((short) 1, 0L)));
    }

    // Evolve points: the wallet, the fodders' rows and the pet's points are stored at once.
    [Test]
    public void EvolvePoints_IsStoredAtOnce() {
        GameSession session = Login(meso: 50000, pets: 3);
        pet.Pet!.Level = 50;

        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(18);
            writer.WriteLong(pet.Uid);
            writer.WriteShort(2);
            writer.WriteLong(Fodders[0].Uid);
            writer.WriteLong(Fodders[1].Uid);
        }));

        Assert.That(test.Errors, Is.Empty);
        Assert.That(StoredMeso(), Is.EqualTo(10000));
        Assert.That(test.Row(Fodders[0].Uid)!.OwnerId, Is.EqualTo(0));
        Assert.That(test.Row(Fodders[1].Uid)!.OwnerId, Is.EqualTo(0));
        Assert.That(StoredPet().Points, Is.EqualTo(2));
    }

    // Evolve points whose store fails take nothing: the mesos are given back, the fodders stay and the points too.
    [Test]
    public void EvolvePoints_NotStored_TakesNothing() {
        GameSession session = Login(meso: 50000, pets: 3);
        pet.Pet!.Level = 50;
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any();

        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(18);
            writer.WriteLong(pet.Uid);
            writer.WriteShort(2);
            writer.WriteLong(Fodders[0].Uid);
            writer.WriteLong(Fodders[1].Uid);
        }));
        test.FailSave = null;

        Assert.That(session.Currency.Meso, Is.EqualTo(50000));
        Assert.That(session.Item.Inventory.Get(Fodders[0].Uid), Is.Not.Null);
        Assert.That(session.Item.Inventory.Get(Fodders[1].Uid), Is.Not.Null);
        Assert.That(pet.Pet.EvolvePoints, Is.EqualTo(0));
        Assert.That(test.Row(Fodders[0].Uid)!.OwnerId, Is.EqualTo(test.CharacterId));
    }

    // A fodder locked between the request's check and its store (here while the wallet is written) is not taken:
    // the checks run again under the item lock at save time. Before, the store took the locked fodder.
    [Test]
    public void Fusion_FodderLockedBeforeTheStore_TakesNothing() {
        GameSession session = Login(meso: 10_000_000, pets: 2);
        Item fodder = Fodders[0];
        test.FailSave = _ => {
            fodder.IsLocked = true;
            return false;
        };

        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteLong(pet.Uid);
            writer.WriteShort(1);
            writer.WriteLong(fodder.Uid);
            writer.WriteInt(1);
        }));
        test.FailSave = null;

        Assert.That(session.Currency.Meso, Is.EqualTo(10_000_000));
        Assert.That(session.Item.Inventory.Get(fodder.Uid), Is.Not.Null);
        Assert.That(test.Row(fodder.Uid)!.OwnerId, Is.EqualTo(test.CharacterId));
        Assert.That(StoredPet(), Is.EqualTo(((short) 1, 0L, 0)));
    }

    [Test]
    public void EvolvePoints_FodderLockedBeforeTheStore_TakesNothing() {
        GameSession session = Login(meso: 50000, pets: 3);
        pet.Pet!.Level = 50;
        Item fodder = Fodders[1];
        test.FailSave = _ => {
            fodder.IsLocked = true;
            return false;
        };

        new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(18);
            writer.WriteLong(pet.Uid);
            writer.WriteShort(2);
            writer.WriteLong(Fodders[0].Uid);
            writer.WriteLong(fodder.Uid);
        }));
        test.FailSave = null;

        Assert.That(session.Currency.Meso, Is.EqualTo(50000));
        Assert.That(test.Row(Fodders[0].Uid)!.OwnerId, Is.EqualTo(test.CharacterId));
        Assert.That(test.Row(fodder.Uid)!.OwnerId, Is.EqualTo(test.CharacterId));
        Assert.That(StoredPet().Points, Is.EqualTo(0));
    }

    // A running PetComposeSale event lowers each fodder's fee by its rate (CGameRule::GetPetComposeSaleRate, the
    // highest of the running events); an ended one does not.
    [Test]
    public void Fusion_ComposeSaleLowersTheFee() {
        long Spent(params (int Rate, bool Over)[] events) {
            GameSession session = Login(meso: 10_000_000, pets: 2, events: events);
            new PetHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(12);
                writer.WriteLong(pet.Uid);
                writer.WriteShort(1);
                writer.WriteLong(Fodders[0].Uid);
                writer.WriteInt(1);
            }));
            Assert.That(session.Item.Inventory.Get(Fodders[0].Uid), Is.Null);
            return 10_000_000 - session.Currency.Meso;
        }

        long full = Spent();
        Assert.Multiple(() => {
            Assert.That(full, Is.GreaterThan(0));
            Assert.That(Spent((3000, false)), Is.EqualTo(PetFusionRules.ApplySale(full, 3000)));
            Assert.That(Spent((1000, false), (3000, false)), Is.EqualTo(PetFusionRules.ApplySale(full, 3000)));
            Assert.That(Spent((3000, true)), Is.EqualTo(full));
        });
    }
}
