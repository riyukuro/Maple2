using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Ms2.Net;
using Ms2.Net.Packets;
using Ms2.Net.Wire;
using Buff = Maple2.Server.Game.Model.Buff;
using ModelSkillBook = Maple2.Model.Game.SkillBook;
using ModelSkillMacro = Maple2.Model.Game.SkillMacro;
using ModelSkillCooldown = Maple2.Model.Game.SkillCooldown;
using ReadBuffPacket = Ms2.Net.Packets.BuffPacket;
using ReadSkillCooldown = Ms2.Net.Packets.SkillCooldown;
using ReadSkillMacroPacket = Ms2.Net.Packets.SkillMacroPacket;
using ServerBuffPacket = Maple2.Server.Game.Packets.BuffPacket;
using ServerSkillMacroPacket = Maple2.Server.Game.Packets.SkillMacroPacket;

namespace Maple2.Server.Tests.Global;

// Skills, damage, effects, stats, experience, death, the skill book and the PvP score.
public partial class ClientReaderTests {
    private const long CastUid = 9_000_000_001;

    private static FieldPlayer Fighter() {
        var test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000023));
        return test.Session.Player;
    }

    private static SkillMetadata Skill(int id, short level) {
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        return new SkillMetadata(id, level, null, property, null!, null!);
    }

    private static SkillRecord Cast(FieldPlayer caster) => new(Skill(10200001, 3), CastUid, caster) {
        ServerTick = 123_456,
        Position = new Vector3(100, -200, 300),
        Direction = new Vector3(0, 1, 0),
        CastDirection = new Vector3(0, 1, 0),
        Rotation = new Vector3(0, 0, 90),
        Rotate2Z = 1.5f,
    };

    private static SkillDamage Damage(ByteWriter packet) => SkillDamage.Read(Wire(packet, Inbound.SkillDamage), Client);

    [TestCase(false)]
    [TestCase(true)]
    public void SkillUseOfAnotherPlayer(bool hold) {
        FieldPlayer caster = Fighter();
        SkillRecord cast = Cast(caster);
        cast.IsHold = hold;
        cast.HoldInt = 55;
        cast.HoldString = "node";
        SkillUse read = SkillUse.Read(Wire(SkillPacket.Use(cast), Inbound.SkillUse));
        Assert.That((read.CastUid, read.Serial, read.ActorId, read.SkillId, read.Level), Is.EqualTo((CastUid, 123_456, caster.ObjectId, 10200001, (short) 3)));
        Assert.That((read.Position, read.Direction, read.Rotation), Is.EqualTo((new Vector3S(100, -200, 300), new Vector3(0, 1, 0), new Vector3(0, 0, 90))));
        Assert.That((read.HasExtra, read.Extra, read.ExtraText), Is.EqualTo(hold ? (true, 55, "node") : (false, 0, (string?) null)));
    }

    [Test]
    public void SkillSyncCancelAndRefusal() {
        FieldPlayer caster = Fighter();
        SkillRecord cast = Cast(caster);
        SkillSync sync = SkillSync.Read(Wire(SkillPacket.Sync(cast, new Vector3(1, 2, 3), new Vector3(0, 1, 0), new Vector3(0, 0, 45), new Vector3(1, 0, 0),
            true, false, BitConverter.SingleToInt32Bits(2.5f)), Inbound.SkillSync));
        Assert.That((sync.CastUid, sync.ActorId, sync.SkillId, sync.Level), Is.EqualTo((CastUid, caster.ObjectId, 10200001, (short) 3)));
        Assert.That((sync.Position, sync.Direction, sync.Rotation, sync.Move), Is.EqualTo((new Vector3(1, 2, 3), new Vector3(0, 1, 0), new Vector3(0, 0, 45), new Vector3(1, 0, 0))));
        Assert.That((sync.A, sync.B, sync.Speed), Is.EqualTo((true, false, 2.5f)));

        SkillCancel cancel = SkillCancel.Read(Wire(SkillPacket.Cancel(CastUid, caster.ObjectId), Inbound.SkillCancel));
        Assert.That((cancel.CastUid, cancel.ActorId), Is.EqualTo((CastUid, caster.ObjectId)));

        var cooldown = new ModelSkillCooldown(10200001, 1) { EndTick = 50_000, Charges = 2 };
        SkillUseFailed failed = SkillUseFailed.Read(Wire(SkillUseFailedPacket.Fail(CastUid, 10200001, 12.5f, cooldown, 45_000), Inbound.SkillUseFailed));
        Assert.That((failed.Mode, failed.SkillUid, failed.SkillId, failed.StartTick, failed.Cooldown, failed.Uses), Is.EqualTo(((byte) 5, CastUid, 10200001, 37_500, 12.5f, 2)));
    }

    [Test]
    public void Cooldowns() {
        ReadSkillCooldown read = ReadSkillCooldown.Read(Wire(SkillPacket.Cooldown(
            new ModelSkillCooldown(10200001, 1) { GroupId = 7, EndTick = 9000, Charges = 2 }), Inbound.SkillCooldown));
        Assert.That(read.Entries, Is.EqualTo(new[] { new SkillCooldownEntry((7L << 32) | 10200001, 9000, 2) }));
        AtEnd(Wire(SkillPacket.ResetCooldown(), Inbound.SkillResetCooldown));
        Assert.That(WireNumbers.ForGms2(SkillPacket.RechargeUses(10200001, 1, 1).ToArray()), Is.Null, "the global client has no such packet");
    }

    [Test]
    public void DamageStart() {
        FieldPlayer caster = Fighter();
        SkillDamage read = Damage(SkillDamagePacket.Target(Cast(caster), [new TargetRecord { PrevUid = 0, Uid = 22, TargetId = 33, Unknown = 4, Index = 5 }]));
        Assert.That((read.Mode, read.CastUid, read.OwnerId, read.SkillId, read.Level), Is.EqualTo(((byte) 0, CastUid, caster.ObjectId, 10200001, (short) 3)));
        Assert.That((read.Position, read.MagicDirection, read.FromServer, read.ServerTick), Is.EqualTo((new Vector3S(100, -200, 300), new Vector3(0, 1, 0), true, 123_456)));
        Assert.That((read.ProjectileCount, read.Projectiles[0].Serial, read.Projectiles[0].TargetId), Is.EqualTo((1, 22L, 33)));
    }

    private static (DamageRecord Record, FieldPlayer Hit) DamageOf(params (DamageType, long)[] hits) {
        FieldPlayer caster = Fighter();
        FieldPlayer hit = Fighter();
        SkillMetadata skill = Skill(10200001, 3);
        var attack = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            CompulsionTypes = [],
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: true, Value: 1, DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        var record = new DamageRecord(skill, attack) {
            SkillUid = CastUid,
            TargetUid = 9_000_000_002,
            CasterId = caster.ObjectId,
            SkillId = 10200001,
            Level = 3,
            MotionPoint = 1,
            AttackPoint = 2,
            Position = new Vector3(10, 20, 30),
            Direction = new Vector3(0, 1, 0),
        };
        var entry = new DamageRecordTarget(hit);
        foreach ((DamageType type, long amount) in hits) entry.AddDamage(type, amount);
        record.Targets[hit.ObjectId] = entry;
        return (record, hit);
    }

    [Test]
    public void DamageOfASkill() {
        (DamageRecord record, FieldPlayer hit) = DamageOf((DamageType.Normal, 100), (DamageType.Critical, 1234));
        SkillDamage read = Damage(SkillDamagePacket.Damage(record));
        Assert.That((read.Mode, read.CasterUid, read.CastUid, read.OwnerId, read.SkillId, read.Level, read.Motion, read.AttackPoint),
            Is.EqualTo(((byte) 1, CastUid, 9_000_000_002, record.CasterId, 10200001, (short) 3, (byte) 1, (byte) 2)));
        Assert.That(read.Targets.Single().TargetId, Is.EqualTo(hit.ObjectId));
        Assert.That(read.Targets.Single().Hits, Is.EqualTo(new[] { new Hit((byte) DamageType.Normal, -100), new Hit((byte) DamageType.Critical, -1234) }));
    }

    // The global client casts every hit to an int and adds the hits of one target as ints: neither may leave its range.
    [Test]
    public void DamageStaysInTheRangeTheClientCounts() {
        (DamageRecord record, FieldPlayer _) = DamageOf((DamageType.Normal, 5_000_000_000), (DamageType.Normal, 5));
        SkillDamage read = Damage(SkillDamagePacket.Damage(record));
        long[] amounts = read.Targets.Single().Hits.Select(hit => hit.Damage).ToArray();
        Assert.That(amounts, Has.All.InRange((long) int.MinValue, 0L));
        Assert.That(amounts.Sum(), Is.InRange((long) int.MinValue, -2_147_000_000L));
    }

    [Test]
    public void DamageOverTimeAndHealing() {
        FieldPlayer caster = Fighter();
        FieldPlayer target = Fighter();
        var dot = new DotDamageRecord(caster, target, new AdditionalEffectMetadataDot.DotDamage(AttackType.None, Element.None, UseGrade: false, Rate: 0, HpValue: 300,
            SpValue: 0, EpValue: 0, DamageByTargetMaxHp: 0, RecoverHpByDamage: 0, IsConstDamage: true, NotKill: false)) { BuffObjectId = 4321 };
        SkillDamage read = Damage(SkillDamagePacket.DotDamage(dot));
        Assert.That((read.Mode, read.OwnerId, read.TargetId, read.BuffId), Is.EqualTo(((byte) 3, caster.ObjectId, target.ObjectId, 4321)));
        Assert.That(read.DotHit.Damage, Is.EqualTo((long) dot.HpAmount));

        var heal = new HealDamageRecord(caster, target, 77, new AdditionalEffectMetadataRecovery(RecoveryRate: 0, HpValue: 1000, HpRate: 0, HpConsumeRate: 0, SpValue: 100,
            SpRate: 0, SpConsumeRate: 0, EpValue: 50, EpRate: 0, DisableCrit: true));
        read = Damage(SkillDamagePacket.Heal(heal, true));
        Assert.That((read.Mode, read.TargetId, read.OwnerId, read.BuffId), Is.EqualTo(((byte) 4, caster.ObjectId, target.ObjectId, 77)));
        Assert.That((read.Value1, read.Value2, read.Value3, read.ShowValues), Is.EqualTo((1000L, 100L, 50L, true)));
    }

    [Test]
    public void DamageOfRegionsAndTiles() {
        var target = new SkillDamagePacket.RegionTarget(33, new Vector3(1, 2, 3), new Vector3(0, 1, 0), [(DamageType.Critical, -500)]);
        SkillDamage read = Damage(SkillDamagePacket.Region(CastUid, 5, 6, 2, [target]));
        Assert.That((read.Mode, read.CastUid, read.OwnerId, read.RegionId, read.AttackPoint), Is.EqualTo(((byte) 5, CastUid, 5, 6, (byte) 2)));
        Assert.That((read.Targets[0].TargetId, read.Targets[0].Hits[0], read.Targets[0].Origin, read.Targets[0].Direction),
            Is.EqualTo((33, new Hit((byte) DamageType.Critical, -500), new Vector3S(1, 2, 3), new Vector3(0, 1, 0))));

        read = Damage(SkillDamagePacket.Tile(70000001, 2, target, 88));
        Assert.That((read.Mode, read.CastUid, read.SkillId, read.Level, read.Targets[0].TargetId, read.Targets[0].Hits[0].Damage),
            Is.EqualTo(((byte) 6, 88L, 70000001, (short) 2, 33, -500L)));
    }

    [Test]
    public void GrabReleaseAndLink() {
        SkillDamage read = Damage(SkillDamagePacket.GrabRelease(5, [6, 7]));
        Assert.That((read.Mode, read.TargetId), Is.EqualTo(((byte) 7, 5)));
        Assert.That(read.Released, Is.EqualTo(new[] { 6, 7 }));
        read = Damage(SkillDamagePacket.Target(CastUid, true, 10200001, 3, 5, 6));
        Assert.That((read.Mode, read.CastUid, read.Create, read.SkillId, read.Level, read.OwnerId, read.CasterId),
            Is.EqualTo(((byte) 8, CastUid, true, 10200001, (short) 3, 5, 6)));
        Assert.That(Damage(SkillDamagePacket.Target(CastUid, false, 10200001, 3, 5, 6)).Create, Is.False);
    }

    private static Buff HeldBuff(FieldPlayer caster, FieldPlayer owner) {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var buff = (Buff) RuntimeHelpers.GetUninitializedObject(typeof(Buff));
        void Set(string field, object value) => typeof(Buff).GetField(field, any)!.SetValue(buff, value);
        Set(nameof(Buff.Metadata), DisabledBuffTests.Effect(10200221));
        Set(nameof(Buff.ObjectId), 4321);
        Set("<Caster>k__BackingField", caster);
        Set("<Owner>k__BackingField", owner);
        Set("<StartTick>k__BackingField", 1_000L);
        Set("<EndTick>k__BackingField", 9_000L);
        Set("<Stacks>k__BackingField", 1);
        Set("<Enabled>k__BackingField", true);
        buff.ShieldHealth = 5000;
        return buff;
    }

    [Test]
    public void Buffs() {
        FieldPlayer caster = Fighter();
        FieldPlayer owner = Fighter();
        Buff buff = HeldBuff(caster, owner);
        var state = new BuffState(1000, 9000, 10200221, 1, 1, 1);
        foreach ((ByteWriter packet, byte mode, bool states, bool shield) in new[] {
                     (ServerBuffPacket.Add(buff), (byte) 0, true, true),
                     (ServerBuffPacket.Remove(buff), (byte) 1, false, false),
                     (ServerBuffPacket.Update(buff, BuffFlag.UpdateBuff), (byte) 2, true, false),
                     (ServerBuffPacket.Update(buff, BuffFlag.UpdateBuff | BuffFlag.UpdateShield), (byte) 2, true, true),
                 }) {
            ByteReader reader = Wire(packet, Inbound.Buff);
            ReadBuffPacket read = ReadBuffPacket.Read(reader);
            AtEnd(reader);
            Assert.That((read.Mode, read.OwnerObjectId, read.Key, read.CasterObjectId), Is.EqualTo((mode, owner.ObjectId, 4321, caster.ObjectId)));
            Assert.That(read.State, Is.EqualTo(states ? state : (BuffState?) null));
            Assert.That(read.Shield, Is.EqualTo(shield ? 5000L : (long?) null));
        }
    }

    [Test]
    public void ExperienceAndLevel() {
        FieldPlayer player = Fighter();
        ByteReader reader = Wire(ExperienceUpPacket.Add(500, 123_456_789_012, 40, ExpMessageCode.s_msg_take_exp, 33), Inbound.ExpUp);
        ExpUp exp = ExpUp.Read(reader);
        AtEnd(reader);
        Assert.That((exp.Mode, exp.Gained, exp.Type, exp.Total, exp.Rest, exp.NpcId, exp.Flag),
            Is.EqualTo(((byte) 0, 500L, (int) ExpMessageCode.s_msg_take_exp, 123_456_789_012, 40L, 33, false)));
        reader = Wire(ExperienceUpPacket.SetRestExp(77), Inbound.ExpUp);
        exp = ExpUp.Read(reader);
        AtEnd(reader);
        Assert.That((exp.Mode, exp.Rest), Is.EqualTo(((byte) 1, 77L)));

        LevelUp level = LevelUp.Read(Wire(LevelUpPacket.LevelUp(player), Inbound.LevelUp));
        Assert.That((level.ObjectId, level.Level), Is.EqualTo((player.ObjectId, (int) player.Value.Character.Level)));
    }

    // One stat, two and all of them: the numbers and the size of health are the client's.
    [Test]
    public void StatsOfAPlayer() {
        FieldPlayer player = Fighter();
        player.Stats.Values[BasicAttribute.Health].AddTotal(5000);
        player.Stats.Values[BasicAttribute.Strength].AddTotal(70);
        player.Stats.Values[BasicAttribute.Piercing].AddTotal(11);
        foreach (ByteWriter packet in new[] {
                     StatsPacket.Init(player),
                     StatsPacket.Update(player, BasicAttribute.Health),
                     StatsPacket.Update(player, BasicAttribute.Strength, BasicAttribute.Piercing),
                 }) {
            ByteReader reader = Wire(packet, Inbound.Stat);
            PlayerStat read = PlayerStat.Read(reader);
            AtEnd(reader);
            Assert.That(read.ObjectId, Is.EqualTo(player.ObjectId));
            foreach (BasicAttribute stat in new[] { BasicAttribute.Health, BasicAttribute.Strength, BasicAttribute.Piercing }) {
                if (read.Values.TryGetValue((byte) stat, out long[]? value)) {
                    Assert.That(value[0], Is.EqualTo(player.Stats.Values[stat].Total), stat.ToString());
                }
            }
        }
    }

    // The five stats of another player, in the three kinds: total, base, current.
    [Test]
    public void StatsOfAnotherPlayer() {
        FieldPlayer player = Fighter();
        player.Stats.Values[BasicAttribute.Health].AddTotal(5000);
        ByteReader reader = Wire(StatsPacket.Update(player), Inbound.Stat);
        PcStat read = PcStat.Read(reader);
        AtEnd(reader);
        Assert.That(read.ObjectId, Is.EqualTo(player.ObjectId));
    }

    [Test]
    public void DeathAndRevival() {
        ByteReader reader = Wire(RevivalPacket.UpdatePenalty(5, 9000, 2), Inbound.RevivalConfirm);
        Assert.That(RevivalConfirm.Read(reader), Is.EqualTo(new RevivalConfirm(5, 9000, 2)));
        AtEnd(reader);
        reader = Wire(RevivalPacket.RevivalCount(3), Inbound.RevivalCount);
        Assert.That(RevivalCount.Read(reader).Used, Is.EqualTo(3));
        AtEnd(reader);
        reader = Wire(RevivalPacket.DungeonReviveCount(4), Inbound.DungeonReviveCount);
        Assert.That(DungeonReviveCount.Read(reader).Used, Is.EqualTo(4));
        AtEnd(reader);
        reader = Wire(RevivalPacket.Revive(5), Inbound.Revival);
        Assert.That((reader.ReadInt(), reader.ReadByte()), Is.EqualTo((5, (byte) 0)));
        AtEnd(reader);
        FieldPlayer player = Fighter();
        reader = Wire(FallDamagePacket.FallDamage(player.ObjectId, 120), Inbound.StateFallDamage);
        Assert.That((reader.ReadInt(), reader.ReadInt()), Is.EqualTo((player.ObjectId, 120)));
        AtEnd(reader);
    }

    [Test]
    public void SkillBookAnswers() {
        var tab = new SkillTab("tab") { Id = 7 };
        tab.Skills[10200001] = 3;
        var book = new ModelSkillBook { MaxSkillTabs = 2, ActiveSkillTabId = 7, SkillTabs = [tab] };
        SkillBookTreePacket Read(ByteWriter packet) => SkillBookTreePacket.Read(Wire(packet, Inbound.SkillBookTree), Client);

        SkillBookTreePacket read = Read(SkillBookPacket.Load(book));
        Assert.That((read.Mode, read.MaxTabs, read.TabId, read.Tabs.Single().Id, read.Tabs.Single().Name), Is.EqualTo(((byte) 0, 2, 7L, 7L, "tab")));
        Assert.That(read.Tabs.Single().Slots.Single(), Is.EqualTo((10200001, 3)));
        read = Read(SkillBookPacket.Save(book, 8, 1));
        Assert.That((read.Mode, read.TabId, read.SavedTabId, read.Rank), Is.EqualTo(((byte) 1, 7L, 8L, 2)));
        read = Read(SkillBookPacket.Rename(tab, true));
        Assert.That((read.Mode, read.TabId, read.Name, (int) read.Result), Is.EqualTo(((byte) 2, 7L, "tab", 1)));
        read = Read(SkillBookPacket.Expand(book));
        Assert.That((read.Mode, read.MaxTabs), Is.EqualTo(((byte) 4, 2)));
    }

    // The client library's ranks are 0 both, 1 first, 2 second; what it writes for the global client is that client's.
    [TestCase(0, SkillRank.Both)]
    [TestCase(1, SkillRank.Basic)]
    [TestCase(2, SkillRank.Awakening)]
    public void SkillBookRequests(int rank, SkillRank expected) {
        ByteReader reader = Request(new JobResetRequest(rank), RecvOp.Job);
        Assert.That((reader.ReadByte(), JobRules.ResetRank(reader.ReadInt())), Is.EqualTo(((byte) 10, (SkillRank?) expected)));
        AtEnd(reader);
        reader = Request(new SkillBookTreeSave(7, 8, rank, [new SkillTreeTab(8, "tab", [(10200001, 3)])]), RecvOp.RequestSkillBookTree);
        Assert.That((reader.ReadByte(), reader.ReadLong(), reader.ReadLong(), JobRules.ResetRank(reader.ReadInt()), reader.ReadInt()),
            Is.EqualTo(((byte) 1, 7L, 8L, (SkillRank?) expected, 1)));
        SkillTab tab = new SkillTab("");
        tab.ReadFrom(reader);
        Assert.That((tab.Id, tab.Name, tab.Skills[10200001]), Is.EqualTo((8L, "tab", 3)));
        AtEnd(reader);
    }

    [Test]
    public void SkillBookExpandRequest() {
        ByteReader reader = Request(new SkillBookTreeAddPaid(true), RecvOp.RequestSkillBookTree);
        Assert.That(reader.ReadByte(), Is.EqualTo(4));
        Assert.That(SkillBookRules.ReadExpand(reader), Is.EqualTo((SkillBookRules.DialogId, true)));
        AtEnd(reader);
    }

    [TestCase(0)]
    [TestCase(77)]
    public void SkillUseRequest(int attach) {
        ByteReader reader = Request(new SkillCastRequest(CastUid, 123, 10200001, 3, 1, new Vector3(1, 2, 3), new Vector3(0, 1, 0), new Vector3(0, 0, 90),
            2.5f, 4567, true, 8001, 99, true, attach, attach == 0 ? "" : "node"), RecvOp.Skill);
        Assert.That((reader.ReadByte(), reader.ReadLong(), reader.ReadInt(), reader.ReadInt(), reader.ReadShort(), reader.ReadByte()),
            Is.EqualTo(((byte) 0, CastUid, 123, 10200001, (short) 3, (byte) 1)));
        Assert.That((reader.Read<Vector3>(), reader.Read<Vector3>(), reader.Read<Vector3>(), reader.ReadFloat()),
            Is.EqualTo((new Vector3(1, 2, 3), new Vector3(0, 1, 0), new Vector3(0, 0, 90), 2.5f)));
        SkillUseTail tail = SkillUseTail.Read(reader);
        Assert.That(tail, Is.EqualTo(new SkillUseTail(4567, true, 8001, 0, attach != 0, attach, attach == 0 ? "" : "node")));
        AtEnd(reader);
    }

    [Test]
    public void Macros() {
        ModelSkillMacro[] macros = [new("one", 65, [10200001, 10200002])];
        foreach ((ByteWriter packet, byte mode) in new[] { (ServerSkillMacroPacket.Load(macros), (byte) 0), (ServerSkillMacroPacket.Init(macros), (byte) 2) }) {
            ByteReader reader = Wire(packet, Inbound.SkillMacro);
            ReadSkillMacroPacket read = ReadSkillMacroPacket.Read(reader);
            AtEnd(reader);
            Assert.That((read.Mode, read.Tabs.Single().Name, read.Tabs.Single().KeyAction), Is.EqualTo((mode, "one", 65L)));
            Assert.That(read.Tabs.Single().Skills, Is.EqualTo(new[] { 10200001, 10200002 }));
        }
    }

    // The global client's own mode (0x140ad2530, by hand: the client library does not have it).
    [Test]
    public void KeyLayoutQuestion() {
        ByteReader reader = Wire(KeyTablePacket.AskLayout(), Inbound.KeyTable);
        Assert.That(reader.ReadByte(), Is.EqualTo(9));
        AtEnd(reader);
    }

    // The global client's row of a player ends at the deaths. Its team record (0x6d, by hand: the client library reads
    // the Korean form of it) is one int shorter too.
    [Test]
    public void PvpScore() {
        PvpMessage read = PvpMessage.Read(Wire(PvpPacket.RankRow(CastUid, 10, 3, 2), Inbound.Pvp), Client);
        Assert.That(read, Is.EqualTo(new PvpRankRow(CastUid, 10, 3, 2, 0)));

        ByteReader reader = Wire(PvpPacket.TeamRecord(CastUid, 3, 2), Inbound.Pvp);
        Assert.That((reader.ReadByte(), reader.ReadLong(), reader.ReadInt(), reader.ReadInt()), Is.EqualTo(((byte) 0x6d, CastUid, 3, 2)));
        AtEnd(reader);
    }
}
