using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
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

    // KMS2 npc 23407012, an arm of a boss: its row has the server's own box far smaller than its <collision>, on the same
    // side of it although the two x offsets have opposite signs (the client turns only the latter by half a turn).
    private static readonly NpcMetadataCollision Arm = new(new Vector3(1100, 1200, 1800), new Vector3(600, 0, -300),
        new NpcMetadataServerBox(new Vector3(300, 450, 300), new Vector3(-700, 0, 750)));

    [TestCase(0, -700, 0)]
    [TestCase(90, 0, -700)]
    [TestCase(180, 700, 0)]
    public void TheServersBoxStandsWhereTheClientPlacesIt(float yaw, float x, float y) {
        IPrism box = SkillHitRules.NpcServerBox(Vector3.Zero, yaw, Arm.ServerBox!, 1);
        Assert.Multiple(() => {
            Assert.That(box.Polygon.Center().X, Is.EqualTo(x).Within(1e-2));
            Assert.That(box.Polygon.Center().Y, Is.EqualTo(y).Within(1e-2));
            Assert.That((box.Height.Min, box.Height.Max), Is.EqualTo((750f, 1050f)));
            Assert.That(SkillHitRules.NpcBox(Vector3.Zero, yaw, Arm, 1).Contains(new Vector3(x, y, 900)), Is.True, "in its whole box");
        });
        IPrism scaled = SkillHitRules.NpcServerBox(Vector3.Zero, yaw, Arm.ServerBox!, 2);
        Assert.That(scaled.Polygon.Center().Length(), Is.EqualTo(1400).Within(1e-2), "the offset is scaled too");
        Assert.That((scaled.Height.Min, scaled.Height.Max), Is.EqualTo((1500f, 2100f)));
    }

    [Test]
    public void AShotAtTheNpc_AimsIntoTheServersBox() {
        FieldManagerSetUp();
        FieldNpc arm = Spawn(1, Arm);
        FieldNpc whole = Spawn(2, new NpcMetadataCollision(new Vector3(1100, 1200, 1800), new Vector3(600, 0, 0)));
        Assert.Multiple(() => {
            Assert.That(SkillUtils.HitShape(arm).Contains(SkillUtils.AimPoint(arm)), Is.True);
            Assert.That(SkillUtils.AimPoint(whole), Is.EqualTo(whole.Position + new Vector3(0, 0, 900)), "over its place without one");
        });
    }

    [Test]
    public void TheServersSearchesTakeTheServersBox_AndANamedHitTheWholeBoxToo() {
        FieldManagerSetUp();
        FieldNpc arm = Spawn(1, Arm);
        Prism At(float x, float z) => new(new Circle(new Vector2(arm.Position.X + x, arm.Position.Y), 10), arm.Position.Z + z, 50);
        Assert.Multiple(() => {
            Assert.That(At(-700, 900).Intersects(SkillUtils.HitShape(arm)), Is.True);
            Assert.That(At(-200, 900).Intersects(SkillUtils.HitShape(arm)), Is.False, "beside the arm, in its whole box only");
            Assert.That(At(-700, 0).Intersects(SkillUtils.HitShape(arm)), Is.False, "under the arm");
            Assert.That(SkillHitRules.Reaches(At(-200, 900), arm, 0), Is.True, "a hit a client names");
            Assert.That(SkillHitRules.Reaches(At(-700, 900), arm, 0), Is.True);
            Assert.That(SkillHitRules.Reaches(At(200, 900), arm, 0), Is.False);
        });
    }

    // Rows of both clients; a row ingested before the field existed has no such box and is hit as before.
    [Test]
    public void TheServersBoxIsReadFromTheRow() {
        Assert.Multiple(() => {
            Assert.That(NpcMapper.ParseServerBox("""<npc><collision shape="box" width="180" height="450" depth="180" /><nodeCollisions><collision targetNode="Bip01 Head" volume="200,150,150" offset="5,0,-75" /></nodeCollisions><nodeServerCollisions><collision volume="275,275,500" /></nodeServerCollisions></npc>"""),
                Is.EqualTo(new NpcMetadataServerBox(new Vector3(275, 275, 500), Vector3.Zero)));
            Assert.That(NpcMapper.ParseServerBox("<nodeServerCollisions>\n\t<collision volume=\"300.000000, 450.000000, 300.000000\" offset=\"-825.000000, 0.000000, 75.000000\" />\n</nodeServerCollisions>"),
                Is.EqualTo(new NpcMetadataServerBox(new Vector3(300, 450, 300), new Vector3(-825, 0, 75))));
            Assert.That(NpcMapper.ParseServerBox("""<npc><collision shape="box" width="180" height="450" depth="180" /></npc>"""), Is.Null);
        });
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
        Assert.That(SkillHitRules.HitPlaces(npc, 1100).All(at => at.Shape.Polygon is Circle), Is.True);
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

    private static Buff Growing(float scale, int stacks = 1, bool enabled = true) =>
        DisabledBuffTests.Held(DisabledBuffTests.Effect(1, property: DisabledBuffTests.Property with { Scale = scale }), enabled, stacks);

    // AdditionalCliList::GetScaleMultiplier (additionalcli_2.cpp:475): 1 and the scale of each stack, of an enabled buff.
    [Test]
    public void ABuffDrawsItsHolderLargerPerStack() {
        Assert.Multiple(() => {
            Assert.That(BuffManager.GrownScale([]), Is.EqualTo(1));
            Assert.That(BuffManager.GrownScale([Growing(0)]), Is.EqualTo(1), "a row without a scale");
            Assert.That(BuffManager.GrownScale([Growing(0.5f, 5)]), Is.EqualTo(3.5f));
            Assert.That(BuffManager.GrownScale([Growing(1.5f, enabled: false)]), Is.EqualTo(1), "disabled");
            Assert.That(BuffManager.GrownScale([Growing(-0.7f)]), Is.EqualTo(1), "smaller: hit as before");
            Assert.That(BuffManager.GrownScale([Growing(1), Growing(0.3f)]), Is.EqualTo(2), "the largest");
        });
    }

    [Test]
    public void AGrownNpcIsHitOnItsLargerBox_AndForAMomentAfter() {
        FieldManagerSetUp();
        FieldNpc boss = Spawn(1, new NpcMetadataCollision(new Vector3(200, 200, 200), Vector3.Zero));
        Prism beside = Beside(boss, 300);
        Assert.That(SkillHitRules.Reaches(beside, boss, 1000), Is.False);

        boss.Buffs.TrackScale([Growing(1.5f)], 1000); // 250 to each side
        Assert.That(SkillHitRules.Reaches(Beside(boss, 230), boss, 1000), Is.True);
        Assert.That(SkillHitRules.Reaches(beside, boss, 1000), Is.False, "past the larger box");
        boss.Buffs.TrackScale([Growing(0.5f, 5)], 1050); // 350
        Assert.That(SkillHitRules.Reaches(beside, boss, 1050), Is.True);
        Assert.That(beside.Intersects(SkillUtils.HitShape(boss)), Is.False, "the server's own searches take its data's box");

        boss.Buffs.TrackScale([Growing(1.5f)], 1100);
        long last = 1050 + BuffManager.GrownKeepMs;
        Assert.That(SkillHitRules.Reaches(beside, boss, last), Is.True, "the larger one of a moment ago");
        Assert.That(SkillHitRules.Reaches(beside, boss, last + 1), Is.False);
        Assert.That(SkillHitRules.Reaches(Beside(boss, 230), boss, last + 1), Is.True, "the one it has now");
        boss.Buffs.TrackScale([], last + 50);
        Assert.That(SkillHitRules.Reaches(Beside(boss, 230), boss, last + 50), Is.False, "none any more");
    }

    // PCBase::vfunc_52 scales a player the same way: its 70 by 70 by 150 box.
    [Test]
    public void AGrownPlayerIsHitOnItsLargerBox() {
        FieldManagerSetUp();
        FieldPlayer player = test.Session.Player;
        Prism beside = Beside(player, 80);
        Assert.That(SkillHitRules.Reaches(beside, player, 1000), Is.False);
        player.Buffs.TrackScale([Growing(1.5f)], 1000); // 87.5
        Assert.That(SkillHitRules.Reaches(beside, player, 1000), Is.True);
        Assert.That(beside.Intersects(SkillUtils.HitShape(player)), Is.False);
    }

    // Npc 21421527: a box of 1 by 1 by 1, 1,000 under the ground, over a capsule. The original named hits on it.
    [Test]
    public void AnNpcWithItsBoxUnderTheGroundIsHitOnItsCapsule() {
        FieldManagerSetUp();
        FieldNpc sunk = Spawn(1, new NpcMetadataCollision(Vector3.One, new Vector3(0, 0, -1000)));
        Prism at = Beside(sunk, 0);
        Assert.That(SkillHitRules.Reaches(at, sunk, 0), Is.True);
        Assert.That(at.Intersects(SkillUtils.HitShape(sunk)), Is.False, "the server's own searches take the box, as before");

        FieldNpc low = Spawn(2, new NpcMetadataCollision(Vector3.One, new Vector3(0, 0, -100)));
        Assert.That(SkillHitRules.Reaches(at, low, 0), Is.False, "within the margin of the hit check: its box alone");
    }

    // The client moves the box up by the playing animation's text key (animationcallbackmanager.cpp:277).
    [Test]
    public void TheLiftsOfAModelAreItsHeightKeys() {
        AnimationSequenceMetadata Sequence(short id, params string[] keys) => new($"S{id}", id, 1, keys.Select(key => new AnimationKey(key, 0)).ToList());
        var model = new AnimationMetadata("m", new Dictionary<string, AnimationSequenceMetadata> {
            ["a"] = Sequence(1, "start", "HeightFromGround_450", "end"),
            ["b"] = Sequence(2, "HeightFromGround_62.5", "HeightFromGround_450", "HeightFromGround_0", "HeightFromGround_x"),
        });
        Assert.That(SkillHitRules.Lifts(model), Is.EqualTo(new[] { 62.5f, 450f }));
        Assert.That(SkillHitRules.Lifts(null), Is.Empty);
    }

    [Test]
    public void AnNpcIsHitAtEachHeightItsModelIsLiftedTo() {
        FieldManagerSetUp();
        FieldNpc flyer = Spawn(1, new NpcMetadataCollision(new Vector3(100, 100, 100), Vector3.Zero));
        var above = new Prism(new Circle(new Vector2(flyer.Position.X, flyer.Position.Y), 10), flyer.Position.Z + 480, 20);
        Assert.That(SkillHitRules.Reaches(above, flyer, 0), Is.False, "a model without a lift");
        typeof(FieldNpc).GetField("lifts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(flyer, new[] { 450f });
        Assert.That(SkillHitRules.Reaches(above, flyer, 0), Is.True);
        Assert.That(SkillHitRules.HitPlaces(flyer, 0).Select(at => at.Position.Z - flyer.Position.Z), Is.EqualTo(new[] { 0f, 450f }));
    }

    // CPet::vfunc_52 (unit_140b0f4c0_petactor.cpp:346): a pet that is being tamed is drawn twice as large, and hit so by
    // the server's own searches too; a hungry one is not. A client may still draw it large in the moment after.
    [Test]
    public void AWildPetIsHitOnTwiceItsBox_WhileItIsTamed() {
        FieldManagerSetUp();
        NpcMetadata row = AiStateTests.Npc(3);
        NpcMetadata metadata = row with {
            Property = row.Property with { Capsule = new NpcMetadataCapsule(1, 1), Collision = new NpcMetadataCollision(new Vector3(100, 100, 100), Vector3.Zero) },
        };
        var petMetadata = (PetMetadata) RuntimeHelpers.GetUninitializedObject(typeof(PetMetadata)) with {
            Id = 3, NpcId = 3, Distance = new PetMetadataDistance(3000, 300, 5000), Effect = [],
        };
        var pet = new FieldPet(Field, 950, Field.Navigation.AddAgent(metadata, new Vector3(0, -100, 0)), new Npc(metadata, null),
            new Item(TestGameSession.Metadata(30000071)), petMetadata, string.Empty) { Origin = Vector3.Zero };
        (bool Named, bool Searched) At(float x, long tick) =>
            (SkillHitRules.Reaches(Beside(pet, x), pet, tick), Beside(pet, x).Intersects(SkillUtils.HitShape(pet)));
        long now = Field.FieldTick;
        Assert.That(At(80, now), Is.EqualTo((false, false)), "hungry");

        typeof(FieldPet).GetField("tamer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pet, test.Session.Player);
        Assert.Multiple(() => {
            Assert.That(At(80, now), Is.EqualTo((true, true)), "tamed");
            Assert.That(At(120, now), Is.EqualTo((false, false)));
        });

        pet.EndTaming();
        Assert.Multiple(() => {
            Assert.That(At(80, now + 500), Is.EqualTo((true, false)), "hungry again a moment ago");
            Assert.That(At(80, now + 1500), Is.EqualTo((false, false)));
        });
    }

    // A small area on the ground to the side of an actor, without any margin.
    private static Prism Beside(IActor actor, float x) =>
        new(new Circle(new Vector2(actor.Position.X + x, actor.Position.Y), 5), actor.Position.Z, 50);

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
