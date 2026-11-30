using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// The player's stamina (EP) rules: a cast with an EP cost takes it when it is paid, the first refill comes one
// StaminaRegenInterval (500 ms) after a use with no RecoveryEPWaitTick on top, full EP stays full, and a held state
// skill pays its cost at entry and again each second (SkillCastRules.StateSkillTickMs).
public class StaminaRulesTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Interval = 500; // userStat ep_inv
    private TestGameSession test = null!;
    private FieldPlayer player => test.Session.Player;
    private Stat stamina => player.Stats.Values[BasicAttribute.Stamina];
    private RegenClock clock = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000003));
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(player, test.Session.Field);
        clock = new RegenClock();
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(player, clock);
        typeof(FieldPlayer).GetField("regenStats", Any)!.SetValue(player, new Dictionary<BasicAttribute, Tuple<BasicAttribute, BasicAttribute>>());
        typeof(Actor<Player>).GetField("Logger", Any)!.SetValue(player, Serilog.Log.Logger.ForContext<FieldPlayer>());
        typeof(FieldManager).GetProperty(nameof(FieldManager.FieldTick))!.SetValue(test.Session.Field, 10_000L);
        Set(120, 120);
        test.TakeSent();
    }

    private void Set(long total, long current) => (stamina.Total, stamina.Current) = (total, current);

    // A skill that costs `ep` stamina.
    private SkillRecord Skill(long ep) {
        SkillMetadata skill = QuestConditionWiringTests.CastSkill(20000011);
        skill = skill with {
            Data = skill.Data with { Consume = skill.Data.Consume with { Stat = new Dictionary<BasicAttribute, long> { [BasicAttribute.Stamina] = ep } } },
        };
        return new SkillRecord(skill, 1, player);
    }

    private int StatPackets() => test.TakeSentOps().Count(op => op == SendOp.Stat);

    [Test]
    public void ACastWithAnEpCost_TakesItOnce() {
        Assert.That(player.SkillCastConsume(Skill(40)), Is.True);
        Assert.That(stamina.Current, Is.EqualTo(80));
        Assert.That(StatPackets(), Is.EqualTo(1));
    }

    [Test]
    public void ACastWithTooLittleEp_PaysNothing() {
        Set(120, 30);
        Assert.That(player.SkillCastConsume(Skill(40)), Is.False);
        Assert.That(stamina.Current, Is.EqualTo(30));
        Assert.That(StatPackets(), Is.Zero);
    }

    // RecoveryEPWaitTick (1000) is not applied to a use: the client does not read it (FORK.md, Stamina refill).
    [Test]
    public void TheFirstRefill_ComesOneIntervalAfterTheCast() {
        Assert.That(player.SkillCastConsume(Skill(40)), Is.True);
        Assert.That(clock.TryTick(BasicAttribute.Stamina, 10_000 + Interval - 1, Interval), Is.False);
        Assert.That(clock.TryTick(BasicAttribute.Stamina, 10_000 + Interval, Interval), Is.True);
        Assert.That(clock.TryTick(BasicAttribute.Stamina, 10_000 + 2 * Interval, Interval), Is.True);
    }

    [Test]
    public void ARefillAtFullEp_ChangesNothingAndSendsNothing() {
        Assert.That(player.RecoverStamina(10), Is.Zero);
        Assert.That(stamina.Current, Is.EqualTo(120));
        Assert.That(StatPackets(), Is.Zero);
    }

    [Test]
    public void ARefill_StopsAtTheTotal() {
        Set(120, 115);
        Assert.That(player.RecoverStamina(10), Is.EqualTo(5));
        Assert.That(stamina.Current, Is.EqualTo(120));
    }

    [Test]
    public void FullEp_IsNotListedForRegen_AndAUseIs() {
        var regenStats = (Dictionary<BasicAttribute, Tuple<BasicAttribute, BasicAttribute>>) typeof(FieldPlayer).GetField("regenStats", Any)!.GetValue(player)!;
        player.CheckRegen();
        Assert.That(regenStats.ContainsKey(BasicAttribute.Stamina), Is.False);
        player.ConsumeStamina(10);
        player.CheckRegen();
        Assert.That(regenStats.ContainsKey(BasicAttribute.Stamina), Is.True);
    }

    // A held state skill pays at entry (StateSkillHandler, SkillCastConsume) and again at each tick
    // (FieldPlayer.UpdateStateSkill, SkillCastConsume), 1000 ms apart. The client's own check once a second takes
    // nothing: it leaves the state when the EP shown is under the level's ep (StateMoveSkill, statemanager.cpp:794-801).
    // So the first second of a 20 EP state costs 40 here: the entry charge and the first tick's.
    [Test]
    public void AHeldStateSkill_PaysAtEntryAndAtEachTick() {
        SkillRecord state = Skill(20);
        Assert.That(player.SkillCastConsume(state), Is.True);
        Assert.That(stamina.Current, Is.EqualTo(100));
        Assert.That(player.SkillCastConsume(state), Is.True);
        Assert.That(stamina.Current, Is.EqualTo(80));
    }

    // Entering with 39 EP pays 20 and leaves 19: the first tick finds less than the level's ep and ends the state,
    // where the client's check of the same 19 would end it too (it checks the EP the server reports, 19 < 20).
    [Test]
    public void AHeldStateSkillEnteredWithLessThanTwiceItsCost_EndsAtTheFirstTick() {
        Set(120, 39);
        SkillRecord state = Skill(20);
        Assert.That(player.SkillCastConsume(state), Is.True);
        Assert.That(stamina.Current, Is.EqualTo(19));
        Assert.That(player.SkillCastConsume(state), Is.False);
        Assert.That(stamina.Current, Is.EqualTo(19));
    }
}
