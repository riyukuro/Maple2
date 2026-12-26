using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// What a player wears counts in the stats the damage formula reads (Stats.Values, DamageCalculator) as soon as it is put
// on, and no longer as soon as it is taken off: armour, weapon, a set's bonus and the gems in worn gear, as the
// client's own sums over its worn items (CEquipment, equipment.cpp:2920-3067) and their gems (mypc.cpp:1546). Not only
// after the next login. The effects of worn items and gems follow them too.
public class WornStatsTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Coat = 11400664, Pants = 11500577, Sword = 13200001, Badge = 70400001, SetId = 5;
    private const int Gem = 40200001, NextGem = 40200002, GemConstant = 77;
    private const int GemDefense = 20, NextGemDefense = 50;
    private const int Coat2 = 11400665, Hat = 11300100, HatGem = 40220001, NextHatGem = 40220002;
    // The effects: of the armour (one stack a piece), of the lower gems (one a gem), one that needs two of those, and of
    // the next gem.
    private const int ArmourEffect = 90050809, GemEffect = 90051021, FullEffect = 90051022, NextGemEffect = 90051030;

    private TestGameSession test = null!;
    private Item coat = null!, coat2 = null!, pants = null!, sword = null!, badge = null!, gem = null!, hat = null!, hatGem = null!;
    private GameSession Session => test.Session;
    private FieldPlayer Player => Session.Player;
    private long Defense => Player.Stats.Values[BasicAttribute.Defense].Total;
    private long WeaponAttack => Player.Stats.Values[BasicAttribute.MinWeaponAtk].Total;
    private long Attack => Player.Stats.Values[BasicAttribute.PhysicalAtk].Total - bareAttack;
    private long bareAttack;

    // A session that runs whole stat rebuilds (as PcBangStatsTests): a coat (100 defense), pants (40 defense) that make
    // a set of two (30 defense), a sword (60 weapon attack), a badge and a gem in the bag.
    [SetUp]
    public void Start() {
        test = new TestGameSession();
        test.SetTable(new SetItemTable(new Dictionary<int, SetItemTable.Entry> {
            [SetId] = new(new SetItemInfoMetadata(SetId, "set", [Coat, Pants], 1), [
                new SetBonusMetadata(2, [], new Dictionary<BasicAttribute, long> { [BasicAttribute.Defense] = 30 },
                    new Dictionary<BasicAttribute, float>(), new Dictionary<SpecialAttribute, float>(), new Dictionary<SpecialAttribute, float>()),
            ]),
        }));
        // The next gem has 50 defense, as a new one of its id is made (its option constant).
        test.SetTable(new ItemOptionPickTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionPickTable.Option>>()));
        test.SetTable(new ItemOptionStaticTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.SetTable(new ItemOptionRandomTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.SetTable(new ItemOptionConstantTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionConstant>> {
            [GemConstant] = new Dictionary<int, ItemOptionConstant> {
                [Constant.GemstoneGrade] = new(new Dictionary<BasicAttribute, int> { [BasicAttribute.Defense] = NextGemDefense },
                    new Dictionary<BasicAttribute, float>(), new Dictionary<SpecialAttribute, int>(), new Dictionary<SpecialAttribute, float>()),
            },
        }));
        test.SetTable(new GemstoneUpgradeTable(new Dictionary<int, GemstoneUpgradeTable.Entry> {
            [Gem] = new(1, NextGem, [], 0),
            [NextGem] = new(2, 0, [], 0),
            [HatGem] = new(1, NextHatGem, [], ItemSocketRules.SkinGemEquipPart),
            [NextHatGem] = new(2, 0, [], ItemSocketRules.SkinGemEquipPart),
        }));
        int[] sure = [0, 0, 100, 100, 100, 100, 100, 100, 100, 100, 100];
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { GemStoneProbList = sure, SkinGemStoneProbList = sure });

        coat = test.Store(Gives(InSet(TestGameSession.Metadata(Coat, EquipSlot.CL, type: 1, slotMax: 1)), ArmourEffect));
        coat2 = test.Store(TestGameSession.Metadata(Coat2, EquipSlot.CL, type: 1, slotMax: 1));
        pants = test.Store(Gives(InSet(TestGameSession.Metadata(Pants, EquipSlot.PA, type: 1, slotMax: 1)), ArmourEffect));
        ItemMetadata outfit = TestGameSession.Metadata(Hat, EquipSlot.CP, type: 1, slotMax: 1);
        hat = test.Store(outfit with { Property = outfit.Property with { IsSkin = true, SkinType = 1 } });
        sword = test.Store(TestGameSession.Metadata(Sword, EquipSlot.RH, type: 1, slotMax: 1));
        badge = test.Store(TestGameSession.Metadata(Badge, type: 7, slotMax: 1));
        gem = test.Store(Gives(TestGameSession.Metadata(Gem, type: 13), GemEffect, FullEffect), amount: 6, rarity: Constant.GemstoneGrade);
        hatGem = test.Store(TestGameSession.Metadata(HatGem, type: 13), amount: 6, rarity: Constant.GemstoneGrade);
        test.Register(Gives(NextOf(NextGem), NextGemEffect));
        test.Register(NextOf(NextHatGem));
        if (ClientVersion.IsGms2) { // mesos do not stand in for the fragments there
            ItemMetadata chip = TestGameSession.Metadata(40100001, type: 2);
            test.Store(chip with { Property = chip.Property with { Tag = ItemTag.CrystalPiece } }, amount: 1000);
        }

        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        FieldManager field = session.Field!;
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        foreach (AdditionalEffectMetadata effect in Effects()) {
            object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(effect.Id, effect.Level), effect]);
        }
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(field, skills);
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!.SetValue(field, new FieldActor(field, 99, field.Metadata, null!));
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Player, field);
        session.Ride = new RideManager(session);
        Character character = Player.Value.Character;
        session.Stats = new StatsManager(Player, new UserStatTable(new Dictionary<JobCode, IReadOnlyDictionary<short, IReadOnlyDictionary<BasicAttribute, long>>> {
            [character.Job.Code()] = new Dictionary<short, IReadOnlyDictionary<BasicAttribute, long>> {
                [character.Level] = new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 1000 },
            },
        }));
        typeof(ConfigManager).GetField("session", Any)!.SetValue(session.Config, session);
        typeof(ConfigManager).GetField("statAttributes", Any)!.SetValue(session.Config,
            new Maple2.Server.Game.Manager.Config.StatAttributes(new Dictionary<string, int>()));

        coat = With(coat, BasicAttribute.Defense, 100);
        pants = With(pants, BasicAttribute.Defense, 40);
        sword = With(sword, BasicAttribute.MinWeaponAtk, 60);
        coat2 = With(coat2, BasicAttribute.Defense, 70);
        hat = With(hat, BasicAttribute.Defense, 5);
        gem = session.Item.Inventory.Get(gem.Uid, InventoryType.Gemstone)!;
        gem.Stats = Stats(BasicAttribute.Defense, GemDefense);
        hatGem = session.Item.Inventory.Get(hatGem.Uid, InventoryType.Gemstone)!;
        hatGem.Stats = Stats(BasicAttribute.Defense, GemDefense);
        session.Stats.Refresh();
        session.Currency.Meso = 1_000_000; // a gear gem costs mesos to take out
        bareAttack = Player.Stats.Values[BasicAttribute.PhysicalAtk].Total;
        Assume.That((Defense, WeaponAttack), Is.EqualTo((0, 0)));
    }

    private static ItemMetadata InSet(ItemMetadata data) => data with { Property = data.Property with { SetOptionIds = [SetId] } };

    private static ItemMetadata Gives(ItemMetadata data, params int[] effects) =>
        data with { AdditionalEffects = effects.Select(id => new ItemMetadataAdditionalEffect(id, 1, false)).ToArray() };

    private static ItemMetadata NextOf(int id) =>
        TestGameSession.Metadata(id, type: 13) with { Option = new ItemMetadataOption(0, default, 0, default, GemConstant, default, 0, 0) };

    // Held without an end while worn: 1 physical attack a gem (the most counted 6), 10 an armour piece (5), 100 with two
    // gems' effects held, 1000 by the next gem.
    private static AdditionalEffectMetadata[] Effects() {
        AdditionalEffectMetadata Effect(int id, int most, long attack) {
            AdditionalEffectMetadata effect = BuffAttributeTests.Effect(id, DisabledBuffTests.Property with {
                DurationTick = 0, KeepCondition = BuffKeepCondition.UnlimitedDuration, MaxCount = most, ResetCondition = BuffResetCondition.Reset2,
            });
            return effect with { Status = effect.Status with { Values = new Dictionary<BasicAttribute, long> { [BasicAttribute.PhysicalAtk] = attack } } };
        }

        AdditionalEffectMetadata full = Effect(FullEffect, 1, 100);
        var twoGems = new BeginConditionTarget([new BeginConditionTarget.HasBuff(GemEffect, 1, false, 2, CompareType.GreaterEquals)],
            new BeginConditionTarget.EventCondition(EventConditionType.Activate, false, [], []), [], [], [], new Dictionary<MasteryType, int>(), [], []);
        return [Effect(ArmourEffect, 5, 10), Effect(GemEffect, 6, 1), full with { Condition = full.Condition with { Owner = twoGems } }, Effect(NextGemEffect, 6, 1000)];
    }

    private static ItemStats Stats(BasicAttribute attribute, int value) {
        var stats = new ItemStats();
        stats[ItemStats.Type.Constant].Basic[attribute] = new BasicOption(value);
        return stats;
    }

    private Item With(Item stored, BasicAttribute attribute, int value) {
        Item item = Session.Item.Inventory.Get(stored.Uid)!;
        item.Stats = Stats(attribute, value);
        item.Socket = new ItemSocket(1, 1);
        return item;
    }

    private void PutOn(Item item, EquipSlot slot) => Assert.That(Session.Item.Equips.Equip(item.Uid, slot, item.Metadata.Property.IsSkin), Is.True);
    private void TakeOff(Item item) => Assert.That(Session.Item.Equips.Unequip(item.Uid), Is.True);

    private void Socket(byte command, Action<Maple2.PacketLib.Tools.IByteWriter> write) =>
        new ItemSocketHandler { ItemMetadata = Session.ItemMetadata, TableMetadata = test.TableMetadata }.Handle(Session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            write(writer);
        }));

    private void GemIn(Item item) => GemIn(item, gem.Uid);
    private void GemIn(Item item, long gemUid) => Socket(8, writer => {
        writer.WriteLong(item.Uid);
        writer.WriteLong(gemUid);
        writer.WriteByte(0);
    });

    private void GemOut(Item item) => Socket(10, writer => {
        writer.WriteLong(item.Uid);
        writer.WriteByte(0);
    });

    private void UpgradeGem(long itemUid, byte slot, long gemUid) => Socket(4, writer => {
        writer.WriteLong(itemUid);
        writer.WriteByte(slot);
        writer.WriteLong(gemUid);
    });

    [Test]
    public void Armour_CountsWhileWorn() {
        PutOn(coat, EquipSlot.CL);
        Assert.That(Defense, Is.EqualTo(100));
        TakeOff(coat);
        Assert.That(Defense, Is.Zero);
    }

    [Test]
    public void AWeapon_CountsWhileWorn() {
        PutOn(sword, EquipSlot.RH);
        Assert.That(WeaponAttack, Is.EqualTo(60));
        TakeOff(sword);
        Assert.That(WeaponAttack, Is.Zero);
    }

    [Test]
    public void ASetsBonus_CountsWhileThePiecesAreWorn() {
        PutOn(coat, EquipSlot.CL);
        PutOn(pants, EquipSlot.PA);
        Assert.That(Defense, Is.EqualTo(100 + 40 + 30));
        TakeOff(pants);
        Assert.That(Defense, Is.EqualTo(100));
    }

    // A badge has no stats of its own to add (every badge row's option constant, 1-4, is empty); the stats are sent anew
    // when it goes on and off, and stay what they were.
    [Test]
    public void ABadge_ChangesNoStat() {
        PutOn(coat, EquipSlot.CL);
        test.TakeSent();
        Assert.That(Session.Item.Equips.EquipBadge(badge.Uid), Is.True);
        Assert.That(test.TakeSent().Select(TestGameSession.Op), Does.Contain(SendOp.Stat));
        Assert.That(Defense, Is.EqualTo(100));
        Assert.That(Session.Item.Equips.UnequipBadge(BadgeType.Damage), Is.True);
        Assert.That(test.TakeSent().Select(TestGameSession.Op), Does.Contain(SendOp.Stat));
        Assert.That(Defense, Is.EqualTo(100));
    }

    [Test]
    public void AGemOfWornGear_CountsWhileItIsIn() {
        PutOn(coat, EquipSlot.CL);
        GemIn(coat);
        Assert.That(Defense, Is.EqualTo(100 + GemDefense));
        GemOut(coat);
        Assert.That(coat.Socket!.Sockets[0], Is.Null);
        Assert.That(Defense, Is.EqualTo(100));
    }

    // A gem in gear of the bag counts only once the gear is worn.
    [Test]
    public void AGemOfGearInTheBag_CountsWithTheGear() {
        GemIn(coat);
        Assert.That(Defense, Is.Zero);
        PutOn(coat, EquipSlot.CL);
        Assert.That(Defense, Is.EqualTo(100 + GemDefense));
        TakeOff(coat);
        Assert.That(Defense, Is.Zero);
    }

    // An upgraded gem is the next gem, with that one's stats: it kept the lower gem's until the next login.
    [Test]
    public void AnUpgradedGemOfWornGear_CountsAsTheNextGem() {
        PutOn(coat, EquipSlot.CL);
        GemIn(coat);

        UpgradeGem(coat.Uid, 0, 0);

        Assert.That(coat.Socket!.Sockets[0]!.ItemId, Is.EqualTo(NextGem));
        Assert.That(Defense, Is.EqualTo(100 + NextGemDefense));
    }

    [Test]
    public void AnUpgradedGemOfTheBag_HasTheNextGemsStats() {
        UpgradeGem(0, 0xFF, gem.Uid);

        Item next = Session.Item.Inventory.Find(NextGem).Single();
        Assert.That(next.Stats![ItemStats.Type.Constant].Basic[BasicAttribute.Defense].Value, Is.EqualTo(NextGemDefense));
    }

    // An outfit's gem counts while the outfit is worn, as a gem of worn gear does.
    [Test]
    public void AGemOfAWornOutfit_CountsWhileItIsIn() {
        PutOn(hat, EquipSlot.CP);
        Assert.That(Defense, Is.EqualTo(5));
        GemIn(hat, hatGem.Uid);
        Assert.That(Defense, Is.EqualTo(5 + GemDefense));
        UpgradeGem(hat.Uid, 0, 0);
        Assert.That(hat.Socket!.Sockets[0]!.ItemId, Is.EqualTo(NextHatGem));
        Assert.That(Defense, Is.EqualTo(5 + NextGemDefense));
        GemOut(hat);
        Assert.That(hat.Socket!.Sockets[0], Is.Null);
        Assert.That(Defense, Is.EqualTo(5));
    }

    private int StacksOf(int effect) => Player.Buffs.EnumerateBuffs(effect).Sum(buff => buff.Stacks);

    // A gem's effect goes with the gem, not only with the gear it was in, and an upgraded gem gives the next gem's.
    [Test]
    public void AGemsEffect_GoesWithTheGem() {
        PutOn(coat2, EquipSlot.CL);
        GemIn(coat2);
        Assert.That((StacksOf(GemEffect), Attack), Is.EqualTo((1, 1)));
        GemOut(coat2);
        Assert.That((StacksOf(GemEffect), StacksOf(FullEffect), Attack), Is.EqualTo((0, 0, 0)));

        GemIn(coat2, Session.Item.Inventory.Find(Gem).First().Uid);
        UpgradeGem(coat2.Uid, 0, 0);
        Assert.That((StacksOf(GemEffect), StacksOf(NextGemEffect), Attack), Is.EqualTo((0, 1, 1000)));
    }

    // Each armour piece of the set adds to the effect ("each armour piece adds 6% physical damage"), once: a refresh
    // for another reason adds nothing.
    [Test]
    public void AnEffectOfSeveralPieces_HasOneStackAPiece() {
        PutOn(coat, EquipSlot.CL);
        Assert.That((StacksOf(ArmourEffect), Attack), Is.EqualTo((1, 10)));
        PutOn(pants, EquipSlot.PA);
        Assert.That((StacksOf(ArmourEffect), Attack), Is.EqualTo((2, 20)));
        Session.Stats.Refresh();
        Assert.That((StacksOf(ArmourEffect), Attack), Is.EqualTo((2, 20)));
        TakeOff(coat);
        Assert.That((StacksOf(ArmourEffect), Attack), Is.EqualTo((1, 10)));
        TakeOff(pants);
        Assert.That((StacksOf(ArmourEffect), Attack), Is.EqualTo((0, 0)));
    }

    // An effect that needs a number of gems ("Equip 6 to increase bonus attack") is on from that number and off below it.
    [Test]
    public void AnEffectForANumberOfGems_IsOnWithThem() {
        PutOn(coat2, EquipSlot.CL);
        PutOn(sword, EquipSlot.RH);
        GemIn(coat2);
        Settle();
        Assert.That(Attack, Is.EqualTo(1), "one gem");
        GemIn(sword);
        Settle();
        Assert.That(Attack, Is.EqualTo(2 + 100), "two gems");
        GemOut(coat2);
        Settle();
        Assert.That(Attack, Is.EqualTo(1), "one again");
    }

    private long tick;

    // The field's next updates, on which a buff's condition is judged again.
    private void Settle() {
        for (int i = 0; i < 3; i++) {
            Player.Buffs.Update(tick += 100);
        }
    }

    private string Snapshot() {
        Settle();
        return string.Join(", ", Player.Buffs.EnumerateBuffs().OrderBy(buff => buff.Id).Select(buff => $"{buff.Id}x{buff.Stacks}{(buff.Enabled ? "" : " off")}"))
            + $"; defense {Defense}, weapon {WeaponAttack}, attack {Attack}";
    }

    // The same as a login with the same worn items: no buff held (one without an end is not saved) and new sums.
    private string AfterLogin() {
        BuffManager buffs = Session.Buffs;
        Session.Buffs = new BuffManager(Player);
        Session.Stats.Refresh();
        string login = Snapshot();
        Session.Buffs = buffs;
        Session.Stats.Refresh();
        return login;
    }

    // Whatever is put on, taken off, swapped, socketed, taken out and upgraded in whatever order, the stats and effects
    // are those a login would give: none counted twice, none left behind.
    [Test]
    public void AnyOrderOfChanges_GivesWhatALoginGives([Range(1, 24)] int seed) {
        var random = new Random(seed);
        (Item Item, EquipSlot Slot)[] gear = [(coat, EquipSlot.CL), (coat2, EquipSlot.CL), (pants, EquipSlot.PA), (sword, EquipSlot.RH), (hat, EquipSlot.CP)];
        var steps = new List<string>();
        int gems = 0, upgrades = 0;
        for (int i = 0; i < 50; i++) {
            (Item item, EquipSlot slot) = gear[random.Next(gear.Length)];
            bool worn = Session.Item.Equips.Get(item.Uid) != null;
            ItemGemstone? socketed = item.Socket!.Sockets[0];
            switch (random.Next(4)) {
                case 0 when worn:
                    TakeOff(item);
                    steps.Add($"off {item.Id}");
                    break;
                case 0 or 1 when !worn:
                    PutOn(item, slot);
                    steps.Add($"on {item.Id}");
                    break;
                case 2 when socketed is { ItemId: Gem or HatGem }:
                    int next = socketed.ItemId + 1;
                    UpgradeGem(item.Uid, 0, 0);
                    Assert.That(item.Socket.Sockets[0]!.ItemId, Is.EqualTo(next));
                    steps.Add($"upgrade in {item.Id}");
                    upgrades++;
                    break;
                case 2 or 3 when socketed != null:
                    GemOut(item);
                    Assert.That(item.Socket.Sockets[0], Is.Null);
                    steps.Add($"gem out of {item.Id}");
                    break;
                default:
                    int id = item == hat ? HatGem : Gem;
                    Item? bag = Session.Item.Inventory.Find(random.Next(2) == 0 ? id : id + 1).Concat(Session.Item.Inventory.Find(id)).FirstOrDefault();
                    if (bag == null || socketed != null) {
                        continue;
                    }
                    GemIn(item, bag.Uid);
                    Assert.That(item.Socket.Sockets[0]?.ItemId, Is.EqualTo(bag.Id));
                    steps.Add($"gem {bag.Id} into {item.Id}");
                    gems++;
                    break;
            }

            string now = Snapshot();
            Assert.That(now, Is.EqualTo(AfterLogin()), string.Join(", ", steps));
            Assert.That(Snapshot(), Is.EqualTo(now), "a refresh changes nothing");
        }
        Assert.That((gems, upgrades), Is.GreaterThan((2, 0)), "the run did socket gems");
    }
}
