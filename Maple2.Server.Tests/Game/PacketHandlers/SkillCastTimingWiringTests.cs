using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// What a cast's check asks of the cooldown and of the last cast's motion (SkillCastCheck, SkillHandler.HandleCancel).
// The client's cast check asks the cooldown of every skill (CSkillSystem::FUN_14176a530 calls FUN_141765fe0,
// skillslot.cpp:3129-3145) but a later motion of the cast (stateskill.cpp:2977), and the item, the full pool and the
// cooldown of every item skill (:3109-3146), useItem or a targetItem's takesItem. The skill ids are made up.
[NonParallelizable]
public class SkillCastTimingWiringTests : TriggerTestBase {
    private const int SkillId = 90000955;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    [TearDown]
    public void ResetMode() => CastCheckSetting.Mode = CastCheckSetting.Default;

    private void SetUpSkill(System.Func<SkillMetadata, SkillMetadata> change, MapType? field = null) {
        Start();
        MapMetadata map = TestGameSession.Map(2000001) with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true) };
        test.EnterMap(field is { } type ? map with { Property = map.Property with { Type = type } } : map);
        SkillMetadata cast = QuestConditionWiringTests.CastSkill(SkillId);
        var arrow = (SkillMetadataArrow) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataArrow));
        var attack = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            Arrow = arrow, TargetCount = 1,
            Range = (SkillMetadataRange) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataRange)),
        };
        SkillMetadataMotion motion = cast.Data.Motions[0] with { Attacks = [attack] };
        cast = cast with { Data = cast.Data with { Motions = [motion, motion] } };
        QuestConditionWiringTests.SetSkills(test, change(cast));
        test.Session.Player.Stats.Values[BasicAttribute.Health].Current = 100;
        typeof(Actor<Player>).GetField("Logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Session.Player, Serilog.Log.ForContext<Player>());
        typeof(FieldManager).GetField("fieldSkills", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldSkill>());
        typeof(FieldManager).GetField("removedSkills", Any)!.SetValue(Field, new ConcurrentDictionary<int, (FieldSkill, long)>());
        typeof(FieldPlayer).GetProperty("StateSyncTrackingTick", Any)!.SetValue(test.Session.Player, Field.FieldTick);
    }

    private static SkillMetadata Cooldown(SkillMetadata skill, float seconds) =>
        skill with { Data = skill.Data with { Condition = skill.Data.Condition with { CooldownTime = seconds, CooldownShownInUi = true } } };

    private void Handle(System.Action<Maple2.PacketLib.Tools.ByteWriter> write) {
        new SkillHandler { SkillMetadata = Field.SkillMetadata, TableMetadata = null! }.Handle(test.Session, TestGameSession.Packet(write));
    }

    private SkillRecord? Cast(long uid, int castTickOffset, byte motionPoint = 0, long itemUid = 0, short level = 1) {
        Handle(writer => {
            writer.WriteByte(0);
            writer.WriteLong(uid);
            writer.WriteInt((int) Field.FieldTick + castTickOffset);
            writer.WriteInt(SkillId);
            writer.WriteShort(level);
            writer.WriteByte(motionPoint);
            writer.Write(test.Session.Player.Position);
            writer.Write(Vector3.UnitY);
            writer.Write(Vector3.Zero);
            writer.WriteFloat(0);
            writer.WriteInt(0);
            writer.WriteBool(false);
            writer.WriteLong(itemUid);
            writer.WriteLong(0);
        });
        SkillRecord? record = test.Session.Player.ActiveSkills.Get(uid);
        return record != null && record.MotionPoint == motionPoint ? record : null;
    }

    // Whether a timing check found the cast early: LogGate counted it as refused or, log only, as not refused.
    private bool TimingFlagged() => Counted(test.Session.Config.CastRefusedLog) || Counted(test.Session.Config.CastLog);

    private static bool Counted(LogGate gate) => (long) typeof(LogGate).GetField("nextLog", Any)!.GetValue(gate)! != long.MinValue;

    // A skill outside the job trees with a cooldown (a shard's, a ride's): before, only a job skill's cooldown was
    // checked, so it could be cast again at once.
    [Test]
    public void NonJobSkillCastAgainOnItsCooldown_IsEarly() {
        SetUpSkill(skill => Cooldown(skill, 30));
        Assert.That(Cast(5, 0), Is.Not.Null);
        Assert.That(TimingFlagged(), Is.False);
        Assert.That(Cast(6, 100), Is.Null);
        Assert.That(Counted(test.Session.Config.CastRefusedLog), Is.True);
        Assert.That(Counted(test.Session.Config.CastLog), Is.False);
    }

    // The default refuses a cast on its cooldown and one that comes before the last motion's end, as enforce does; cooldown
    // takes the second, log both. The refused cast is answered with SkillUseFailed and starts nothing.
    [TestCase(CastCheckMode.LogOnly, false, false)]
    [TestCase(CastCheckMode.Cooldown, true, false)]
    [TestCase(CastCheckSetting.Default, true, true)]
    public void ModeSaysWhichEarlyCastIsRefused(CastCheckMode mode, bool cooldown, bool motion) {
        CastCheckSetting.Mode = mode;
        SetUpSkill(skill => Cooldown(skill, 30));
        Assert.That(Cast(5, 0), Is.Not.Null);
        test.TakeSent();
        Assert.That(Cast(6, 100), cooldown ? Is.Null : Is.Not.Null, "on its cooldown");
        Assert.That(test.TakeSentOps().Contains(SendOp.SkillUseFailed), Is.EqualTo(cooldown));

        SetUpSkill(skill => skill);
        typeof(ConfigManager).GetField("lastMotion", Any)!.SetValue(test.Session.Config,
            new SkillCastRules.LastMotion(SkillId, 9f, 9f, 1f, 100, Field.FieldTick, (int) Field.FieldTick));
        Assert.That(Cast(7, 100), motion ? Is.Null : Is.Not.Null, "in the last motion");
    }

    // The client puts itself in the battle stance when a battle skill's cast starts and only UserBattle ends it, so a
    // refusal is followed by the server's own state, as the original server sent it. Before, nothing ended the stance; a
    // cast of a level or a motion the server does not have got no answer at all.
    [TestCase(1, 0)]
    [TestCase(9, 0)]
    [TestCase(1, 7)]
    public void CastNotTaken_EndsTheClientsBattleStance(short level, byte motion) {
        SetUpSkill(skill => skill with { State = skill.State with { InBattle = true } });
        typeof(FieldPlayer).GetField("isDead", Any)!.SetValue(test.Session.Player, true); // refused
        Assert.That(Cast(5, 0, motion, level: level), Is.Null);
        AssertRefused(inBattle: false);
    }

    // In a fight the client keeps its stance; InBattle ends it when its time is over.
    [Test]
    public void CastNotTakenInAFight_KeepsTheStance() {
        SetUpSkill(skill => Cooldown(skill, 30) with { State = skill.State with { InBattle = true } });
        Assert.That(Cast(5, 0), Is.Not.Null);
        test.TakeSent();
        Assert.That(Cast(6, 100), Is.Null);
        AssertRefused(inBattle: true);
    }

    private void AssertRefused(bool inBattle) {
        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.SkillUseFailed, SendOp.UserBattle }));
        Assert.That(sent[1].Take(7), Is.EqualTo(SkillPacket.InBattle(test.Session.Player).Buffer.Take(7)));
        Assert.That(sent[1][6], Is.EqualTo(inBattle ? 1 : 0));
    }

    // A cooldown not shown in the UI runs at the cast motion's speed in the client (MyPC::FUN_141525ff0): at attack speed
    // 150 a 10 s one is over after 6.7 s. Before, it was held to 9.5 s.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void CooldownNotShown_EndsAtTheMotionsSpeed(bool shown, bool taken) {
        SetUpSkill(skill => {
            SkillMetadata cast = Cooldown(skill, 10);
            return cast with { Data = cast.Data with { Condition = cast.Data.Condition with { CooldownShownInUi = shown } } };
        });
        Stat speed = test.Session.Player.Stats.Values[BasicAttribute.AttackSpeed];
        speed.AddTotal(150 - speed.Total);
        Assert.That(Cast(5, 0), Is.Not.Null);
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Field.FieldTick + 6700);
        Assert.That(Cast(6, 0), taken ? Is.Not.Null : Is.Null);
    }

    // At attack speed 200 the client counts 150, so the 30 s are over after 20 s; the global client counts all 200 on a
    // field of type 14 (its calc_pc_asiR), where they are over after 15 s. Before, that cast was refused there too.
    [TestCase(MapType.None)]
    [TestCase(MapType.Event2)]
    public void AttackSpeedOver150_CountsOnTheGlobalClientsEventFields(MapType field) {
        SetUpSkill(skill => {
            SkillMetadata cast = Cooldown(skill, 30);
            return cast with { Data = cast.Data with { Condition = cast.Data.Condition with { CooldownShownInUi = false } } };
        }, field);
        Stat speed = test.Session.Player.Stats.Values[BasicAttribute.AttackSpeed];
        speed.AddTotal(200 - speed.Total);
        Assert.That(Cast(5, 0), Is.Not.Null);
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Field.FieldTick + 15000);
        Assert.That(Cast(6, 0), Maple2.Tools.ClientVersion.IsGms2 && field == MapType.Event2 ? Is.Not.Null : Is.Null);
    }

    // A later motion of the cast starts and asks no cooldown.
    [Test]
    public void LaterMotionOfTheCast_IsNotEarlyOnItsCooldown() {
        SetUpSkill(skill => Cooldown(skill, 30));
        Assert.That(Cast(5, 0), Is.Not.Null);
        Assert.That(Cast(5, 100, motionPoint: 1), Is.Not.Null);
        Assert.That(TimingFlagged(), Is.False);
    }

    // An item skill that takes its item through takesItem (an elixir's targetItem), not useItem: before, it skipped the
    // item skill checks, its cooldown among them, and two casts of it 100 ms apart both ran.
    [Test]
    public void TakesItemSkillOnItsCooldown_IsRefused() {
        SetUpSkill(skill => Cooldown(skill, 10) with {
            Data = Cooldown(skill, 10).Data with { Consume = new SkillMetadataConsume(0, false, 0, new Dictionary<BasicAttribute, long>(), TakesItem: true) },
        });
        ItemMetadata elixir = TestGameSession.Metadata(20000955) with { Skill = new ItemMetadataSkill(SkillId, 1, 0, 0) };
        test.Register(elixir);
        Assert.That(test.Session.Item.Inventory.Add(new Item(elixir, 1, 5), commit: true), Is.True);
        long itemUid = test.Session.Item.Inventory.Find(elixir.Id).Single().Uid;
        Assert.That(Cast(5, 0, itemUid: itemUid), Is.Not.Null, "the first cast");
        Assert.That(Cast(6, 100, itemUid: itemUid), Is.Null, "on its cooldown");
    }

    // A cancel after the cast took an attack point keeps the cast's motion for the next cast: the client sends one
    // there only past the motion's combo or end key (stateskill.cpp:952, :1004, :1025, :1064, :1541-1561). Before, it
    // cleared the motion and the next cast came in with no motion time.
    [Test]
    public void CancelAfterAnAttackPoint_KeepsTheMotion() {
        SetUpSkill(skill => skill);
        FieldInfo lastMotion = typeof(ConfigManager).GetField("lastMotion", Any)!;
        SkillRecord record = Cast(5, 0)!;
        lastMotion.SetValue(test.Session.Config, new SkillCastRules.LastMotion(SkillId, 1f, 1f, 1f, 100, Field.FieldTick, (int) Field.FieldTick));
        Assert.That(record.Hits.TakePoint(0, 0, held: false, count: 1, tick: Field.FieldTick), Is.True);
        CancelCast(5);
        Assert.That(lastMotion.GetValue(test.Session.Config), Is.Not.Null, "after an attack point");

        SetUpSkill(skill => skill);
        Cast(7, 0);
        lastMotion.SetValue(test.Session.Config, new SkillCastRules.LastMotion(SkillId, 1f, 1f, 1f, 100, Field.FieldTick, (int) Field.FieldTick));
        CancelCast(7);
        Assert.That(lastMotion.GetValue(test.Session.Config), Is.Null, "before any attack point");
    }

    private void SetTick(long tick) => typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);

    // The ticks come from the client. One that sends an old tick with each cast that is on time by its arrival made the
    // next cast on time by its ticks at once: two casts for each cooldown, for as long as it liked.
    [Test]
    public void OldTicks_GiveNoSecondCastInACooldown() {
        SetUpSkill(skill => Cooldown(skill, 6));
        test.Session.Player.Stats.Values[BasicAttribute.Health].Current = 100;
        long start = Field.FieldTick;
        test.Session.Config.CastClock.Start((int) start, start);
        const long seconds = 120;
        int casts = 0;
        long uid = 100, now = start + 10_000;
        // Never a step back in the ticks, which would count as clock trouble.
        for (; now < start + 10_000 + seconds * 1000; now += 6000) {
            SetTick(now);
            casts += Cast(uid++, -4900) != null ? 1 : 0;
            SetTick(now += 750);
            casts += Cast(uid++, 0) != null ? 1 : 0;
        }
        // One per 5.5 s (the slack), the held-up time once, and the lag budget (2 s, and 1 s back in 10 s).
        Assert.That(casts, Is.LessThanOrEqualTo((seconds * 1000 + SkillCastRules.HeldUpMs + LagBudget.CapacityMs + seconds * 100) / 5500 + 1));
    }

    // The line holds a cast up for 3 s; the next one arrives on time by its ticks and is taken, as before.
    [Test]
    public void CastAfterAHeldUpOne_IsTaken() {
        SetUpSkill(skill => Cooldown(skill, 6));
        long start = Field.FieldTick;
        test.Session.Config.CastClock.Start((int) start, start);
        SetTick(start + 10_000);
        Assert.That(Cast(5, 0), Is.Not.Null);
        SetTick(start + 19_000);
        Assert.That(Cast(6, -3000), Is.Not.Null, "sent at 16 s, held up for 3 s");
        SetTick(start + 22_000);
        Assert.That(Cast(7, 0), Is.Not.Null, "sent at 22 s");
        Assert.That(TimingFlagged(), Is.False);
    }

    // The client starts a cooldown with the cast's first motion only (MyPC::FUN_141525ff0): measured from the later one,
    // the next honest cast came 3 s too early.
    [Test]
    public void LaterMotionOfTheCast_StartsNoCooldown() {
        SetUpSkill(skill => Cooldown(skill, 8));
        long start = Field.FieldTick;
        Assert.That(Cast(5, 0), Is.Not.Null);
        SetTick(start + 3000);
        Assert.That(Cast(5, 0, motionPoint: 1), Is.Not.Null);
        SetTick(start + 8000);
        Assert.That(Cast(6, 0), Is.Not.Null);
        Assert.That(TimingFlagged(), Is.False);
    }

    // The cooldowns kept over a relog or a channel change were only shown to the client: the first cast of each skill in
    // the new session was checked against nothing.
    [Test]
    public void CooldownOfTheLastSession_HoldsTheFirstCast() {
        SetUpSkill(skill => Cooldown(skill, 60));
        long start = Field.FieldTick;
        test.Session.Config.SetCacheSkillCooldowns([new Maple2.Server.World.Service.SkillCooldownInfo { SkillId = SkillId, SkillLevel = 1, MsRemaining = 40_000 }], start);
        SetTick(start + 1000);
        Assert.That(Cast(5, 0), Is.Null);
        SetTick(start + 40_000);
        Assert.That(Cast(6, 0), Is.Not.Null);
    }

    // The client keeps a cooldown under its group and its skill: a reset sent with group 0 ended nothing there for a
    // skill of a group.
    [Test]
    public void ResetOfAGroupsSkill_NamesTheGroup() {
        SetUpSkill(skill => Cooldown(skill, 30) with { State = skill.State with { CooldownGroupId = 7 } });
        Assert.That(Cast(5, 0), Is.Not.Null);
        test.TakeSent();
        test.Session.Config.SetSkillCooldown(SkillId);
        (int skillId, int group, int end, int _) = SentCooldown();
        Assert.That((skillId, group, end), Is.EqualTo((SkillId, 7, 0)));
        Assert.That(Cast(6, 0), Is.Not.Null);
    }

    // The server ends a cooldown while a cast of the skill is on its way: the client's new cooldown is ended by that, the
    // server's runs, and the next cast would be refused. The client is told the cooldown of the cast, by the cast's tick.
    [Test]
    public void CastThatCrossesAReset_TellsTheClientItsCooldown() {
        SetUpSkill(skill => Cooldown(skill, 30));
        Assert.That(Cast(5, 0), Is.Not.Null);
        test.TakeSent();
        Assert.That(Cast(6, 0), Is.Null);
        test.Session.Config.SetSkillCooldown(SkillId);
        test.TakeSent();
        Assert.That(Cast(7, -200), Is.Not.Null);
        (int skillId, int _, int end, int _) = SentCooldown();
        Assert.That((skillId, end), Is.EqualTo((SkillId, (int) Field.FieldTick - 200 + 30_000)));
    }

    // The one cooldown sent since the last look.
    private (int SkillId, int Group, int End, int Uses) SentCooldown() {
        byte[] packet = test.TakeSent().Single(sent => System.BitConverter.ToUInt16(sent, 0) == (ushort) SendOp.SkillCooldown);
        Assert.That(packet[2], Is.EqualTo(1));
        return (System.BitConverter.ToInt32(packet, 3), System.BitConverter.ToInt32(packet, 7), System.BitConverter.ToInt32(packet, 11), System.BitConverter.ToInt32(packet, 15));
    }

    private void CancelCast(long uid) {
        Handle(writer => {
            writer.WriteByte(4);
            writer.WriteLong(uid);
        });
    }
}
