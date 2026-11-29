using Maple2.File.Flat;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Flat.standardmodellibrary;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Tools.VectorMath;
using System.Numerics;

namespace Maple2.File.Ingest.Helpers;

/// <summary>
/// Makes a map's <see cref="FieldCollision"/> from its xblock entities: the colliders <see cref="SpawnGround"/> stands
/// spawn points on (PhysXWhitebox boxes, GeneratePhysX boxes, the NIF PhysX meshes; breakables, vibrate entities and
/// sellable tiles standing; fluids left out). A DisableCollision entity is a floor only: its boxes hold up what stands
/// on them but do not block a move or count as an inside, and of its mesh only the up-facing triangles are kept.
/// </summary>
/// <remarks>
/// A box that is not turned off the axes and whose faces lie on the 150 block grid fills whole cells of the grid. So
/// does a mesh whose triangles all lie on the faces of its bounds (a cube cooked as a mesh). Every other box goes in
/// the tree as an oriented box, and every other mesh as its triangles: the up-facing ones (floors, slopes, steps) and
/// the walls steeper than a walkable slope; triangles facing down that are not walls are left out (no query reads them).
/// </remarks>
public sealed class MapCollisionBuilder {
    private const float BLOCK = (float) Constant.BlockSize;
    private const float HALF_BLOCK = 0.5f * BLOCK;
    // How far a face may be from a grid line, and a box vertex from its bounds, in map units.
    private const float GRID_EPSILON = 0.5f;
    // The steepest walkable slope's normal z (47 degrees), as in FieldCollision.
    private const float WALKABLE_NORMAL_Z = 0.682f;

    /// <summary>Counts of what the shapes were, by kind; keys are "kind" and "kind|detail".</summary>
    public sealed class Census {
        public readonly Dictionary<string, long> Counts = [];

        public void Add(string key, long count = 1) {
            Counts[key] = Counts.GetValueOrDefault(key) + count;
        }

        public void Merge(Census other) {
            foreach ((string key, long count) in other.Counts) {
                Add(key, count);
            }
        }
    }

    private readonly HashSet<(int, int, int)> cells = [];
    private readonly List<FieldCollision.Box> boxes = [];
    private readonly List<FieldCollision.Box> floorBoxes = [];
    private readonly List<FieldCollision.Triangle> triangles = [];
    private readonly Census? census;

    internal MapCollisionBuilder(Census? census = null) {
        this.census = census;
    }

    public static FieldCollision Build(IEnumerable<IMapEntity> entities, Census? census = null) {
        var builder = new MapCollisionBuilder(census);
        var transform = new Transform();
        foreach (IMapEntity entity in entities) {
            if (entity is not IPlaceable placeable) {
                continue;
            }
            Matrix4x4 transformation = MapColliders.EntityTransform(placeable, transform);
            builder.Add(entity, placeable, transformation);
        }
        return builder.ToCollision();
    }

    internal FieldCollision ToCollision() {
        census?.Add("cells", cells.Count);
        return new FieldCollision(cells, boxes, triangles, floorBoxes);
    }

    private void Add(IMapEntity entity, IPlaceable placeable, Matrix4x4 transformation) {
        string tok = entity is IMS2PathEngineTOK { doesMakeTOK: true } ? "tok" : "notok";
        bool floorOnly = entity is IMS2MapProperties { DisableCollision: true };
        string disabled = floorOnly ? "|disabled" : "";
        switch (MapColliders.Create(entity, placeable, transformation, vibrateIndex: 0, standing: true, disabledCollision: true)) {
            case FieldBoxColliderEntity { IsFluid: true }:
                census?.Add("fluid-box");
                return;
            case FieldFluidEntity:
                census?.Add("fluid-mesh");
                return;
            case FieldBoxColliderEntity { IsWhiteBox: true } whitebox:
                AddBox("whitebox", tok + disabled, floorOnly, placeable.Rotation, transformation, -0.5f * whitebox.Size, 0.5f * whitebox.Size);
                return;
            case FieldBoxColliderEntity generated: {
                Matrix4x4 standing = Matrix4x4.CreateRotationZ(placeable.Rotation.Z * MathF.PI / 180f)
                                     * Matrix4x4.CreateTranslation(placeable.Position);
                Vector3 half = 0.5f * generated.Size;
                AddBox("generated", tok + disabled, floorOnly, placeable.Rotation, standing, new Vector3(-half.X, -half.Y, 0), new Vector3(half.X, half.Y, generated.Size.Z));
                return;
            }
            case FieldMeshColliderEntity mesh:
                if (SpawnGround.Model(mesh.MeshLlid) is not { } model) {
                    census?.Add("mesh-no-physx");
                    return;
                }
                if (BoxShaped(model.Triangles, model.Bounds)) {
                    AddBox("meshbox", tok + disabled, floorOnly, placeable.Rotation, transformation, model.Bounds.Min, model.Bounds.Max);
                    return;
                }
                AddMesh(tok + disabled, floorOnly, mesh.MeshLlid, model.Triangles, transformation);
                return;
            case null:
                return;
            default:
                census?.Add("other-collider");
                return;
        }
    }

