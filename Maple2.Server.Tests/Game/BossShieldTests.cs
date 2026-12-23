using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;

namespace Maple2.Server.Tests.Game;

// The skill-break shields of the boss npcs: only the named dots break them (attackPossible), a refused skill hit takes 1
// off, and the npc's AI and the trigger scripts read how the shield ended (remainShieldHP, brokenShieldSuccess,
// brokenShieldFail, brokenShieldRemainTick). The effects are small copies of KR 62100016 and 50004546.
public class BossShieldTests : NpcCastFixture {
    private const int Shield = 62100016;
    private const int OtherShield = 50004546;
    private const int Breaker = 120030007;
    private const int OtherDot = 120030008;
    private const int Limit = 70002201;
    private const long BossHealth = 1_000_000;

    private long BossHp => npc.Stats.Values[BasicAttribute.Health].Current;
    private Buff Held => npc.Buffs.EnumerateBuffs(Shield).Single();

    private (int Remain, int Success, int Fail, int Tick) Result() => (Value("remainShieldHP"), Value("brokenShieldSuccess"),
        Value("brokenShieldFail"), Value("brokenShieldRemainTick"));

    private int Value(string key) => npc.AiExtraData.GetValueOrDefault(key, 0);

    private static AdditionalEffectMetadata ShieldEffect(int id, long health, int duration = 15000) => BuffAttributeTests.Effect(id,
        DisabledBuffTests.Property with { DurationTick = duration, AttackPossible = new AttackPossibleMetadata([90003005], [Breaker], 0) }) with {
        Shield = health > 0 ? new AdditionalEffectMetadataShield(health, 0f) : null,
        Dot = new AdditionalEffectMetadataDot(null, null),
    };

