using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Tests.Game;
using Ms2.Net;
using Ms2.Net.Packets;
using Ms2.Net.Wire;
using ServerWriter = Maple2.PacketLib.Tools.ByteWriter;

namespace Maple2.Server.Tests.Global;

// Monsters, the regions of skills and the hits a player's client sends, with the global client's reader and writer.
public class ClientNpcReaderTests : NpcCastFixture {
    private const int BossSkill = 40000101;
    private const int PlayerSkill = 10200001;
    private const long CastUid = 9_000_000_001;

    [OneTimeSetUp]
    public void OneTimeSetUp() {
        if (!Maple2.Tools.ClientVersion.IsGms2) Assert.Ignore("CLIENT_VERSION=12 needed");
    }

    private static FieldAddNpc Added(FieldNpc npc, bool boss = false, bool tag = false) =>
        FieldAddNpc.Read(ClientReaderTests.Wire(FieldPacket.AddNpc(npc), Inbound.FieldAddNpc), _ => new NpcLayout(boss, tag));

    private static NpcSync Block(ServerWriter packet, bool boss = false) =>
        NpcControl.Read(ClientReaderTests.Wire(packet, Inbound.NpcControl), _ => boss).Blocks.Single();

    private void Boss(params string[] tags) {
        NpcMetadata plain = AiStateTests.Npc(CasterId);
        CasterMetadata = plain with {
            Basic = plain.Basic with { Class = 4, PropertyTags = tags },
            Skill = new NpcMetadataSkill([new NpcMetadataSkill.Entry(BossSkill, 1)], 0),
        };
        StartCaster(["Idle_A", "Attack_A"], Skill(BossSkill, ("Attack_A", "Hit")));
    }

