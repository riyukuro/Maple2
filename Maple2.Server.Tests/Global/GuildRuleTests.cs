using System.Collections.Generic;
using Maple2.Model.Error;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Global;

// The guild rules with the rows of the global client's own tables (guildbuff.xml, guildproperty.xml, guildhouse.xml,
// guildnpc.xml): the prices and limits its guild window shows are the ones the server asks for.
public class GuildRuleTests {
    private const long Day = 86400;
    private static readonly GuildTable.Buff Attack1 = new(110000113, 1, 1, 20000000, 0, 10080);
    private static readonly GuildTable.Buff Attack2 = new(110000113, 2, 5, 30000000, 30000000, 10080);
    private static readonly GuildTable.Buff Personal1 = new(110000117, 1, 1, 100000, 0, 60);
    private static readonly GuildTable.Buff Personal2 = new(110000117, 2, 3, 120000, 20000000, 60);
    private static readonly GuildTable.House House1 = new(66100001, 1, 0, 0, [1, 2, 3, 5, 14]);
    private static readonly GuildTable.House House2 = new(66100002, 6, 50000000, 10000000, [1, 2, 3, 5, 6, 14, 15]);
    private static readonly GuildTable.Npc Goods2 = new(default, 2, 7, 2, 30000000);

    private static readonly Dictionary<short, GuildTable.Property> Levels = new() {
        [1] = Level(1, 10000, 60, 20000000, 10),
        [2] = Level(2, 30000, 60, 50000000, 10),
        [3] = Level(3, 70000, 60, 50000000, 10),
        [4] = Level(4, 140000, 70, 50000000, 10),
        [15] = Level(15, 4350000, 100, 1000000000, 50),
    };

    private static GuildTable.Property Level(short level, int experience, byte capacity, long fundMax, int donateMax) =>
        new(level, experience, capacity, fundMax, donateMax, 80, 4000, 2000, 150, 10000, 2000000, 400000, 30000, 5, 1, 8, 1, 30, 15);

    [TestCase(0, 60)]
    [TestCase(69999, 60)]
    [TestCase(70000, 70)]
    [TestCase(140000, 100)]
    public void TheMemberLimitComesFromTheGuildLevel(int experience, int capacity) {
        Assert.That(GuildRules.PropertyAt(Levels, experience)!.Capacity, Is.EqualTo(capacity));
    }

    [Test]
    public void AGuildBuffCostsItsFundPrice_AndOnlyTheMasterUsesIt() {
        const long now = 1700000000;
        Assert.Multiple(() => {
            Assert.That(GuildRules.CheckUseSkill(true, 1, Attack1, 1, 20000000, 0, now), Is.EqualTo(GuildError.none));
            Assert.That(GuildRules.CheckUseSkill(true, 1, Attack1, 1, 19999999, 0, now), Is.EqualTo(GuildError.s_guild_err_not_enough_guild_fund));
            Assert.That(GuildRules.CheckUseSkill(false, 1, Attack1, 1, 20000000, 0, now), Is.EqualTo(GuildError.s_guild_err_no_master));
            Assert.That(GuildRules.CheckUseSkill(true, 1, Attack2, 4, 30000000, 0, now), Is.EqualTo(GuildError.s_guild_err_not_enough_guild_level));
            Assert.That(GuildRules.CheckUseSkill(true, 1, Attack1, 1, 20000000, now - 60, now), Is.EqualTo(GuildError.s_guild_err_cannot_use_skill), "it still runs");
            Assert.That(GuildRules.CheckUseSkill(true, 1, Attack1, 1, 10000000, 0, now, 5000), Is.EqualTo(GuildError.none), "half price sale");
        });
    }

