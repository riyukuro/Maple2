using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

public class SkillCastRulesTests {
    private static AdditionalEffectMetadataProperty Property(int duration, int interval, BuffDotCondition condition) {
        return new AdditionalEffectMetadataProperty(BuffType.Buff, BuffSubType.Status, BuffCategory.None, BuffEventType.None, 0,
            duration, interval, 0, 1, false, false, false, false, false, false, false, 0, 0, 0, 0, 0,
            BuffKeepCondition.TimerDuration, BuffResetCondition.ResetEndTick, condition, 0);
    }

    private static int Procs(int duration, int interval, BuffDotCondition condition = BuffDotCondition.Default) {
        AdditionalEffectMetadataProperty property = Property(duration, interval, condition);
        // The buff's own interval: one past the duration when the data has none.
        long intervalTick = interval > 0 ? interval : duration + 1000;
        return Buff.ProcLimit(property, duration, intervalTick);
    }

    [Test]
    public void InstantEffectProcsOnce() {
        // A potion: 100 ms long, 100 ms interval.
        Assert.That(Procs(100, 100), Is.EqualTo(1));
        Assert.That(Procs(200, 150), Is.EqualTo(1));
        Assert.That(Procs(100, 0), Is.EqualTo(1));
        Assert.That(Procs(0, 100), Is.EqualTo(1));
    }

    [Test]
    public void DotProcsDurationOverInterval() {
        Assert.That(Procs(8000, 1000), Is.EqualTo(8));
        Assert.That(Procs(4000, 1000), Is.EqualTo(4));
        Assert.That(Procs(11000, 1000), Is.EqualTo(11));
        Assert.That(Procs(25000, 1500), Is.EqualTo(16));
    }

    [Test]
    public void ProcsStopAtTheLimit() {
        // The ticks of an 8 s dot with a 1 s interval: 0 to 7 s; the tick at 8 s, still inside the end tick, is not made.
        AdditionalEffectMetadataProperty property = Property(8000, 1000, BuffDotCondition.Default);
        long start = 10_000, end = start + 8000;
        long next = Buff.FirstProcTick(property, start, 1000);
        int count = 0;
        long last = 0;
        while (true) {
            last = next;
            count++;
            next += 1000;
            if (next > end || count >= Buff.ProcLimit(property, end - start, 1000)) {
                break;
            }
        }
        Assert.That(count, Is.EqualTo(8));
        Assert.That(last, Is.EqualTo(start + 7000));
    }

    [Test]
    public void OnIntervalBuffHasNoCountLimit() {
        // A herb, 28 s with a 1 s interval, first tick after one interval: its 28 ticks end with the end tick.
        Assert.That(Procs(28000, 1000, BuffDotCondition.OnInterval), Is.EqualTo(int.MaxValue));
    }

    [Test]
    public void DeadCastNeedsAllowDead() {
        Assert.That(SkillCastRules.RefusedDead(true, false), Is.True);
        Assert.That(SkillCastRules.RefusedDead(true, true), Is.False);
        Assert.That(SkillCastRules.RefusedDead(false, false), Is.False);
    }

    [Test]
    public void OwnCooldownRefusesUntilSlack() {
        // Used at 0 with a 5 s cooldown.
        SkillCooldown[] cooldowns = [new SkillCooldown(90000036, 1) { EndTick = 5000, GroupId = 90000001 }];
        Assert.That(SkillCastRules.BlockingCooldown(cooldowns, 90000036, 90000001, 2000), Is.SameAs(cooldowns[0]));
        Assert.That(SkillCastRules.BlockingCooldown(cooldowns, 90000036, 90000001, 3499), Is.SameAs(cooldowns[0]));
        Assert.That(SkillCastRules.BlockingCooldown(cooldowns, 90000036, 90000001, 3500), Is.Null);
        Assert.That(SkillCastRules.BlockingCooldown(cooldowns, 90000036, 90000001, 4000), Is.Null);
        Assert.That(SkillCastRules.BlockingCooldown(cooldowns, 90000036, 90000001, 6000), Is.Null);
    }

    [Test]
    public void GroupCooldownIsShared() {
        SkillCooldown[] cooldowns = [
            new SkillCooldown(90000032, 1) { EndTick = 5000, GroupId = 90000001 },
            new SkillCooldown(90000038, 1) { EndTick = 9000, GroupId = 0 },
        ];
        // Another potion of the group is refused; a herb (no group) and a skill of another group are not.
        Assert.That(SkillCastRules.BlockingCooldown(cooldowns, 90000036, 90000001, 1000), Is.SameAs(cooldowns[0]));
        Assert.That(SkillCastRules.BlockingCooldown(cooldowns, 90000039, 0, 1000), Is.Null);
        Assert.That(SkillCastRules.BlockingCooldown(cooldowns, 90000010, 90000005, 1000), Is.Null);
        Assert.That(SkillCastRules.BlockingCooldown(cooldowns, 90000038, 0, 1000), Is.SameAs(cooldowns[1]));
    }

    [Test]
    public void LatestBlockingCooldownIsReported() {
        SkillCooldown[] cooldowns = [
            new SkillCooldown(90000032, 1) { EndTick = 5000, GroupId = 90000001 },
            new SkillCooldown(90000033, 1) { EndTick = 7000, GroupId = 90000001 },
        ];
        Assert.That(SkillCastRules.BlockingCooldown(cooldowns, 90000032, 90000001, 1000), Is.SameAs(cooldowns[1]));
    }

    [Test]
    public void ItemIsTakenOncePerCast() {
        Assert.That(SkillCastRules.ConsumesItem(true, 5, false), Is.True);
        Assert.That(SkillCastRules.ConsumesItem(true, 5, true), Is.False);
        Assert.That(SkillCastRules.ConsumesItem(false, 5, false), Is.False);
    }

    // Candy (94000001, main type 18), master snare (94000005, 19) and snare (93000001, 17) carry no useItem, yet
    // each cast takes one of the stack; 14 (an emotion) takes none.
    [Test]
    public void PetTamingCast_TakesItsItem() {
        Assert.That(SkillCastRules.ConsumesItem(false, 18, false), Is.True);
        Assert.That(SkillCastRules.ConsumesItem(false, 19, false), Is.True);
        Assert.That(SkillCastRules.ConsumesItem(false, 17, false), Is.True);
        Assert.That(SkillCastRules.ConsumesItem(false, 17, true), Is.False);
        Assert.That(SkillCastRules.ConsumesItem(false, 14, false), Is.False);
    }

    [Test]
    public void ResistanceMatchesTheAttackStat() {
        Assert.That(SkillCastRules.ResistanceOf(BasicAttribute.PhysicalAtk), Is.EqualTo(BasicAttribute.PhysicalRes));
        Assert.That(SkillCastRules.ResistanceOf(BasicAttribute.MagicalAtk), Is.EqualTo(BasicAttribute.MagicalRes));
    }

    [Test]
    public void LongCooldownTakesACastHalfASecondEarly() {
        Assert.That(SkillCastRules.RequiredGap(8000), Is.EqualTo(7500));
        Assert.That(SkillCastRules.RequiredGap(1000), Is.EqualTo(500));
        Assert.That(SkillCastRules.RequiredGap(0), Is.EqualTo(0));
        SkillCastRules.LastCast[] casts = [new SkillCastRules.LastCast(10900061, 0, 8000, 100_000, 50_000)];
        Assert.That(SkillCastRules.CooldownRefuses(casts, 10900061, 0, 57_499, 107_499), Is.True);
        Assert.That(SkillCastRules.CooldownRefuses(casts, 10900061, 0, 57_500, 107_500), Is.False);
        Assert.That(SkillCastRules.CooldownRefuses(casts, 10900061, 0, 58_000, 108_000), Is.False);
        // Another skill without a group is not held back.
        Assert.That(SkillCastRules.CooldownRefuses(casts, 10900081, 0, 50_100, 100_100), Is.False);
    }

    [Test]
    public void ShortCooldownTakesThreeQuarters() {
        Assert.That(SkillCastRules.RequiredGap(800), Is.EqualTo(600));
        Assert.That(SkillCastRules.RequiredGap(400), Is.EqualTo(300));
        SkillCastRules.LastCast[] casts = [new SkillCastRules.LastCast(10900001, 0, 800, 100_000, 50_000)];
        Assert.That(SkillCastRules.CooldownRefuses(casts, 10900001, 0, 50_599, 100_599), Is.True);
        Assert.That(SkillCastRules.CooldownRefuses(casts, 10900001, 0, 50_600, 100_600), Is.False);
        // The attack speed cuts a short cooldown: 450 ms at 100 needs 337 ms, at 140 it needs 241 ms.
        Assert.That(SkillCastRules.RequiredGap(450), Is.EqualTo(337));
        Assert.That(SkillCastRules.RequiredGap(450, 140), Is.EqualTo(241));
        Assert.That(SkillCastRules.RequiredGap(450, 50), Is.EqualTo(675), "50 plays the motion at half speed");
        Assert.That(SkillCastRules.RequiredGap(450, SkillCastRules.MotionAttackSpeed(false, 200, null)), Is.EqualTo(225), "200 is capped at 1.5");
        Assert.That(SkillCastRules.RequiredGap(8000, 140), Is.EqualTo(7500), "1 s or more is not cut");
        Assert.That(SkillCastRules.RequiredGap(10_000, 150, shown: false), Is.EqualTo(6166), "one not shown runs at the motion's speed");
        Assert.That(SkillCastRules.RequiredGap(10_000, 100, shown: false), Is.EqualTo(9500));
        Assert.That(SkillCastRules.RequiredGap(10_000, 150, 1f, SkillCastRules.UnscaledMoveType, shown: false), Is.EqualTo(9500));
        // 10500001 (0.45 s, motion speed 1): the client's cooldown is 450 ms at 100 and 412 ms at 109.
        Assert.That(SkillCastRules.RequiredGap(450, 100), Is.EqualTo(337));
        Assert.That(SkillCastRules.RequiredGap(450, 109), Is.EqualTo(309));
        SkillCastRules.LastCast[] at109 = [new SkillCastRules.LastCast(10500001, 0, 450, 100_000, 50_000, 109)];
        Assert.That(SkillCastRules.CooldownRefuses(at109, 10500001, 0, 50_412, 100_412, 109), Is.False, "the client's own cooldown end");
        Assert.That(SkillCastRules.CooldownRefuses(at109, 10500001, 0, 50_309, 100_309, 109), Is.False);
        Assert.That(SkillCastRules.CooldownRefuses(at109, 10500001, 0, 50_308, 100_308, 109), Is.True);
        // The cast motion's own speed cuts it too: 0.25 s at motion speed 1.5 is 166 ms in the client.
        Assert.That(SkillCastRules.RequiredGap(250, 100, 1.5f), Is.EqualTo(125));
        Assert.That(SkillCastRules.RequiredGap(250, 109, 1.5f), Is.EqualTo(114));
        Assert.That(SkillCastRules.RequiredGap(450, 100, 0.8f), Is.EqualTo(421), "a slower motion lengthens it");
        Assert.That(SkillCastRules.RequiredGap(450, 140, 1f, SkillCastRules.UnscaledMoveType), Is.EqualTo(337), "move type 3: the motion's own speed only");
        SkillCastRules.LastCast[] quick = [new SkillCastRules.LastCast(10500173, 0, 250, 100_000, 50_000, 100, 1.5f)];
        Assert.That(SkillCastRules.CooldownRefuses(quick, 10500173, 0, 50_166, 100_166), Is.False);
        Assert.That(SkillCastRules.CooldownRefuses(quick, 10500173, 0, 50_124, 100_124), Is.True);
        SkillCastRules.LastCast[] strafe = [new SkillCastRules.LastCast(10500001, 0, 450, 100_000, 50_000)];
        Assert.That(SkillCastRules.CooldownRefuses(strafe, 10500001, 0, 50_300, 100_300), Is.True);
        Assert.That(SkillCastRules.CooldownRefuses(strafe, 10500001, 0, 50_300, 100_300, 140), Is.False);
        // The attack speed fell since the last cast: the higher one counts.
        SkillCastRules.LastCast[] fast = [new SkillCastRules.LastCast(10500001, 0, 450, 100_000, 50_000, 140)];
        Assert.That(SkillCastRules.CooldownRefuses(fast, 10500001, 0, 50_300, 100_300), Is.False);
    }

    [Test]
    public void CooldownIsNotShortenedByTheClientTick() {
        // Cooldown 8 s, taken from 7.5 s on. The client's tick says 8 s, the arrivals 1 s apart: 6.5 s early.
        SkillCastRules.LastCast[] casts = [new SkillCastRules.LastCast(10900061, 0, 8000, 100_000, 50_000)];
        Assert.That(SkillCastRules.CooldownShortfall(casts, 10900061, 0, 58_000, 101_000), Is.EqualTo(6500));
        Assert.That(SkillCastRules.CooldownRefuses(casts, 10900061, 0, 58_000, 101_000), Is.True);
        // Arrivals 7.2 s apart: 300 ms early, for the lag budget.
        Assert.That(SkillCastRules.CooldownShortfall(casts, 10900061, 0, 58_000, 107_200), Is.EqualTo(300));
        // The ticks closer than that (a time sync answer held up): the same.
        Assert.That(SkillCastRules.CooldownShortfall(casts, 10900061, 0, 55_500, 107_200), Is.EqualTo(300));
        // More than 2 s closer.
        Assert.That(SkillCastRules.CooldownShortfall(casts, 10900061, 0, 55_499, 107_200), Is.EqualTo(SkillCastRules.ClientRefused));
        // Long enough by the arrivals: taken whatever the tick says.
        Assert.That(SkillCastRules.CooldownShortfall(casts, 10900061, 0, 57_000, 107_500), Is.EqualTo(0));
        Assert.That(SkillCastRules.CooldownShortfall(casts, 10900062, 0, 50_001, 100_001), Is.EqualTo(0), "another skill");
    }

    [Test]
    public void CooldownGroupHoldsBackItsOtherSkills() {
        SkillCastRules.LastCast[] casts = [new SkillCastRules.LastCast(10300021, 77, 6000, 100_000, 50_000)];
        Assert.That(SkillCastRules.CooldownRefuses(casts, 10300031, 77, 52_000, 102_000), Is.True);
        Assert.That(SkillCastRules.CooldownRefuses(casts, 10300031, 77, 55_500, 105_500), Is.False);
        Assert.That(SkillCastRules.CooldownRefuses(casts, 10300031, 78, 52_000, 102_000), Is.False);
        Assert.That(SkillCastRules.CooldownRefuses([], 10300031, 77, 52_000, 102_000), Is.False);
    }

    [Test]
    public void JobSkillsAreTheTreeAndTheJobIds() {
        Assert.That(SkillCastRules.IsJobSkill(10900061, false), Is.True);
        Assert.That(SkillCastRules.IsJobSkill(1000001, true), Is.True);
        Assert.That(SkillCastRules.IsJobSkill(90000036, false), Is.False);
        Assert.That(SkillCastRules.IsJobSkill(12000001, false), Is.False);
    }

    [Test]
    public void OnlyAHeldSkillPaysAtASync() {
        Assert.That(SkillCastRules.SyncPays(true), Is.True);
        Assert.That(SkillCastRules.SyncPays(false), Is.False);
    }

