using System;
using System.Collections.Generic;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Recast.Toolset.Builder;

namespace Maple2.Tools.DotRecast;

/// <summary>
/// Disables the walkable top of a wall-type trigger mesh in a freshly built navmesh tile.
///
/// A trigger mesh (MS2TriggerMesh with doesMakeTOK) is baked into the navmesh whatever its visibility, so the top face of
/// a tall barrier becomes a small walkable island. Nothing walks onto it, but a position snap (FindNearestPoly) near it can
/// land an NPC there: in Van Corta the boss ends up on the 18 m elevator-shaft barrier. NPCs never ride or fall on the
/// client (only the player does), so a top that only exists as a separate island over the floor must not take NPCs.
///
/// Wall-type, by geometry only (floor-type meshes a trigger shows or hides, such as bridges, stairs and covers, keep
/// their tops):
///  - the top polys (centre inside a mesh footprint, at that mesh's top) form a component with no poly outside the
///    footprints of the meshes it lies on (a row of meshes shares one top), i.e. no walkable link off the meshes;
///  - around the footprint (within <see cref="RING"/>) nothing walkable lies within one step (<see cref="MAX_STEP"/>) of the
///    top, so no step link reaches it either;
///  - the mesh stands on the floor beside it (its bottom is at or below the highest poly there): a floating tile or a
///    platform over a pit is a floor, not a wall.
/// The polys get <see cref="SampleAreaModifications.SAMPLE_POLYFLAGS_DISABLED"/>, which every server query filter excludes.
/// All values are navmesh space (map units / 100, y up).
/// </summary>
public static class NavMeshWallTops {
    /// <summary>Height tolerance for "at the top" and "on the floor" (12 map units).</summary>
    public const float TOLERANCE = 0.12f;
    /// <summary>Highest step the server links (NavMeshStepLinks, 165 map units).</summary>
    public const float MAX_STEP = 1.65f;
    /// <summary>Band around the footprint searched for the adjacent floor (80 map units).</summary>
    public const float RING = 0.8f;

    private readonly record struct PolyInfo(float CenterX, float CenterY, float CenterZ, float MinX, float MaxX, float MaxY, float MinZ, float MaxZ);

    /// <summary>Disables the wall-type tops among <paramref name="boxes"/> (bounds of each trigger mesh's baked geometry).
    /// Returns the number of polys disabled.</summary>
    public static int Disable(DtMeshData data, IReadOnlyList<(RcVec3f Min, RcVec3f Max)> boxes) {
        if (boxes.Count == 0 || data.header == null) {
            return 0;
        }

        int polyCount = data.header.polyCount;
        var infos = new PolyInfo[polyCount];
        for (int p = 0; p < polyCount; p++) {
            DtPoly poly = data.polys[p];
            float cx = 0, cy = 0, cz = 0;
            float minX = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            for (int i = 0; i < poly.vertCount; i++) {
                int v = poly.verts[i] * 3;
                float x = data.verts[v], y = data.verts[v + 1], z = data.verts[v + 2];
                cx += x;
                cy += y;
                cz += z;
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
                minZ = Math.Min(minZ, z);
                maxZ = Math.Max(maxZ, z);
            }
            int n = Math.Max(1, (int) poly.vertCount);
            infos[p] = new PolyInfo(cx / n, cy / n, cz / n, minX, maxX, maxY, minZ, maxZ);
        }

        // components of top polys: the walkable link flood from each box's top polys (a row of cubes shares one component)
        var componentOf = new int[polyCount];
        Array.Fill(componentOf, -1);
        var components = new List<(List<int> Polys, List<int> Boxes)>();
        var stack = new Stack<int>();
        for (int b = 0; b < boxes.Count; b++) {
            (RcVec3f min, RcVec3f max) = boxes[b];
            for (int p = 0; p < polyCount; p++) {
                if (!IsGround(data.polys[p]) || !Inside(infos[p], min, max, 0f) || Math.Abs(infos[p].CenterY - max.Y) > TOLERANCE) {
                    continue;
                }
                if (componentOf[p] >= 0) {
                    List<int> owners = components[componentOf[p]].Boxes;
                    if (!owners.Contains(b)) {
                        owners.Add(b);
                    }
                    continue;
                }
                int id = components.Count;
                var polys = new List<int>();
                components.Add((polys, [b]));
                componentOf[p] = id;
                stack.Push(p);
                while (stack.Count > 0) {
                    int c = stack.Pop();
                    polys.Add(c);
                    DtPoly poly = data.polys[c];
                    for (int e = 0; e < poly.vertCount; e++) {
                        int nei = poly.neis[e];
                        if (nei == 0 || (nei & DtDetour.DT_EXT_LINK) != 0) {
                            continue;
                        }
                        int m = nei - 1;
                        if (m < polyCount && componentOf[m] < 0 && IsGround(data.polys[m])) {
                            componentOf[m] = id;
                            stack.Push(m);
                        }
                    }
                }
            }
        }

        int disabled = 0;
        for (int id = 0; id < components.Count; id++) {
            (List<int> polys, List<int> owners) = components[id];
            if (!IsWallTop(infos, data, polys, owners, boxes, componentOf, id)) {
                continue;
            }
            foreach (int p in polys) {
                data.polys[p].flags = SampleAreaModifications.SAMPLE_POLYFLAGS_DISABLED;
                disabled++;
            }
        }
        return disabled;
    }

    private static bool IsWallTop(PolyInfo[] infos, DtMeshData data, List<int> polys, List<int> owners,
                                  IReadOnlyList<(RcVec3f Min, RcVec3f Max)> boxes, int[] componentOf, int id) {
        foreach (int p in polys) {
            // a walkable link leaves the meshes' footprints, or reaches another height: the top is part of a floor
            bool onTop = false;
            foreach (int b in owners) {
                if (Inside(infos[p], boxes[b].Min, boxes[b].Max, TOLERANCE) && Math.Abs(infos[p].CenterY - boxes[b].Max.Y) <= TOLERANCE) {
                    onTop = true;
                    break;
                }
            }
            if (!onTop) {
                return false;
            }
        }

        foreach (int b in owners) {
            (RcVec3f min, RcVec3f max) = boxes[b];
            float top = max.Y;
            float floor = float.MinValue;
            for (int p = 0; p < infos.Length; p++) {
                if (componentOf[p] == id || !IsGround(data.polys[p]) || !Overlaps(infos[p], min, max, RING)) {
                    continue;
                }
                float y = infos[p].MaxY;
                if (y > top - MAX_STEP && y < top + MAX_STEP) {
                    return false; // something walkable within one step of the top: a step link can reach it
                }
                if (y < top) {
                    floor = Math.Max(floor, y);
                }
            }
            // no floor beside it, or the mesh floats above that floor (the first term names the no-floor case; the second
            // alone would also catch it, as float.MinValue + TOLERANCE is still float.MinValue)
            if (floor == float.MinValue || min.Y > floor + TOLERANCE) {
                return false;
            }
        }
        return true;
    }

    private static bool IsGround(DtPoly poly) => poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_GROUND;

    private static bool Inside(PolyInfo info, RcVec3f min, RcVec3f max, float margin) =>
        info.CenterX >= min.X - margin && info.CenterX <= max.X + margin && info.CenterZ >= min.Z - margin && info.CenterZ <= max.Z + margin;

    private static bool Overlaps(PolyInfo info, RcVec3f min, RcVec3f max, float margin) =>
        info.MaxX >= min.X - margin && info.MinX <= max.X + margin && info.MaxZ >= min.Z - margin && info.MinZ <= max.Z + margin;
}
