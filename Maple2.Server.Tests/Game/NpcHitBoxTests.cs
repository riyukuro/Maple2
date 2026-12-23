using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;

namespace Maple2.Server.Tests.Game;

// What an attack hits an npc on: its data's <collision> box times the model's scale, turned to the npc's facing, at its
// place moved by the box's offsets (SkillHitRules.NpcBox), not the capsule it stands and walks on. The places, facings and
// hits are recorded ones the original server paid damage for.
public class NpcHitBoxTests : TriggerTestBase {
    // GMS2 npc 21421700, a flying boss: 160 wide, 270 deep, 160 high, 230 ahead of its place, model scale 2.25.
    private static readonly NpcMetadataCollision Flyer = new(new Vector3(160, 270, 160), new Vector3(0, 230, 0));

    private static SkillMetadataRange Range(float distance, float add) => new(SkillRegion.Box, distance, 150, 300, 0, 0,
        new Vector3(0, add, 0), Vector3.Zero, IncludeCasterType.Exclude, ApplyTargetType.Hostile, SkillTargetType.None);

    // The box attack from the player's place along its facing, without any margin.
    private static Prism Area(float x, float y, float facing, float distance, float add) =>
        Range(distance, add).GetPrism(new Vector3(x, y, 9151), facing, ApplyTargetType.Hostile);

    [TestCase(881, 58, -34.3f, 1028, 759, 350, 600, 25, false, TestName = "The boss turned away: its box is ahead of it, its back in reach")]
    [TestCase(1050, 150, -180, 1306, 790, 271, 375, 0, false, TestName = "The boss beside the player: only its box ahead is in reach")]
    [TestCase(1050, 150, -180, 1380, 695, 280, 600, 25, true, TestName = "The boss beside the player, further off")]
    public void ARecordedHitTouchesTheScaledBoxAheadOfTheNpc(float x, float y, float yaw, float px, float py, float facing, float distance, float add, bool unscaled) {
        var place = new Vector3(x, y, 9149);
        Prism area = Area(px, py, facing, distance, add);

        Assert.That(area.Intersects(SkillHitRules.NpcBox(place, yaw, Flyer, 2.25f)), Is.True);
        Assert.That(area.Intersects(SkillHitRules.NpcBox(place, yaw, Flyer, 1)), Is.EqualTo(unscaled), "without the model's scale");
    }

    [Test]
    public void TheBoxTurnsWithTheNpcAndItsOffsetsAreNotScaled() {
        var collision = new NpcMetadataCollision(new Vector3(100, 40, 60), new Vector3(0, 200, 10));
        // Facing 0 looks along -y, 90 along +x.
        IPrism box = SkillHitRules.NpcBox(Vector3.Zero, 0, collision, 2);
        Assert.That(box.Contains(new Vector3(0, -200, 20)), Is.True);
        Assert.That(box.Contains(new Vector3(95, -235, 125)), Is.True, "100 by 40 by 60, twice");
        Assert.That(box.Contains(new Vector3(105, -200, 20)), Is.False);
        Assert.That(box.Contains(new Vector3(0, -245, 20)), Is.False);
        Assert.That(box.Contains(new Vector3(0, -200, 5)), Is.False, "under the height offset");
        Assert.That(box.Contains(new Vector3(0, 200, 20)), Is.False, "behind it");

        IPrism turned = SkillHitRules.NpcBox(Vector3.Zero, 90, collision, 2);
        Assert.That(turned.Contains(new Vector3(235, 95, 20)), Is.True);
        Assert.That(turned.Contains(new Vector3(-200, 0, 20)), Is.False);
    }

    [Test]
    public void AnNpcIsHitOnItsBox_AndOnItsCapsuleWithoutOne() {
        // KMS2 npc 23407012: a capsule of 1 by 1 under a box of 1100 by 1200 by 1800.
        FieldManagerSetUp();
        FieldNpc boss = Spawn(1, new NpcMetadataCollision(new Vector3(1100, 1200, 1800), new Vector3(600, 0, -300)));
        var above = new Prism(new Circle(new Vector2(boss.Position.X - 200, boss.Position.Y), 10), boss.Position.Z + 900, 150);
        Assert.That(SkillHitRules.Reaches(above, boss, 0), Is.True, "a player 200 beside and 900 above its place");
        Assert.That(SkillUtils.HitHeight(boss), Is.EqualTo(1800));

        FieldNpc plain = Spawn(2, null);
        Assert.That(SkillUtils.HitShape(plain), Is.InstanceOf<Prism>().With.Property(nameof(IPrism.Polygon)).InstanceOf<Circle>());
        Assert.That(SkillHitRules.Reaches(above, plain, 0), Is.False);
    }