    [Test]
    public void SpiritCostTakesInvokesAndBuffRates() {
        Assert.That(SkillCastRules.SpiritCost(40, 0, 0f, 0f), Is.EqualTo(40));
        // Cost invokes: a flat value and a rate of the full cost.
        Assert.That(SkillCastRules.SpiritCost(40, 5, 0.25f, 0f), Is.EqualTo(25));
        // A buff's consume rate: -1 makes the cast free, -0.5 halves it, 0.5 adds half.
        Assert.That(SkillCastRules.SpiritCost(40, 0, 0f, -1f), Is.EqualTo(0));
        Assert.That(SkillCastRules.SpiritCost(40, 0, 0f, -0.5f), Is.EqualTo(20));
        Assert.That(SkillCastRules.SpiritCost(40, 0, 0f, 0.5f), Is.EqualTo(60));
        Assert.That(SkillCastRules.SpiritCost(15, 0, 0f, -0.7f), Is.EqualTo(4));
        Assert.That(SkillCastRules.SpiritCost(40, 0, 0.5f, -1f), Is.EqualTo(0));
        Assert.That(SkillCastRules.SpiritCost(10, 30, 0f, 0f), Is.EqualTo(0));
    }

    // Any one weapon row fits: a hand of 0 is any weapon (or none), else the subtype held there.
    [Test]
    public void WeaponConditionNeedsOneRowToFit() {
        (int, int)[] bowOrKnifeDagger = [(0, 30), (41, 33)];
        Assert.That(SkillCastRules.WeaponRefuses([], 0, 0), Is.False);
        Assert.That(SkillCastRules.WeaponRefuses(bowOrKnifeDagger, 0, 30), Is.False);
        Assert.That(SkillCastRules.WeaponRefuses(bowOrKnifeDagger, 41, 30), Is.False);
        Assert.That(SkillCastRules.WeaponRefuses(bowOrKnifeDagger, 41, 33), Is.False);
        Assert.That(SkillCastRules.WeaponRefuses(bowOrKnifeDagger, 0, 33), Is.True);
        Assert.That(SkillCastRules.WeaponRefuses(bowOrKnifeDagger, 0, 0), Is.True);
        Assert.That(SkillCastRules.WeaponRefuses([(41, 0)], 41, 0), Is.False);
        Assert.That(SkillCastRules.WeaponRefuses([(41, 0)], 0, 30), Is.True);
    }

    // A buff that disables the right hand's slot (5) keeps the rows that need a right hand weapon from fitting, the left
    // hand's (4) those that need a left hand one (skillslot.cpp:3285-3293); another row still fits. The data's one such
    // buff, 90051242 (20 s, cleared on entering a PvP zone), disables slot 3 (the face decal): no row changes.
    [Test]
    public void ADisabledHandSlotKeepsTheRowsThatNeedThatHandFromFitting() {
        (int, int)[] anyMace = [(0, 30)];
        (int, int)[] maceOrShield = [(0, 30), (41, 0)];
        Assert.Multiple(() => {
            Assert.That(SkillCastRules.WeaponRefuses(anyMace, 41, 30, 0), Is.False);
            Assert.That(SkillCastRules.WeaponRefuses(anyMace, 41, 30, 3), Is.False);
            Assert.That(SkillCastRules.WeaponRefuses(anyMace, 41, 30, 4), Is.False);
            Assert.That(SkillCastRules.WeaponRefuses(anyMace, 41, 30, 5), Is.True);
            Assert.That(SkillCastRules.WeaponRefuses([(41, 0)], 41, 30, 4), Is.True);
            Assert.That(SkillCastRules.WeaponRefuses([(41, 0)], 41, 30, 5), Is.False);
            Assert.That(SkillCastRules.WeaponRefuses(maceOrShield, 41, 30, 5), Is.False);
            Assert.That(SkillCastRules.WeaponRefuses(maceOrShield, 0, 30, 5), Is.True);
            Assert.That(SkillCastRules.WeaponRefuses([(0, 0)], 41, 30, 5), Is.False);
        });
    }

    // The slot of the enabled buffs held that are not suspended; a buff without one leaves it.
    [Test]
    public void TheDisabledSlotIsAnEnabledBuffs() {
        AdditionalEffectMetadata Slot(int id, int slot) => DisabledBuffTests.Effect(id, property: DisabledBuffTests.Property with { ItemSlotDisable = slot });
        Assert.Multiple(() => {
            Assert.That(BuffManager.ItemSlotDisable([DisabledBuffTests.Held(Slot(1, 5), true), DisabledBuffTests.Held(Slot(2, 0), true)]), Is.EqualTo(5));
            Assert.That(BuffManager.ItemSlotDisable([DisabledBuffTests.Held(Slot(1, 5), false)]), Is.EqualTo(0));
            Assert.That(BuffManager.ItemSlotDisable([DisabledBuffTests.Held(Slot(1, 4), true, suspended: true)]), Is.EqualTo(0));
            Assert.That(BuffManager.ItemSlotDisable([]), Is.EqualTo(0));
        });
    }

    // Rows of the client's table/weaponaction.xml.
    private const string WeaponActions = """
        <ms2>
          <allowWeapon rh="30" lh="0" />
          <allowWeapon rh="32" lh="41" />
          <allowWeapon rh="32" lh="31" />
          <weapon rh="0" lh="0" normalAttack="00000001" actionprefix="" />
          <weapon rh="30" lh="0" normalAttack="00100001" actionprefix="Blunt_" />
          <weapon rh="30" lh="41" normalAttack="00100001" actionprefix="Blunt_" />
          <weapon rh="32" lh="0" normalAttack="00200001" actionprefix="Sword_" />
          <weapon rh="32" lh="41" normalAttack="00200001" actionprefix="Sword_" />
          <weapon rh="51" lh="0" normalAttack="00600001" actionprefix="Bow_" />
        </ms2>
        """;

    private static WeaponActionTable ReadWeaponActions() {
        var document = new XmlDocument();
        document.LoadXml(WeaponActions);
        return TableMapper.ReadWeaponAction(document);
    }

    [Test]
    public void WeaponActionTableReadsTheClientRows() {
        WeaponActionTable table = ReadWeaponActions();
        Assert.That(table.Actions, Has.Count.EqualTo(6));
        Assert.That(table.Actions[1], Is.EqualTo(new WeaponActionTable.Action(30, 0, 100001)));
        // A later row of the same right hand replaces the earlier one.
        Assert.That(table.Allows[32], Is.EqualTo(new[] { 31 }));
        Assert.That(table.Allows[30], Is.EqualTo(new[] { 0 }));
    }

    // PC::UpdateWeaponAction: a left hand the table does not allow with the right is dropped, a right hand with
    // no allow row takes any left hand, and a pair with no action row holds no action.
    [Test]
    public void WeaponActionHeldDropsTheLeftHand() {
        WeaponActionTable table = ReadWeaponActions();
        Assert.That(table.IsAllowed(30, 41), Is.False);
        Assert.That(table.IsAllowed(30, 0), Is.True);
        Assert.That(table.IsAllowed(51, 41), Is.True);
        Assert.That(table.Held(30, 41), Is.EqualTo(new WeaponActionTable.Action(30, 0, 100001)));
        // 32 allows only 31 (the later row), so 41 is dropped; 31 is allowed but has no action row.
        Assert.That(table.Held(32, 41)?.LeftHand, Is.EqualTo(0));
        Assert.That(table.Held(32, 31), Is.Null);
        Assert.That(table.Held(51, 41), Is.Null);
        Assert.That(table.Held(51, 0)?.RightHand, Is.EqualTo(51));
        Assert.That(table.Held(0, 0), Is.Not.Null);
    }

    // A skill with weapon rows is refused when no action is held; otherwise the rows are matched on the action's hands.
    [Test]
    public void WeaponConditionOnTheHeldAction() {
        WeaponActionTable table = ReadWeaponActions();
        (int, int)[] maceAndShield = [(41, 30)];
        (int, int)[] anyMace = [(0, 30)];
        Assert.That(SkillCastRules.WeaponRefuses(anyMace, table.Held(30, 41)), Is.False);
        // The table drops the mace's left hand, so a row that needs it does not fit.
        Assert.That(SkillCastRules.WeaponRefuses(maceAndShield, table.Held(30, 41)), Is.True);
        Assert.That(SkillCastRules.WeaponRefuses([(0, 51)], table.Held(51, 41)), Is.True);
        Assert.That(SkillCastRules.WeaponRefuses([(0, 51)], table.Held(51, 0)), Is.False);
        // No weapon rows: no check, even with no action.
        Assert.That(SkillCastRules.WeaponRefuses([], null), Is.False);
    }

    // An item the character cannot use counts as none; a two-handed weapon in both hands leaves the left empty.
    [Test]
    public void HandTypesOfUnusableAndTwoHandedItems() {
        Assert.That(SkillCastRules.HandTypes(30, 1, true, 41, 2, true), Is.EqualTo((30, 41)));
        Assert.That(SkillCastRules.HandTypes(30, 1, false, 41, 2, true), Is.EqualTo((0, 41)));
        Assert.That(SkillCastRules.HandTypes(30, 1, true, 41, 2, false), Is.EqualTo((30, 0)));
        Assert.That(SkillCastRules.HandTypes(51, 1, true, 51, 1, true), Is.EqualTo((51, 0)));
        Assert.That(SkillCastRules.HandTypes(0, 0, true, 0, 0, true), Is.EqualTo((0, 0)));
    }

    // The threshold, after the spirit cost reductions, is met with that much spirit; 0 is no threshold.
    [TestCase(20, 20, false)]
    [TestCase(20, 19, true)]
    [TestCase(60, 0, true)]
    [TestCase(0, 0, false)]
    public void SpiritThresholdNeedsThatMuchSpirit(long reducedThreshold, long spirit, bool expected) {
        Assert.That(SkillCastRules.SpiritThresholdRefuses(reducedThreshold, spirit), Is.EqualTo(expected));
        Assert.That(SkillCastRules.SpiritThresholdRefuses(SkillCastRules.SpiritCost(40, 0, 0f, -0.5f), 19), Is.True);
    }

    [Test]
    public void BuffListDisablesOnlyItsSkills() {
        int[]?[] held = [null, [11000101, 11000121], []];
        Assert.That(SkillCastRules.DisabledByBuff(held, 11000121), Is.True);
        Assert.That(SkillCastRules.DisabledByBuff(held, 11000122), Is.False);
        Assert.That(SkillCastRules.DisabledByBuff([], 11000121), Is.False);
    }

    [Test]
    public void SkillOfNamedFieldsIsCastOnlyThere() {
        Assert.That(SkillCastRules.MapRefuses([], 2000001), Is.False);
        Assert.That(SkillCastRules.MapRefuses([0], 2000001), Is.False);
        Assert.That(SkillCastRules.MapRefuses([2000001, 2000002], 2000002), Is.False);
        Assert.That(SkillCastRules.MapRefuses([0, 2000001], 2000003), Is.True);
    }

    // KR 10100091 costs 40 EP; field 84000007's <ui> has useEPSkill="0", field 02000001's useEPSkill="1". The client
    // answers 3 for an EP skill on such a field whatever EP is held; a skill with no EP cost is cast there.
    [Test]
    public void SkillWithAnEpCostIsNotCastOnAFieldWithoutEpSkills() {
        Assert.Multiple(() => {
            Assert.That(SkillCastRules.EpFieldRefuses(false, 40), Is.True);
            Assert.That(SkillCastRules.EpFieldRefuses(true, 40), Is.False);
            Assert.That(SkillCastRules.EpFieldRefuses(false, 0), Is.False);
        });
    }

    // FUN_14176a8c0's begin condition answers, in the client's order; a later motion and skill 20000011 are not tested.
    // KR 100000003 has onlyShadowWorld, 81000081 and 90000837 onlyFlyableMap, 178 levels onlyBattleRidingState.
    [Test]
    public void ConditionRefusal_IsTheClientsAnswer() {
        int? Refusal(int skillId = 10100091, bool later = false, bool shadowOnly = false, bool onShadow = false, bool flyOnly = false, bool canFly = false,
            bool allowBattle = false, bool onlyBattle = false, bool battle = false, long hp = 100) =>
            SkillCastRules.ConditionRefusal(skillId, later, shadowOnly, onShadow, flyOnly, canFly, allowBattle, onlyBattle, battle, hp);
        Assert.Multiple(() => {
            Assert.That(Refusal(), Is.Null);
            Assert.That(Refusal(shadowOnly: true), Is.EqualTo(0x15));
            Assert.That(Refusal(shadowOnly: true, onShadow: true), Is.Null);
            Assert.That(Refusal(flyOnly: true), Is.EqualTo(0x16));
            Assert.That(Refusal(flyOnly: true, canFly: true), Is.Null);
            Assert.That(Refusal(battle: true), Is.EqualTo(0x19));
            Assert.That(Refusal(battle: true, allowBattle: true), Is.Null);
            Assert.That(Refusal(onlyBattle: true), Is.EqualTo(0x1a));
            Assert.That(Refusal(onlyBattle: true, battle: true, allowBattle: true), Is.Null);
            Assert.That(Refusal(hp: 0), Is.EqualTo(5));
            Assert.That(Refusal(hp: 1), Is.Null);
            Assert.That(Refusal(flyOnly: true, hp: 0), Is.EqualTo(0x16));
            Assert.That(Refusal(later: true, battle: true, hp: 0), Is.Null);
            Assert.That(Refusal(skillId: SkillCastRules.UncheckedCastSkill, flyOnly: true, battle: true, hp: 0), Is.Null);
        });
    }

    // FUN_14176a8c0's answer 0x1b: a skill a worn shard gives is not cast on a PvP field. KR 41000011 (a red shard)
    // gives skill 120010001 with no skillLevel; the other shards give none.
    [Test]
    public void LapenshardFieldRefuses_OnAPvpFieldOnly() {
        ItemMetadataSkill?[] worn = [null, new ItemMetadataSkill(120010001, 0, 0, 0)];
        bool Refuses(int skillId = 120010001, bool later = false, bool pvp = true, bool shut = false, ItemMetadataSkill?[]? shards = null) =>
            SkillCastRules.LapenshardFieldRefuses(skillId, later, pvp, shut, shards ?? worn);
        Assert.Multiple(() => {
            Assert.That(Refuses(), Is.True);
            Assert.That(Refuses(pvp: false), Is.False);
            Assert.That(Refuses(skillId: 10100091), Is.False);
            Assert.That(Refuses(shards: [null]), Is.False);
            Assert.That(Refuses(later: true), Is.False);
            Assert.That(Refuses(shut: true), Is.False);
        });
    }

    // JobSystemCli::vfunc_2 / vfunc_1: a shard's skill in no tree is cast only up to the highest worn grade of it
    // (KR 41000011 gives 120010001 with no skillLevel, so grade 1; 41000013 gives it at 3), with feature 0xd3 on and
    // content 0x5b open; a bag item giving it is the inventory path. Other skills are not checked here.
    [Test]
    public void ShardSourceRefuses_WithoutAWornShardOfIt() {
        ItemMetadataSkill?[] worn = [null, new ItemMetadataSkill(120010001, 0, 0, 0), new ItemMetadataSkill(120010001, 3, 0, 0)];
        bool Refuses(short level = 3, bool later = false, bool tree = false, bool shardSkill = true, bool bag = false, bool on = true,
                bool shut = false, ItemMetadataSkill?[]? shards = null, int skillId = 120010001) =>
            SkillCastRules.ShardSourceRefuses(skillId, level, later, tree, shardSkill, bag, on, shut, shards ?? worn);
        Assert.Multiple(() => {
            Assert.That(Refuses(), Is.False);
            Assert.That(Refuses(level: 1), Is.False);
            Assert.That(Refuses(level: 4), Is.True);
            Assert.That(Refuses(shards: [new ItemMetadataSkill(120010001, 0, 0, 0)], level: 1), Is.False);
            Assert.That(Refuses(shards: [new ItemMetadataSkill(120010001, 0, 0, 0)], level: 2), Is.True);
            Assert.That(Refuses(shards: [null, new ItemMetadataSkill(120010002, 5, 0, 0)]), Is.True);
            Assert.That(Refuses(shards: []), Is.True);
            Assert.That(Refuses(on: false), Is.True);
            Assert.That(Refuses(shut: true), Is.True);
            Assert.That(Refuses(level: 9, later: true), Is.False);
            Assert.That(Refuses(level: 9, tree: true), Is.False);
            Assert.That(Refuses(level: 9, shardSkill: false), Is.False);
            Assert.That(Refuses(level: 9, bag: true), Is.False);
            Assert.That(Refuses(shards: [], skillId: SkillCastRules.UncheckedCastSkill), Is.False);
        });
    }

