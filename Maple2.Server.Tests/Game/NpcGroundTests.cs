using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Maple2.Model.Enum;
using Maple2.Model.Game;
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
    private static Navigation FloorAt(float height) {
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
}
