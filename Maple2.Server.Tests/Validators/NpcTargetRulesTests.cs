using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Validators;

public class NpcTargetRulesTests {
    // A dead actor is not a target, so a monster drops it and does not pick it again before the revive.
    [TestCase(false, false, true)]
    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, true, false)]
    public void CanTarget_OnlyTheLivingAndVisible(bool dead, bool invisible, bool expected) {
        Assert.That(NpcTargetRules.CanTarget(dead, invisible), Is.EqualTo(expected));
    }

    // A monster (1/2) and a battle npc (friendly 1, 2/1) fight each other; a monster leaves alone a talk npc
    // (friendly 2), a guarded object of 2/4 and another monster; a monster of 4/2 hits only the 2/4 npcs.
    [TestCase(0, 1, 1, 1, true)]
    [TestCase(1, 2, 0, 2, true)]
    [TestCase(0, 1, 2, 1, false)]
    [TestCase(0, 1, 1, 4, false)]
    [TestCase(0, 4, 1, 4, true)]
    [TestCase(0, 4, 1, 1, false)]
    [TestCase(0, 1, 0, 2, false)]
    [TestCase(1, 2, 1, 1, false)]
    [TestCase(2, 2, 0, 2, true)]
    public void FightsNpc_OtherSideAndASharedGroupBit(int attackerFriendly, int attackGroup, int targetFriendly, int defenseGroup, bool expected) {
        Assert.That(NpcTargetRules.FightsNpc(attackerFriendly, attackGroup, targetFriendly, defenseGroup), Is.EqualTo(expected));
    }

    // The walk home heals a living mob that is below full health: not a dead one, not one killed before the walk
    // started (no health left), not a linked member, not one already at full health, not one with a dealer still near.
    [TestCase(false, false, 50L, 100L, false, true)]
    [TestCase(false, false, 1L, 100L, false, true)]
    [TestCase(false, false, 100L, 100L, false, false)]
    [TestCase(false, false, 0L, 100L, false, false)]
    [TestCase(true, false, 50L, 100L, false, false)]
    [TestCase(false, true, 50L, 100L, false, false)]
    [TestCase(false, false, 50L, 100L, true, false)]
    public void HealsOnReturn_OnlyALivingDamagedMobOutsideALink(bool dead, bool linked, long current, long total, bool dealerNear, bool expected) {
        Assert.That(NpcTargetRules.HealsOnReturn(dead, linked, current, total, dealerNear), Is.EqualTo(expected));
    }

    // The leash heal's health: the full health, or a masterHP summon's summoned health within the full health.
    [TestCase(100L, null, 100L)]
    [TestCase(100L, 40L, 40L)]
    [TestCase(100L, 400L, 100L)]
    public void ReturnHealth_IsTheSummonedHealthWithinTheTotal(long total, long? summoned, long expected) {
        Assert.That(NpcTargetRules.ReturnHealth(total, summoned), Is.EqualTo(expected));
    }

    // A no_die npc is held at 1 health by damage; healing and npcs without the tag are unchanged.
    [TestCase(100, -500, true, -99)]
    [TestCase(100, -20, true, -20)]
    [TestCase(1, -5, true, 0)]
    [TestCase(100, -500, false, -500)]
    [TestCase(100, 50, true, 50)]
    public void HealthChange_NoDieHoldsHealthAtOne(long current, long change, bool noDie, long expected) {
        Assert.That(NpcTargetRules.HealthChange(current, change, noDie), Is.EqualTo(expected));
    }

    // KR AI_Archeon.xml <MinimumHp hpPercent="84" />, commented as health that does not fall below 84% whatever the
    // attack: on a 1000-health npc a hit of 500 from full stops at 840, a hit at 850 takes 10, one at the floor takes
    // nothing. Healing and a cleared floor (bare <MinimumHp />, 0) pass unchanged.
    [TestCase(1000, -500, 840, -160)]
    [TestCase(850, -500, 840, -10)]
    [TestCase(840, -500, 840, 0)]
    [TestCase(800, -500, 840, 0)]
    [TestCase(1000, -100, 840, -100)]
    [TestCase(900, 50, 840, 50)]
    [TestCase(1000, -500, 0, -500)]
    public void FloorChange_DamageStopsAtTheFloor(long current, long change, long floor, long expected) {
        Assert.That(NpcTargetRules.FloorChange(current, change, floor), Is.EqualTo(expected));
    }

    // A MinimumHp floor is its percent of the full health, rounded down. KR boss totals reach tens of billions, where
    // a float product (84 / 100f * total) lands about 1000 health off: 30000000000 at 84% is 25200000000 exactly.
    [TestCase(84f, 30000000000L, 25200000000L)]
    [TestCase(84f, 100L, 84L)]
    [TestCase(59f, 999L, 589L)]
    [TestCase(0f, 30000000000L, 0L)]
    [TestCase(50f, 0L, 0L)]
    public void MinimumHealth_ThePercentOfTheFullHealth(float percent, long total, long expected) {
        Assert.That(NpcTargetRules.MinimumHealth(percent, total), Is.EqualTo(expected));
    }

    // KR AI_ZakumBrown CurseZakumArms: rank 1 is the player who dealt the body the most damage, rank 2 the second.
    // Equal totals go to the lower object id; a rank nobody holds (or a dealer with no damage) gives 0.
    [TestCase(1, 12)]
    [TestCase(2, 11)]
    [TestCase(3, 13)]
    [TestCase(4, 0)]
    [TestCase(0, 12)]
    public void RankedDealer_ThePlaceByDamageDealt(int rank, int expected) {
        (int, long)[] dealers = [(13, 300), (11, 500), (12, 900), (14, 0)];
        Assert.That(NpcTargetRules.RankedDealer(dealers, rank), Is.EqualTo(expected));
    }

    [Test]
    public void RankedDealer_EqualTotalsGoToTheLowerId() {
        (int, long)[] dealers = [(22, 400), (21, 400)];
        Assert.Multiple(() => {
            Assert.That(NpcTargetRules.RankedDealer(dealers, 1), Is.EqualTo(21));
            Assert.That(NpcTargetRules.RankedDealer(dealers, 2), Is.EqualTo(22));
            Assert.That(NpcTargetRules.RankedDealer([], 1), Is.EqualTo(0));
        });
    }

    // A Dummy model without a shown bar is a script marker; a Dummy with a bar is an object to guard.
    [TestCase("Dummy", false, true)]
    [TestCase("Dummy", true, false)]
    [TestCase("02010018_Helena", false, false)]
    public void IsScriptMarker_DummyWithoutABar(string model, bool showsHpBar, bool expected) {
        Assert.That(NpcTargetRules.IsScriptMarker(model, showsHpBar), Is.EqualTo(expected));
    }

    // isKeepBattle holds a target that is out of sight, never one that is gone (dead or off the field).
    [TestCase(false, false, false, false)]
    [TestCase(false, false, true, false)]
    [TestCase(false, true, false, true)]
    [TestCase(false, true, true, false)]
    [TestCase(true, false, false, true)]
    [TestCase(true, false, true, true)]
    [TestCase(true, true, true, true)]
    public void LosesTarget_KeepBattleDoesNotHoldAGoneTarget(bool gone, bool outOfSight, bool keepBattle, bool expected) {
        Assert.That(NpcTargetRules.LosesTarget(gone, outOfSight, keepBattle), Is.EqualTo(expected));
    }

    // The walk to a target stops when the npc drops that target (0) or takes another one.
    [TestCase(101, 101, false)]
    [TestCase(101, 0, true)]
    [TestCase(101, 102, true)]
    public void ChaseEnds_WhenTheChasedActorIsNoLongerTheTarget(int chased, int target, bool expected) {
        Assert.That(NpcTargetRules.ChaseEnds(chased, target), Is.EqualTo(expected));
    }

    // A friendly npc a script walks along a path keeps to it; a monster on one, or an npc off one, fights.
    [TestCase(1, true, true)]
    [TestCase(2, true, true)]
    [TestCase(1, false, false)]
    [TestCase(0, true, false)]
    [TestCase(0, false, false)]
    public void HoldsScriptPath_OnlyForAFriendlyNpcOnAScriptsPath(int friendly, bool onScriptPath, bool expected) {
        Assert.That(NpcTargetRules.HoldsScriptPath(friendly, onScriptPath), Is.EqualTo(expected));
    }
}
