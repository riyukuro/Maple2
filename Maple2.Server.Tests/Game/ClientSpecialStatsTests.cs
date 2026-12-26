using System.Collections.Generic;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// The special options of an item whose options come from the client's option tables carry the client's special ability
// ids (the wire keeps them). Where the client's id means another stat than the server's SpecialAttribute of that number
// (ClientStatNames.SpecialIds), the stats count the client's: the weapon attack gemstones' wapRate (6, the server's
// GearDropRate) adds its thousandths as a weapon attack rate. Made-up ids.
public class ClientSpecialStatsTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Weapon = 15200001, Gem = 40200201, WeaponConstant = 7001;
    private const SpecialAttribute WapRate = (SpecialAttribute) 6;

    private TestGameSession test = null!;
    private FieldPlayer Player => test.Session.Player;

    private static ClientItemOptionTable Table() => new(
        new Dictionary<int, ClientItemOptionTable.ConstantRank[]> {
            [WeaponConstant] = [new(0, false, [new ClientItemOptionTable.ConstantValue("wapmin", 27, 0, 1000, 0)])],
            [Gem] = [new(0, false, [new ClientItemOptionTable.ConstantValue("wapRate", -1, (int) WapRate, 5, 0)])],
        },
        new Dictionary<int, ClientItemOptionTable.RandomOption>(),
        new Dictionary<int, ClientItemOptionTable.Variation>());

    // A session (as PcBangStatsTests) that wears a weapon with one socket holding a gem of wapRate 5; clientGem: the
    // gem's data names its client option row.
    private void Start(bool clientGem, bool basicGem = false) {
        test = new TestGameSession();
        test.SetTable(new SetItemTable(new Dictionary<int, SetItemTable.Entry>()));
        test.SetTable(Table());
        test.Register(TestGameSession.Metadata(Gem, type: 13, slotMax: 1) with {
            ClientOption = clientGem ? new ItemMetadataClientOption(Gem, 0, 1, 0, 0, false) : null,
        });
        ItemMetadata weapon = TestGameSession.Metadata(Weapon, slot: EquipSlot.RH, type: 1, slotMax: 1) with {
            ClientOption = new ItemMetadataClientOption(WeaponConstant, 0, 1, 0, 0, false),
        };
        long weaponUid = test.Store(weapon).Uid;
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        FieldManager field = session.Field!;
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(System.Guid.NewGuid().ToString()).Options));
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

        Item item = session.Item.Inventory.Get(weaponUid)!;
        item.Stats = new ItemStats();
        item.Stats[ItemStats.Type.Constant].Basic[BasicAttribute.MinWeaponAtk] = new BasicOption(1000);
        item.Stats[ItemStats.Type.Constant].Basic[BasicAttribute.MaxWeaponAtk] = new BasicOption(1200);
        var gemStats = new ItemStats();
        if (basicGem) {
            gemStats[ItemStats.Type.Constant].Basic[BasicAttribute.MinWeaponAtk] = new BasicOption(0.032f);
            gemStats[ItemStats.Type.Constant].Basic[BasicAttribute.MaxWeaponAtk] = new BasicOption(0.032f);
        } else {
            gemStats[ItemStats.Type.Constant].Special[WapRate] = new SpecialOption(5);
        }
        item.Socket = new ItemSocket(1, [new ItemGemstone(Gem, stats: gemStats)]);
        Assert.That(session.Item.Equips.Equip(weaponUid, EquipSlot.RH, isSkin: false), Is.True);
    }

    [Test]
    public void ASocketedWapRateGem_AddsAWeaponAttackRate() {
        Start(clientGem: true);
        Assert.Multiple(() => {
            Assert.That(Player.Stats.Values[BasicAttribute.MinWeaponAtk].Rate, Is.EqualTo(0.005f).Within(1e-6f));
            Assert.That(Player.Stats.Values[BasicAttribute.MaxWeaponAtk].Rate, Is.EqualTo(0.005f).Within(1e-6f));
            Assert.That(Player.Stats.Values[SpecialAttribute.GearDropRate].Total, Is.Zero, "not the server's id 6");
        });
    }

    // A gem whose options are the server pack's keeps the server's meaning of its special ids.
    [Test]
    public void AServerGem_KeepsTheServersMeaning() {
        Start(clientGem: false);
        Assert.Multiple(() => {
            Assert.That(Player.Stats.Values[BasicAttribute.MinWeaponAtk].Rate, Is.Zero);
            Assert.That(Player.Stats.Values[SpecialAttribute.GearDropRate].Total, Is.EqualTo(5));
        });
    }

    // The global data's gems name the two weapon attack stats with a rate (0.032 for 40220122). In global mode it adds as
    // a rate; in KMS mode a server pack's gem adds its thousandths as before.
    [Test]
    public void AGlobalWeaponAttackGem_AddsARateInGlobalMode() {
        Start(clientGem: false, basicGem: true);
        Stat min = Player.Stats.Values[BasicAttribute.MinWeaponAtk], max = Player.Stats.Values[BasicAttribute.MaxWeaponAtk];
        bool global = ClientVersion.IsGms2;
        Assert.Multiple(() => {
            Assert.That(min.Rate, Is.EqualTo(global ? 0.032f : 0f).Within(1e-6f));
            Assert.That(max.Rate, Is.EqualTo(global ? 0.032f : 0f).Within(1e-6f));
            Assert.That((min.Total, max.Total), Is.EqualTo(global ? (1032L, 1238L) : (1032L, 1232L)));
        });
    }

    [Test]
    public void TryClientSpecial_GivesTheClientsStat() {
        Assert.That(ClientStatNames.TryClientSpecial(6, out IReadOnlyList<BasicAttribute> wapRate, out bool wapIsRate), Is.True);
        Assert.That(wapRate, Is.EqualTo(new[] { BasicAttribute.MinWeaponAtk, BasicAttribute.MaxWeaponAtk }));
        Assert.That(wapIsRate, Is.True);

        Assert.That(ClientStatNames.TryClientSpecial(152, out IReadOnlyList<BasicAttribute> str, out bool strIsRate), Is.True);
        Assert.That(str, Is.EqualTo(new[] { BasicAttribute.Strength }));
        Assert.That(strIsRate, Is.False);

        Assert.That(ClientStatNames.TryClientSpecial(10, out IReadOnlyList<BasicAttribute> conversion, out bool _), Is.True, "atpToBap");
        Assert.That(conversion, Is.Empty, "a conversion is no item stat");

        // defensive_damageV reads the same on items as on additional effects: the resistance value pair.
        Assert.That(ClientStatNames.TryClientSpecial(171, out IReadOnlyList<BasicAttribute> res, out bool resIsRate), Is.True, "defensive_damageV");
        Assert.That(res, Is.EqualTo(new[] { BasicAttribute.PhysicalRes, BasicAttribute.MagicalRes }));
        Assert.That(resIsRate, Is.False);

        Assert.That(ClientStatNames.TryClientSpecial(7, out IReadOnlyList<BasicAttribute> same, out bool _), Is.False, "7 means the same on both");
        Assert.That(same, Is.Empty);
    }
}
