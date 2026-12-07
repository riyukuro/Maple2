using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// What a cast's check asks of the cooldown and of the last cast's motion (SkillCastCheck, SkillHandler.HandleCancel).
// The client's cast check asks the cooldown of every skill (CSkillSystem::FUN_14176a530 calls FUN_141765fe0,
// skillslot.cpp:3129-3145) but a later motion of the cast (stateskill.cpp:2977), and the item, the full pool and the
// cooldown of every item skill (:3109-3146), useItem or a targetItem's takesItem. The skill ids are made up; the timing
// checks run log only here (CastCheckSetting), so a timing refusal shows as a counted log line (ConfigManager.CastLog).
public class SkillCastTimingWiringTests : TriggerTestBase {
    private const int SkillId = 90000955;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private void SetUpSkill(System.Func<SkillMetadata, SkillMetadata> change) {
        Start();
        test.EnterMap(TestGameSession.Map(2000001) with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true) });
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
        skill with { Data = skill.Data with { Condition = skill.Data.Condition with { CooldownTime = seconds } } };

    private void Handle(System.Action<Maple2.PacketLib.Tools.ByteWriter> write) {
        new SkillHandler { SkillMetadata = Field.SkillMetadata, TableMetadata = null! }.Handle(test.Session, TestGameSession.Packet(write));
    }

    private SkillRecord? Cast(long uid, int castTickOffset, byte motionPoint = 0, long itemUid = 0) {
        Handle(writer => {
            writer.WriteByte(0);
            writer.WriteLong(uid);
            writer.WriteInt((int) Field.FieldTick + castTickOffset);
            writer.WriteInt(SkillId);
            writer.WriteShort(1);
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

    // Whether a timing check found the cast early (log only: LogGate counted it).
    private bool TimingFlagged() =>
        (long) typeof(LogGate).GetField("nextLog", Any)!.GetValue(test.Session.Config.CastLog)! != long.MinValue;

    // A skill outside the job trees with a cooldown (a shard's, a ride's): before, only a job skill's cooldown was
    // checked, so it could be cast again at once.
    [Test]
    public void NonJobSkillCastAgainOnItsCooldown_IsEarly() {
        SetUpSkill(skill => Cooldown(skill, 30));
        Assert.That(Cast(5, 0), Is.Not.Null);
        Assert.That(TimingFlagged(), Is.False);
        Cast(6, 100);
        Assert.That(TimingFlagged(), Is.True);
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

    private void CancelCast(long uid) {
        Handle(writer => {
            writer.WriteByte(4);
            writer.WriteLong(uid);
        });
    }
}