    // Recorded (GMS2 npc 23000113): the boss blinks 978 away and the hit the player still aimed at its old place comes 70 ms
    // after, paid by the original.
    [Test]
    public void AnNpcThatJumpedIsHitWhereItStoodForAShortTime() {
        FieldManagerSetUp();
        FieldNpc boss = Spawn(1, new NpcMetadataCollision(new Vector3(110, 110, 190), Vector3.Zero));
        Vector3 old = boss.Position;
        var area = new Prism(new Circle(new Vector2(old.X, old.Y), 100), old.Z, 150);
        boss.TrackPlace(1000);
        boss.Position = old + new Vector3(100, 0, 0);
        boss.TrackPlace(1050);
        Assert.That(boss.LeftShape(1050, out _), Is.Null, "a step");
        boss.Position = old;
        boss.TrackPlace(1100);

        boss.Position = old + new Vector3(975, -75, 0);
        Assert.That(SkillHitRules.Reaches(area, boss, 1120), Is.True, "before the next update");
        boss.TrackPlace(1150);
        Assert.That(SkillHitRules.Reaches(area, boss, 1220), Is.True);
        boss.TrackPlace(1200);
        Assert.That(SkillHitRules.Reaches(area, boss, 1150 + SkillHitRules.JumpKeepMs), Is.True);
        Assert.That(SkillHitRules.Reaches(area, boss, 1151 + SkillHitRules.JumpKeepMs), Is.False, "too long ago");
        Assert.That(area.Intersects(SkillUtils.HitShape(boss)), Is.False, "the server's own searches take its place");
    }

    // An npc without a box jumps too: its capsule stands at the place it left.
    [Test]
    public void AnNpcWithoutABoxThatJumpedIsHitOnItsCapsuleThere() {
        FieldManagerSetUp();
        FieldNpc npc = Spawn(1, null);
        Vector3 old = npc.Position;
        var area = new Prism(new Circle(new Vector2(old.X, old.Y), 100), old.Z, 150);
        npc.TrackPlace(1000);
        npc.Position = old + new Vector3(900, 0, 0);
        npc.TrackPlace(1050);
        Assert.That(SkillHitRules.Reaches(area, npc, 1100), Is.True);
        Assert.That(SkillHitRules.HitPlaces(npc, 1100).Select(at => at.Position), Is.EqualTo(new[] { npc.Position, old }));
        Assert.That(SkillHitRules.HitPlaces(npc, 1100).All(at => at.Shape is Circle), Is.True);
        Assert.That(SkillHitRules.Reaches(area, npc, 1051 + SkillHitRules.JumpKeepMs), Is.False);
    }

    // The search puts its targets in order by their boxes, which may stand far from their places
    // (CBaseCollision::TestShape, basecollision.cpp:518-665).
    [Test]
    public void TheOrderOfTheTargetsIsByTheirBoxes() {
        FieldManagerSetUp();
        // Facing 0 looks along -y: the box stands from 260 to 340 ahead of the npc and 100 to each side.
        FieldNpc boss = Spawn(1, new NpcMetadataCollision(new Vector3(200, 80, 100), new Vector3(0, 300, 0)));
        boss.Position = Vector3.Zero;
        FieldNpc plain = Spawn(2, null); // a capsule of radius 1
        plain.Position = new Vector3(0, -200, 0);
        var ahead = new TargetSort(3, new Vector3(0, 100, 0), 0);
        Assert.Multiple(() => {
            Assert.That(RangeTargetSelect.Measured(boss, SkillRegion.Box, ahead).Forward, Is.EqualTo(400).Within(1e-2));
            Assert.That(RangeTargetSelect.Measured(boss, SkillRegion.HoleCylinder, ahead).Distance, Is.EqualTo(400).Within(1e-2));
            Assert.That(RangeTargetSelect.Measured(boss, SkillRegion.Cylinder, ahead).Distance, Is.EqualTo(360 * 360).Within(1));
            Assert.That(RangeTargetSelect.Measured(boss, SkillRegion.Cylinder, ahead with { Origin = new Vector3(90, -290, 0) }).Distance, Is.Zero, "inside");
            Assert.That(RangeTargetSelect.Measured(boss, SkillRegion.Box, ahead with { Direction = 5 }).Facing, Is.EqualTo(1).Within(1e-3), "by its place");
            Assert.That(RangeTargetSelect.Apply(null, plain, [boss, plain], SkillRegion.Box, ahead), Is.EqualTo(new IActor[] { plain, boss }));
        });
    }

    private void FieldManagerSetUp() {
        Start();
        void Set(string name, object value) =>
            typeof(FieldManager).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(Field, value);
        Set("<Navigation>k__BackingField", TriggerHallGameTests.FlatNavigation());
        Set("<Mobs>k__BackingField", new ConcurrentDictionary<int, FieldNpc>());
        Set("<Npcs>k__BackingField", new ConcurrentDictionary<int, FieldNpc>());
        Set("fieldBreakables", new ConcurrentDictionary<string, FieldBreakable>());
        Set("<FieldInstance>k__BackingField", new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        Set("<NpcMetadata>k__BackingField", AiStateTests.NpcTable([]));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
    }

    private FieldNpc Spawn(int id, NpcMetadataCollision? collision) {
        NpcMetadata metadata = AiStateTests.Npc(id);
        return Field.SpawnNpc(metadata with { Property = metadata.Property with { Capsule = new NpcMetadataCapsule(1, 1), Collision = collision } },
            new Vector3(0, -100, 0), Vector3.Zero, disableAi: true)!;
    }
}