    [SetUp]
    public void StartBoss() {
        NpcMetadata boss = AiStateTests.Npc(CasterId);
        CasterMetadata = boss with { Stat = boss.Stat with { Stats = new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = BossHealth } } };
        StartCaster(["Idle_A"]);
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(Field.SkillMetadata)!;
        foreach (AdditionalEffectMetadata effect in new[] {
                     ShieldEffect(Shield, 1000), ShieldEffect(OtherShield, 500, 20000), ShieldEffect(Limit, 0),
                 }) {
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(effect.Id, effect.Level), effect]);
        }
    }

    private void Raise(int id = Shield) {
        Assert.That(npc.Buffs.AddBuff(npc, npc, id, 1, Field.FieldTick), Is.True);
        test.TakeSent();
    }

    private void Pass(long milliseconds) {
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Field.FieldTick + milliseconds);
        npc.Buffs.Update(Field.FieldTick);
    }

    // The first update is the effect's first proc; the shield ends at the next one past its 15 s.
    private void RunOut() {
        Pass(100);
        Pass(14901);
    }

    private static AdditionalEffectMetadataDot.DotDamage Dot(int value) => new(AttackType.None, Element.None, UseGrade: false, Rate: 0,
        HpValue: value, SpValue: 0, EpValue: 0, DamageByTargetMaxHp: 0, RecoverHpByDamage: 0, IsConstDamage: true, NotKill: false);

    private DotDamageRecord Tick(int value, int effectId = Breaker) => new(test.Session.Player, npc, Dot(value), effectId: effectId);

    private IReadOnlyList<(DamageType Type, long Amount)> Hit(int count = 1, float rate = 1) {
        const int skillId = 10000001;
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var attack = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            CompulsionTypes = [],
            Damage = new SkillMetadataDamage(Count: count, Rate: rate, HitSpeed: 0, HitDelay: 0, IsConstDamage: false, Value: 0,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        var record = new DamageRecord(new SkillMetadata(skillId, 1, null, property, null!, null!), attack) { SkillId = skillId };
        npc.ApplyDamage(test.Session.Player, record, attack);
        return record.Targets[npc.ObjectId].Damage;
    }

    [Test]
    public void ARaisedShieldTellsItsHealth() {
        Raise();
        Assert.That(Result(), Is.EqualTo((1000, 0, 0, 0)));
    }

    // A fixed tick of the named dot goes into the shield and is not sent; before, it went past the shield to the health.
    [Test]
    public void ATickOfTheNamedDotTakesTheShield() {
        Raise();
        DotDamageRecord tick = Tick(400);
        Assert.Multiple(() => {
            Assert.That((tick.HpAmount, tick.Sends), Is.EqualTo((0, false)));
            Assert.That(Held.ShieldHealth, Is.EqualTo(600));
            Assert.That(Result(), Is.EqualTo((600, 0, 0, 0)));
            Assert.That(Sent(SendOp.Buff, out _), Is.EqualTo(1), "the shield bar");
        });
        // A dot it does not name takes nothing.
        DotDamageRecord refused = Tick(400, OtherDot);
        Assert.That((refused.HpAmount, refused.Invincible, Held.ShieldHealth), Is.EqualTo((0, true, 600L)));
    }

    // The tick that breaks it takes the rest off the health, as in retail play (13346 on the last 6179 took 7167). The time
    // left is that of the shield, and the bar shows 0 before the effect goes.
    [Test]
    public void ABrokenShieldTellsItsTimeLeft() {
        Raise();
        Pass(5000);
        test.TakeSent();
        Assert.That(Tick(1300).HpAmount, Is.EqualTo(-300));
        Assert.Multiple(() => {
            Assert.That(npc.Buffs.HasBuff(Shield), Is.False);
            Assert.That(Result(), Is.EqualTo((0, 1, 0, 10000)));
            Sent(SendOp.Buff, out List<byte[]> packets);
            Assert.That(packets.Select(packet => new ByteReader(packet, 2).ReadByte()), Is.EqualTo(new byte[] { 2, 1 }), "the update, then the remove");
        });
        // The result stays: the scripts ask for it with an effect the AI puts on later.
        Pass(12000);
        Assert.That(Result(), Is.EqualTo((0, 1, 0, 10000)));
    }

    // A tick of just what is left breaks it (0 health removes the effect).
    [Test]
    public void AnExactTickBreaks() {
        Raise();
        Assert.That(Tick(1000).HpAmount, Is.EqualTo(0));
        Assert.That((npc.Buffs.HasBuff(Shield), Result()), Is.EqualTo((false, (0, 1, 0, 15000))));
    }

    [Test]
    public void AShieldThatRunsOutFails() {
        Raise();
        Tick(400);
        RunOut();
        Assert.That((npc.Buffs.HasBuff(Shield), Result()), Is.EqualTo((false, (0, 0, 1, 0))));
    }

    // The boss's next shield starts over, whatever the last one left: the AI asks for the fail first.
    [TestCase(true)]
    [TestCase(false)]
    public void TheNextShieldStartsOver(bool broken) {
        Raise();
        if (broken) {
            Tick(5000);
        } else {
            RunOut();
        }
        Raise();
        Assert.That(Result(), Is.EqualTo((1000, 0, 0, 0)));
    }

    // Taken off in another way: neither result.
    [Test]
    public void ACancelledShieldHasNoResult() {
        Raise();
        npc.Buffs.Remove(Shield, npc.ObjectId);
        Assert.That(Result(), Is.EqualTo((0, 0, 0, 0)));
    }

    // Two shields held: their health is summed, and only the end of the last one gives a result.
    [Test]
    public void OfTwoShieldsTheLastOneCounts() {
        Raise();
        Raise(OtherShield);
        Assert.That(Result(), Is.EqualTo((1500, 0, 0, 0)));
        Assert.That(Tick(1200).HpAmount, Is.EqualTo(0));
        Assert.That(npc.Buffs.EnumerateBuffs().Count(buff => buff.Metadata.Shield != null), Is.EqualTo(1));
        Assert.That(Result(), Is.EqualTo((300, 0, 0, 0)));
        Assert.That(Tick(350).HpAmount, Is.EqualTo(-50));
        Assert.That((Value("remainShieldHP"), Value("brokenShieldSuccess"), Value("brokenShieldFail")), Is.EqualTo((0, 1, 0)));
    }

    // Healing the npc gives the shield nothing.
    [Test]
    public void AHealLeavesTheShield() {
        Raise();
        Tick(400);
        npc.Stats.Values[BasicAttribute.Health].Add(1000);
        Pass(100);
        Assert.That(Result(), Is.EqualTo((600, 0, 0, 0)));
    }

    // A refused skill hit on the shield: a normal hit of 0 that takes 1 off the shield and fires the hit events. Before, it
    // was an invincible hit, which fires none, so the effect that casts the named dot never started.
    [Test]
    public void ARefusedHitTakesOneOffTheShield() {
        Raise();
        Assert.That(Hit(count: 3).ToArray(), Is.EqualTo(Enumerable.Repeat((DamageType.Normal, 0L), 3).ToArray()));
        Assert.That((BossHp, Held.ShieldHealth, Value("remainShieldHP")), Is.EqualTo((BossHealth, 997L, 997)));
        // A skill without damage takes nothing.
        Hit(rate: 0);
        Assert.That(Held.ShieldHealth, Is.EqualTo(997));
    }

    // A limit without a shield still refuses as an invincible one.
    [Test]
    public void ARefusedHitWithoutAShieldIsInvincible() {
        Raise(Limit);
        Assert.That(Hit().ToArray(), Is.EqualTo(new[] { (DamageType.Invincible, 0L) }));
    }

    // A player's shield takes a constant tick as well.
    [Test]
    public void AConstantTickGoesThroughAPlayersShield() {
        FieldPlayer player = test.Session.Player;
        Assert.That(player.Buffs.AddBuff(player, player, OtherShield, 1, Field.FieldTick), Is.True);
        Assert.That(new DotDamageRecord(npc, player, Dot(600), effectId: Breaker).HpAmount, Is.EqualTo(-100));
        Assert.That(player.Buffs.HasBuff(OtherShield), Is.False);
    }

    // The players' hits come on other threads than the end of the shield's time: broken just before, the end that was on
    // its way changes nothing. Before, the boss had a success and a fail, and its AI asks for the fail first.
    [Test]
    public void TheTimeOfABrokenShieldChangesNothing() {
        Raise();
        Pass(100);
        Buff held = Held;
        Tick(1300);
        Pass(14901);
        test.TakeSent();
        held.Update(Field.FieldTick);
        Assert.That(Result(), Is.EqualTo((0, 1, 0, 14900)));
        Assert.That(Sent(SendOp.Buff, out _), Is.EqualTo(0), "no second remove");
    }

    // The ticks of eight players at the same moment: each takes its part, the shield breaks once, and what it did not take
    // goes to the health. Before, two of them took the same health of the shield, or each broke it.
    [Test]
    public void TicksAtTheSameMomentEachTakeTheirPart() {
        const int players = 8;
        for (int round = 0; round < 300; round++) {
            Raise();
            Buff held = Held;
            long left = 0;
            Together(players, _ => {
                for (int i = 0; i < 10; i++) {
                    Interlocked.Add(ref left, -Tick(9).HpAmount);
                }
            });
            Assert.That((held.ShieldHealth, left, Result()), Is.EqualTo((280L, 0L, (280, 0, 0, 0))), $"round {round}");
            Together(players, _ => Interlocked.Add(ref left, -Tick(40).HpAmount));
            Assert.That((left, Result()), Is.EqualTo((40L, (0, 1, 0, 15000))), $"round {round}");
            Assert.That(npc.Buffs.HasBuff(Shield), Is.False, $"round {round}");
            test.TakeSent();
        }
    }

    // A shield is whole for everyone who finds it. Before, it was held for a moment with 0 health, and a hit then broke it:
    // a success with all of the time left.
    [Test]
    public void AShieldIsWholeFromItsFirstMoment() {
        int empty = 0;
        Meanwhile(2, () => {
            if (npc.Buffs.EnumerateBuffs().ToArray().Any(buff => buff is { Id: Shield, ShieldHealth: 0 })) {
                Interlocked.Increment(ref empty);
            }
        }, () => {
            for (int i = 0; i < 20_000; i++) {
                npc.Buffs.AddBuff(npc, npc, Shield, 1, Field.FieldTick);
                npc.Buffs.Remove(Shield, npc.ObjectId);
                test.TakeSent();
            }
        });
        Assert.That(empty, Is.EqualTo(0));
    }

    // Dots of players tick while shields come and go on another thread. Before, a hit read the list as it changed and failed.
    // A shield they break (this thread may stand still for long enough) took a hit for each point of its health.
    [Test]
    public void TicksWhileShieldsComeAndGoAllHit() {
        const int threads = 4;
        long hits = 0;
        IReadOnlyCollection<Exception> failed = Meanwhile(threads, () => {
            Tick(1);
            Interlocked.Increment(ref hits);
        }, () => {
            for (int i = 0; i < 5000; i++) {
                long before = Interlocked.Read(ref hits);
                npc.Buffs.AddBuff(npc, npc, Shield, 1, Field.FieldTick);
                npc.Buffs.Remove(Shield, npc.ObjectId);
                if (Value("brokenShieldSuccess") != 0) {
                    Assert.That(Interlocked.Read(ref hits) - before, Is.GreaterThanOrEqualTo(1000 - threads), $"raise {i} broken");
                }
                Assert.That(Value("remainShieldHP"), Is.EqualTo(0), $"raise {i}");
                test.TakeSent();
            }
        });
        Assert.That(failed, Is.Empty);
    }

    // Runs one action over and over on other threads until the other one is done; gives the first errors of the former.
    private static IReadOnlyCollection<Exception> Meanwhile(int threads, Action again, Action run) {
        var failed = new ConcurrentQueue<Exception>();
        bool stop = false;
        Task[] tasks = Enumerable.Range(0, threads).Select(_ => Task.Factory.StartNew(() => {
            while (!Volatile.Read(ref stop)) {
                try {
                    again();
                } catch (Exception e) when (failed.Count < 5) {
                    failed.Enqueue(e);
                } catch (Exception) {
                    // enough of them
                }
            }
        }, TaskCreationOptions.LongRunning)).ToArray();
        try {
            run();
        } finally {
            Volatile.Write(ref stop, true);
            Task.WaitAll(tasks);
        }
        return failed;
    }

    private static void Together(int threads, Action<int> run) {
        using var start = new Barrier(threads);
        Task.WaitAll(Enumerable.Range(0, threads).Select(i => Task.Factory.StartNew(() => {
            start.SignalAndWait();
            run(i);
        }, TaskCreationOptions.LongRunning)).ToArray());
    }
}
