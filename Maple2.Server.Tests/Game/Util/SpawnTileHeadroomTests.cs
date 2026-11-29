using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Tests.Game.Util;

// A spawn tile is an empty cell over a cube. One with a cube right over it is a one-cube gap inside a stack (a hollow
// under a hill's top layer): a mob put there stands inside the blocks, so the tile is not handed out.
public class SpawnTileHeadroomTests {
    private const float Block = FieldAccelerationStructure.BLOCK_SIZE;
    private static readonly FieldEntityId Id = new(0, 0, string.Empty);

    private static BoundingBox3 CellBounds(Vector3S cell) {
        Vector3 at = Block * new Vector3(cell.X, cell.Y, cell.Z);
        return new BoundingBox3(at - new Vector3(Block / 2, Block / 2, 0), at + new Vector3(Block / 2, Block / 2, Block));
    }

    private static FieldBoxColliderEntity Cube(Vector3S cell, bool whiteBox = false) =>
        new(Id, Block * new Vector3(cell.X, cell.Y, cell.Z), default, 1f, CellBounds(cell), default, whiteBox, false, MapAttribute.grass, 9);

    private static FieldAccelerationStructure Field(params FieldBoxColliderEntity[] cubes) {
        var grid = new Dictionary<Vector3S, List<FieldEntity>>();
        foreach (FieldBoxColliderEntity cube in cubes) {
            grid[FieldAccelerationStructure.PointToCell(cube.Position)] = [cube];
        }
        var structure = new FieldAccelerationStructure();
        structure.AddEntities(grid, new Vector3S(0, 0, 0), new Vector3S(5, 5, 5), [], 0);
        return structure;
    }

    private static List<Vector3> Tiles(FieldAccelerationStructure structure) =>
        structure.QuerySpawnsList(new Vector3(2 * Block, 2 * Block, 2 * Block), 4 * Block).Select(tile => tile.Position).Distinct().ToList();

    [Test]
    public void AGapUnderACubeIsNoSpawnTile() {
        // A column with cubes at z 0 and 2 and a hollow at z 1, and a plain cube beside it.
        FieldAccelerationStructure structure = Field(Cube(new Vector3S(1, 1, 0)), Cube(new Vector3S(1, 1, 2)), Cube(new Vector3S(3, 1, 0)));
        List<Vector3> tiles = Tiles(structure);
        Assert.Multiple(() => {
            Assert.That(tiles, Does.Not.Contain(new Vector3(Block, Block, Block)), "the hollow inside the stack");
            Assert.That(tiles, Does.Contain(new Vector3(Block, Block, 3 * Block)), "the stack's top");
            Assert.That(tiles, Does.Contain(new Vector3(3 * Block, Block, Block)), "the plain cube's top");
        });
    }

    [Test]
    public void APointIsUnderACubeOnlyWhenACubeFillsTheCellRightOverIt() {
        FieldAccelerationStructure structure = Field(Cube(new Vector3S(1, 1, 0)), Cube(new Vector3S(1, 1, 2)),
            Cube(new Vector3S(3, 1, 0)), Cube(new Vector3S(3, 1, 3)), Cube(new Vector3S(1, 3, 0)), Cube(new Vector3S(1, 3, 2), whiteBox: true));
        Assert.Multiple(() => {
            Assert.That(structure.IsUnderCube(new Vector3(Block, Block, Block)), Is.True, "one-cube gap");
            Assert.That(structure.IsUnderCube(new Vector3(Block + 60, Block - 60, Block)), Is.True, "off the cell's middle");
            Assert.That(structure.IsUnderCube(new Vector3(3 * Block, Block, Block)), Is.False, "two free cells over the floor");
            Assert.That(structure.IsUnderCube(new Vector3(Block, 3 * Block, Block)), Is.False, "a whitebox over it");
            Assert.That(structure.IsUnderCube(new Vector3(Block, Block, 3 * Block)), Is.False, "the stack's top");
        });
    }
}