    [Test]
    public void AMonster() {
        StartCaster(["Idle_A"]);
        FieldAddNpc read = Added(npc);
        Assert.That((read.ObjectId, read.NpcId, read.Position, read.Level), Is.EqualTo((npc.ObjectId, CasterId, npc.Position, 1)));
        Assert.That(read.Stats.Select(row => row.Health), Is.EqualTo(new[] { 100L, 100L, 100L }));

        ByteReader removed = ClientReaderTests.Wire(FieldPacket.RemoveNpc(npc.ObjectId), Inbound.FieldRemoveNpc);
        Assert.That(NpcObjectId.Read(removed).ObjectId, Is.EqualTo(npc.ObjectId));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ABoss(bool tag) {
        Boss(tag ? ["damaged_hp_upper_hp_bar"] : []);
        FieldAddNpc read = Added(npc, boss: true, tag: tag);
        Assert.That((read.NpcId, read.BossModelName), Is.EqualTo((CasterId, "test_model")));
        Assert.That(read.BossSkills, Is.EqualTo(new[] { (BossSkill, (short) 1) }));
        Assert.That(Block(NpcControlPacket.Control(npc), boss: true).OwnerActor, Is.EqualTo(npc.BattleState.TargetId));
    }

    [Test]
    public void MovingAndDying() {
        StartCaster(["Idle_A"]);
        NpcSync idle = Block(NpcControlPacket.Control(npc));
        Assert.That((idle.ObjectId, idle.AnimSpeed), Is.EqualTo((npc.ObjectId, 1f)));
        // It stands on the test's mesh, up to one unit under its spawn.
        Assert.That((idle.Position.X, idle.Position.Y), Is.EqualTo(((short) 1000, (short) 0)));
        Assert.That(idle.Position.Z, Is.InRange(-1, 0));
        Assert.That(Block(NpcControlPacket.Dead(npc)).Sequence, Is.EqualTo(-1));
        NpcSync corpse = Block(NpcControlPacket.CorpseHit(npc));
        Assert.That((corpse.State, corpse.HitData.HasValue), Is.EqualTo(((byte) 0xd, true)));

        NpcSync jump = Block(NpcControlPacket.Jump(npc, NpcControlPacket.ANI_JUMP_A, new Vector3(1, 2, 3), new Vector3(4, 5, 6), 0.5f, 2));
        Assert.That((jump.JumpAbsolute, jump.JumpFrom, jump.JumpTo, jump.JumpWidth, jump.JumpScale),
            Is.EqualTo((true, new Vector3(1, 2, 3), new Vector3(4, 5, 6), 0.5f, 2f)));
        NpcSync step = Block(NpcControlPacket.StepJump(npc, new Vector3(1, 2, 3), new Vector3(4, 5, 6)));
        Assert.That((step.JumpAbsolute, step.JumpTo), Is.EqualTo((false, new Vector3(4, 5, 6))));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ARegion(bool directed) {
        StartCaster(["Idle_A"]);
        var splash = new SkillEffectMetadataSplash(Interval: 100, Delay: 0, RemoveDelay: 0, UseDirection: directed, ImmediateActive: false, NonTargetActive: false,
            OnlySensingActive: false, DependOnCasterState: false, Independent: false, Chain: null);
        var points = new[] { new Vector3(10, 20, 30), new Vector3(40, 50, 60) };
        var region = new FieldSkill(Field, 501, npc, Skill(BossSkill, ("Attack_A", "Hit")), 100, splash, points) { Rotation = new Vector3(0, 0, 45) };
        var read = (RegionSkillMessage.Add) RegionSkillMessage.Read(ClientReaderTests.Wire(RegionSkillPacket.Add(region), Inbound.RegionSkill));
        Assert.That((read.Id, read.OwnerId, read.SkillId, read.Level), Is.EqualTo((501, npc.ObjectId, BossSkill, (short) 1)));
        Assert.That(read.RotY + read.RotX, Is.EqualTo(directed ? 45f : 0f).Within(0.001f));
        Assert.That(read.Points, Is.EqualTo(points));
        Assert.That(RegionSkillMessage.Read(ClientReaderTests.Wire(RegionSkillPacket.Remove(501), Inbound.RegionSkill)), Is.EqualTo(new RegionSkillMessage.Remove(501)));
    }

    // The client's own requests of a running cast go through the handler, which must read each of them to the end.
    private SkillRecord StartCast() {
        SkillMetadata skill = Skill(PlayerSkill, ("Attack_A", "Hit"));
        SkillMetadataLevel rows = Game.QuestConditionWiringTests.CastSkill(PlayerSkill).Data;
        skill = skill with { Data = skill.Data with { Condition = rows.Condition, Consume = rows.Consume } };
        StartCaster(["Idle_A", "Attack_A"], skill);
        FieldPlayer player = test.Session.Player;
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<ActiveSkills>k__BackingField", Any)!.SetValue(player, new SkillQueue());
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Animation>k__BackingField", Any)!
            .SetValue(player, RuntimeHelpers.GetUninitializedObject(typeof(AnimationManager)));
        test.Session.Stats = new StatsManager(player, new UserStatTable(new Dictionary<JobCode, IReadOnlyDictionary<short, IReadOnlyDictionary<BasicAttribute, long>>> {
            [player.Value.Character.Job.Code()] = new Dictionary<short, IReadOnlyDictionary<BasicAttribute, long>> {
                [player.Value.Character.Level] = new Dictionary<BasicAttribute, long> { [BasicAttribute.AttackSpeed] = 100 },
            },
        }));
        Game.QuestConditionWiringTests.SetSkills(test, skill);
        var cast = new SkillRecord(skill, CastUid, test.Session.Player);
        cast.Hits.Open(Field.FieldTick);
        player.ActiveSkills.Add(cast, Field.FieldTick);
        return cast;
    }

    private void Handle(IOutPacket request) {
        ByteReader reader = ClientReaderTests.Request(request, RecvOp.Skill);
        new SkillHandler { SkillMetadata = Field.SkillMetadata, TableMetadata = null! }.Handle(test.Session, reader);
        ClientReaderTests.AtEnd(reader);
    }

    [Test]
    public void SyncAndEndOfACast() {
        SkillRecord cast = StartCast();
        Handle(new SkillRoundRequest(CastUid, 777));
        Assert.That(cast.ServerTick, Is.EqualTo(777));
        Handle(new SkillSyncRequest(CastUid, PlayerSkill, 1, 0, Vector3.Zero, Vector3.UnitY, Vector3.Zero, Vector3.UnitX, false, true, 2.5f));
        Handle(new SkillStopRequest(CastUid));
        Assert.That(cast.CancelTick, Is.Not.Zero);
    }

    [Test]
    public void HitsOfACast() {
        SkillRecord cast = StartCast();
        cast.TrySetAttackPoint(0);
        Handle(new SkillDamageRequest(CastUid, 0, Vector3.Zero, Vector3.UnitY, 0, [new SkillDamageTarget(1, npc.ObjectId, 0, [])]));
        Handle(new SkillHitRequest(CastUid, 1, Vector3.Zero, Vector3.Zero, Vector3.Zero, 0, 1, [new SkillHitTarget(npc.ObjectId, 0)]));
    }

    [Test]
    public void LinkedTagsAndTheEndOfAnArrow() {
        ByteReader tags = ClientReaderTests.Request(new SkillDamageRequest(CastUid, 0, Vector3.Zero, Vector3.UnitY, 1,
            [new SkillDamageTarget(1, 11, 2, [new SkillDamageLink(3, 12, 1, 4)])]), RecvOp.Skill);
        Assert.That((tags.ReadByte(), tags.ReadByte(), tags.ReadLong(), tags.ReadByte()), Is.EqualTo(((byte) 1, (byte) 0, CastUid, (byte) 0)));
        Assert.That((tags.Read<Vector3>(), tags.Read<Vector3>()), Is.EqualTo((Vector3.Zero, Vector3.UnitY)));
        byte count = tags.ReadByte();
        Assert.That((count, tags.ReadInt()), Is.EqualTo(((byte) 1, 1)));
        List<List<TargetRecord>>? read = SkillHandler.ReadPointTags(tags, count, 1);
        ClientReaderTests.AtEnd(tags);
        Assert.That(read!.Single().Select(tag => (tag.Uid, tag.TargetId)), Is.EqualTo(new[] { (1L, 11), (3L, 12) }));

        ByteReader end = ClientReaderTests.Request(new SkillSplashRequest(CastUid, 0, 5, 6, new Vector3(1, 2, 3), new Vector3(4, 5, 6)), RecvOp.Skill);
        Assert.That((end.ReadByte(), end.ReadByte(), end.ReadLong(), end.ReadByte()), Is.EqualTo(((byte) 1, (byte) 2, CastUid, (byte) 0)));
        Assert.That(SkillHandler.ReadRegionPath(end), Is.EqualTo(new SkillHandler.RegionPath(5, 6, new Vector3(1, 2, 3), new Vector3(4, 5, 6))));
        ClientReaderTests.AtEnd(end);
    }

    [Test]
    public void FallDamageRequest() {
        StartCaster(["Idle_A"]);
        ByteReader reader = ClientReaderTests.Request(new StateFallDamageRequest(100f), RecvOp.StateFallDamage);
        Assert.That(reader.ReadFloat(), Is.EqualTo(100f));
        ClientReaderTests.AtEnd(reader);
    }
}
