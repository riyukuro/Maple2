using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game;

// Where an npc stands on the floor (NpcGround): one unit under the block top, as retail's npc sync blocks put it
// (149 mod 150), whatever height the navmesh over that top was built at.
public class NpcGroundTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int MobId = 21001015;

    // A flat poly over map x and y from -2000 to 2000 at the given navmesh height (map z / 100).
    internal static Navigation FloorAt(float height) {
        var option = new DtNavMeshCreateParams {
            verts = [0, 0, 0, 0, 0, 400, 400, 0, 400, 400, 0, 0],
            vertCount = 4,
            polys = [0, 1, 2, 3, 0xffff, 0xffff, 0xffff, 0xffff, 0xffff, 0xffff, 0xffff, 0xffff],
            polyAreas = [0],
            polyFlags = [1],
            polyCount = 1,
            nvp = 6,
            walkableHeight = 2,
            walkableRadius = 0.5f,
            walkableClimb = 0.5f,
            bmin = new RcVec3f(-20, height, -20),
            bmax = new RcVec3f(20, height + 1, 20),
            cs = 0.1f,
            ch = 0.1f,
            buildBvTree = true,
            offMeshConVerts = [],
            offMeshConRad = [],
            offMeshConDir = [],
            offMeshConAreas = [],
            offMeshConFlags = [],
            offMeshConUserID = [],
        };
        return TriggerHallGameTests.MeshNavigation(option);
    }

    private void StartField(Navigation navigation) {
        Start();
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, navigation);
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("<Pets>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldPet>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int,
            IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field,
            TriggerNpcSpawnTests.NpcTable(TriggerNpcSpawnTests.Npc(MobId, 0)));
        test.TakeSent();
    }

    private FieldNpc Spawn(Vector3 position) {
        FieldNpc? npc = Field.SpawnNpc(TriggerNpcSpawnTests.Npc(MobId, 0), position, Vector3.Zero);
        Assert.That(npc, Is.Not.Null);
        return npc!;
    }

    // A floor height within one navmesh grid step (5) above a block top is that top; the npc stands one under it.
    // Any other height (a slope, a prop) drops by the map's lift.
    [TestCase(900f, 5f, 899f)]
    [TestCase(905f, 5f, 899f)]
    [TestCase(905.4f, 0f, 899f)]
    [TestCase(902f, 0f, 899f)]
    [TestCase(-295f, 5f, -301f)]
    [TestCase(920f, 5f, 914f)]
    [TestCase(920f, 0f, 919f)]
    public void Stand_SnapsToTheBlockTopOrDropsTheLift(float meshZ, float lift, float stand) {
        Assert.That(NpcGround.Stand(meshZ, lift), Is.EqualTo(stand).Within(0.01f));
    }

    // A spawn point on a block top stands one under it, even where the navmesh over it reads well over a grid step
    // higher (a poly over a step: +11 here); a point off the block grid takes the navmesh's standing height; a point
    // far from it (a flier's, also on a block top, or one under another floor) keeps its own.
    [TestCase(900f, 899f, 899f)]
    [TestCase(900f, 901.16f, 899f)]
    [TestCase(900f, 907f, 899f)]
    [TestCase(900f, 910f, 899f)]
    [TestCase(902.5f, 897.5f, 897.5f)]
    [TestCase(1200f, 899f, 1200f)]
    [TestCase(1050f, 899f, 1050f)]
    [TestCase(900f, 1049f, 900f)]
    public void SpawnStand_PutsABlockTopPointOneUnderIt(float spawnZ, float navStand, float stand) {
        Assert.That(NpcGround.SpawnStand(spawnZ, navStand), Is.EqualTo(stand).Within(0.01f));
    }

    // A query point from a standing height lies on the navmesh again.
    [Test]
    public void MeshHeight_UndoesTheStandOffAGridTop() {
        Assert.That(NpcGround.MeshHeight(NpcGround.Stand(920, 5), 5), Is.EqualTo(920).Within(0.01f));
        Assert.That(NpcGround.MeshHeight(NpcGround.Stand(905, 5), 5), Is.EqualTo(905).Within(0.01f));
    }

    // The lift is the navmesh's commonest height above a block top: 5 for a floor built over the top 900 at 905, 0 for
    // one built at the top itself.
    [Test]
    public void Lift_IsTheNavmeshHeightOverTheBlockTops() {
        Assert.Multiple(() => {
            Assert.That(FloorAt(9.05f).Lift, Is.EqualTo(5));
            Assert.That(FloorAt(9f).Lift, Is.EqualTo(0));
            Assert.That(FloorAt(-2.97f).Lift, Is.EqualTo(3));
        });
    }

    // An npc spawned on a block top whose navmesh lies 5 over it stands one under the top, and stays there when it moves
    // on the navmesh (it stood at the navmesh height, 6 above, before).
    [Test]
    public void NpcOnALiftedNavmesh_StandsOneUnderTheBlockTop() {
        StartField(FloorAt(9.05f));
        FieldNpc npc = Spawn(new Vector3(100, 200, 900));

        float spawned = npc.Position.Z;
        Assert.That(npc.Navigation, Is.Not.Null);
        npc.Navigation!.UpdatePosition(new Vector3(300, 400, npc.Position.Z));
        float moved = npc.Position.Z;
        float agent = npc.Navigation.GetAgentPosition().Z;

        Assert.Multiple(() => {
            Assert.That(spawned, Is.EqualTo(899).Within(0.01f), "spawned");
            Assert.That(moved, Is.EqualTo(899).Within(0.01f), "moved");
            Assert.That(agent, Is.EqualTo(899).Within(0.01f), "agent");
            Assert.That(npc.Position.X, Is.EqualTo(300).Within(0.01f));
            Assert.That(npc.Position.Y, Is.EqualTo(400).Within(0.01f));
        });
    }

    // A spawn point far above the floor (a flier's) keeps its height.
    [Test]
    public void SpawnHighAboveTheFloor_KeepsItsHeight() {
        StartField(FloorAt(9.05f));

        FieldNpc npc = Spawn(new Vector3(100, 200, 1200));

        Assert.That(npc.Position.Z, Is.EqualTo(1200).Within(0.01f));
    }

    // The sight window is taken from the npc's floor: an npc with a sight height up of 0 sees a player standing on the
    // block top it stands one under (it saw the player 1 above it as out of its window before).
    [Test]
    public void SightHeightUpZero_SeesAPlayerOnItsOwnFloor() {
        StartField(FloorAt(9.05f));
        FieldNpc npc = Spawn(new Vector3(100, 200, 900));
        test.Session.Player.Position = new Vector3(400, 200, 900);

        Assert.Multiple(() => {
            Assert.That(npc.Position.Z, Is.EqualTo(899).Within(0.01f));
            Assert.That(npc.BattleState.ShouldTargetActor(test.Session.Player, 1000 * 1000, 0, 0), Is.True, "same floor");
            test.Session.Player.Position = new Vector3(400, 200, 1050);
            Assert.That(npc.BattleState.ShouldTargetActor(test.Session.Player, 1000 * 1000, 0, 0), Is.False, "a block up");
        });
    }

    // A pet summoned beside its owner on a block top stands where an npc spawned there would, one under the top, as does
    // a pet that goes to its owner's spot on landing.
    [Test]
    public void APet_StandsOneUnderItsOwnersBlockTop() {
        StartField(FloorAt(9.05f));
        // A field pet (type 2), with the field pet AI.
        test.RegisterPet(MobId, type: 2);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field,
            AiStateTests.AiTable(new AiMetadata(Constant.PetFieldAiPath, [], [], [], [])));
        ItemMetadata metadata = TestGameSession.Metadata(MobId, type: 11, slotMax: 1);
        var item = new Item(metadata with { Property = metadata.Property with { PetId = MobId } });

        FieldPet? pet = Field.SpawnPet(item, new Vector3(100, 200, 900), Vector3.Zero, player: test.Session.Player);
        Assert.That(pet, Is.Not.Null);
        try {
            float summoned = pet!.Position.Z;
            pet.AwaitOwnerLanding(new Vector3(100, 200, 1000), 0);
            pet.OwnerLanded(new Vector3(300, 400, 900), 10);
            pet.Update(Field.FieldTick);

            Assert.Multiple(() => {
                Assert.That(summoned, Is.EqualTo(899).Within(0.01f), "summoned");
                Assert.That(pet.Position.X, Is.EqualTo(300).Within(0.01f));
                Assert.That(pet.Position.Z, Is.EqualTo(899).Within(0.01f), "landed");
                Assert.That(pet.Origin.Z, Is.EqualTo(899).Within(0.01f), "landed origin");
            });
        } finally {
            pet!.Dispose();
        }
    }

    // ---- The map's world collision (FieldCollision): heights from the real floor, pushes kept out of walls and solids.

    // A navmesh of quads over map x (x0..x1 each) and map y -2000..2000, at navmesh heights (map z / 100) h0 at x0 and h1
    // at x1 (a slope when they differ).
    private static Navigation Quads(params (float X0, float X1, float H0, float H1)[] quads) {
        const float baseHeight = 5f;
        const float ch = 0.05f;
        var verts = new List<int>();
        var polys = new List<int>();
        float top = 0;
        foreach ((float x0, float x1, float h0, float h1) in quads) {
            int v = verts.Count / 3;
            int c0 = (int) MathF.Round(x0 / 10 + 200), c1 = (int) MathF.Round(x1 / 10 + 200);
            int y0 = (int) MathF.Round((h0 - baseHeight) / ch), y1 = (int) MathF.Round((h1 - baseHeight) / ch);
            verts.AddRange([c0, y0, 0, c0, y0, 400, c1, y1, 400, c1, y1, 0]);
            polys.AddRange([v, v + 1, v + 2, v + 3, 0xffff, 0xffff, 0xffff, 0xffff, 0xffff, 0xffff, 0xffff, 0xffff]);
            top = MathF.Max(top, MathF.Max(h0, h1));
        }
        var option = new DtNavMeshCreateParams {
            verts = verts.ToArray(),
            vertCount = verts.Count / 3,
            polys = polys.ToArray(),
            polyAreas = new int[quads.Length],
            polyFlags = Enumerable.Repeat(1, quads.Length).ToArray(),
            polyCount = quads.Length,
            nvp = 6,
            walkableHeight = 2,
            walkableRadius = 0.3f,
            walkableClimb = 0.7f,
            bmin = new RcVec3f(-20, baseHeight, -20),
            bmax = new RcVec3f(20, top + 1, 20),
            cs = 0.1f,
            ch = ch,
            buildBvTree = true,
            offMeshConVerts = [],
            offMeshConRad = [],
            offMeshConDir = [],
            offMeshConAreas = [],
            offMeshConFlags = [],
            offMeshConUserID = [],
        };
        return TriggerHallGameTests.MeshNavigation(option);
    }

    // Block cells of the 150 grid: columns x0..x1, y0..y1 with their top block at the given cell z (top (z + 1) * 150).
    internal static IEnumerable<(int, int, int)> Cells(int x0, int x1, int y0, int y1, int z) {
        for (int x = x0; x <= x1; x++) {
            for (int y = y0; y <= y1; y++) {
                yield return (x, y, z);
            }
        }
    }

    private static FieldCollision.Box Box(Vector3 min, Vector3 max) {
        return new FieldCollision.Box(0.5f * (min + max), Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, 0.5f * (max - min));
    }

    // Gives the navigation the map's collision (by name, so the test builds against sources without it too).
    internal static Navigation WithCollision(Navigation navigation, IEnumerable<(int, int, int)> cells,
            FieldCollision.Box[]? boxes = null, FieldCollision.Triangle[]? triangles = null, FieldCollision.Box[]? floorBoxes = null) {
        typeof(Navigation).GetProperty("Collision")?.SetValue(navigation,
            new FieldCollision(cells, boxes ?? [], triangles ?? [], floorBoxes));
        return navigation;
    }

    // The block floor (top 900) under the whole test area.
    private static IEnumerable<(int, int, int)> Floor900 => Cells(-14, 14, -14, 14, 5);

    // A walker crossing a poly that spans a step (top 900, then a slab to 930 from x 0 to 150; the navmesh poly over it
    // rises from 905 to 935) stands one under the floor under it at every point: it read 4 to 14 over it before, from
    // the navmesh height dropped by the map's lift.
    [Test]
    public void AWalkerOverAStepSpanningPoly_StaysOneUnderTheFloor() {
        StartField(WithCollision(Quads((-150, 150, 9.05f, 9.35f)), Floor900,
            [Box(new Vector3(0, -2000, 900), new Vector3(150, 2000, 930))]));
        FieldNpc npc = Spawn(new Vector3(-140, 0, 899));

        var wrong = new List<string>();
        for (float x = -140; x <= 140; x += 10) {
            if (x == 0) {
                continue;
            }
            Assert.That(npc.Navigation!.UpdatePosition(new Vector3(x, 0, npc.Position.Z)), Is.True, $"x {x}");
            float floor = x < 0 ? 900 : 930;
            if (MathF.Abs(npc.Position.Z - (floor - 1)) > 0.01f || MathF.Abs(npc.Navigation.GetAgentPosition().Z - (floor - 1)) > 0.01f) {
                wrong.Add($"x {x}: {npc.Position.Z:F1} for {floor - 1}");
            }
        }
        Assert.That(wrong, Is.Empty);
    }

    // A spawn point on a half block (top 975, its navmesh 3 over it) or on a slope (937.5 at x 0, a flat navmesh at
    // 940 there) stands one under that floor; before, it took the navmesh height less one.
    [TestCase(false, 9.78f, 75f, 974f, 974f)]
    [TestCase(true, 9.40f, 0f, 936.5f, 936.5f)]
    public void ASpawnOnAHalfBlockOrSlope_StandsOneUnderIt(bool slope, float meshHeight, float x, float spawnZ, float stand) {
        Navigation navigation = FloorAt(meshHeight);
        if (slope) {
            var a = new Vector3(-150, -150, 900);
            var b = new Vector3(150, -150, 975);
            var c = new Vector3(150, 150, 975);
            var d = new Vector3(-150, 150, 900);
            WithCollision(navigation, Floor900, triangles: [new FieldCollision.Triangle(a, b, c), new FieldCollision.Triangle(a, c, d)]);
        } else {
            WithCollision(navigation, Floor900, [Box(new Vector3(0, -75, 900), new Vector3(150, 75, 975))]);
        }
        StartField(navigation);

        FieldNpc npc = Spawn(new Vector3(x, 0, spawnZ));

        Assert.That(npc.Position.Z, Is.EqualTo(stand).Within(0.01f));
    }

    // A flier (more than a grid step over the floor) keeps its height with the collision as without it.
    [Test]
    public void AFlierOverTheCollisionFloor_KeepsItsHeight() {
        StartField(WithCollision(FloorAt(9.05f), Floor900));

        FieldNpc high = Spawn(new Vector3(100, 200, 1200));
        FieldNpc low = Spawn(new Vector3(100, 200, 910));

        Assert.Multiple(() => {
            Assert.That(high.Position.Z, Is.EqualTo(1200).Within(0.01f));
            Assert.That(low.Position.Z, Is.EqualTo(910).Within(0.01f));
        });
    }

    // A push off a ledge (navmesh edge at x 40, the floor 150 below from x 110) does not step down past a railing at the
    // edge (x 60 to 75, up to 1040): it ends at the edge. It went through the railing to the floor below before.
    [Test]
    public void APushOffALedgeIntoARailing_StopsAtTheEdge() {
        StartField(WithCollision(Quads((-2000, 40, 9.05f, 9.05f), (110, 2000, 7.55f, 7.55f)),
            Cells(-14, 0, -14, 14, 5).Concat(Cells(1, 14, -14, 14, 4)),
            [Box(new Vector3(60, -2000, 900), new Vector3(75, 2000, 1040))]));
        FieldNpc npc = Spawn(new Vector3(-100, 0, 899));

        Assert.That(npc.Navigation!.MoveStraight(new Vector3(400, 0, 899), 150), Is.True);

        Assert.Multiple(() => {
            Assert.That(npc.Position.X, Is.LessThanOrEqualTo(41));
            Assert.That(npc.Position.Z, Is.EqualTo(899).Within(0.01f));
        });
    }

    // The same push with the railing made of mesh triangles (an upright wall at x 68, up to 1040) and not a box also
    // ends at the edge.
    [Test]
    public void APushOffALedgeIntoAMeshRailing_StopsAtTheEdge() {
        var a = new Vector3(68, -2000, 900);
        var b = new Vector3(68, 2000, 900);
        var c = new Vector3(68, 2000, 1040);
        var d = new Vector3(68, -2000, 1040);
        Navigation navigation = WithCollision(Quads((-2000, 40, 9.05f, 9.05f), (110, 2000, 7.55f, 7.55f)),
            Cells(-14, 0, -14, 14, 5).Concat(Cells(1, 14, -14, 14, 4)),
            triangles: [new FieldCollision.Triangle(a, b, c), new FieldCollision.Triangle(a, c, d)]);
        StartField(navigation);
        FieldNpc npc = Spawn(new Vector3(-100, 0, 899));

        Assert.That(npc.Navigation!.MoveStraight(new Vector3(400, 0, 899), 150), Is.True);

        Assert.Multiple(() => {
            Assert.That(navigation.Collision!.Blocked(new Vector3(40, 0, 900), new Vector3(110, 0, 900), 1, 140, 70, out _), Is.True, "wall");
            Assert.That(npc.Position.X, Is.LessThanOrEqualTo(41));
            Assert.That(npc.Position.Z, Is.EqualTo(899).Within(0.01f));
        });
    }

    // Queries far outside the map or with NaN coordinates find nothing and do not throw: the grid cell of such a point
    // overflowed the int cast before.
    [Test]
    public void QueriesFarOutsideTheMap_FindNothing() {
        var collision = new FieldCollision(Floor900, [Box(new Vector3(200, -100, 900), new Vector3(350, 100, 1500))], []);

        Assert.Multiple(() => {
            Assert.That(FieldCollision.CellOf(1e30f), Is.GreaterThan(0));
            Assert.That(FieldCollision.CellOf(-1e30f), Is.LessThan(0));
            Assert.That(collision.GroundAt(1e30f, 0, 900, 75, 1500), Is.Null);
            Assert.That(collision.GroundAt(float.NaN, float.NaN, 900, 75, 1500), Is.Null);
            Assert.That(collision.Inside(new Vector3(-1e30f, 1e30f, 900)), Is.False);
            Assert.That(collision.Inside(new Vector3(float.NaN, 0, 900)), Is.False);
            Assert.DoesNotThrow(() => collision.Blocked(new Vector3(-1e30f, 0, 901), new Vector3(float.NaN, 0, 901), 30, 140, 70, out _));
            Assert.That(collision.GroundAt(0, 0, 1000, 75, 1500), Is.EqualTo(900));
        });
    }

    // The same push with no railing still steps down to the floor below.
    [Test]
    public void APushOffALedge_StepsDownWithNoRailing() {
        StartField(WithCollision(Quads((-2000, 40, 9.05f, 9.05f), (110, 2000, 7.55f, 7.55f)),
            Cells(-14, 0, -14, 14, 5).Concat(Cells(1, 14, -14, 14, 4))));
        FieldNpc npc = Spawn(new Vector3(-100, 0, 899));

        Assert.That(npc.Navigation!.MoveStraight(new Vector3(400, 0, 899), 150), Is.True);

        Assert.Multiple(() => {
            Assert.That(npc.Position.X, Is.EqualTo(400).Within(0.5f));
            Assert.That(npc.Position.Z, Is.EqualTo(749).Within(0.01f));
        });
    }

    // A push whose navmesh runs into a pillar the navmesh does not know (x 200 to 350, up to 1500) does not end inside
    // it: it stops the agent radius short of it. It ended inside the pillar before.
    [Test]
    public void APushIntoAPillar_DoesNotEndInsideIt() {
        StartField(WithCollision(FloorAt(9.05f), Floor900, [Box(new Vector3(200, -75, 900), new Vector3(350, 75, 1500))]));
        FieldNpc npc = Spawn(new Vector3(0, 0, 899));

        Assert.That(npc.Navigation!.MoveStraight(new Vector3(275, 0, 899), 150), Is.True);

        Assert.Multiple(() => {
            Assert.That(npc.Position.X, Is.InRange(150f, 200f));
            Assert.That(npc.Position.Z, Is.EqualTo(899).Within(0.01f));
        });
    }

    // A shape the map marks as not colliding is a floor only: a spawn on it stands on it, and a push into it is not
    // stopped by it.
    [Test]
    public void AShapeWithCollisionOff_IsAFloorButNotAWall() {
        StartField(WithCollision(FloorAt(9.78f), Floor900, floorBoxes: [
            Box(new Vector3(0, -75, 900), new Vector3(150, 75, 975)),
            Box(new Vector3(400, -75, 900), new Vector3(550, 75, 1500)),
        ]));
        FieldNpc onTop = Spawn(new Vector3(75, 0, 974));
        FieldNpc pushed = Spawn(new Vector3(300, 0, 976));

        Assert.That(pushed.Navigation!.MoveStraight(new Vector3(475, 0, 976), 150), Is.True);

        Assert.Multiple(() => {
            Assert.That(onTop.Position.Z, Is.EqualTo(974).Within(0.01f));
            Assert.That(pushed.Position.X, Is.EqualTo(475).Within(0.5f));
        });
    }

    // A pet summoned beside its owner on a half block (top 975, its navmesh 3 over it) stands one under it, as does a
    // pet that goes to its owner's spot on landing there.
    [Test]
    public void APet_StandsOneUnderItsOwnersHalfBlock() {
        StartField(WithCollision(FloorAt(9.78f), Floor900, [Box(new Vector3(0, -75, 900), new Vector3(150, 75, 975))]));
        test.RegisterPet(MobId, type: 2);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field,
            AiStateTests.AiTable(new AiMetadata(Constant.PetFieldAiPath, [], [], [], [])));
        ItemMetadata metadata = TestGameSession.Metadata(MobId, type: 11, slotMax: 1);
        var item = new Item(metadata with { Property = metadata.Property with { PetId = MobId } });

        FieldPet? pet = Field.SpawnPet(item, new Vector3(75, 0, 975), Vector3.Zero, player: test.Session.Player);
        Assert.That(pet, Is.Not.Null);
        try {
            float summoned = pet!.Position.Z;
            pet.AwaitOwnerLanding(new Vector3(75, 0, 1100), 0);
            pet.OwnerLanded(new Vector3(100, 50, 975), 10);
            pet.Update(Field.FieldTick);

            Assert.Multiple(() => {
                Assert.That(summoned, Is.EqualTo(974).Within(0.01f), "summoned");
                Assert.That(pet.Position.X, Is.EqualTo(100).Within(0.01f));
                Assert.That(pet.Position.Z, Is.EqualTo(974).Within(0.01f), "landed");
            });
        } finally {
            pet!.Dispose();
        }
    }
}
