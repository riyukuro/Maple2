using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// An attack with compulsionType 1 cannot be evaded, but it can be blocked: in KMS2 and GMS2 packets no hit of one is a
// Miss, and one of 50100082 was blocked by a player with perfect guard.
public class UnevadableHitTests {
    private static readonly CompulsionType[] Hit = [CompulsionType.Hit, CompulsionType.Interrupt]; // as 50100082
    private static readonly CompulsionType[] Interrupt = [CompulsionType.Interrupt];

    private static FieldPlayer Player() {
        var test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000023));
        return test.Session.Player;
    }

    private static DamageType? Roll(FieldPlayer caster, FieldPlayer target, CompulsionType[] types) =>
        DamageCalculator.HitRoll(caster, target, new DamagePropertyRecord { Rate = 1, AttackType = AttackType.Physical, CompulsionTypes = types });

    private static void Hold(FieldPlayer target, BuffCompulsionEventType type) {
        AdditionalEffectMetadata effect = DisabledBuffTests.Effect(10700193, compulsion: new AdditionalEffectMetadataStatus.CompulsionEvent(type, 1f, []));
        var held = (ConcurrentDictionary<int, List<Buff>>) typeof(BuffManager).GetField("buffs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target.Buffs)!;
        held[10700193] = [DisabledBuffTests.Held(effect, true)];
    }

    [Test]
    public void TrueEvasionDoesNotEvadeIt() {
        FieldPlayer caster = Player();
        FieldPlayer target = Player();
        target.Stats.Values[SpecialAttribute.TrueEvasion].AddTotal(1000);
        Assert.That(Roll(caster, target, []), Is.EqualTo(DamageType.Miss));
        Assert.That(Roll(caster, target, Interrupt), Is.EqualTo(DamageType.Miss));
        Assert.That(Roll(caster, target, Hit), Is.Null);
    }

    // An accuracy of 0 misses every hit (Damage.HitRate).
    [Test]
    public void ALowAccuracyDoesNotMissWithIt() {
        FieldPlayer caster = Player();
        FieldPlayer target = Player();
        Stat accuracy = caster.Stats.Values[BasicAttribute.Accuracy];
        accuracy.AddTotal(-accuracy.Total);
        target.Stats.Values[BasicAttribute.Evasion].AddTotal(100_000);
        Assert.That(Roll(caster, target, []), Is.EqualTo(DamageType.Miss));
        Assert.That(Roll(caster, target, Hit), Is.Null);
    }

    [Test]
    public void AnEvasionBuffDoesNotEvadeIt() {
        FieldPlayer target = Player();
        Hold(target, BuffCompulsionEventType.EvasionChanceOverride);
        Assert.That(Roll(Player(), target, []), Is.EqualTo(DamageType.Miss));
        Assert.That(Roll(Player(), target, Hit), Is.Null);
    }

    [Test]
    public void ItIsStillBlocked() {
        FieldPlayer guard = Player();
        guard.Stats.Values[BasicAttribute.PerfectGuard].AddTotal(1000);
        Assert.That(Roll(Player(), guard, Hit), Is.EqualTo(DamageType.Block));

        FieldPlayer blocker = Player();
        Hold(blocker, BuffCompulsionEventType.BlockChance);
        Assert.That(Roll(Player(), blocker, Hit), Is.EqualTo(DamageType.Block));
    }
}