    // FUN_14176a8c0's field answers for a glide (0xf, no checkFly; a GM glides anywhere) and a climb (0x10, no checkClimb).
    [Test]
    public void StateFieldRefusal_IsTheClientsAnswer() {
        int? Refusal(ActorState state, bool later = false, bool canFly = false, bool canClimb = true, byte admin = 0, bool gmGlide = true) =>
            SkillCastRules.StateFieldRefusal(state, later, canFly, canClimb, admin, gmGlide);
        Assert.Multiple(() => {
            Assert.That(Refusal(ActorState.Glide), Is.EqualTo(0xf));
            Assert.That(Refusal(ActorState.Glide, canFly: true), Is.Null);
            Assert.That(Refusal(ActorState.Glide, admin: 50), Is.Null);
            Assert.That(Refusal(ActorState.Glide, admin: 49), Is.EqualTo(0xf));
            Assert.That(Refusal(ActorState.Glide, admin: 50, gmGlide: false), Is.EqualTo(0xf));
            Assert.That(SkillCastRules.IsGmGlide(80010001, global: false), Is.True);
            Assert.That(SkillCastRules.IsGmGlide(80010001, global: true), Is.False);
            Assert.That(SkillCastRules.IsGmGlide(19900011, global: true), Is.True);
            Assert.That(Refusal(ActorState.Climb, canClimb: false), Is.EqualTo(0x10));
            Assert.That(Refusal(ActorState.Climb, canClimb: false, admin: 50), Is.EqualTo(0x10));
            Assert.That(Refusal(ActorState.Climb), Is.Null);
            Assert.That(Refusal(ActorState.Glide, later: true), Is.Null);
            Assert.That(Refusal(ActorState.Climb, later: true, canClimb: false), Is.Null);
            Assert.That(Refusal(ActorState.None, canClimb: false), Is.Null);
            Assert.That(SkillCastRules.ExpectedState(7, ActorState.None), Is.EqualTo(ActorState.Glide));
            Assert.That(SkillCastRules.ExpectedState(0, ActorState.Climb), Is.EqualTo(ActorState.Climb));
        });
    }

    // FUN_14176a8c0's effect answers: every requireEffect code held (0x14), no buff held of a hasNotAdditionalEffectGroup
    // group (0x18). KR 10200281 requires its own buff 10200281; item skills 90000596-90000601 refuse groups 10 and 11.
    // A buff state that changed within BuffStateSlackMs counts both ways, as the client may not have it yet.
    [Test]
    public void EffectRefusal_IsTheClientsAnswer() {
        var held = new HashSet<int> { 10200281, 10200034 };
        var groups = new HashSet<int> { 10 };
        int? Refusal(int[]? require = null, int[]? notGroups = null, bool later = false, int skillId = 10200281) =>
            SkillCastRules.EffectRefusal(skillId, later, require, held.Contains, notGroups, groups.Contains);
        Assert.Multiple(() => {
            Assert.That(Refusal(), Is.Null);
            Assert.That(Refusal(require: [10200281]), Is.Null);
            Assert.That(Refusal(require: [10200281, 10200034]), Is.Null);
            Assert.That(Refusal(require: [10200281, 10200282]), Is.EqualTo(0x14), "every code must be held");
            Assert.That(Refusal(notGroups: [11]), Is.Null);
            Assert.That(Refusal(notGroups: [11, 10]), Is.EqualTo(0x18));
            Assert.That(Refusal(require: [5], notGroups: [10]), Is.EqualTo(0x14), "0x14 is asked first");
            Assert.That(Refusal(require: [5], notGroups: [10], later: true), Is.Null);
            Assert.That(Refusal(require: [5], skillId: SkillCastRules.UncheckedCastSkill), Is.Null);

            Assert.That(SkillCastRules.ChangedWithinSlack(null, 10_000), Is.False);
            Assert.That(SkillCastRules.ChangedWithinSlack(10_000 - SkillCastRules.BuffStateSlackMs, 10_000), Is.True);
            Assert.That(SkillCastRules.ChangedWithinSlack(10_000 - SkillCastRules.BuffStateSlackMs - 1, 10_000), Is.False);
        });
    }

    // An item skill is paid only by an owned item whose own skill it is; the ids are made up.
    [Test]
    public void ItemOfACastMustBeThereBeforePaying() {
        ItemMetadata potion = Maple2.Server.Tests.Game.TestGameSession.Metadata(20000001) with { Skill = new ItemMetadataSkill(90000001, 3, 0, 0) };
        ItemMetadata junk = Maple2.Server.Tests.Game.TestGameSession.Metadata(20000002);
        ItemMetadata other = potion with { Skill = new ItemMetadataSkill(90000002, 1, 0, 0) };
        Assert.Multiple(() => {
            Assert.That(SkillCastRules.ItemMissing(false, 0, null, 90000001), Is.False, "no item asked");
            Assert.That(SkillCastRules.ItemMissing(true, 0, potion, 90000001), Is.True, "no uid");
            Assert.That(SkillCastRules.ItemMissing(true, 7, null, 90000001), Is.True, "not owned");
            Assert.That(SkillCastRules.ItemMissing(true, 7, potion, 90000001), Is.False, "the item's own skill, any level asked");
            Assert.That(SkillCastRules.ItemMissing(true, 7, junk, 90000001), Is.True, "an item with no skill");
            Assert.That(SkillCastRules.ItemMissing(true, 7, other, 90000001), Is.True, "another item skill's item");
        });
    }

    [Test]
    public void HealthCostMustLeaveHealth() {
        Assert.That(SkillCastRules.HpCost(1000, -0.01f), Is.EqualTo(10));
        Assert.That(SkillCastRules.HpCost(50, -0.01f), Is.EqualTo(0));
        Assert.That(SkillCastRules.HpCost(1000, 0f), Is.EqualTo(0));
        Assert.That(SkillCastRules.HpCostRefused(1000, 10), Is.False);
        Assert.That(SkillCastRules.HpCostRefused(50, 0), Is.False);
        Assert.That(SkillCastRules.HpCostRefused(10, 10), Is.True);
        Assert.That(SkillCastRules.HpCostRefused(10, 25), Is.True);
    }

    private static JobTable.Skill Tree(int main, short maxLevel, params int[] sub) => new(main, sub, maxLevel, 0);

    private static JobTable.Entry Entry(JobTable.Skill[] basic, JobTable.Skill[] awakening, params int[] baseSkills) {
        return new JobTable.Entry(null!, new Dictionary<SkillRank, JobTable.Skill[]> {
            [SkillRank.Basic] = basic,
            [SkillRank.Awakening] = awakening,
        }, baseSkills);
    }

    // The Runeblade's and the Knight's trees of the job table.
    private static readonly JobTable.Entry RuneBlader = Entry([
        Tree(20000001, 1), Tree(20000011, 1), Tree(1000001, 1, 1000003, 1000005, 1000007), Tree(1000011, 1, 1000012, 1000013, 1000014),
        Tree(10900041, 1), Tree(10900051, 1), Tree(10900031, 10, 10900032, 10900033, 10900034),
        Tree(10900151, 10, 10900153, 10900155, 10900157), Tree(10900001, 10), Tree(10900061, 10, 10900062, 10900063, 10900065),
        Tree(10900081, 10), Tree(10900071, 10, 10900072, 10900074, 10900076), Tree(10900011, 10), Tree(10900111, 10),
        Tree(10900091, 10, 10900092, 10900094, 10900095), Tree(10900121, 10), Tree(10900021, 10), Tree(10900141, 10),
        Tree(10900131, 10), Tree(10900101, 10, 10900103, 10900105, 10900107), Tree(10900161, 10, 10900163),
    ], [
        Tree(10900211, 5, 10900212, 10900213, 10900214), Tree(10900221, 5, 10900222, 10900223, 10900225), Tree(10900241, 5),
        Tree(10900181, 5), Tree(10900271, 5), Tree(10900261, 5), Tree(10900201, 5, 10900203, 10900205, 10900207),
        Tree(10900171, 5, 10900173, 10900175, 10900177), Tree(10900251, 5), Tree(10900191, 5, 10900193, 10900196, 10900198),
        Tree(10900281, 5), Tree(10900291, 5, 10900292, 10900293, 10900294), Tree(10900231, 1, 10900232),
    ], 1000001, 1000011, 10900031, 10900041, 10900051, 10900151, 10900231, 20000001, 20000011);

    private static readonly JobTable.Entry Knight = Entry([
        Tree(20000001, 1), Tree(20000011, 1), Tree(10100061, 1, 10100062), Tree(10100091, 1), Tree(10100001, 10), Tree(10100011, 10),
        Tree(10100151, 10), Tree(10100021, 10), Tree(10100161, 10, 10100162),
    ], [Tree(10100171, 5), Tree(10100231, 1)], 10100001, 10100011, 10100061, 10100091, 10100231, 20000001, 20000011);

    private static readonly JobTable Jobs = new(new Dictionary<JobCode, JobTable.Entry> {
        [JobCode.RuneBlader] = RuneBlader,
        [JobCode.Knight] = Knight,
    });

    // A first-job Runeblade's tree with these points on top of its base skills, as SkillInfo holds it.
    private static void AssertRunebladeCasts(Dictionary<int, short> points) {
        HashSet<int> treeSkills = SkillCastRules.TreeSkills(Jobs);
        Dictionary<int, int> mainOf = SkillCastRules.MainSkills(RuneBlader, awakening: false);
        var levels = new Dictionary<int, short>();
        foreach (JobTable.Skill skill in RuneBlader.Skills[SkillRank.Basic]) {
            short level = (short) (RuneBlader.BaseSkills.Contains(skill.Main) ? 1 : 0);
            levels[skill.Main] = (short) Math.Min(level + points.GetValueOrDefault(skill.Main), skill.MaxLevel);
        }
        short? TreeLevel(int skillId) => mainOf.TryGetValue(skillId, out int main) ? levels[main] : null;

        foreach (JobTable.Skill skill in RuneBlader.Skills[SkillRank.Basic]) {
            foreach (int skillId in skill.Sub.Prepend(skill.Main)) {
                short learned = levels[skill.Main];
                Assert.That(treeSkills, Does.Contain(skillId));
                for (short level = 1; level <= learned; level++) {
                    Assert.That(SkillCastRules.TreeRefuses(true, TreeLevel(skillId), level), Is.False, $"{skillId} level {level}");
                }
                Assert.That(SkillCastRules.TreeRefuses(true, TreeLevel(skillId), (short) (learned + 1)), Is.True, $"{skillId} above {learned}");
            }
        }
        // The awakening rank is not in a first job's tree; another job's skill is in none of its own.
        Assert.That(SkillCastRules.TreeRefuses(treeSkills.Contains(10900211), TreeLevel(10900211), 1), Is.True);
        Assert.That(SkillCastRules.TreeRefuses(treeSkills.Contains(10100001), TreeLevel(10100001), 1), Is.True);
        Assert.That(SkillCastRules.TreeRefuses(treeSkills.Contains(10100162), TreeLevel(10100162), 1), Is.True);
        // Skills of no tree are never refused: an item skill, a mount skill.
        Assert.That(SkillCastRules.TreeRefuses(treeSkills.Contains(90000036), TreeLevel(90000036), 1), Is.False);
        Assert.That(SkillCastRules.TreeRefuses(treeSkills.Contains(80000001), TreeLevel(80000001), 3), Is.False);
    }

    [Test]
    public void RunebladeCastsItsTreeAtLevel13() {
        AssertRunebladeCasts(new Dictionary<int, short> {
            [10900001] = 3,
            [10900061] = 2,
            [10900081] = 1,
            [10900031] = 2,
            [10900151] = 1,
            [10900071] = 1,
        });
    }

    [Test]
    public void RunebladeCastsItsTreeAtLevel30() {
        AssertRunebladeCasts(new Dictionary<int, short> {
            [10900001] = 5,
            [10900061] = 4,
            [10900081] = 3,
            [10900031] = 4,
            [10900151] = 3,
            [10900071] = 3,
            [10900011] = 2,
            [10900111] = 2,
            [10900091] = 1,
            [10900121] = 1,
            [10900021] = 1,
        });
    }

    [Test]
    public void AwakenedJobHoldsItsAwakeningRank() {
        Dictionary<int, int> mainOf = SkillCastRules.MainSkills(RuneBlader, awakening: true);
        Assert.That(mainOf[10900212], Is.EqualTo(10900211));
        Assert.That(mainOf[10900231], Is.EqualTo(10900231));
        Assert.That(SkillCastRules.MainSkills(RuneBlader, awakening: false).ContainsKey(10900212), Is.False);
        Assert.That(SkillCastRules.TreeRefuses(true, 0, 1), Is.True);
        Assert.That(SkillCastRules.TreeRefuses(true, 3, 3), Is.False);
        Assert.That(SkillCastRules.TreeRefuses(true, 3, 4), Is.True);
    }

    [Test]
    public void MotionKeysPickTheNextCastKey() {
        var keys = new List<AnimationKey> { new("start", 0f), new("inputcombo", 0.3f), new("combo", 0.5f), new("selfinputcombo", 0.2f), new("end", 1.2f) };
        Assert.That(SkillCastRules.MotionKeys(keys), Is.EqualTo((0.3f, 0.2f)));
        keys = [new("combo", 0.5f), new("end", 1.2f)];
        Assert.That(SkillCastRules.MotionKeys(keys), Is.EqualTo((0.5f, 0.5f)));
        keys = [new("End", 1.2f)];
        Assert.That(SkillCastRules.MotionKeys(keys), Is.EqualTo((1.2f, 1.2f)));
        Assert.That(SkillCastRules.MotionKeys(new List<AnimationKey> { new("start", 0f) }), Is.Null);
        // A hold released early leaves the loop: a key after the loop is counted without the loop's 0.5 s.
        keys = [new("loopstart", 0.2f), new("selfinputcombo", 0.3f), new("loopend", 0.7f), new("inputcombo", 0.9f), new("end", 1.2f)];
        (float next, float self) = SkillCastRules.MotionKeys(keys)!.Value;
        Assert.That(next, Is.EqualTo(0.4f).Within(0.0001f));
        Assert.That(self, Is.EqualTo(0.3f), "inside the loop");
    }

