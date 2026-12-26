using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A magicControl cast (SkillMetadataMagicControl) and its guide, GuideObject type 2: made at the cast's first attack
// point and sent to the whole field (owner too) with the cast's tag and magics, steered by its owner within maxDistance
// of where it was made, stopped (mode 3) by the owner's next cast, taken off (mode 1) after its duration, on the cast's
// cancel and when the owner leaves; the cast's hits are held to it. Before, the server sent no guide at all. The skill
// id is made up; the numbers are those of the Heavy Gunner's Ion Cannon (moveSpeed 450, fire offset 0,750,600).
public class MagicControlGuideTests : TriggerTestBase {
    private const int SkillId = 90000978;
    private const long CastUid = 7;
    private const long MagicPathId = 9000097801;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly Vector3 FireOffset = new(0, 750, 600);

    private TestGameSession other = null!;

    private void SetUpSkill(SkillMetadataMagicControl? control) {
        Start();
        test.EnterMap(TestGameSession.Map(2000001) with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true) });
        SkillMetadata cast = QuestConditionWiringTests.CastSkill(SkillId);
        var arrow = (SkillMetadataArrow) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataArrow));
        var attack = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            Arrow = arrow, TargetCount = 1, AttackMethodType = 1, MagicPathId = MagicPathId,
            Range = (SkillMetadataRange) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataRange)),
            Skills = [ActionSkill],
        };
        QuestConditionWiringTests.SetSkills(test, cast with {
            Property = cast.Property with { MagicControl = control },
            Data = cast.Data with { Motions = [cast.Data.Motions[0] with { Attacks = [attack] }] },
        }, QuestConditionWiringTests.CastSkill(SplashId));
        var path = (MagicPath) RuntimeHelpers.GetUninitializedObject(typeof(MagicPath)) with { FireOffset = FireOffset };
        test.SetTable(new MagicPathTable(new Dictionary<long, IReadOnlyList<MagicPath>> { [MagicPathId] = [path] }));
        test.Session.Player.Stats.Values[BasicAttribute.Health].Current = 100;
        typeof(Actor<Player>).GetField("Logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Session.Player, Serilog.Log.ForContext<Player>());
        typeof(FieldManager).GetField("fieldSkills", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldSkill>());
        typeof(FieldManager).GetField("removedSkills", Any)!.SetValue(Field, new ConcurrentDictionary<int, (FieldSkill, long)>());
        typeof(FieldPlayer).GetProperty("StateSyncTrackingTick", Any)!.SetValue(test.Session.Player, Field.FieldTick);
        Field.Players[test.Session.Player.ObjectId] = test.Session.Player;
        other = SecondPlayer();
        test.Session.State = SessionState.Connected;
    }

    private static readonly SkillMetadataMagicControl Kms = new(2, 450, 5, 0);
    // The attack's <actionSkill> as Ion Cannon's: 10600212, delay 400, interval 500, fireCount 2 (the id made up).
    private const int SplashId = 90000979;
    private static readonly SkillEffectMetadata ActionSkill = new(2, [new SkillEffectMetadata.Skill(SplashId, 1)], null,
        new SkillEffectMetadataSplash(Interval: 500, Delay: 400, RemoveDelay: 0, UseDirection: false, ImmediateActive: false,
            NonTargetActive: false, OnlySensingActive: false, DependOnCasterState: false, Independent: false, Chain: null));
    private static readonly SkillMetadataMagicControl Steered = new(1, 450, 10, 1200);

    private void Handle(System.Action<ByteWriter> write) {
        new SkillHandler { SkillMetadata = Field.SkillMetadata, TableMetadata = test.TableMetadata }.Handle(test.Session, TestGameSession.Packet(write));
    }

    private SkillRecord Cast(long castUid) {
        Handle(writer => {
            writer.WriteByte(0);
            writer.WriteLong(castUid);
            writer.WriteInt((int) Field.FieldTick);
            writer.WriteInt(SkillId);
            writer.WriteShort(1);
            writer.WriteByte(0);
            writer.Write(test.Session.Player.Position);
            writer.Write(Vector3.UnitY);
            writer.Write(Vector3.Zero);
            writer.WriteFloat(0);
            writer.WriteInt(0);
            writer.WriteBool(false);
            writer.WriteLong(0);
            writer.WriteLong(0);
        });
        SkillRecord? record = test.Session.Player.ActiveSkills.Get(castUid);
        Assert.That(record, Is.Not.Null, "the cast runs");
        return record!;
    }

    // The attack point (Skill 1 0) facing +x, declaring magic 100 (index 3) as attack 0's.
    private void Point(long castUid) {
        Handle(writer => {
            writer.WriteByte(1);
            writer.WriteByte(0);
            writer.WriteLong(castUid);
            writer.WriteByte(0);
            writer.Write(test.Session.Player.Position);
            writer.Write(Vector3.UnitX);
            writer.WriteByte(1);
            writer.WriteInt(0);
            writer.WriteLong(100);
            writer.WriteInt(1);
            writer.WriteByte(3);
            writer.WriteBool(false);
        });
    }

    // The target packet (Skill 1 1) of magic 100 hitting nothing at the position given; whether it was taken.
    private bool Target(SkillRecord record, Vector3 impact) {
        record.TargetUid = 0;
        Handle(writer => {
            writer.WriteByte(1);
            writer.WriteByte(1);
            writer.WriteLong(record.CastUid);
            writer.WriteLong(100);
            writer.Write(impact);
            writer.Write(impact);
            writer.Write(Vector3.UnitX);
            writer.WriteByte(0);
            writer.WriteByte(0);
            writer.WriteInt(0);
        });
        return record.TargetUid == 100;
    }

    private void Cancel(long castUid) {
        Handle(writer => {
            writer.WriteByte(4);
            writer.WriteLong(castUid);
        });
    }

    // GuideObjectSync kind 2 with one record at the position given (whole units, as the record carries them).
    private void Steer(Vector3 to) {
        new GuideObjectSyncHandler().Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteShort((short) GuideObjectType.SkillGuide);
            writer.WriteByte(1);
            writer.WriteByte((byte) ActorState.Idle);
            writer.WriteByte(0);
            writer.WriteSyncFlagsFirst();
            writer.WriteShort((short) MathF.Round(to.X));
            writer.WriteShort((short) MathF.Round(to.Y));
            writer.WriteShort((short) MathF.Round(to.Z));
            writer.WriteShort(900);
            writer.WriteByte(9);
            writer.WriteShort(0);
            writer.WriteShort(0);
            writer.WriteShort(0);
            writer.WriteByte(2);
            writer.WriteShort(0);
            writer.WriteShort(0);
            writer.WriteSyncFlagsLast();
            writer.WriteInt(1);
            writer.WriteSyncTick(123456);
        }));
    }

    private static List<ByteReader> Guides(TestGameSession session, byte mode) =>
        session.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.GuideObject && packet[2] == mode)
            .Select(packet => new ByteReader(packet, 3)).ToList();

    [Test]
    public void TheFirstPoint_MakesTheGuideForTheWholeField() {
        SetUpSkill(Kms);
        Vector3 cast = test.Session.Player.Position;
        Cast(CastUid);
        test.TakeSent();
        other.TakeSent();

        Point(CastUid);

        FieldGuideObject? guide = test.Session.MagicGuide;
        Assert.That(guide, Is.Not.Null, "the guide is made");
        // The fire offset turned to the point's direction (+x): 750 forward, on the cast's z.
        Vector3 at = cast + new Vector3(750, 0, 0);
        Assert.That(Vector3.Distance(guide!.Position, at), Is.LessThan(0.01f));
        foreach (TestGameSession session in new[] { test, other }) {
            ByteReader reader = Guides(session, 0).Single();
            Assert.Multiple(() => {
                Assert.That(reader.ReadShort(), Is.EqualTo((short) GuideObjectType.SkillGuide));
                Assert.That(reader.ReadInt(), Is.EqualTo(guide.ObjectId));
                Assert.That(reader.ReadLong(), Is.EqualTo(test.Session.CharacterId));
                Assert.That(Vector3.Distance(reader.Read<Vector3>(), at), Is.LessThan(0.01f));
                Assert.That(reader.Read<Vector3>(), Is.EqualTo(Vector3.UnitX), "a direction vector");
                Assert.That(reader.ReadLong(), Is.EqualTo(CastUid), "the tag is the cast");
                Assert.That(reader.ReadInt(), Is.EqualTo(SkillId));
                Assert.That(reader.ReadShort(), Is.EqualTo(1));
                Assert.That(reader.ReadByte(), Is.EqualTo(0), "motion point");
                Assert.That(reader.ReadByte(), Is.EqualTo(0), "attack point");
                if (Maple2.Tools.ClientVersion.IsGms2) reader.ReadInt(); // when the cast began
                Assert.That(reader.ReadByte(), Is.EqualTo(1), "one magic");
                Assert.That(reader.ReadLong(), Is.EqualTo(100));
                Assert.That(reader.ReadByte(), Is.EqualTo(3));
                Assert.That(reader.Available, Is.EqualTo(0));
            });
        }

        // The same cast's next point keeps it.
        Point(CastUid);
        Assert.That(test.Session.MagicGuide, Is.SameAs(guide));
    }

    [Test]
    public void ASkillWithoutMagicControl_MakesNoGuide() {
        SetUpSkill(null);
        Cast(CastUid);
        other.TakeSent();
        Point(CastUid);
        Assert.Multiple(() => {
            Assert.That(test.Session.MagicGuide, Is.Null);
            Assert.That(Guides(other, 0), Is.Empty);
        });
    }

    // KMS2's data has no maxDistance: the guide never moves, so only a sync at its place goes on.
    [Test]
    public void WithoutMaxDistance_TheGuideDoesNotMove() {
        SetUpSkill(Kms);
        Cast(CastUid);
        Point(CastUid);
        FieldGuideObject guide = test.Session.MagicGuide!;
        Vector3 origin = guide.Position;
        other.TakeSent();

        Steer(origin + new Vector3(0, 100, 0));
        Assert.Multiple(() => {
            Assert.That(other.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.GuideObject), Is.Empty);
            Assert.That(guide.Position, Is.EqualTo(origin));
        });
        Steer(origin);
        Assert.That(Guides(other, 2), Has.Count.EqualTo(1), "a sync at its place goes on");
    }

    [Test]
    public void WithMaxDistance_TheOwnerSteersWithinIt_OnTheSameZ() {
        SetUpSkill(Steered);
        Cast(CastUid);
        Point(CastUid);
        FieldGuideObject guide = test.Session.MagicGuide!;
        Vector3 origin = guide.Position;
        test.TakeSent();
        other.TakeSent();

        Steer(origin + new Vector3(0, 1100, 0));
        Assert.Multiple(() => {
            Assert.That(Guides(other, 2), Has.Count.EqualTo(1), "the others see the move");
            Assert.That(Guides(test, 2), Is.Empty, "not sent back to the owner");
            Assert.That(Vector3.Distance(guide.Position, origin + new Vector3(0, 1100, 0)), Is.LessThan(1f));
        });
        Vector3 moved = guide.Position;
        Steer(origin + new Vector3(0, 1300, 0));
        Steer(origin + new Vector3(0, 100, 50));
        Assert.Multiple(() => {
            Assert.That(Guides(other, 2), Is.Empty, "past maxDistance or off its z: dropped");
            Assert.That(guide.Position, Is.EqualTo(moved));
        });
    }

    [KmsClientOnly]
    [Test]
    public void TheNextCast_ReleasesTheGuide_ItEndsAfterItsDuration() {
        SetUpSkill(Steered);
        Cast(CastUid);
        Point(CastUid);
        FieldGuideObject guide = test.Session.MagicGuide!;
        var control = (SkillMagicControlGuide) guide.Value;
        other.TakeSent();

        Cast(CastUid + 1);
        ByteReader release = Guides(other, 3).Single();
        Assert.Multiple(() => {
            Assert.That(release.ReadInt(), Is.EqualTo(guide.ObjectId));
            Assert.That(release.ReadLong(), Is.EqualTo(test.Session.CharacterId));
            Assert.That(control.Released, Is.True);
        });
        // A released guide is not steered any more.
        Steer(guide.Position + new Vector3(0, 50, 0));
        Assert.That(Guides(other, 2), Is.Empty);

        test.Session.ExpireMagicGuide(control.EndTick - 1);
        Assert.That(test.Session.MagicGuide, Is.SameAs(guide), "kept until its duration ends");
        test.Session.ExpireMagicGuide(control.EndTick);
        ByteReader remove = Guides(other, 1).Single();
        Assert.Multiple(() => {
            Assert.That(test.Session.MagicGuide, Is.Null);
            Assert.That(remove.ReadInt(), Is.EqualTo(guide.ObjectId));
            Assert.That(control.EndTick - Field.FieldTick, Is.LessThanOrEqualTo(10_000));
        });
    }

    [Test]
    public void TheCastsCancel_AndLeavingTheField_TakeTheGuideOff() {
        SetUpSkill(Kms);
        Cast(CastUid);
        Point(CastUid);
        other.TakeSent();
        Cancel(CastUid);
        Assert.Multiple(() => {
            Assert.That(test.Session.MagicGuide, Is.Null);
            Assert.That(Guides(other, 1), Has.Count.EqualTo(1));
        });

        Cast(CastUid + 1);
        Point(CastUid + 1);
        Assert.That(test.Session.MagicGuide, Is.Not.Null);
        LeaveField();
        Assert.That(test.Session.MagicGuide, Is.Null);
    }

    // GameSession.LeaveField. What the leave clears that the test session is made without (FishingCastTests); the
    // field's own removal of the player is not under test, so the session leaves no field and only its slot is checked
    // (the remove packet is the cancel's, above).
    private void LeaveField() {
        foreach (string name in new[] { nameof(GameSession.InteractStarted), nameof(GameSession.CubeStarted) }) {
            typeof(GameSession).GetField(name)!.SetValue(test.Session, new HashSet<string>());
        }
        typeof(GameSession).GetField(nameof(GameSession.ItemLockStaging))!.SetValue(test.Session, new long[18]);
        FieldInfo dismantle = typeof(GameSession).GetField(nameof(GameSession.DismantleStaging))!;
        dismantle.SetValue(test.Session, Array.CreateInstance(dismantle.FieldType.GetElementType()!, 0));
        test.Session.Field = null;
        typeof(GameSession).GetMethod("LeaveField", Any)!.Invoke(test.Session, []);
    }

    // A point that still comes in the cancel's window (SkillCastRules.CancelledRefuses) makes no guide: it would outlive
    // the cancel, which took the guide off or found none.
    [Test]
    public void APointAfterTheCancel_MakesNoGuide() {
        SetUpSkill(Kms);
        // A cancel marks its cast with the field tick, which a running field never has at 0.
        typeof(FieldManager).GetProperty(nameof(FieldManager.FieldTick))!.SetValue(Field, 10_000L);
        Cast(CastUid);
        Cancel(CastUid);
        other.TakeSent();
        Point(CastUid);
        Assert.Multiple(() => {
            Assert.That(test.Session.MagicGuide, Is.Null);
            Assert.That(Guides(other, 0), Is.Empty);
        });
    }

    private List<FieldSkill> Splashes() => Field.DebugFieldSkills.Where(skill => skill.Value.Id == SplashId).ToList();

    private static int RegionAdds(TestGameSession session) =>
        session.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.RegionSkill && packet[2] == 0);

    // On enable 2 the client sends no hit or splash for the guide's magic: the server places the attack's actionSkill
    // regions at the guide when it ends, once, with the row's timing, for the whole field. Before, it placed none.
    [Test]
    public void Enable2_FiresTheActionSkillAtTheGuide_WhenItEnds_Once() {
        SetUpSkill(Kms);
        Cast(CastUid);
        Point(CastUid);
        FieldGuideObject guide = test.Session.MagicGuide!;
        var control = (SkillMagicControlGuide) guide.Value;
        other.TakeSent();

        test.Session.ExpireMagicGuide(control.EndTick - 1);
        Assert.That(Splashes(), Is.Empty, "none while the guide stands");
        long now = Field.FieldTick;
        test.Session.ExpireMagicGuide(control.EndTick);
        List<FieldSkill> splashes = Splashes();
        Assert.Multiple(() => {
            Assert.That(test.Session.MagicGuide, Is.Null);
            Assert.That(splashes, Has.Count.EqualTo(1));
            Assert.That(splashes[0].Caster, Is.SameAs(test.Session.Player));
            Assert.That(splashes[0].Points, Is.EqualTo(new[] { guide.Position }));
            Assert.That(splashes[0].Position, Is.EqualTo(guide.Position));
            Assert.That(splashes[0].FireCount, Is.EqualTo(2));
            Assert.That(splashes[0].Interval, Is.EqualTo(500));
            Assert.That(splashes[0].NextTick, Is.EqualTo(now + SplashTiming.FirstFire(false, false, 400, 500)));
            Assert.That(RegionAdds(other), Is.EqualTo(1), "the other player sees it");
        });

        test.Session.ExpireMagicGuide(control.EndTick + 1000);
        test.Session.EndMagicGuide();
        Assert.That(Splashes(), Has.Count.EqualTo(1), "one set per guide");
    }

    // A newer cast's guide takes the old one's place: the old one ends and fires, the new one fires at its own end.
    [Test]
    public void Enable2_AReplacedGuide_Fires() {
        SetUpSkill(Kms);
        Cast(CastUid);
        Point(CastUid);
        Vector3 first = test.Session.MagicGuide!.Position;
        Cast(CastUid + 1);
        Assert.That(Splashes(), Is.Empty, "the release does not end it");
        Point(CastUid + 1);
        Assert.Multiple(() => {
            Assert.That(Splashes().Select(skill => skill.Position), Is.EqualTo(new[] { first }));
            Assert.That(test.Session.MagicGuide, Is.Not.Null);
        });
    }

    // Enable 1 keeps its splash on the client (its piercing arrow), so its guide's end places nothing.
    [Test]
    public void Enable1_FiresNothing() {
        SetUpSkill(Steered);
        Cast(CastUid);
        Point(CastUid);
        test.Session.ExpireMagicGuide(((SkillMagicControlGuide) test.Session.MagicGuide!.Value).EndTick);
        Assert.Multiple(() => {
            Assert.That(test.Session.MagicGuide, Is.Null);
            Assert.That(Splashes(), Is.Empty);
        });
    }

    // Nothing after the cast's cancel, the owner's leave or death.
    [Test]
    public void Enable2_NoFire_AfterCancelLeaveOrDeath() {
        SetUpSkill(Kms);
        Cast(CastUid);
        Point(CastUid);
        Cancel(CastUid);
        test.Session.EndMagicGuide();
        Assert.That(Splashes(), Is.Empty, "cancel");

        // FieldPlayer.OnDeath (the field's death of the player), then up again before the guide's end.
        Cast(CastUid + 1);
        Point(CastUid + 1);
        typeof(FieldPlayer).GetMethod("OnDeath", Any)!.Invoke(test.Session.Player, null);
        Assert.That(test.Session.Player.IsDead, Is.False);
        test.Session.ExpireMagicGuide(long.MaxValue);
        Assert.That(Splashes(), Is.Empty, "a death in the guide's time");

        Cast(CastUid + 2);
        Point(CastUid + 2);
        typeof(FieldPlayer).GetField("isDead", Any)!.SetValue(test.Session.Player, true);
        test.Session.ExpireMagicGuide(long.MaxValue);
        Assert.That(Splashes(), Is.Empty, "dead at its end");
        typeof(FieldPlayer).GetField("isDead", Any)!.SetValue(test.Session.Player, false);

        // GameSession.LeaveField, the field kept for the end so only the leave's own removal holds the fire back.
        Cast(CastUid + 3);
        Point(CastUid + 3);
        FieldManager field = test.Session.Field!;
        LeaveField();
        test.Session.Field = field;
        test.Session.ExpireMagicGuide(long.MaxValue);
        Assert.That(Splashes(), Is.Empty, "the leave");
    }

    // The cast's magics stand at the guide: a hit there is taken, one back at the cast (750 away) is not.
    [Test]
    public void Hits_AreHeldToTheGuide() {
        SetUpSkill(Kms);
        SkillRecord record = Cast(CastUid);
        Vector3 cast = test.Session.Player.Position;
        Point(CastUid);
        Vector3 guide = test.Session.MagicGuide!.Position;
        Assert.Multiple(() => {
            Assert.That(Target(record, cast), Is.False, "back at the cast");
            Assert.That(Target(record, guide + new Vector3(0, 0, 200)), Is.True, "at the guide");
        });
    }

    [Test]
    public void TheCastIsKept_ForTheGuidesDuration() {
        SkillMetadata skill = QuestConditionWiringTests.CastSkill(SkillId);
        var paths = new Dictionary<long, IReadOnlyList<MagicPath>>();
        Assert.Multiple(() => {
            Assert.That(SkillHitRules.CastFlightMs(skill, paths), Is.EqualTo(0));
            Assert.That(SkillHitRules.CastFlightMs(skill with { Property = skill.Property with { MagicControl = Kms } }, paths), Is.EqualTo(6000));
            Assert.That(SkillHitRules.CastFlightMs(skill with { Property = skill.Property with { MagicControl = Steered } }, paths), Is.EqualTo(11000));
        });
        // A piercing arrow forgets what it pierced each interval for as long as the guide holds it.
        var arrow = (SkillMetadataArrow) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataArrow)) with { BounceType = BounceType.Pierce };
        var attack = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with { Arrow = arrow, AttackMethodType = 1 };
        var path = (MagicPath) RuntimeHelpers.GetUninitializedObject(typeof(MagicPath)) with { PiercingAttackInterval = 500, Velocity = 1000, Distance = 1200 };
        Assert.Multiple(() => {
            Assert.That(SkillHitRules.TargetRounds(attack, [path]), Is.EqualTo(1 + 3));
            Assert.That(SkillHitRules.TargetRounds(attack, [path], MagicControlRules.HoldMs(Kms)), Is.EqualTo(1 + 12));
        });
    }

    [Test]
    public void MoveAllowed_AndGuidePosition() {
        var origin = new Vector3(100, 200, 300);
        Assert.Multiple(() => {
            Assert.That(MagicControlRules.MoveAllowed(origin, origin, 0), Is.True);
            Assert.That(MagicControlRules.MoveAllowed(origin, origin + new Vector3(0.5f, 0, 0), 0), Is.True, "rounding");
            Assert.That(MagicControlRules.MoveAllowed(origin, origin + new Vector3(5, 0, 0), 0), Is.False);
            Assert.That(MagicControlRules.MoveAllowed(origin, origin + new Vector3(800, 800, 0), 1200), Is.True);
            Assert.That(MagicControlRules.MoveAllowed(origin, origin + new Vector3(900, 900, 0), 1200), Is.False);
            Assert.That(MagicControlRules.MoveAllowed(origin, origin + new Vector3(0, 10, 5), 1200), Is.False, "off its z");
            Assert.That(MagicControlRules.MoveAllowed(origin, new Vector3(float.NaN, 0, 300), 1200), Is.False);
            Assert.That(MagicControlRules.GuidePosition(origin, new Vector3(0, 2, 7), new Vector3(10, 750, 600)),
                Is.EqualTo(new Vector3(110, 950, 300)), "x right, y forward, the cast's z");
            Assert.That(MagicControlRules.GuidePosition(origin, new Vector3(-1, 0, 0), new Vector3(10, 750, 600)),
                Is.EqualTo(new Vector3(-650, 210, 300)));
            Assert.That(MagicControlRules.Forward(Vector3.Zero), Is.EqualTo(Vector3.UnitY));
        });
    }

    // The played client's <basic><magicControl> (Unk_SkillBlock150::Load): values missing are 0, enable 0 is none.
    [Test]
    public void ThePlayedClientsBasicMagicControl_IsRead() {
        static XmlElement Basic(string inner) {
            var document = new XmlDocument();
            document.LoadXml($"<basic>{inner}</basic>");
            return document.DocumentElement!;
        }
        Assert.Multiple(() => {
            Assert.That(PlayedClientSkills.ReadMagicControl(Basic("<magicControl enable=\"2\" moveSpeed=\"450\" duration=\"5\"/>")),
                Is.EqualTo(new SkillMetadataMagicControl(2, 450, 5, 0)));
            Assert.That(PlayedClientSkills.ReadMagicControl(Basic("<magicControl enable=\"1\" moveSpeed=\"450\" duration=\"10\" maxDistance=\"1200\"/>")),
                Is.EqualTo(new SkillMetadataMagicControl(1, 450, 10, 1200)));
            Assert.That(PlayedClientSkills.ReadMagicControl(Basic("<magicControl enable=\"0\" moveSpeed=\"450\"/>")), Is.Null);
            Assert.That(PlayedClientSkills.ReadMagicControl(Basic("<kinds/>")), Is.Null);
            Assert.That(PlayedClientSkills.ReadMagicControl(null), Is.Null);
        });
    }
}