    // rotation is the entity's, for the census only.
    internal void AddBox(string source, string tag, bool floorOnly, Vector3 rotation, Matrix4x4 toWorld, Vector3 min, Vector3 max) {
        Vector3 axisX = Vector3.TransformNormal(Vector3.UnitX, toWorld);
        Vector3 axisY = Vector3.TransformNormal(Vector3.UnitY, toWorld);
        Vector3 axisZ = Vector3.TransformNormal(Vector3.UnitZ, toWorld);
        Vector3 scale = new(axisX.Length(), axisY.Length(), axisZ.Length());
        if (scale.X < 1e-6f || scale.Y < 1e-6f || scale.Z < 1e-6f) {
            census?.Add($"{source}-degenerate");
            return;
        }
        axisX /= scale.X;
        axisY /= scale.Y;
        axisZ /= scale.Z;
        Vector3 half = 0.5f * (max - min) * scale;
        Vector3 center = Vector3.Transform(0.5f * (min + max), toWorld);
        var box = new FieldCollision.Box(center, axisX, axisY, axisZ, half);
        Vector3 extent = box.Extent;
        Vector3 worldMin = center - extent, worldMax = center + extent;
        Vector3 size = worldMax - worldMin;

        if (AxisAligned(axisX) && AxisAligned(axisY) && AxisAligned(axisZ)
            && OnGrid(worldMin.X + HALF_BLOCK) && OnGrid(worldMax.X + HALF_BLOCK)
            && OnGrid(worldMin.Y + HALF_BLOCK) && OnGrid(worldMax.Y + HALF_BLOCK)
            && OnGrid(worldMin.Z) && OnGrid(worldMax.Z)
            && size.X > GRID_EPSILON && size.Y > GRID_EPSILON && size.Z > GRID_EPSILON) {
            bool oneCell = MathF.Abs(size.X - BLOCK) <= GRID_EPSILON && MathF.Abs(size.Y - BLOCK) <= GRID_EPSILON && MathF.Abs(size.Z - BLOCK) <= GRID_EPSILON;
            if (floorOnly) {
                // A floor only is not a solid cell: it goes in the tree.
                floorBoxes.Add(box);
                census?.Add(oneCell ? "grid-cell" : "grid-multi");
                census?.Add($"{(oneCell ? "grid-cell" : "grid-multi")}|{source}|{tag}");
                census?.Add("floor-only-box");
                return;
            }
            int x0 = (int) MathF.Round((worldMin.X + HALF_BLOCK) / BLOCK), x1 = (int) MathF.Round((worldMax.X + HALF_BLOCK) / BLOCK);
            int y0 = (int) MathF.Round((worldMin.Y + HALF_BLOCK) / BLOCK), y1 = (int) MathF.Round((worldMax.Y + HALF_BLOCK) / BLOCK);
            int z0 = (int) MathF.Round(worldMin.Z / BLOCK), z1 = (int) MathF.Round(worldMax.Z / BLOCK);
            for (int x = x0; x < x1; x++) {
                for (int y = y0; y < y1; y++) {
                    for (int z = z0; z < z1; z++) {
                        cells.Add((x, y, z));
                    }
                }
            }
            bool single = x1 - x0 == 1 && y1 - y0 == 1 && z1 - z0 == 1;
            census?.Add(single ? "grid-cell" : "grid-multi");
            census?.Add($"{(single ? "grid-cell" : "grid-multi")}|{source}|{tag}");
            return;
        }

        (floorOnly ? floorBoxes : boxes).Add(box);
        if (floorOnly) {
            census?.Add("floor-only-box");
        }
        bool turned = !(AxisAligned(axisX) && AxisAligned(axisY) && AxisAligned(axisZ));
        string kind = turned ? "box-turned" : "box-offgrid";
        census?.Add(kind);
        census?.Add($"{kind}|{source}|{tag}");
        census?.Add($"{kind}|size {Round(size.X)}x{Round(size.Y)}x{Round(size.Z)}");
        if (turned) {
            census?.Add($"{kind}|rot {Round(rotation.X)},{Round(rotation.Y)},{Round(rotation.Z)}");
        }
    }