    [Test]
    public void MotionSpeedIsScaledByTheAttackSpeed() {
        Assert.That(SkillCastRules.MotionSpeed(1f, 100), Is.EqualTo(1f));
        Assert.That(SkillCastRules.MotionSpeed(1.5f, 120), Is.EqualTo(1.8f).Within(0.0001f));
        Assert.That(SkillCastRules.MotionSpeed(0f, 100), Is.EqualTo(1f), "no speed in the data");
        // calc_pc_asiR clips the attack speed scale to 0.1-1.5.
        Assert.That(SkillCastRules.MotionSpeed(1f, SkillCastRules.MotionAttackSpeed(false, 200, MapType.None)), Is.EqualTo(1.5f), "200 is capped at 1.5");
        Assert.That(SkillCastRules.MotionSpeed(1f, 50), Is.EqualTo(0.5f), "50 slows to half");
        Assert.That(SkillCastRules.MotionSpeed(1f, 80), Is.EqualTo(0.8f).Within(0.0001f));
        Assert.That(SkillCastRules.MotionSpeed(1f, 5), Is.EqualTo(0.1f).Within(0.0001f), "floor 0.1");
        Assert.That(SkillCastRules.MotionSpeed(1.5f, 120, 3), Is.EqualTo(1.5f), "move type 3 keeps its own speed");
        Assert.That(SkillCastRules.MotionSpeed(1.5f, 120, 2), Is.EqualTo(1.8f).Within(0.0001f));
        Assert.That(SkillCastRules.MotionRequiredGap(0.6f, 1.2f), Is.EqualTo(400));
        Assert.That(SkillCastRules.MotionRequiredGap(0.7f, 1f), Is.EqualTo(600), "rounded, not cut");
    }

    // calc_pc_asiR of the global client gets the field's type and has no upper limit on type 14; the Korean one has it on
    // every field. Before, a cast at attack speed 200 there was counted as too early.
    [TestCase(false, MapType.None, 150)]
    [TestCase(false, MapType.Event2, 150)]
    [TestCase(true, MapType.None, 150)]
    [TestCase(true, MapType.Pvp, 150)]
    [TestCase(true, MapType.Event2, 200)]
    [TestCase(true, null, 150)]
    public void AttackSpeedOfAMotion(bool global, MapType? field, long expected) {
        Assert.Multiple(() => {
            Assert.That(SkillCastRules.MotionAttackSpeed(global, 200, field), Is.EqualTo(expected));
            Assert.That(SkillCastRules.MotionAttackSpeed(global, 120, field), Is.EqualTo(120));
        });
    }

    [Test]
    public void CastWaitsForTheLastMotion() {
        // inputcombo 0.6 s, selfinputcombo 0.3 s, speed 1: another skill from 500 ms on, the same from 200 ms on.
        var last = new SkillCastRules.LastMotion(10, 0.6f, 0.3f, 1f, 100, ServerTick: 10000, CastTick: 5000);
        Assert.That(SkillCastRules.MotionRefuses(last, 11, false, 100, 5499, 10499), Is.True);
        Assert.That(SkillCastRules.MotionRefuses(last, 11, false, 100, 5500, 10500), Is.False);
        Assert.That(SkillCastRules.MotionRefuses(last, 10, false, 100, 5199, 10199), Is.True);
        Assert.That(SkillCastRules.MotionRefuses(last, 10, false, 100, 5200, 10200), Is.False);
        Assert.That(SkillCastRules.MotionRefuses(last, 11, true, 100, 5001, 10001), Is.False, "active at once");
        // Attack speed 120 now: 0.6 / 1.2 = 500 ms, from 400 ms on.
        Assert.That(SkillCastRules.MotionRefuses(last, 11, false, 120, 5400, 10400), Is.False);
        Assert.That(SkillCastRules.MotionRefuses(last, 11, false, 120, 5399, 10399), Is.True);
        // The client's tick cannot lengthen the time: the arrivals count, the rest is for the lag budget.
        Assert.That(SkillCastRules.MotionShortfall(last, 11, false, 100, 9000, 10000), Is.EqualTo(500), "arrivals 0 ms apart");
        // On time by the arrivals is on time, whatever the ticks say.
        Assert.That(SkillCastRules.MotionShortfall(last, 11, false, 100, 5001, 10500), Is.EqualTo(0));
        // A motion of move type 3 is not sped up: 0.6 s at attack speed 120, from 500 ms on.
        var unscaled = last with { MoveType = 3 };
        Assert.That(SkillCastRules.MotionRefuses(unscaled, 11, false, 120, 5499, 10499), Is.True);
        Assert.That(SkillCastRules.MotionRefuses(unscaled, 11, false, 120, 5500, 10500), Is.False);
        var slow = new SkillCastRules.LastMotion(10, 1.2f, 1.2f, 1f, 100, ServerTick: 10000, CastTick: 5000);
        Assert.That(SkillCastRules.MotionShortfall(slow, 11, false, 100, 9000, 10000), Is.EqualTo(1100));
        Assert.That(SkillCastRules.MotionShortfall(slow, 11, false, 100, 9000, 10100), Is.EqualTo(1000), "two casts held up together");
        // The attack speed fell since the last cast: the higher one counts.
        var fast = last with { AttackSpeed = 150 };
        Assert.That(SkillCastRules.MotionRefuses(fast, 11, false, 100, 5300, 10300), Is.False, "0.6 / 1.5 = 400 ms");
        // Arriving in a burst: a tick more than 2 s short of the time needed is refused outright.
        Assert.That(SkillCastRules.MotionShortfall(slow, 11, false, 100, 6099, 10600), Is.EqualTo(500));
        Assert.That(SkillCastRules.MotionShortfall(slow, 11, false, 100, 4100, 10600), Is.EqualTo(500));
        Assert.That(SkillCastRules.MotionShortfall(slow, 11, false, 100, 4099, 10600), Is.EqualTo(SkillCastRules.ClientRefused));
        Assert.That(SkillCastRules.MotionShortfall(slow, 11, false, 100, 6100, 10100), Is.EqualTo(1000));
    }

    [Test]
    public void CancelledCastStopsTakingAttacks() {
        Assert.That(SkillCastRules.CancelledRefuses(0, 99999), Is.False, "not cancelled");
        Assert.That(SkillCastRules.CancelledRefuses(5000, 5000), Is.False);
        Assert.That(SkillCastRules.CancelledRefuses(5000, 7000), Is.False, "an attack already on its way");
        Assert.That(SkillCastRules.CancelledRefuses(5000, 7001), Is.True);
    }

    [Test]
    public void AClientsOwnCancelIsNotSentBackToIt() {
        Assert.That(SkillCastRules.CancelGoesToCaster(endedByServer: false), Is.False);
        Assert.That(SkillCastRules.CancelGoesToCaster(endedByServer: true), Is.True, "a state skill the server ends");
    }

    [Test]
    public void CooldownIsCutByGroupAndCasterRates() {
        // Made-up ids. Two buffs held cut group 90000001 by 0.2 each; another group and no group get nothing.
        CooldownGroupRate[]?[] held = [[new CooldownGroupRate(90000001, 0.2f)], null, [new CooldownGroupRate(90000005, 0.5f), new CooldownGroupRate(90000001, 0.2f)]];
        Assert.That(SkillCastRules.GroupReduceRate(held, 90000001), Is.EqualTo(0.4f).Within(1e-6));
        Assert.That(SkillCastRules.GroupReduceRate(held, 90000002), Is.EqualTo(0f));
        Assert.That(SkillCastRules.GroupReduceRate(held, 0), Is.EqualTo(0f));

        Assert.That(SkillCastRules.CooldownMs(30f, false, 0f, 0), Is.EqualTo(30000));
        Assert.That(SkillCastRules.CooldownMs(30f, false, 0.2f, 0), Is.EqualTo(24000).Within(1));
        Assert.That(SkillCastRules.CooldownMs(30f, false, 0.2f, 0.1), Is.EqualTo(21000).Within(1), "the rates add up");
        Assert.That(SkillCastRules.CooldownMs(30f, true, 0.2f, 0.1), Is.EqualTo(24000).Within(1), "the skill ignores the caster's rate only");
        Assert.That(SkillCastRules.CooldownMs(30f, false, 0.8f, 0.5), Is.EqualTo(0));
        Assert.That(SkillCastRules.CooldownMs(60f, false, 0f, 0), Is.EqualTo(60000), "no rate: the full length, nothing off");
        Assert.That(SkillCastRules.CooldownMs(1f, false, 0f, 0.99), Is.EqualTo(10).Within(1));
    }

    [Test]
    public void CooldownTakesTheInvokeEffectsSecondsAndRate() {
        // The skill options 1002 (flat seconds) and 1001 (rate) of FUN_1417664e0: (cool - flat) - cool * rate.
        Assert.That(SkillCastRules.CooldownMs(16f, false, 0f, 0, 4, 0f), Is.EqualTo(12000), "4 s off (11100062's 4)");
        Assert.That(SkillCastRules.CooldownMs(20f, false, 0f, 0, 0, 0.5f), Is.EqualTo(10000).Within(1));
        Assert.That(SkillCastRules.CooldownMs(20f, false, 0.1f, 0.1, 4, 0.3f), Is.EqualTo(6000).Within(1), "rates add up, the flat seconds come off first");
        Assert.That(SkillCastRules.CooldownMs(20f, true, 0.1f, 0.1, 4, 0.3f), Is.EqualTo(18000).Within(1), "ignoring reduction keeps the group rate only");
        Assert.That(SkillCastRules.CooldownMs(3f, false, 0f, 0, 4, 0f), Is.EqualTo(0), "never under 0");
    }

    [Test]
    public void RechargeUsesComeBackOnePerCooldown() {
        // Two uses out, 10 s each, the first cooldown ends at 10000.
        Assert.That(SkillCastRules.SettleRecharge(10_000, 2, 10_000, 9_999), Is.EqualTo((10_000L, 2)));
        Assert.That(SkillCastRules.SettleRecharge(10_000, 2, 10_000, 10_000), Is.EqualTo((20_000L, 1)), "one back, the next runs from the end");
        Assert.That(SkillCastRules.SettleRecharge(10_000, 2, 10_000, 19_999), Is.EqualTo((20_000L, 1)));
        Assert.That(SkillCastRules.SettleRecharge(10_000, 2, 10_000, 25_000), Is.EqualTo((20_000L, 0)));
        Assert.That(SkillCastRules.SettleRecharge(10_000, 3, 10_000, 25_000), Is.EqualTo((30_000L, 1)));
        Assert.That(SkillCastRules.SettleRecharge(10_000, 0, 10_000, 25_000), Is.EqualTo((10_000L, 0)));
        Assert.That(SkillCastRules.SettleRecharge(10_000, 3, 0, 25_000), Is.EqualTo((10_000L, 0)), "no length: nothing left out");
    }

    [Test]
    public void RechargeTakesAShorterLengthGainedMidChain() {
        Assert.That(SkillCastRules.ShortenRecharge(10_000, 10_000, 10_000), Is.EqualTo((10_000L, 10_000L)), "same length: unchanged");
        Assert.That(SkillCastRules.ShortenRecharge(10_000, 10_000, 12_000), Is.EqualTo((10_000L, 10_000L)), "a reduction lost keeps the kept length");
        Assert.That(SkillCastRules.ShortenRecharge(10_000, 10_000, 8_000), Is.EqualTo((8_000L, 8_000L)), "the running step ends sooner by the difference");
        Assert.That(SkillCastRules.ShortenRecharge(10_000, 10_000, 0), Is.EqualTo((0L, 0L)));

        // Three uses out on a 10 s cooldown from 0; at 5000 a 20 % group reduction makes it 8 s. The client's next
        // steps run 8 s; the kept 10 s would hold a use back until 20000 that the client has at 16000.
        (long end, long length) = SkillCastRules.ShortenRecharge(10_000, 10_000, 8_000);
        Assert.That(SkillCastRules.SettleRecharge(end, 3, length, 16_000), Is.EqualTo((24_000L, 1)));
        Assert.That(SkillCastRules.SettleRecharge(10_000, 3, 10_000, 16_000), Is.EqualTo((20_000L, 2)), "without it: one use fewer");
    }

    [Test]
    public void GroupReductionIsReadFromTheSpecialEffect() {
        // Made-up rows: type 4 with probability 1 is taken; another type or a rolled one is not.
        const string values = "<v groupID=\"90000001\" reduceRate=\"0.20\" />";
        List<CooldownGroupRate> found = Maple2.File.Ingest.Helpers.CooldownGroupRates.Read([
            ("4", "1", values), ("3", "1", values), ("4", "0.5", values), ("4", "1", "<v groupID=\"0\" reduceRate=\"0.2\" />"), ("4", "1", "<v"),
        ]);
        Assert.That(found, Is.EqualTo(new[] { new CooldownGroupRate(90000001, 0.2f) }));
        found = Maple2.File.Ingest.Helpers.CooldownGroupRates.Read([
            ("4", "1", values + "<v groupID=\"90000002\" reduceRate=\"0.1\" />"), ("4", "1", "<v groupID=\"90000003\" reduceRate=\"0.1\" />"),
        ]);
        Assert.That(found, Is.EqualTo(new[] { new CooldownGroupRate(90000001, 0.2f) }), "one per effect");
    }

    [Test]
    public void UnrideSkillIsNotCastFromOwnRide() {
        Assert.That(SkillCastRules.RideRefuses(unrideOnUse: true, mainType: 0, onOwnItemRide: true), Is.True);
        Assert.That(SkillCastRules.RideRefuses(unrideOnUse: false, mainType: 0, onOwnItemRide: true), Is.False, "a skill cast from the ride");
        Assert.That(SkillCastRules.RideRefuses(unrideOnUse: true, mainType: 0, onOwnItemRide: false), Is.False);
    }

    [Test]
    public void UnrideMainTypesLeaveTheRideWithoutTheFlag() {
        int[] unride = [1, 4, 7, 11, 12, 13, 14, 15, 17, 18, 19];
        for (int mainType = 0; mainType <= 40; mainType++) {
            Assert.That(SkillCastRules.RideRefuses(unrideOnUse: false, mainType, onOwnItemRide: true), Is.EqualTo(unride.Contains(mainType)), $"main type {mainType}");
            Assert.That(SkillCastRules.RideRefuses(unrideOnUse: false, mainType, onOwnItemRide: false), Is.False);
        }
    }

