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
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// What a player wears counts in the stats the damage formula reads (Stats.Values, DamageCalculator) as soon as it is put
// on, and no longer as soon as it is taken off: armour, weapon, a set's bonus and the gems in worn gear, as the
// client's own sum over its worn items (CEquipment, equipment.cpp:2920-3067). Not only after the next login.
public class WornStatsTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Coat = 11400664, Pants = 11500577, Sword = 13200001, Badge = 70400001, SetId = 5;
    private const int Gem = 40200001, NextGem = 40200002, GemConstant = 77;
    private const int GemDefense = 20, NextGemDefense = 50;

    private TestGameSession test = null!;
    private Item coat = null!, pants = null!, sword = null!, badge = null!, gem = null!;
    private GameSession Session => test.Session;
    private FieldPlayer Player => Session.Player;
    private long Defense => Player.Stats.Values[BasicAttribute.Defense].Total;
    private long WeaponAttack => Player.Stats.Values[BasicAttribute.MinWeaponAtk].Total;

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
        test.SetTable(new GemstoneUpgradeTable(new Dictionary<int, GemstoneUpgradeTable.Entry> { [Gem] = new(1, NextGem, [], 0) }));
        int[] sure = [0, 0, 100, 100, 100, 100, 100, 100, 100, 100, 100];
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { GemStoneProbList = sure, SkinGemStoneProbList = sure });

        coat = test.Store(InSet(TestGameSession.Metadata(Coat, EquipSlot.CL, type: 1, slotMax: 1)));
        pants = test.Store(InSet(TestGameSession.Metadata(Pants, EquipSlot.PA, type: 1, slotMax: 1)));
        sword = test.Store(TestGameSession.Metadata(Sword, EquipSlot.RH, type: 1, slotMax: 1));
        badge = test.Store(TestGameSession.Metadata(Badge, type: 7, slotMax: 1));
        gem = test.Store(TestGameSession.Metadata(Gem, type: 13), rarity: Constant.GemstoneGrade);
        ItemMetadata next = TestGameSession.Metadata(NextGem, type: 13);
        test.Register(next with { Option = new ItemMetadataOption(0, default, 0, default, GemConstant, default, 0, 0) });

        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        FieldManager field = session.Field!;
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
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
        gem = session.Item.Inventory.Get(gem.Uid, InventoryType.Gemstone)!;
        gem.Stats = Stats(BasicAttribute.Defense, GemDefense);
        session.Stats.Refresh();
        session.Currency.Meso = 1_000_000; // a gear gem costs mesos to take out
        Assume.That((Defense, WeaponAttack), Is.EqualTo((0, 0)));
    }

    private static ItemMetadata InSet(ItemMetadata data) => data with { Property = data.Property with { SetOptionIds = [SetId] } };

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

    private void PutOn(Item item, EquipSlot slot) => Assert.That(Session.Item.Equips.Equip(item.Uid, slot, isSkin: false), Is.True);
    private void TakeOff(Item item) => Assert.That(Session.Item.Equips.Unequip(item.Uid), Is.True);

    private void Socket(byte command, Action<Maple2.PacketLib.Tools.IByteWriter> write) =>
        new ItemSocketHandler { ItemMetadata = Session.ItemMetadata, TableMetadata = test.TableMetadata }.Handle(Session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            write(writer);
        }));

    private void GemIn(Item item) => Socket(8, writer => {
        writer.WriteLong(item.Uid);
        writer.WriteLong(gem.Uid);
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
}