    internal void AddMesh(string tag, bool floorOnly, uint llid, Vector3[] model, Matrix4x4 toWorld) {
        int up = 0, walls = 0, sloped = 0;
        var levels = new HashSet<int>();
        for (int i = 0; i + 2 < model.Length; i += 3) {
            Vector3 a = Vector3.Transform(model[i], toWorld);
            Vector3 b = Vector3.Transform(model[i + 1], toWorld);
            Vector3 c = Vector3.Transform(model[i + 2], toWorld);
            Vector3 normal = Vector3.Cross(b - a, c - a);
            float length = normal.Length();
            if (length < 1e-6f) {
                continue;
            }
            float nz = normal.Z / length;
            if (MathF.Abs(nz) <= WALKABLE_NORMAL_Z) {
                walls++;
                if (floorOnly) {
                    continue;
                }
            } else if (nz > 0) {
                up++;
                if (nz < 0.999f) {
                    sloped++;
                } else {
                    levels.Add((int) MathF.Round(a.Z / 5));
                }
            } else {
                continue;
            }
            triangles.Add(new FieldCollision.Triangle(a, b, c));
        }

        string kind = sloped > 0 ? "mesh-slope" : levels.Count > 1 ? "mesh-steps" : up > 0 ? "mesh-flat" : "mesh-walls";
        census?.Add(kind);
        census?.Add($"{kind}|{tag}");
        census?.Add($"{kind}|llid {llid:x8}");
        census?.Add("tris-kept", floorOnly ? up : up + walls);
        census?.Add("tris-model", model.Length / 3);
    }

    // A mesh whose triangles all lie on faces of its bounds and that has a whole top face: a box cooked as a mesh.
    internal static bool BoxShaped(Vector3[] model, BoundingBox3 bounds) {
        Vector3 size = bounds.Max - bounds.Min;
        float epsilon = 0.01f * MathF.Max(size.X, MathF.Max(size.Y, size.Z)) + 1e-3f;
        float topArea = 0;
        for (int i = 0; i + 2 < model.Length; i += 3) {
            Vector3 a = model[i], b = model[i + 1], c = model[i + 2];
            bool onFace = false;
            for (int axis = 0; axis < 3 && !onFace; axis++) {
                onFace = Same(a[axis], b[axis], c[axis], bounds.Min[axis], epsilon) || Same(a[axis], b[axis], c[axis], bounds.Max[axis], epsilon);
            }
            if (!onFace) {
                return false;
            }
            Vector3 normal = Vector3.Cross(b - a, c - a);
            if (normal.Z > 0 && Same(a.Z, b.Z, c.Z, bounds.Max.Z, epsilon)) {
                topArea += 0.5f * normal.Z;
            }
        }
        return size.X > 0 && size.Y > 0 && size.Z > 0 && topArea >= 0.98f * size.X * size.Y;
    }

    private static bool Same(float a, float b, float c, float plane, float epsilon) {
        return MathF.Abs(a - plane) <= epsilon && MathF.Abs(b - plane) <= epsilon && MathF.Abs(c - plane) <= epsilon;
    }

    private static bool AxisAligned(Vector3 axis) {
        float largest = MathF.Max(MathF.Abs(axis.X), MathF.Max(MathF.Abs(axis.Y), MathF.Abs(axis.Z)));
        return largest > 0.9999f;
    }

    private static bool OnGrid(float coordinate) {
        float cells = coordinate / BLOCK;
        return MathF.Abs(cells - MathF.Round(cells)) * BLOCK <= GRID_EPSILON;
    }

    private static int Round(float value) => (int) MathF.Round(value);
}