    [Test]
    public void PlayedClientSkillDataIsReadFromTheFirstBasic() {
        // Made-up rows.
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="100"><basic mainType="9" /></skill>
              <skill id="100"><basic mainType="4"><stateAttr rechargeMaxCount="6" /></basic></skill>
              <skill id="101" originID="100"><basic><stateAttr rechargeMaxCount="6" rechargeShareOrigin="1" /></basic></skill>
              <skill id="102" originID="100"><basic mainType="2" feature="X"><stateAttr rechargeMaxCount="3" /><condition sp="20"><weapon lh="0" rh="32" /><weapon lh="41" rh="30" /></condition></basic></skill>
              <skill id="103"><basic><stateAttr rechargeShareOrigin="1" /><condition onlyShadowWorld="1" onlyFlyableMap="1" allowBattleRidingState="1" onlyBattleRidingState="1"><requireEffect code="10200281" /><hasNotAdditionalEffectGroup id="10" /></condition></basic></skill>
              <skill id="0"><basic mainType="1" /></skill>
              <skill id="104" />
            </ms2>
            """);
        Dictionary<int, PlayedClientSkills.Entry> read = PlayedClientSkills.Read([document]);
        Assert.That(read.Keys.OrderBy(id => id), Is.EqualTo(new[] { 100, 101, 102, 103, 104 }));
        Assert.That(Kept(read[100]), Is.EqualTo((4, 6, false)), "the last <skill> of an id");
        Assert.That(Kept(read[101]), Is.EqualTo((0, 6, true)), "uses counted on the origin skill");
        Assert.That(Kept(read[102]), Is.EqualTo((2, 3, false)));
        Assert.That(Kept(read[103]), Is.EqualTo((0, 0, false)), "no origin: its own uses");
        Assert.That(Kept(read[104]), Is.EqualTo((0, 0, false)));
        Assert.That(read[102].Weapons, Is.EqualTo(new[] { (0, 32), (41, 30) }), "the hand weapons of <condition>");
        Assert.That(read[100].Weapons, Is.Empty);
        Assert.That(read[104].Weapons, Is.Empty);
        PlayedClientSkills.Entry flagged = read[103];
        Assert.That((flagged.OnlyShadowWorld, flagged.OnlyFlyableMap, flagged.AllowBattleRiding, flagged.OnlyBattleRiding),
            Is.EqualTo((true, true, true, true)), "the cast flags of <condition>");
        PlayedClientSkills.Entry plain = read[102];
        Assert.That((plain.OnlyShadowWorld, plain.OnlyFlyableMap, plain.AllowBattleRiding, plain.OnlyBattleRiding),
            Is.EqualTo((false, false, false, false)));
        Assert.That((flagged.RequireEffects, flagged.NotEffectGroups), Is.EqualTo((new[] { 10200281 }, new[] { 10 })), "the effect rows of <condition>");
        Assert.That((plain.RequireEffects, plain.NotEffectGroups), Is.EqualTo(((int[]?) null, (int[]?) null)));
        Assert.That(PlayedClientSkills.IsSkillFile("skilldata/010.xml"), Is.True);
        Assert.That(PlayedClientSkills.IsSkillFile("skill/10/10000001.xml"), Is.False);
    }

    // Every attack of the client's levels, by level, motion place and attack place, 0 kept; the last <skill> of an id
    // counts (AddSkill), and of two levels of a value the first without a feature pick.
    [Test]
    public void PlayedClientAttackMethods() {
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="200"><level value="3"><motion><attack attackMethodType="1" /></motion></level></skill>
              <skill id="200">
                <level value="1"><motion><attack point="p0" attackMethodType="1" /><attack point="p1" /></motion><motion><attack attackMethodType="2" /></motion></level>
                <level value="2"><motion><attack /></motion></level>
                <level value="1"><motion><attack attackMethodType="2" /></motion></level>
              </skill>
            </ms2>
            """);
        Dictionary<(int, short, int, int), (int, string)> read = PlayedClientSkills.ReadAttackMethods([document]);
        Assert.That(read, Is.EquivalentTo(new Dictionary<(int, short, int, int), (int, string)> {
            [(200, 1, 0, 0)] = (1, "p0"),
            [(200, 1, 0, 1)] = (0, "p1"),
            [(200, 1, 1, 0)] = (2, ""),
            [(200, 2, 0, 0)] = (0, ""),
        }));
    }

    [Test]
    public void SplashActiveIsReadPerAttack() {
        // The heal 10400071's attack names 10400292 (skillattackdata.cpp:597, a comma list); other attacks name none.
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="10400071"><level value="3"><motion><attack splashActiveSkillID="2" /></motion></level></skill>
              <skill id="10400071">
                <level value="1"><motion><attack point="p0" splashActiveSkillID="10400292" /><attack point="p1" /></motion></level>
                <level value="2"><motion><attack point="p0" splashActiveSkillID="10400292, 10400293" /></motion></level>
                <level value="1"><motion><attack point="p0" splashActiveSkillID="1" /></motion></level>
              </skill>
            </ms2>
            """);
        Dictionary<(int, short, int, int), (int[] Ids, string Point)> read = PlayedClientSkills.ReadSplashActive([document]);
        Assert.Multiple(() => {
            Assert.That(read.Keys, Is.EquivalentTo(new[] { (10400071, (short) 1, 0, 0), (10400071, (short) 2, 0, 0) }));
            Assert.That(read[(10400071, 1, 0, 0)].Ids, Is.EqualTo(new[] { 10400292 }));
            Assert.That(read[(10400071, 1, 0, 0)].Point, Is.EqualTo("p0"));
            Assert.That(read[(10400071, 2, 0, 0)].Ids, Is.EqualTo(new[] { 10400292, 10400293 }));
        });
    }

    [Test]
    public void UnrideOnHitIsReadPerAttack() {
        // unrideOnHit is an attack attribute (skillattackdata.cpp:586); attacks without it are left out. The ids and
        // values are made up.
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="300">
                <level value="1"><motion><attack point="p0" unrideOnHit="1" /><attack point="p1" /></motion>
                  <motion><attack point="p2" unrideOnHit="5" /></motion></level>
                <level value="2"><motion><attack point="p0" unrideOnHit="0" /></motion></level>
              </skill>
            </ms2>
            """);
        Dictionary<(int, short, int, int), (int, string)> read = PlayedClientSkills.ReadAttackUnrides([document]);
        Assert.That(read, Is.EquivalentTo(new Dictionary<(int, short, int, int), (int, string)> {
            [(300, 1, 0, 0)] = (1, "p0"),
            [(300, 1, 1, 0)] = (5, "p2"),
        }));
    }

    [Test]
    public void LevelCooldownIsTheClientsMilliseconds() {
        // Sticky Monster 10600281 and Holy Symbol 10400051 as the played client gives them (SkillLevelData::Load reads
        // the level's cooldown in milliseconds): 40 s and 120 s, where the data pack's beginCondition says 60 s and 180 s.
        // A level without the attribute is left to the data pack. The last <skill> of an id counts (AddSkill); a level
        // the feature filter does not let in is skipped, and of two levels of a value the feature pick decides
        // (FUN_14028faa0). The level 2 and 3 rows and the features are made up.
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="10600281">
                <level value="1" cooldown="40000" stringParam="92,283,712" />
                <level value="2" sp="10" />
                <level value="1" cooldown="1000" />
                <level value="2" cooldown="30000" feature="New" />
                <level value="3" cooldown="5000" feature="Off" />
              </skill>
              <skill id="10400051"><level value="1" cooldown="3000" /></skill>
              <skill id="10400051"><level value="1" cooldown="120000" /></skill>
            </ms2>
            """);
        Dictionary<(int Skill, short Level), int> read = PlayedClientSkills.ReadLevelCooldowns([document],
            level => level.GetAttribute("feature") != "Off", (a, b) => b.GetAttribute("feature") == "New" ? b : a);
        Dictionary<(int Skill, short Level), int> unfiltered = PlayedClientSkills.ReadLevelCooldowns([document]);
        Assert.Multiple(() => {
            Assert.That(read, Is.EquivalentTo(new Dictionary<(int, short), int> {
                [(10600281, 1)] = 40000,
                [(10600281, 2)] = 30000,
                [(10400051, 1)] = 120000,
            }));
            // Without a filter or a pick, every level counts and the first of a value is kept.
            Assert.That(unfiltered, Is.EquivalentTo(new Dictionary<(int, short), int> {
                [(10600281, 1)] = 40000,
                [(10600281, 3)] = 5000,
                [(10400051, 1)] = 120000,
            }));
            // The length the server counts from them with no rate held.
            Assert.That(SkillCastRules.CooldownMs(read[(10600281, 1)] / 1000f, false, 0f, 0), Is.EqualTo(40000));
            Assert.That(SkillCastRules.CooldownMs(read[(10400051, 1)] / 1000f, false, 0f, 0), Is.EqualTo(120000));
        });
    }

    [Test]
    public void LevelCostIsTheClients() {
        // Skill levels as the played client gives them (SkillLevelData::Load reads the level's sp and ep, 0 when not
        // given): 10100041 costs 20 spirit where the data pack says 40, 10700271 costs 16 where the data pack charges
        // none, 10600081 costs 40 stamina where the data pack says 60. The client checks the caster against them
        // before it sends a cast (CSkillSystem::FUN_14176a530), so a caster with 25 spirit casts 10100041.
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="10100041"><level value="1" sp="20" cooldown="1000" /></skill>
              <skill id="10700271"><level value="1" sp="16" /></skill>
              <skill id="10600081"><level value="1" ep="40" /></skill>
              <skill id="10000001"><level value="1" /></skill>
            </ms2>
            """);
        Dictionary<(int Skill, short Level), (int Sp, int Ep)> read = PlayedClientSkills.ReadLevelCosts([document]);
        Assert.Multiple(() => {
            Assert.That(read, Is.EquivalentTo(new Dictionary<(int, short), (int, int)> {
                [(10100041, 1)] = (20, 0),
                [(10700271, 1)] = (16, 0),
                [(10600081, 1)] = (0, 40),
                [(10000001, 1)] = (0, 0),
            }));

            Dictionary<BasicAttribute, long>? taken = PlayedClientSkills.WithLevelCost(
                new Dictionary<BasicAttribute, long> { [BasicAttribute.Spirit] = 40, [BasicAttribute.Health] = 5 }, read[(10100041, 1)]);
            Assert.That(taken, Is.EquivalentTo(new Dictionary<BasicAttribute, long> { [BasicAttribute.Spirit] = 20, [BasicAttribute.Health] = 5 }));
            Assert.That(SkillCastRules.SpiritCost(taken![BasicAttribute.Spirit], 0, 0f, 0f), Is.LessThanOrEqualTo(25), "25 spirit is enough");
            Assert.That(SkillCastRules.SpiritCost(40, 0, 0f, 0f), Is.GreaterThan(25), "the data pack's 40 is not");

            Assert.That(PlayedClientSkills.WithLevelCost(new Dictionary<BasicAttribute, long>(), read[(10700271, 1)]),
                Is.EquivalentTo(new Dictionary<BasicAttribute, long> { [BasicAttribute.Spirit] = 16 }));
            Assert.That(PlayedClientSkills.WithLevelCost(new Dictionary<BasicAttribute, long> { [BasicAttribute.Stamina] = 60 }, read[(10600081, 1)]),
                Is.EquivalentTo(new Dictionary<BasicAttribute, long> { [BasicAttribute.Stamina] = 40 }));
            Assert.That(PlayedClientSkills.WithLevelCost(new Dictionary<BasicAttribute, long>(), read[(10000001, 1)]), Is.Null, "the same: kept");
        });
    }

    [Test]
    public void AttackDamageRateIsTheClients() {
        // Attacks as the played client gives them (SkillDamage::Load reads the rate of the attack's <damage>, 0 when
        // it has none): 10100001 level 1 hits for 0.79 where the data pack says 0.76, the second attack of its motion
        // has no <damage> (0), and of a skill given twice the client keeps the last.
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="10100001"><level value="1"><motion><attack point="p0"><damage rate="0.79" /></attack><attack point="p1" /></motion></level></skill>
              <skill id="10800202"><level value="1"><motion><attack point="p0"><damage rate="0.81" /></attack></motion></level></skill>
              <skill id="10800202"><level value="1"><motion><attack point="p0"><damage count="0" /></attack></motion><motion><attack point="p2"><damage rate="1.5" /></attack></motion></level></skill>
            </ms2>
            """);
        Dictionary<(int Skill, short Level, int Motion, int Attack), (float Rate, string Point)> read = PlayedClientSkills.ReadAttackDamageRates([document]);
        Assert.That(read, Is.EquivalentTo(new Dictionary<(int, short, int, int), (float, string)> {
            [(10100001, 1, 0, 0)] = (0.79f, "p0"),
            [(10100001, 1, 0, 1)] = (0f, "p1"),
            [(10800202, 1, 0, 0)] = (0f, "p0"),
            [(10800202, 1, 1, 0)] = (1.5f, "p2"),
        }));
    }

    [Test]
    public void AttackRangeIsTheClients() {
        // Attacks as the played client gives them (Unk_RangeShape::Load reads the attack's <range>, SkillAttackData::Load
        // its targetCount, 0 and no type when not given, a vector only as three values): 10400193 hits a cylinder of 8
        // targets where the data pack has a box of 3, 10700273 reaches 550 with a range add of 70, 11000146 is placed 75
        // ahead, and an attack with no <range> has none. The attack's <damage> gives the state filters (60011031 ignores 6
        // Jump, 44110081 takes only 11 Emotion).
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="10400193"><level value="1"><motion><attack point="p0" targetCount="8"><range rangeType="cylinder" distance="250" height="150" width="0" /></attack></motion></level></skill>
              <skill id="10700273"><level value="1"><motion><attack point="p0" targetCount="1"><range rangeType="box" distance="550" width="100" endWidth="20" rangeAdd="0,70,0" rangeZRotateDegree="45" /></attack><attack point="p1" /></motion></level></skill>
              <skill id="11000146"><level value="1"><motion><attack point="p0"><range rangeType="circle" distance="210" height="150" rangeOffset="0,75,0" rangeAdd="0,70" /></attack></motion></level></skill>
              <skill id="60011031"><level value="1"><motion><attack point="p0"><range rangeType="cylinder" distance="450" height="50" /><damage stateHitIgnore="6" /></attack></motion></level></skill>
              <skill id="44110081"><level value="1"><motion><attack point="p0"><damage stateHitOnly="11" /></attack></motion></level></skill>
            </ms2>
            """);
        Dictionary<(int Skill, short Level, int Motion, int Attack), PlayedClientSkills.AttackRange> read = PlayedClientSkills.ReadAttackRanges([document]);
        Assert.That(read, Is.EquivalentTo(new Dictionary<(int, short, int, int), PlayedClientSkills.AttackRange> {
            [(10400193, 1, 0, 0)] = new("cylinder", 250, 150, 0, 0, Vector3.Zero, Vector3.Zero, 0, 8, "p0"),
            [(10700273, 1, 0, 0)] = new("box", 550, 0, 100, 20, new Vector3(0, 70, 0), Vector3.Zero, 45, 1, "p0"),
            [(10700273, 1, 0, 1)] = new("", 0, 0, 0, 0, Vector3.Zero, Vector3.Zero, 0, 0, "p1"),
            [(11000146, 1, 0, 0)] = new("circle", 210, 150, 0, 0, Vector3.Zero, new Vector3(0, 75, 0), 0, 0, "p0"),
            [(60011031, 1, 0, 0)] = new("cylinder", 450, 50, 0, 0, Vector3.Zero, Vector3.Zero, 0, 0, "p0", ActorState.Jump),
            [(44110081, 1, 0, 0)] = new("", 0, 0, 0, 0, Vector3.Zero, Vector3.Zero, 0, 0, "p0", StateHitOnly: ActorState.Emotion),
        }));
    }

    [Test]
    public void AttackRangeTakesTheClientsWholeShape() {
        // The merge: every part of the hit shape is the client's (10700273's data pack reach 100 plus a range add of 400
        // does not stay next to the client's 550), the target properties are the data pack's, a client "circle" is no
        // shape, and a client target count of 0 keeps the data pack's.
        var pack = new SkillMetadataRange(SkillRegion.Box, 100, 300, 50, 10, 30, new Vector3(0, 400, 0), new Vector3(0, 0, 20),
            IncludeCasterType.Priority, ApplyTargetType.Hostile, SkillTargetType.Target, HasNotBuffId: 7);
        var played = new PlayedClientSkills.AttackRange("cylinder", 550, 150, 0, 0, new Vector3(0, 70, 0), new Vector3(0, 75, 0), 0, 8, "p0");
        Assert.That(PlayedClientSkills.WithShape(pack, played), Is.EqualTo(new SkillMetadataRange(SkillRegion.Cylinder, 550, 150, 0, 0, 0,
            new Vector3(0, 70, 0), new Vector3(0, 75, 0), IncludeCasterType.Priority, ApplyTargetType.Hostile, SkillTargetType.Target, HasNotBuffId: 7)));
        // The state filters only the client has (the data pack read lacks <damage> stateHitIgnore/stateHitOnly).
        Assert.That(PlayedClientSkills.WithShape(pack, played with { StateHitIgnore = ActorState.Jump }).StateHitIgnore, Is.EqualTo(ActorState.Jump));
        Assert.That(PlayedClientSkills.WithShape(pack, played with { Type = "circle" }).Type, Is.EqualTo(SkillRegion.None));
        Assert.That(PlayedClientSkills.WithShape(pack, played with { Type = "" }).Type, Is.EqualTo(SkillRegion.None));
        Assert.That(PlayedClientSkills.WithTargetCount(8, 0), Is.EqualTo(8));
        Assert.That(PlayedClientSkills.WithTargetCount(3, 8), Is.EqualTo(8));
        Assert.That(PlayedClientSkills.WithTargetCount(5, 1), Is.EqualTo(1));
    }

    [Test]
    public void MotionTimingIsTheClients() {
        // Motions as the played client gives them (SkillMotionData::Load reads sequenceName, sequenceSpeed, movedistance,
        // splashLifeTick, keyMove and loopCount from the <motion>, "", 1, 0, 0, 0 and 0 when not given): 10100171 plays at 1.15 where
        // the data pack says 1, 10700273 moves 0 where the data pack says 400, 10400292's region stays 8000 ms and
        // 10200252 moves 100 by key, and 50001335's second motion loops twice more. The motion's attack points come along in order, with the level's motion count.
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="10100171"><level value="1"><motion sequenceName="Knight_FinishBlow_01_A" sequenceSpeed="1.15"><attack point="p0" /><attack point="p1" /></motion></level></skill>
              <skill id="10700273"><level value="1"><motion sequenceName="Thief_ChaseSlash_01_A"><attack point="p0" /></motion></level></skill>
              <skill id="10400292"><level value="1"><motion /><motion splashLifeTick="8000" movedistance="50"><attack point="p0" /></motion></level></skill>
              <skill id="10200252"><level value="1"><motion sequenceName="Berserker_BloodSlash_01_A" keyMove="100"><attack point="p0" /></motion></level></skill>
              <skill id="50001335"><level value="1"><motion sequenceName="Attack_01_D" /><motion sequenceName="Attack_02_D" loopCount="2"><attack point="p0" /></motion></level></skill>
            </ms2>
            """);
        Dictionary<(int Skill, short Level, int Motion), PlayedClientSkills.MotionTiming> read = PlayedClientSkills.ReadMotionTimings([document]);
        Assert.That(read, Is.EquivalentTo(new Dictionary<(int, short, int), PlayedClientSkills.MotionTiming> {
            [(10100171, 1, 0)] = new("Knight_FinishBlow_01_A", 1.15f, 0, 0, "p0,p1", 1),
            [(10700273, 1, 0)] = new("Thief_ChaseSlash_01_A", 1, 0, 0, "p0", 1),
            [(10400292, 1, 0)] = new("", 1, 0, 0, "", 2),
            [(10400292, 1, 1)] = new("", 1, 50, 8000, "p0", 2),
            [(10200252, 1, 0)] = new("Berserker_BloodSlash_01_A", 1, 0, 0, "p0", 1, 100),
            [(50001335, 1, 0)] = new("Attack_01_D", 1, 0, 0, "", 2),
            [(50001335, 1, 1)] = new("Attack_02_D", 1, 0, 0, "p0", 2, LoopCount: 2),
        }));
    }

    // A held state skill takes its ep again a second after the last take, whatever its motion's sequence speed: the
    // client checks the stamina once a second from the state's start. Sequence speed 1.15 used to give 1150 ms.
    [Test]
    public void StateSkillTakesItsCostEverySecond() {
        Assert.That(SkillCastRules.StateSkillTickMs, Is.EqualTo(1000));
        Assert.That(SkillCastRules.NextStateTick(5000), Is.EqualTo(6000));
    }

    [Test]
    public void MotionPairsOnlyInALevelOfAsManyMotions() {
        var played = new PlayedClientSkills.MotionTiming("Striker_GigantikBlow1_A", 1.4f, 0, 0, "p0", 2);
        Assert.That(PlayedClientSkills.SameMotion(played, 2, "Striker_GigantikBlow2_A", "p0"), Is.True, "same count and points: the client's name and speed are taken");
        Assert.That(PlayedClientSkills.SameMotion(played, 3, "Striker_GigantikBlow2_A", "p0"), Is.False, "a motion put in before it shifts the places");
        Assert.That(PlayedClientSkills.SameMotion(played, 3, "Striker_GigantikBlow1_A", "p0"), Is.True, "a motion added after it: the same sequence still plays there");
        Assert.That(PlayedClientSkills.SameMotion(played, 2, "Striker_GigantikBlow1_A", "p1"), Is.False, "other attack points");
        var empty = new PlayedClientSkills.MotionTiming("", 1, 0, 0, "", 2);
        Assert.That(PlayedClientSkills.SameMotion(empty, 1, "", ""), Is.False, "an attack-less motion without a name pairs only when the counts agree");
        Assert.That(PlayedClientSkills.SameMotion(empty, 2, "", ""), Is.True);
    }

    [Test]
    public void EmptyClientSequenceIsTaken() {
        // KR 50100036 names no sequence where the data pack names one: the client fires it at once, so it plays none.
        Assert.That(PlayedClientSkills.SequenceName(new("", 1, 0, 0, "p0", 1), "Attack_Idle_A"), Is.Empty);
        Assert.That(PlayedClientSkills.SequenceName(new("Striker_GigantikBlow1_A", 1, 0, 0, "p0", 1), ""), Is.EqualTo("Striker_GigantikBlow1_A"));
    }

    [Test]
    public void AttackPushIsTheClients() {
        // Pushes as the played client gives them (SkillDamage::Load reads them from the attack's <damage>; the
        // probability is 1 and the rest 0 when not given): 50001402 pushes 750 up where the data pack says 0, and
        // 10600191's attack pushes nothing where the data pack pushes it 150 away, and an ease type out of 0-2 is 0.
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="50001402"><level value="7"><motion><attack point="p0"><damage rate="1" push="1" pushdistance="300" pushduration="0.3" pushEaseType="1" pushApplyField="2" pushUpDistance="750" pushDown="1" pushFall="1" pushPriority="50" pushPriorityHitImmune="200" pushprob="0.5" /></attack></motion></level></skill>
              <skill id="10600191"><level value="1"><motion><attack point="p0"><damage rate="1" /></attack><attack point="p1" /></motion></level></skill>
              <skill id="10600192"><level value="1"><motion><attack point="p0"><damage push="2" pushEaseType="5" /></attack></motion></level></skill>
            </ms2>
            """);
        Dictionary<(int Skill, short Level, int Motion, int Attack), (PlayedClientSkills.AttackPush, string)> read = PlayedClientSkills.ReadAttackPushes([document]);
        Assert.That(read, Is.EquivalentTo(new Dictionary<(int, short, int, int), (PlayedClientSkills.AttackPush, string)> {
            [(50001402, 7, 0, 0)] = (new PlayedClientSkills.AttackPush(1, 1, 2, 300, 750, 1, true, 0.3f, 0.5f, 50, 200), "p0"),
            [(10600191, 1, 0, 0)] = (new PlayedClientSkills.AttackPush(0, 0, 0, 0, 0, 0, false, 0, 1, 0, 0), "p0"),
            [(10600191, 1, 0, 1)] = (new PlayedClientSkills.AttackPush(0, 0, 0, 0, 0, 0, false, 0, 1, 0, 0), "p1"),
            [(10600192, 1, 0, 0)] = (new PlayedClientSkills.AttackPush(2, 0, 0, 0, 0, 0, false, 0, 1, 0, 0), "p0"),
        }));
    }

    [Test]
    public void AttackArrowIsTheClients() {
        // Arrows as the played client gives them (SkillArrow::Load reads them from the attack's <arrow>; bounceOverlap
        // is 1 and the rest 0 when not given, a vector only as three values): a bouncing arrow with its collision box,
        // an attack without an <arrow>, an arrow with a two-value collision, which is zero, and 10600211's arrow, which
        // bounces nowhere where the data pack bounces it 160 times.
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="10300014"><level value="2"><motion><attack point="p0"><arrow overlap="1" explosion="1" nonTarget="1" bounceType="1" bounceCount="3" bounceRadius="300" collision="30,30,100" collisionAdd="0,0,50" rayType="2" rayPhysxTest="1" /></attack></motion></level></skill>
              <skill id="10300015"><level value="1"><motion><attack point="p0" /></motion><motion><attack point="p1"><arrow bounceOverlap="0" collision="30,30" /></attack></motion></level></skill>
              <skill id="10600211"><level value="1"><motion><attack point="p0"><arrow nonTarget="1" /></attack></motion></level></skill>
            </ms2>
            """);
        Dictionary<(int Skill, short Level, int Motion, int Attack), (PlayedClientSkills.AttackArrow, string)> read = PlayedClientSkills.ReadAttackArrows([document]);
        Assert.That(read, Is.EquivalentTo(new Dictionary<(int, short, int, int), (PlayedClientSkills.AttackArrow, string)> {
            [(10300014, 2, 0, 0)] = (new PlayedClientSkills.AttackArrow(1, 1, 1, 1, 1, 3, 300, 1, new Vector3(30, 30, 100), new Vector3(0, 0, 50), 2), "p0"),
            [(10300015, 1, 0, 0)] = (new PlayedClientSkills.AttackArrow(0, 0, 0, 0, 0, 0, 0, 1, Vector3.Zero, Vector3.Zero, 0), "p0"),
            [(10300015, 1, 1, 0)] = (new PlayedClientSkills.AttackArrow(0, 0, 0, 0, 0, 0, 0, 0, Vector3.Zero, Vector3.Zero, 0), "p1"),
            [(10600211, 1, 0, 0)] = (new PlayedClientSkills.AttackArrow(0, 0, 0, 1, 0, 0, 0, 1, Vector3.Zero, Vector3.Zero, 0), "p0"),
        }));
    }

    [Test]
    public void ArrowNumbersReadAsTheClientReadsThem() {
        // The client reads an int as sscanf "%d" and a float as "%lf" do (the number in front, after white space), and
        // a vector as three comma tokens read by atof with empty tokens skipped (CString::Tokenize), a token with no
        // number in front reading 0.
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="10300014"><level value="1"><motion><attack point="p0"><arrow overlap="1.0" bounceType=" 1x" bounceCount="+3" bounceRadius="1.5x" bounceOverlap="x" collision="30,,30,100," collisionAdd="x,1, 2" rayType="" /></attack></motion></level></skill>
              <skill id="10300015"><level value="1"><motion><attack point="p0"><arrow bounceRadius="2e2" collision="30,30,100,1" collisionAdd="-.5e1,1e,." /></attack></motion></level></skill>
            </ms2>
            """);
        Dictionary<(int Skill, short Level, int Motion, int Attack), (PlayedClientSkills.AttackArrow, string)> read = PlayedClientSkills.ReadAttackArrows([document]);
        Assert.That(read[(10300014, 1, 0, 0)].Item1, Is.EqualTo(new PlayedClientSkills.AttackArrow(1, 0, 0, 0, 1, 3, 1.5f, 1, new Vector3(30, 30, 100), new Vector3(0, 1, 2), 0)));
        Assert.That(read[(10300015, 1, 0, 0)].Item1, Is.EqualTo(new PlayedClientSkills.AttackArrow(0, 0, 0, 0, 0, 0, 200, 1, Vector3.Zero, new Vector3(-5, 1, 0), 0)));
    }

    [Test]
    public void ClientArrowIsTakenAtTheSamePoint() {
        var bouncing = new PlayedClientSkills.AttackArrow(1, 1, 1, 1, 3, 160, 300, 1, new Vector3(30, 30, 100), new Vector3(0, 0, 50), 2);
        Assert.That(PlayedClientSkills.TakeArrow(bouncing, "p0", "p0"), Is.EqualTo(new SkillMetadataArrow(
            Overlap: true, Explosion: true, RayPhysXTest: true, NonTarget: SkillTargetType.Owner, BounceType: BounceType.Pierce,
            BounceCount: 160, BounceRadius: 300, BounceOverlap: true, Collision: new Vector3(30, 30, 100),
            CollisionAdd: new Vector3(0, 0, 50), RayType: 2)));
        // Another point at that place: the data pack's arrow stays.
        Assert.That(PlayedClientSkills.TakeArrow(bouncing, "p1", "p0"), Is.Null);
        // An arrow that does not bounce keeps no bounce overlap, though the client's default gives it 1.
        var straight = new PlayedClientSkills.AttackArrow(0, 0, 0, 0, 0, 0, 0, 1, Vector3.Zero, Vector3.Zero, 0);
        Assert.That(PlayedClientSkills.TakeArrow(straight, "p0", "p0")?.BounceOverlap, Is.False);
    }

    [Test]
    public void AnyPushTypeButZeroIsAPush() {
        // The client takes push -1 (6 KR attacks) as a push for the hit reaction and super armor, as it does 3.
        foreach (int type in new[] { 1, 2, 3, 4, 5, 6, -1 }) {
            Assert.That(PlayedClientSkills.IsPush(type), Is.True, $"type {type}");
        }
        Assert.That(PlayedClientSkills.IsPush(0), Is.False);
    }

    private static (int, int, bool) Kept(PlayedClientSkills.Entry entry) => (entry.MainType, entry.RechargeMaxCount, entry.RechargeShared);

    [Test]
    public void RechargeSkillIsNotCastWithNoUseLeft() {
        // 3 uses, the running cooldown ends at 10000.
        Assert.That(SkillCastRules.RechargeEmptyShortfall(2, 3, 10_000, 5_000), Is.EqualTo(0), "a use is left");
        Assert.That(SkillCastRules.RechargeEmptyShortfall(3, 3, 10_000, 5_000), Is.EqualTo(10_000 - SkillCastRules.JobCooldownSlackMs - 5_000));
        Assert.That(SkillCastRules.RechargeEmptyShortfall(3, 3, 10_000, 10_000 - SkillCastRules.JobCooldownSlackMs), Is.EqualTo(0));
        Assert.That(SkillCastRules.RechargeEmptyShortfall(3, 0, 10_000, 5_000), Is.EqualTo(0), "no recharge skill");
        // The uses the server counts out come back as the client's do.
        (long end, int uses) = SkillCastRules.SettleRecharge(10_000, 3, 10_000, 10_000);
        Assert.That(SkillCastRules.RechargeEmptyShortfall(uses, 3, end, 10_000), Is.EqualTo(0));
    }

    [Test]
    public void RechargeSkillWaitsItsGapAfterAUse() {
        // A gap of 4 s (longer than the clock's cast-back allowance, ClockRate.CastBackMs); the last use at
        // client tick 1000, arrived at 50000.
        long required = (long) (4000 * SkillCastRules.ShortCooldownShare);
        Assert.That(required - ClockRate.CastBackMs, Is.GreaterThan(200));
        Assert.That(SkillCastRules.RechargeGapShortfall(4f, 1000 + 4000, 1000, 54_000, 50_000), Is.EqualTo(0));
        Assert.That(SkillCastRules.RechargeGapShortfall(4f, 1000 + 200, 1000, 50_200, 50_000), Is.EqualTo(SkillCastRules.ClientRefused), "early by the client's own ticks");
        Assert.That(SkillCastRules.RechargeGapShortfall(4f, 1000 + 4000, 1000, 50_200, 50_000), Is.EqualTo(required - 200), "only arrives early");
        Assert.That(SkillCastRules.RechargeGapShortfall(0, 1000 + 1, 1000, 50_001, 50_000), Is.EqualTo(0), "no gap");
    }

    [Test]
    public void CancelIsCastUidThenCaster() {
        // Made-up ids. 12 bytes after the opcode.
        Maple2.PacketLib.Tools.ByteWriter writer = Maple2.Server.Game.Packets.SkillPacket.Cancel(0x0102030405060708, 0x00112233);
        byte[] expected = [0x3F, 0x00, 0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01, 0x33, 0x22, 0x11, 0x00];
        Assert.That(writer.Buffer.Take(writer.Length).ToArray(), Is.EqualTo(expected));
    }

    private static SkillMetadataMotion Motion(string sequence) {
        var property = (SkillMetadataMotionProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataMotionProperty)) with {
            SequenceName = sequence,
            SequenceSpeed = 1,
        };
        return new SkillMetadataMotion(property, [], new Dictionary<string, byte>());
    }

    // A level with no sequence (Stinky Rafflesia's 60077122 names none) fires at once: the cast was cancelled before, so the npc
    // never attacked with it. The model's sequences are not asked.
    [Test]
    public void LevelWithoutSequenceFiresAtOnce() {
        int asked = 0;
        bool Play() {
            asked++;
            return false;
        }
        Assert.Multiple(() => {
            Assert.That(SkillCastRules.StartOf([Motion("")], Play), Is.EqualTo(SkillCastRules.CastStart.FireNow));
            Assert.That(SkillCastRules.StartOf([Motion(""), Motion("")], Play), Is.EqualTo(SkillCastRules.CastStart.FireNow));
            Assert.That(SkillCastRules.StartOf([], Play), Is.EqualTo(SkillCastRules.CastStart.FireNow));
            Assert.That(asked, Is.EqualTo(0));
        });
    }

    // A level with a sequence plays it, and a motion that cannot play its own (the model lacks it, or it names none
    // beside one that does) is cancelled as before.
    [Test]
    public void LevelWithSequencePlaysOrCancels() {
        Assert.Multiple(() => {
            Assert.That(SkillCastRules.StartOf([Motion("Attack_01_A")], () => true), Is.EqualTo(SkillCastRules.CastStart.Play));
            Assert.That(SkillCastRules.StartOf([Motion("Attack_01_A")], () => false), Is.EqualTo(SkillCastRules.CastStart.Cancel));
            Assert.That(SkillCastRules.StartOf([Motion(""), Motion("Attack_01_A")], () => false), Is.EqualTo(SkillCastRules.CastStart.Cancel));
        });
    }

    // A model with no animation row (23000046's npc data names a kfm the model pack does not ship) is not cancelled: its
    // cast fires each attack of the motion without keys. Its sequences are not asked; a level without a sequence still
    // fires at once.
    [Test]
    public void ModelWithoutRowFiresKeyless() {
        int asked = 0;
        bool Play() {
            asked++;
            return false;
        }
        var attack = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack));
        SkillMetadataMotion threeHits = Motion("Attack_01_A") with { Attacks = [attack, attack, attack] };
        Assert.Multiple(() => {
            Assert.That(SkillCastRules.StartOf([Motion("Attack_01_A")], Play, hasRig: false), Is.EqualTo(SkillCastRules.CastStart.NoRig));
            Assert.That(SkillCastRules.StartOf([Motion(""), Motion("Attack_01_A")], Play, hasRig: false), Is.EqualTo(SkillCastRules.CastStart.NoRig));
            Assert.That(SkillCastRules.StartOf([Motion("")], Play, hasRig: false), Is.EqualTo(SkillCastRules.CastStart.FireNow));
            Assert.That(asked, Is.EqualTo(0));
            Assert.That(SkillCastRules.KeylessAttacks(threeHits), Is.EqualTo(new byte[] { 0, 1, 2 }));
            Assert.That(SkillCastRules.KeylessAttacks(Motion("Attack_01_A")), Is.Empty);
        });
    }

    // KR Mason 50102201 level 1: motion 0 plays Attack_01_A, motion 1 names no sequence. Motion 1 plays nothing, so the
    // cast ends after motion 0 (it was sent and then cancelled). A level with no sequence at all fires at once instead,
    // and motion 0 is never held back.
    [Test]
    public void MixedLevelEndsBeforeAMotionWithoutSequence() {
        SkillMetadataMotion[] mason = [Motion("Attack_01_A"), Motion("")];
        Assert.Multiple(() => {
            Assert.That(SkillCastRules.MotionPlaysNothing(mason, 0), Is.False);
            Assert.That(SkillCastRules.MotionPlaysNothing(mason, 1), Is.True);
            Assert.That(SkillCastRules.MotionPlaysNothing(mason, 2), Is.False);
            Assert.That(SkillCastRules.MotionPlaysNothing([Motion(""), Motion("")], 1), Is.False);
            Assert.That(SkillCastRules.MotionPlaysNothing([Motion("Attack_01_A"), Motion("Attack_01_B")], 1), Is.False);
        });
    }

    [Test]
    public void PlayedOnlyLevelIsBuiltAsTheClientLoadsIt() {
        // Made-up rows. What the level does not give is the client loaders' default: sequence speed 1 and faceTarget 1
        // (SkillMotionData), direction 3 (SkillAttackData, kept as null), count 1, hit speed 1 and push probability 1
        // (SkillDamage), fire count 1 and chain distance 150 (SkillActionSkill), whose rows are all splash ones.
        var document = new XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="300" originID="299">
                <basic mainType="4">
                  <kinds rangeType="2" element="3" groupIDs="7" unrideOnUse="1" />
                  <ui attackType="1" />
                  <stateAttr battle="1" superArmor="3" cooldownGroupID="12" rechargeMaxCount="2" rechargeShareOrigin="1" clearCooldownFromPVPZone="1" />
                  <condition onlyBattleRidingState="1" defaultRechargingCooldownTime="1.5" sp="40">
                    <requireMapCodes code="2000001" /><weapon lh="0" rh="32" /><requireEffect code="5" /><requireEffect code="6" />
                    <hasNotAdditionalEffectGroup id="11" />
                  </condition>
                </basic>
                <level value="2" cooldown="7500" sp="15" meso="100">
                  <detectProperty distance="300" />
                  <motion sequenceName="Attack_01_A" movedistance="50" faceTarget="0">
                    <attack point="p0" targetCount="3" direction="1" compulsionType="1,3" splashActiveSkillID="301">
                      <range rangeType="box" distance="150" width="80" includeCaster="1" applyTarget="1" castTarget="2"
                             targetSelectType="1" targetHasBuffID="400" targetHasNotBuffID="401" applyTargetIgnoreNpcRanks="1,2" />
                      <damage rate="1.25" value="5000000000" push="1" pushdistance="100" />
                      <actionSkill skillID="301,302" level="2,3" delay="200" chain="1" />
                    </attack>
                    <attack point="p0"><range targetHasBuffID="500" /><actionSkill skillID="303" level="1" linkSkillID="304" fireCount="2" chainDistance="90" /></attack>
                  </motion>
                </level>
              </skill>
            </ms2>
            """);
        XmlElement skill = (XmlElement) document.SelectSingleNode("ms2/skill")!;
        XmlElement level = (XmlElement) skill.SelectSingleNode("level")!;
        SkillMetadataLevel built = PlayedClientSkills.BuildLevel(skill, level);
        SkillMetadataProperty property = PlayedClientSkills.BuildProperty(skill, 2);
        SkillMetadataState state = PlayedClientSkills.BuildState(300, skill);
        Assert.Multiple(() => {
            Assert.That(property.RangeType, Is.EqualTo((RangeType) 2));
            Assert.That(property.Element, Is.EqualTo((Element) 3));
            Assert.That(property.AttackType, Is.EqualTo((AttackType) 1));
            Assert.That((property.SkillGroup, property.MaxLevel, property.MainType, property.UnrideOnUse), Is.EqualTo((7, (short) 2, 4, true)));
            // No releaseObjectWeapon: the client's default is true (SkillData ctor, commonfiles/skilloverlapcompare.cpp:670).
            Assert.That(property.ReleaseObjectWeapon, Is.True);
            Assert.That((state.InBattle, state.SuperArmor, state.CooldownGroupId, state.RechargeMaxCount, state.RechargeShared, state.ClearCooldownOnPvpZone),
                Is.EqualTo((true, (SuperArmor) 3, 12, 2, true, true)));

            Assert.That(built.Condition.CooldownTime, Is.EqualTo(7.5f));
            Assert.That((built.Condition.Level, built.Condition.Probability, built.Condition.Gender), Is.EqualTo((1, 1f, Gender.All)));
            Assert.That((built.Condition.OnlyOnBattleMount, built.Condition.AllowOnBattleMount, built.Condition.RechargeGap), Is.EqualTo((true, false, 1.5f)));
            Assert.That(built.Condition.Maps, Is.EqualTo(new[] { 2000001 }));
            Assert.That(built.Condition.Weapon.Select(weapon => (weapon.LeftHand.Type, weapon.RightHand.Type)), Is.EqualTo(new[] { (0, 32) }));
            Assert.That(built.Condition.RequireEffects, Is.EqualTo(new[] { 5, 6 }));
            Assert.That(built.Condition.NotEffectGroups, Is.EqualTo(new[] { 11 }));
            Assert.That(built.Condition.Stat, Is.EqualTo(new Dictionary<BasicAttribute, long> { [BasicAttribute.Spirit] = 40 }), "the condition's sp");
            Assert.That(built.Consume.Meso, Is.EqualTo(100));
            Assert.That(built.Consume.Stat, Is.EqualTo(new Dictionary<BasicAttribute, long> { [BasicAttribute.Spirit] = 15 }));
            Assert.That((built.Detect.IncludeCaster, built.Detect.Distance), Is.EqualTo((false, 300f)));

            SkillMetadataMotion motion = built.Motions.Single();
            Assert.That(motion.MotionProperty.SequenceName, Is.EqualTo("Attack_01_A"));
            Assert.That((motion.MotionProperty.SequenceSpeed, motion.MotionProperty.MoveDistance, motion.MotionProperty.FaceTarget), Is.EqualTo((1f, 50f, false)));
            Assert.That(motion.AttackPoints, Is.EqualTo(new Dictionary<string, byte> { ["p0"] = byte.MaxValue }), "a point named twice");

            SkillMetadataAttack first = motion.Attacks[0];
            Assert.That((first.TargetCount, first.Direction), Is.EqualTo((3, (int?) 1)));
            Assert.That(first.CompulsionTypes, Is.EqualTo(new[] { (CompulsionType) 1, (CompulsionType) 3 }));
            Assert.That(first.SplashActiveSkillIds, Is.EqualTo(new[] { 301 }));
            Assert.That(first.Range.Type, Is.EqualTo(PlayedClientSkills.ShapeType("box")));
            Assert.That((first.Range.Distance, first.Range.Width), Is.EqualTo((150f, 80f)));
            Assert.That((first.Range.IncludeCaster, first.Range.ApplyTarget, first.Range.CastTarget),
                Is.EqualTo(((IncludeCasterType) 1, (ApplyTargetType) 1, (SkillTargetType) 2)));
            Assert.That((first.Range.Select?.Mode, first.Range.Select?.BuffId, first.Range.HasNotBuffId), Is.EqualTo(((int?) 1, (int?) 400, 401)));
            Assert.That(first.Range.IgnoreNpcClasses, Is.EqualTo(new[] { 1, 2 }));
            Assert.That((first.Damage.Count, first.Damage.Rate, first.Damage.HitSpeed, first.Damage.Value), Is.EqualTo((1, 1.25f, 1f, 5000000000L)));
            Assert.That((first.Damage.Push?.Distance, first.Damage.Push?.Probability), Is.EqualTo(((float?) 100f, (float?) 1f)));
            SkillEffectMetadata splash = first.Skills.Single();
            Assert.That(splash.Skills.Select(entry => (entry.Id, entry.Level)), Is.EqualTo(new[] { (301, (short) 2), (302, (short) 3) }));
            Assert.That((splash.FireCount, splash.Condition, splash.Splash?.Delay, splash.Splash?.Chain?.Distance), Is.EqualTo((1, (SkillEffectMetadataCondition?) null, (int?) 200, (float?) 150f)));

            SkillMetadataAttack second = motion.Attacks[1];
            Assert.That((second.Direction, second.Range.Select, second.Range.HasNotBuffId), Is.EqualTo(((int?) null, (SkillMetadataRangeSelect?) null, 0)),
                "the buff fields are read only with a targetSelectType");
            Assert.That((second.Damage.Count, second.Damage.Push), Is.EqualTo((1, (SkillMetadataPush?) null)));
            SkillEffectMetadata linked = second.Skills.Single();
            Assert.That(linked.Skills.Select(entry => (entry.Id, entry.Level, entry.LinkId)), Is.EqualTo(new[] { (303, (short) 1, 304) }));
            Assert.That((linked.FireCount, linked.Splash?.Chain), Is.EqualTo((2, (SkillEffectMetadataChain?) null)));
        });
    }

    // Elixir 20000004's skill 90000010 names its item in targetItem (count 1) and carries no useItem: before, the
    // cast took nothing and the stack stayed at its count. A targetItem row with a count now takes the item, once.
    [Test]
    public void TargetItemCast_TakesItsItem() {
        var elixir = new Maple2.File.Parser.Xml.Skill.TargetItem {
            item = [new Maple2.File.Parser.Xml.Skill.ConsumeItem { id = 20000004, count = 1 }],
        };
        var uncounted = new Maple2.File.Parser.Xml.Skill.TargetItem {
            item = [new Maple2.File.Parser.Xml.Skill.ConsumeItem { id = 20000004, count = 0 }],
        };
        Assert.Multiple(() => {
            Assert.That(SkillMapper.TakesItem(elixir), Is.True);
            Assert.That(SkillMapper.TakesItem(uncounted), Is.False);
            Assert.That(SkillMapper.TakesItem(new Maple2.File.Parser.Xml.Skill.TargetItem()), Is.False);
            Assert.That(SkillMapper.TakesItem(null), Is.False);

            Assert.That(SkillCastRules.ConsumesItem(false, 2, false, takesItem: true), Is.True);
            Assert.That(SkillCastRules.ConsumesItem(false, 2, true, takesItem: true), Is.False, "once per cast");
            Assert.That(SkillCastRules.ConsumesItem(false, 2, false, takesItem: false), Is.False);
        });
    }

    // A played client's level added to a data pack potion skill keeps the pack's targetItem take.
    [Test]
    public void PlayedClientLevel_OfAPackSkill_KeepsTheItemTake() {
        var document = new XmlDocument();
        document.LoadXml("""<ms2><skill id="90000010"><basic><condition /></basic><level value="2" /></skill></ms2>""");
        XmlElement skill = (XmlElement) document.SelectSingleNode("ms2/skill")!;
        SkillMetadataLevel built = PlayedClientSkills.BuildLevel(skill, (XmlElement) skill.SelectSingleNode("level")!);
        SkillMetadataLevel pack = built with { Consume = built.Consume with { TakesItem = true } };
        Assert.That(PlayedClientSkills.WithPackLevel(built, pack).Consume.TakesItem, Is.True);
    }

    // A played client's level added to a data pack item skill: before, the added level had UseItem false and the
    // pack condition's jobs and level left out, so the cast took it as a job skill's and skipped its condition and
    // cooldown. It now takes them from the pack's nearest level and keeps the client's cooldown and weapons.
    [Test]
    public void PlayedClientLevel_OfAPackSkill_TakesThePackLevelsItemUseAndCondition() {
        var document = new XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="310">
                <basic><condition><weapon lh="0" rh="32" /><requireEffect code="7" /><hasNotAdditionalEffectGroup id="10" /></condition></basic>
                <level value="3" cooldown="4000" sp="5" />
              </skill>
            </ms2>
            """);
        XmlElement skill = (XmlElement) document.SelectSingleNode("ms2/skill")!;
        SkillMetadataLevel built = PlayedClientSkills.BuildLevel(skill, (XmlElement) skill.SelectSingleNode("level")!);
        SkillMetadataLevel pack = built with {
            Condition = built.Condition with { Level = 20, JobCode = [JobCode.Knight], CooldownTime = 9f, Weapon = [], RequireEffects = null, NotEffectGroups = [11] },
            Consume = built.Consume with { UseItem = true, Stat = new Dictionary<BasicAttribute, long>() },
        };
        SkillMetadataLevel added = PlayedClientSkills.WithPackLevel(built, pack);
        Assert.Multiple(() => {
            Assert.That(added.Consume.UseItem, Is.True);
            Assert.That((added.Condition.Level, added.Condition.JobCode), Is.EqualTo(((short) 20, new[] { JobCode.Knight })));
            Assert.That(added.Condition.CooldownTime, Is.EqualTo(4f));
            Assert.That(added.Condition.Weapon!.Select(weapon => weapon.RightHand.Type), Is.EqualTo(new[] { 32 }));
            Assert.That((added.Condition.RequireEffects, added.Condition.NotEffectGroups), Is.EqualTo((new[] { 7 }, new[] { 10 })), "the client's effect rows");
            Assert.That(added.Consume.Stat, Is.EqualTo(new Dictionary<BasicAttribute, long> { [BasicAttribute.Spirit] = 5 }));

            Assert.That(PlayedClientSkills.NearestLevel(new short[] { 1, 2, 5 }, 3), Is.EqualTo((short?) 2));
            Assert.That(PlayedClientSkills.NearestLevel(new short[] { 4, 5 }, 3), Is.EqualTo((short?) 4));
            Assert.That(PlayedClientSkills.NearestLevel(new short[] { }, 3), Is.Null);
        });
    }

    // The client fires an attack by its place in its motion, so the data pack's attacks of a motion take the client's
    // order: each client attack pairs with the first data pack attack of its point after the last one paired, a client
    // attack with none is built from the client's row and a data pack attack no client attack takes is left out; the
    // points are then counted again (a point named twice is 0xFF). Made-up rows.
    [Test]
    public void PlayedClientAttacks_PairWithThePacksByPointInOrder() {
        Assert.Multiple(() => {
            Assert.That(PlayedClientSkills.AlignAttacks(new[] { "a", "b", "c" }, new[] { "a", "b", "c" }), Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(PlayedClientSkills.AlignAttacks(new[] { "a", "c" }, new[] { "a", "b", "c" }), Is.EqualTo(new[] { 0, -1, 1 }), "a client attack the pack lacks");
            Assert.That(PlayedClientSkills.AlignAttacks(new[] { "a", "b", "c" }, new[] { "a", "c" }), Is.EqualTo(new[] { 0, 2 }), "a pack attack the client lacks");
            Assert.That(PlayedClientSkills.AlignAttacks(new[] { "b", "a" }, new[] { "a", "b" }), Is.EqualTo(new[] { 1, -1 }), "in order only");
            Assert.That(PlayedClientSkills.AlignAttacks(new[] { "a", "a" }, new[] { "a", "a", "a" }), Is.EqualTo(new[] { 0, 1, -1 }));
            Assert.That(PlayedClientSkills.AttackPoints(new[] { "a", "b", "a" }), Is.EquivalentTo(new Dictionary<string, byte> { ["a"] = 0xFF, ["b"] = 1 }));
        });

        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <level value="1">
              <motion><attack point="a" /></motion>
              <motion><attack point="a"><actionSkill skillID="20,21" level="1,1" /><actionSkill skillID="30" level="2" /></attack><attack point="b" /></motion>
            </level>
            """);
        System.Xml.XmlElement level = document.DocumentElement!;
        Assert.That(PlayedClientSkills.MotionAttacks(level, 1, 2)!.Select(attack => attack.GetAttribute("point")), Is.EqualTo(new[] { "a", "b" }));
        Assert.That(PlayedClientSkills.MotionAttacks(level, 1, 3), Is.Null, "another motion count: no pair by place");
        Assert.That(PlayedClientSkills.MotionAttacks(level, 2, 2), Is.Null);

        System.Xml.XmlElement attack = PlayedClientSkills.MotionAttacks(level, 1, 2)![0];
        SkillEffectMetadata pack = PlayedClientSkills.BuildAttack(attack).Skills[1];
        SkillEffectMetadata[] missing = PlayedClientSkills.MissingSplashes(attack, [pack]);
        Assert.That(missing.Select(splash => splash.Skills.Select(skill => skill.Id).ToArray()), Is.EqualTo(new[] { new[] { 20, 21 } }), "the row the pack has (30) is not added again");
        Assert.That(PlayedClientSkills.MissingSplashes(attack, []).Length, Is.EqualTo(2));
    }

    // The client's second row of a skill the attack fires already is a splash of its own (120010020: 120010021 at once
    // and again after 100 ms), and is added after the one WithClientSplashes paired.
    [Test]
    public void MissingSplashes_AddsTheClientsSecondRowOfTheSameSkill() {
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <attack point="p0">
              <actionSkill skillID="120010021" level="1" useDirection="1" />
              <actionSkill skillID="120010021" level="1" delay="100" fireCount="2" useDirection="1" />
            </attack>
            """);
        System.Xml.XmlElement attack = document.DocumentElement!;
        SkillEffectMetadata[] both = PlayedClientSkills.BuildAttack(attack).Skills;

        SkillEffectMetadata[] missing = PlayedClientSkills.MissingSplashes(attack, [both[0]]);

        Assert.That(missing.Select(splash => (splash.FireCount, splash.Splash!.Delay)), Is.EqualTo(new[] { (2, 100) }));
        Assert.That(PlayedClientSkills.MissingSplashes(attack, both), Is.Empty);
    }

    // A paired attack's splash row takes the client's row of the same skills (10100191: the client's p0 fires
    // 10100192 6 times at 500 ms, the data pack's row 2 times at 2000 ms).
    [Test]
    public void PlayedClientSplashes_TakeTheClientsValues() {
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <level value="11">
              <motion sequenceName="Attack_01_A"><attack point="p0"><actionSkill skillID="10100192" level="11" interval="500" immediateActive="1" fireCount="6" useDirection="1" /></attack></motion>
            </level>
            """);
        System.Xml.XmlElement attack = PlayedClientSkills.MotionAttacks(document.DocumentElement!, 0, 1)![0];
        var condition = (SkillEffectMetadataCondition) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SkillEffectMetadataCondition));
        var splash = new SkillEffectMetadataSplash(2000, 500, 0, false, false, false, false, false, false, null);
        SkillEffectMetadata[] pack = [
            new(2, [new SkillEffectMetadata.Skill(10100192, 11)], condition, splash),
            new(1, [new SkillEffectMetadata.Skill(10100193, 11)], condition, splash),
            new(1, [new SkillEffectMetadata.Skill(10100192, 11)], condition, null),
        ];
        SkillEffectMetadata[] taken = PlayedClientSkills.WithClientSplashes(attack, pack, out int changed);
        Assert.Multiple(() => {
            Assert.That(changed, Is.EqualTo(1));
            Assert.That(taken[0].FireCount, Is.EqualTo(6));
            Assert.That(taken[0].Skills, Is.EqualTo(new[] { new SkillEffectMetadata.Skill(10100192, 11) }));
            Assert.That(taken[0].Splash!.Interval, Is.EqualTo(500));
            Assert.That(taken[0].Splash!.Delay, Is.EqualTo(0), "the client's row has no delay");
            Assert.That(taken[0].Splash!.ImmediateActive, Is.True);
            Assert.That(taken[0].Splash!.UseDirection, Is.True);
            Assert.That(taken[0].Condition, Is.SameAs(condition), "the row's condition is not replaced");
            Assert.That(taken[1], Is.SameAs(pack[1]), "no client row of its skills");
            Assert.That(taken[2], Is.SameAs(pack[2]), "not a splash row");
        });
    }

    // A paired attack or a level keeps only the data pack's link rows whose skills the client's attack or level names
    // (10700001 level 1: the client's p1 attack fires no additional effect, the data pack's fires 10700001 there too;
    // 10800151: the client's level adds 10800151, the data pack's level 10800151 to 10800155). A row kept by its id
    // with another level (taken over by the client's values elsewhere) and a row without skills stay.
    [Test]
    public void PlayedClientLinks_DropRowsTheClientLacks() {
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <skill>
              <level value="1">
                <motion sequenceName="Attack_01_A"><attack point="p0"><actionAdditional additionalID="10700001" level="1" /></attack><attack point="p1" /></motion>
              </level>
              <level value="2"><actionAdditional additionalID="10800151" level="2" skillTarget="1" /><actionSkill skillID="10800160" level="1" /></level>
            </skill>
            """);
        var levels = document.DocumentElement!.ChildNodes.OfType<System.Xml.XmlElement>().ToArray();
        System.Xml.XmlElement[] attacks = PlayedClientSkills.MotionAttacks(levels[0], 0, 1)!;
        var condition = (SkillEffectMetadataCondition) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SkillEffectMetadataCondition));
        SkillEffectMetadata Row(params int[] ids) => new(1, ids.Select(id => new SkillEffectMetadata.Skill(id, 1)).ToArray(), condition, null);

        SkillEffectMetadata[] p0 = [Row(10700001)], p1 = [Row(10700001), Row()];
        var dropped = new List<SkillEffectMetadata>();
        SkillEffectMetadata[] keptP0 = PlayedClientSkills.WithoutRowsClientLacks(attacks[0], p0, dropped);
        SkillEffectMetadata[] keptP1 = PlayedClientSkills.WithoutRowsClientLacks(attacks[1], p1, dropped);
        Assert.Multiple(() => {
            Assert.That(keptP0, Is.EqualTo(p0));
            Assert.That(keptP1, Is.EqualTo(new[] { p1[1] }), "the row without skills stays");
            Assert.That(dropped, Is.EqualTo(new[] { p1[0] }));
        });

        SkillEffectMetadata[] level = [Row(10800151), Row(10800152), Row(10800153, 10800151), Row(10800160), Row(10800155)];
        dropped.Clear();
        SkillEffectMetadata[] kept = PlayedClientSkills.WithoutRowsClientLacks(levels[1], level, dropped);
        Assert.Multiple(() => {
            Assert.That(kept, Is.EqualTo(new[] { level[0], level[2], level[3] }), "level 1 rows of 10800151 stay against the client's level 2 row; a row naming one of the client's skills stays");
            Assert.That(dropped, Is.EqualTo(new[] { level[1], level[4] }));
        });
    }

    // A level with another motion count than the data pack's takes the client's motions (50000036 level 1: the data
    // pack has two motions, Attack_01_A and Attack_01_B, the client one, Attack_01_A with a move distance of 120).
    [Test]
    public void PlayedClientMotions_TakeTheClientsListOnAnotherCount() {
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <level value="1">
              <motion sequenceName="Attack_01_A" movedistance="120" faceTarget="0"><attack point="p0" targetCount="1" attacktype="1"><range rangeType="box" distance="180" height="130" width="60" applyTarget="1" castTarget="1" /><damage rate="1" /></attack></motion>
            </level>
            """);
        System.Xml.XmlElement level = document.DocumentElement!;
        SkillMetadataMotion[] motions = PlayedClientSkills.ClientMotions(level, 2)!;
        Assert.Multiple(() => {
            Assert.That(motions.Select(motion => motion.MotionProperty.SequenceName), Is.EqualTo(new[] { "Attack_01_A" }));
            Assert.That(motions[0].MotionProperty.MoveDistance, Is.EqualTo(120));
            Assert.That(motions[0].Attacks.Select(attack => attack.Point), Is.EqualTo(new[] { "p0" }));
            Assert.That(motions[0].Attacks[0].Range.Distance, Is.EqualTo(180));
            Assert.That(PlayedClientSkills.ClientMotions(level, 1), Is.Null, "the same motion count pairs by place");
        });
    }

    // KR item skills: 90000032 (health 200), 90000333 (spirit 70), 90000334 (health 3410 and spirit 50: only health is
    // tested, as the client tests the first pool an effect recovers), and an effect with no recovery (90000900).
    [Test]
    public void RecoveryFullRefusal_IsTheClientsAnswer() {
        static AdditionalEffectMetadataRecovery Rec(long hp = 0, float hpRate = 0, long sp = 0, long ep = 0) =>
            new(0, hp, hpRate, 0, sp, 0, 0, ep, 0, false);
        (long, long) full = (100, 100), notFull = (99, 100);
        Assert.Multiple(() => {
            Assert.That(SkillCastRules.RecoveryFullRefusal([Rec(hp: 200)], full, notFull, notFull), Is.EqualTo(8));
            Assert.That(SkillCastRules.RecoveryFullRefusal([Rec(hp: 200)], notFull, full, full), Is.Null);
            Assert.That(SkillCastRules.RecoveryFullRefusal([Rec(hpRate: 0.25f)], full, notFull, notFull), Is.EqualTo(8));
            Assert.That(SkillCastRules.RecoveryFullRefusal([Rec(sp: 70)], notFull, full, notFull), Is.EqualTo(9));
            Assert.That(SkillCastRules.RecoveryFullRefusal([Rec(ep: 10)], notFull, notFull, full), Is.EqualTo(10));
            Assert.That(SkillCastRules.RecoveryFullRefusal([Rec(hp: 3410, sp: 50)], notFull, full, notFull), Is.Null, "health first, spirit not tested");
            Assert.That(SkillCastRules.RecoveryFullRefusal([Rec(hp: 3410, sp: 50)], full, notFull, notFull), Is.EqualTo(8));
            Assert.That(SkillCastRules.RecoveryFullRefusal([null, Rec()], full, full, full), Is.Null, "no recovery");
            Assert.That(SkillCastRules.RecoveryFullRefusal([Rec(sp: 70), Rec(hp: 200)], full, notFull, notFull), Is.EqualTo(8), "every effect is tested");
            Assert.That(SkillCastRules.RecoveryFullRefusal([Rec(hp: 200)], (120, 100), notFull, notFull), Is.EqualTo(8), "over the total");
        });
    }

    // FUN_14176a8c0's answer 0x20: a job level 2 skill (main or sub) on a GuildPvp instance field; 0x21: a main type 4
    // skill without a held weapon of that skill.
    [Test]
    public void GuildPvpAwakeningAndHeldWeapon_AreTheClientsAnswers() {
        JobTable.Skill[] awakening = [new JobTable.Skill(10300001, [10300002], 10, 0)];
        bool Awakening(int skillId = 10300001, bool later = false, bool guildPvp = true, JobTable.Skill[]? skills = null) =>
            SkillCastRules.GuildPvpAwakeningRefuses(skillId, later, guildPvp, () => skills ?? awakening);
        Assert.Multiple(() => {
            Assert.That(Awakening(), Is.True);
            Assert.That(Awakening(skillId: 10300002), Is.True);
            Assert.That(Awakening(skillId: 10300003), Is.False);
            Assert.That(Awakening(guildPvp: false), Is.False);
            Assert.That(Awakening(later: true), Is.False);
            Assert.That(Awakening(skills: []), Is.False);
            Assert.That(SkillCastRules.HeldWeaponRefuses(90000001, false, 4, null), Is.True);
            Assert.That(SkillCastRules.HeldWeaponRefuses(90000001, false, 4, 90000002), Is.True);
            Assert.That(SkillCastRules.HeldWeaponRefuses(90000001, false, 4, 90000001), Is.False);
            Assert.That(SkillCastRules.HeldWeaponRefuses(90000001, true, 4, null), Is.False);
            Assert.That(SkillCastRules.HeldWeaponRefuses(90000001, false, 0, 90000002), Is.False);
        });
    }
}
