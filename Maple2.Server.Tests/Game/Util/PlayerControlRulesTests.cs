using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game.Util;

// A player's crowd control as the server holds it: the effects that control the player, the stun sub state the
// client takes for each stun value (AdditionalCliList::FUN_1409713b0), and the watch on requests a stunned player
// sends, which logs them and refuses the casts by default, the others with the switch on.
public class PlayerControlRulesTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static AdditionalEffectMetadata Effect(int id, AdditionalEffectMetadataProperty property) => BuffAttributeTests.Effect(id, property);

    private static readonly AdditionalEffectMetadataProperty Plain = DisabledBuffTests.Property with { DurationTick = 10000 };

    // KR rows: 10300268 a freeze (stun 3), 50002106 confusionMove, 60071071 skillUseDisable 4, 50001401 noFly.
    private static readonly AdditionalEffectMetadata Freeze = Effect(10300268, Plain with { Stun = 3, ImmuneBreak = 5 });
    private static readonly AdditionalEffectMetadata Confusion = Effect(50002106, Plain with { ConfusionMove = true });
    private static readonly AdditionalEffectMetadata Silence = Effect(60071071, Plain with { SkillUseDisableMask = 4 });
    private static readonly AdditionalEffectMetadata NoFly = Effect(50001401, Plain with { NoFly = true });

    [Test]
    public void HeldNamesEachControllingEffect() {
        PlayerControlRules.Held held = PlayerControlRules.Of([(Freeze, true, false), (Confusion, true, false), (Silence, true, false), (NoFly, true, false)]);
        Assert.That(held, Is.EqualTo(new PlayerControlRules.Held(10300268, 3, 50002106, 60071071, 50001401)));
        Assert.That(held.Stunned, Is.True);
        Assert.That(PlayerControlRules.Of(Array.Empty<(AdditionalEffectMetadata, bool, bool)>()), Is.EqualTo(new PlayerControlRules.Held(0, 0, 0, 0, 0)));
    }

    // A disabled effect counts for nothing; a suspended one (its holder rides a battle mount) keeps its stun only.
    [Test]
    public void DisabledCountsForNothingSuspendedKeepsOnlyTheStun() {
        Assert.That(PlayerControlRules.Of([(Freeze, false, false), (Confusion, false, false)]), Is.EqualTo(new PlayerControlRules.Held(0, 0, 0, 0, 0)));
        PlayerControlRules.Held suspended = PlayerControlRules.Of([(Freeze, true, true), (Confusion, true, true), (Silence, true, true), (NoFly, true, true)]);
        Assert.That(suspended, Is.EqualTo(new PlayerControlRules.Held(10300268, 3, 0, 0, 0)));
    }

    [Test]
    public void SilenceByIdListToo() {
        AdditionalEffectMetadata ids = Effect(10, Plain with { SkillUseDisableIds = [10200001] });
        Assert.That(PlayerControlRules.Of([(ids, true, false)]).SilenceId, Is.EqualTo(10));
    }

    // The sub state of the client's StateStun for each stun value (0x3d for 2 and 6 as it first lies down, 0x40 for a
    // value it does not name).
    [TestCase(1, ActorSubState.Stun_Standing, 0x40)]
    [TestCase(2, ActorSubState.Stun_LieStart, 0x3d)]
    [TestCase(3, ActorSubState.Stun_Freezing, 0x41)]
    [TestCase(4, ActorSubState.Stun_Snare, 0x42)]
    [TestCase(5, ActorSubState.Stun_Vomit, 0x43)]
    [TestCase(6, ActorSubState.Stun_LieStart, 0x3d)]
    [TestCase(7, ActorSubState.Stun_Frozen, 0x44)]
    [TestCase(8, ActorSubState.Stun_Stuck, 0x45)]
    [TestCase(99, ActorSubState.Stun_Custom, 0x46)]
    public void StunSubStateFollowsTheClient(int stun, ActorSubState sub, int wire) {
        Assert.That(PlayerControlRules.StunSubState(stun), Is.EqualTo(sub));
        Assert.That((int) sub, Is.EqualTo(wire));
    }

    [Test]
    public void TheStunSettingRefusesCastsUnlessItNamesAnotherMode() {
        Assert.That(PlayerControlRules.ParseStun(null), Is.EqualTo(PlayerControlRules.StunMode.Casts));
        Assert.That(PlayerControlRules.ParseStun(""), Is.EqualTo(PlayerControlRules.StunMode.Casts));
        foreach (string log in new[] { "0", "log", " Off ", "false" }) {
            Assert.That(PlayerControlRules.ParseStun(log), Is.EqualTo(PlayerControlRules.StunMode.LogOnly), log);
        }
        Assert.That(PlayerControlRules.ParseStun("1"), Is.EqualTo(PlayerControlRules.StunMode.All));
        Assert.That(PlayerControlRules.ParseStun("True"), Is.EqualTo(PlayerControlRules.StunMode.All));
    }

    [Test]
    public void TheSwitchIsOffUnlessSet() {
        Assert.That(PlayerControlRules.Switch(null), Is.False);
        Assert.That(PlayerControlRules.Switch(""), Is.False);
        Assert.That(PlayerControlRules.Switch("0"), Is.False);
        Assert.That(PlayerControlRules.Switch("false"), Is.False);
        Assert.That(PlayerControlRules.Switch("1"), Is.True);
        Assert.That(PlayerControlRules.Switch("True"), Is.True);
    }

    [Test]
    public void OnlyAHeldStunWithTheSwitchOnRefuses() {
        var stunned = new PlayerControlRules.Held(10300268, 3, 0, 0, 0);
        var free = new PlayerControlRules.Held(0, 0, 50002106, 60071071, 50001401);
        Assert.That(PlayerControlRules.Refuses(stunned, false, true, 5000), Is.False);
        Assert.That(PlayerControlRules.Refuses(stunned, true, true, 5000), Is.True);
        Assert.That(PlayerControlRules.Refuses(free, true, true, 5000), Is.False);
    }

    // A client that did not report the stun yet may not have heard of it for StunHeardMs; near its end either may
    // have ended first.
    [TestCase(false, 12_000, false)]
    [TestCase(false, 12_001, true)]
    [TestCase(true, 10_001, true)]
    [TestCase(true, 14_499, true)]
    [TestCase(true, 14_500, false)]
    [TestCase(false, 14_500, false)]
    public void AStunRefusesOnlyWhenTheClientKnowsOfIt(bool reported, long tick, bool refused) {
        var stunned = new PlayerControlRules.Held(10300268, 3, 0, 0, 0, 10_000, 15_000);
        Assert.That(PlayerControlRules.Refuses(stunned, true, reported, tick), Is.EqualTo(refused));
    }

    // A cast the line held up is judged by when it was sent: here before the client can have heard of the stun.
    [Test]
    public void ACastSentBeforeTheStunWasHeardOfIsTaken() {
        var stunned = new PlayerControlRules.Held(10300268, 3, 0, 0, 0, 10_000, 20_000);
        Assert.That(PlayerControlRules.Refuses(stunned, true, false, 13_000), Is.True);
        Assert.That(PlayerControlRules.Refuses(stunned, true, false, 13_000, 3_000), Is.False);
        Assert.That(PlayerControlRules.Refuses(stunned, true, true, 13_000, 3_000), Is.True);

        var clock = new ClockRate(ClockRate.CastBoundMs, ClockRate.CastBackMs);
        clock.Start(500, 0);
        clock.Add(8_500, 8_000);
        Assert.That(clock.HeldUp(10_500, 13_000, 5_000), Is.EqualTo(3_000));
        Assert.That(clock.HeldUp(13_500, 13_000, 5_000), Is.Zero);
        Assert.That(clock.HeldUp(7_000, 13_000, 5_000), Is.Zero, "too old to be the time it was sent at");
    }

    // A new stun put on while an old one runs out: neither the time the old one was held nor the state the client reports
    // for it says that the client has heard of the new one. Before, both counted as one long stun.
    [Test]
    public void ANewStunWhileAnOldOneEndsIsJudgedByItself() {
        var watch = new StunWatch();
        var old = new PlayerControlRules.Held(10300268, 3, 0, 0, 0, 10_000, 15_000);
        var fresh = new PlayerControlRules.Held(10300269, 3, 0, 0, 0, 14_800, 18_000);
        Assert.That(PlayerControlRules.Refuses(old, true, watch.Knows(10_000, true, 14_900), 14_900), Is.False, "about to end");
        Assert.That(PlayerControlRules.Refuses(fresh, true, watch.Knows(14_800, false, 14_900), 14_900), Is.False, "just put on");
        watch.Ended(15_000);
        Assert.That(PlayerControlRules.Refuses(fresh, true, watch.Knows(14_800, true, 15_100), 15_100), Is.False, "the state reported can be the old one's");
        Assert.That(PlayerControlRules.Refuses(fresh, true, watch.Knows(14_800, true, 16_801), 16_801), Is.True, "held for longer than a packet takes");
    }

    // The client answers what the server asks when a stun starts, after it has read the stun: from then on it knows,
    // whatever ticks it sends. One that never answers is given no time to hear of the next one.
    [Test]
    public void TheAnswerSaysTheClientHasHeardOfTheStun() {
        var watch = new StunWatch();
        int number = watch.Began(10_000);
        Assert.That(watch.Knows(10_000, false, 10_500), Is.False);
        watch.Answered(number + 1, 10_300);
        Assert.That(watch.Knows(10_000, false, 10_700), Is.False, "not the number asked");
        watch.Answered(number, 10_400);
        Assert.That(watch.Knows(10_000, false, 10_700), Is.False, "may have been sent in the same frame");
        Assert.That(watch.Knows(10_000, false, 10_701), Is.True);
        Assert.That(watch.Knows(10_800, false, 10_900), Is.False, "a later stun");

        watch.Began(20_000);
        Assert.That(watch.Knows(20_000, false, 27_000), Is.False);
        Assert.That(watch.Knows(27_000, false, 27_001), Is.True, "the first one was never answered");
        watch.Answered(watch.Began(27_500), 27_600);
        Assert.That(watch.Knows(28_000, false, 28_001), Is.False, "it answers again");
    }

    // A skill without a motion changes no state in the client, and an item use is not tested for a stun there.
    [TestCase("Attack_A", false, true)]
    [TestCase("", false, false)]
    [TestCase("Attack_A", true, false)]
    public void AStunStopsOnlyASkillWithAMotionThatIsNoItemUse(string sequence, bool useItem, bool stops) {
        SkillMetadata skill = QuestConditionWiringTests.CastSkill(90000941);
        skill = skill with {
            Data = skill.Data with {
                Motions = [new SkillMetadataMotion(new SkillMetadataMotionProperty(sequence, 1, 0, false), [], new Dictionary<string, byte>())],
                Consume = skill.Data.Consume with { UseItem = useItem },
            },
        };
        Assert.That(PlayerControlRules.StunStops(skill), Is.EqualTo(stops));
        Assert.That(PlayerControlRules.StunStops(skill with { Data = skill.Data with { Motions = [] } }), Is.False);
    }

    [Test]
    public void TheQueryShowsTheStateAndTheStunSubState() {
        string[] lines = PlayerControlRules.Describe("Tester", ActorState.Stun, ActorSubState.Stun_Freezing,
            new PlayerControlRules.Held(10300268, 3, 0, 0, 50001401), PlayerControlRules.StunMode.LogOnly).ToArray();
        Assert.That(lines[0], Is.EqualTo("Tester: state Stun (0x12), sub Stun_Freezing (0x41)"));
        Assert.That(lines[1], Does.Contain("10300268").And.Contain("Stun_Freezing 0x41").And.Contain("0x12"));
        Assert.That(lines[2], Is.EqualTo("confusion: none"));
        Assert.That(lines[4], Is.EqualTo("no fly: 50001401"));
        Assert.That(lines[5], Does.Contain("off"));
    }

    // On a player in a field: a held freeze makes a request stunned (logged), refused with the switch on once the client
    // reported the stun; the state the client reports alone is logged and never refused; no stun, nothing.
    [Test]
    public void ARequestWhileStunned() {
        var test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        FieldManager field = test.Session.Field!;
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(Freeze.Id, Freeze.Level), Freeze]);
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(field, skills);
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!.SetValue(field, new FieldActor(field, 99, field.Metadata, null!));
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, field);
        FieldPlayer player = test.Session.Player;

        Assert.That(PlayerControlRules.Stunned(player, "Skill 10000001", refuse: true), Is.False);

        player.State = ActorState.Stun;
        Assert.That(PlayerControlRules.Stunned(player, "Skill 10000001", refuse: true), Is.False);
        player.State = ActorState.Idle;

        player.Buffs.AddBuff(player, player, Freeze.Id, Freeze.Level, field.FieldTick);
        Assert.That(player.Buffs.EnumerateBuffs(Freeze.Id), Has.Count.EqualTo(1));
        Assert.That(PlayerControlRules.Stunned(player, "Skill 10000001", refuse: true), Is.False, "the client may not know yet");
        // The client was asked, and its answer says that it has read the stun.
        long asked = player.Buffs.EnumerateBuffs(Freeze.Id).Single().StunSince;
        byte[] ask = test.TakeSent().Single(sent => BitConverter.ToUInt16(sent, 0) == (ushort) Maple2.Server.Core.Constants.SendOp.RequestClientTickSync);
        Assert.That(BitConverter.ToInt32(ask, 2), Is.EqualTo((int) asked));
        FieldInfo fieldTick = typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!;
        new Maple2.Server.Game.PacketHandlers.ResponseClientTickSyncHandler().Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteInt((int) asked);
            writer.WriteInt(1);
        }));
        Assert.That(PlayerControlRules.Stunned(player, "Skill 10000001", refuse: true), Is.False, "just answered");
        fieldTick.SetValue(field, asked + StunWatch.AnswerSlackMs + 1);
        Assert.That(PlayerControlRules.Stunned(player, "Skill 10000001", refuse: true), Is.True, "answered");
        fieldTick.SetValue(field, asked);
        player.State = ActorState.Stun;
        Assert.That(PlayerControlRules.Stunned(player, "Skill 10000001", refuse: false), Is.False);
        Assert.That(PlayerControlRules.Stunned(player, "Skill 10000001", refuse: true), Is.True);
        Assert.That(PlayerControlRules.Stunned(player, "Skill", true, 10000001, 0), Is.True);
        Assert.That(PlayerControlRules.Stunned(player, "RequestItemUse", false, 20000001), Is.False);
        Assert.That(PlayerControlRules.Of(player.Buffs.EnumerateBuffs()).StunId, Is.EqualTo(Freeze.Id));
    }
}