    [Test]
    public void APersonalBuffTakesItsMesoPrice() {
        Assert.Multiple(() => {
            Assert.That(GuildRules.PersonalSkillCharge(10001, Personal1, 1, 100000, false, out long charge), Is.EqualTo(GuildError.none));
            Assert.That(charge, Is.EqualTo(100000));
            Assert.That(GuildRules.PersonalSkillCharge(10001, Personal1, 1, 99999, false, out charge), Is.EqualTo(GuildError.s_guild_err_no_money));
            Assert.That(charge, Is.Zero);
            Assert.That(GuildRules.PersonalSkillCharge(10001, Personal2, 2, 120000, false, out charge), Is.EqualTo(GuildError.s_guild_err_not_enough_guild_level));
            Assert.That(charge, Is.Zero);
            Assert.That(GuildRules.PersonalSkillCharge(10001, Personal1, 1, 100000, true, out charge), Is.EqualTo(GuildError.s_guild_err_cannot_use_skill));
            Assert.That(charge, Is.Zero);
        });
    }

    [Test]
    public void AnUpgradeCostsItsFundPrice_AndOnlyTheMasterBuysIt() {
        Assert.Multiple(() => {
            Assert.That(GuildRules.CheckUpgradeSkill(true, 1, Attack1, Attack2, 5, 30000000), Is.EqualTo(GuildError.none));
            Assert.That(GuildRules.CheckUpgradeSkill(true, 1, Attack1, Attack2, 5, 29999999), Is.EqualTo(GuildError.s_guild_err_not_enough_guild_fund));
            Assert.That(GuildRules.CheckUpgradeSkill(true, 1, Attack1, Attack2, 4, 30000000), Is.EqualTo(GuildError.s_guild_err_not_enough_guild_level));
            Assert.That(GuildRules.CheckUpgradeSkill(false, 1, Attack1, Attack2, 5, 30000000), Is.EqualTo(GuildError.s_guild_err_no_master));
            Assert.That(GuildRules.CheckUpgradeHouse(true, House2, 6, 50000000), Is.EqualTo(GuildError.none));
            Assert.That(GuildRules.CheckUpgradeHouse(true, House2, 6, 49999999), Is.EqualTo(GuildError.s_guild_err_not_enough_guild_fund));
            Assert.That(GuildRules.CheckUpgradeHouse(false, House2, 6, 50000000), Is.EqualTo(GuildError.s_guild_err_no_master));
            Assert.That(GuildRules.CheckChangeHouseTheme(true, House2, 1, 2, 10000000), Is.EqualTo(GuildError.none));
            Assert.That(GuildRules.CheckChangeHouseTheme(true, House2, 1, 2, 9999999), Is.EqualTo(GuildError.s_guild_err_not_enough_guild_fund));
            Assert.That(GuildRules.CheckChangeHouseTheme(false, House1, 1, 2, 0), Is.EqualTo(GuildError.s_guild_err_no_master));
            Assert.That(GuildRules.CheckUpgradeNpc(true, Goods2, 7, 2, 30000000), Is.EqualTo(GuildError.none));
            Assert.That(GuildRules.CheckUpgradeNpc(true, Goods2, 7, 1, 30000000), Is.EqualTo(GuildError.s_guild_err_not_enough_guild_level));
            Assert.That(GuildRules.CheckUpgradeNpc(true, Goods2, 7, 2, 29999999), Is.EqualTo(GuildError.s_guild_err_not_enough_guild_fund));
        });
    }

    // Ten donations of 10000 a day at level 1, none on the day of joining, none over the level's fund.
    [TestCase(10, 0, 0, true)]
    [TestCase(11, 0, 0, false)]
    [TestCase(1, 10, 0, false)]
    [TestCase(1, 9, 19990000, true)]
    [TestCase(1, 0, 19990001, false)]
    [TestCase(0, 0, 0, false)]
    [TestCase(-1, 0, 0, false)]
    public void ADonationStaysUnderTheLevelsLimits(int count, int today, long funds, bool allowed) {
        const long dayStart = 1700006400;
        GuildTable.Property level = Levels[1];
        Assert.That(GuildRules.CanDonate(count, dayStart - Day, dayStart, today, level.DonateMax, funds, count * 10000L, level.FundMax), Is.EqualTo(allowed));
        Assert.That(GuildRules.CanDonate(count, dayStart, dayStart, today, level.DonateMax, funds, count * 10000L, level.FundMax), Is.False, "joined today");
    }
}
