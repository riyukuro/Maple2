using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Io;
using Maple2.Model.Game.Field;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Manager.Field;
using Maple2.Tools.DotRecast;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Tests.Game;

// The cut-off patrol legs of every map with a navmesh and collision (run by hand, writes files only): for each leg
// whose waypoint lies on a part of the mesh no path reaches from its start (AgentNavigation.GoalCutOff, under the
// filter the npc walks with), whether FieldNpc.NextWaypoint walks it to the edge of the npc's part first or flies it
// whole, and whether the flight crosses the map's collision (FieldCollision.Blocked, with the walks' body).
//
// Input: PATROL_CENSUS_DIR/legs.tsv and PATROL_CENSUS_DIR/md/<map>.mapdata, from the census export script (columns
// map, kind, id, patrol, loop, jump, starts, waypoints); the navmeshes from MS2_NAVMESH_FOLDER. Output in the same
// dir: census-sum.txt (counts per kind) and census-cut.tsv (one row per cut-off leg). The legs counted: from every
// start (the spawn point, the end of the path before) to the first waypoint, from each waypoint to the next, and for
// a loop from the last back to the first. Air waypoints are flown and not counted.
//
// The rules, as NextWaypoint (FieldNpc.WalksToEdge) has them: the walk is taken when the flight from the partial path's
// end (AgentNavigation.CutOffEnd, the end of SmoothPath) is shorter than the flight from the start by more than
// WaypointReach (30), or misses collision the flight from the start crosses (with a walk longer than WaypointReach),
// and never when it runs into collision the flight from the start misses. "old" is the rule before that
// margin (any path end, or none); "flat-rule" measures the margin across the ground only. census-cut.tsv gives both.
[Explicit("census over the map data")]
[NonParallelizable]
public class PatrolCutOffCensus {
    private const float WaypointReach = 30;

    private static bool Hits(FieldCollision collision, Vector3 a, Vector3 b) =>
        collision.Blocked(a, b, AgentNavigation.WALL_RADIUS, AgentNavigation.WALL_BODY, AgentNavigation.WALL_STEP, out _);

    private static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y));

    private static Vector3 ParsePoint(string text) {
        string[] c = text.Split(',');
        return new Vector3(float.Parse(c[0]), float.Parse(c[1]), float.Parse(c[2]));
    }

    [Test]
    public void Census() {
        string dir = Environment.GetEnvironmentVariable("PATROL_CENSUS_DIR")!;
        string navDir = Environment.GetEnvironmentVariable("MS2_NAVMESH_FOLDER")!;
        var byMap = new SortedDictionary<string, List<string[]>>(StringComparer.Ordinal);
        foreach (string line in System.IO.File.ReadAllLines(Path.Combine(dir, "legs.tsv"))) {
            string[] f = line.Split('\t');
            if (f.Length < 8) {
                continue;
            }
            if (!byMap.TryGetValue(f[0], out List<string[]>? list)) {
                byMap[f[0]] = list = [];
            }
            list.Add(f);
        }

        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        void Count(string kind, string key) {
            counts[$"{kind}\t{key}"] = counts.GetValueOrDefault($"{kind}\t{key}") + 1;
            counts[$"all\t{key}"] = counts.GetValueOrDefault($"all\t{key}") + 1;
        }
        var cutRows = new List<string>();

        foreach ((string map, List<string[]> list) in byMap) {
            string meshFile = Path.Combine(navDir, map + ".navmesh");
            string mapData = Path.Combine(dir, "md", map + ".mapdata");
            if (!System.IO.File.Exists(meshFile) || !System.IO.File.Exists(mapData)) {
                Count("maps", "no-navmesh-or-mapdata");
                continue;
            }
            FieldCollision? collision;
            try {
                var output = new MemoryStream();
                using (var inflate = new DeflateStream(new MemoryStream(System.IO.File.ReadAllBytes(mapData)), CompressionMode.Decompress)) {
                    inflate.CopyTo(output);
                }
                collision = new ByteReader(output.ToArray()).ReadClassWithNew<FieldAccelerationStructure>().Collision;
            } catch (Exception) {
                collision = null;
            }
            if (collision is null) {
                Count("maps", "no-collision");
                continue;
            }
            Count("maps", "counted");
            DtNavMesh raw;
            using (var stream = new FileStream(meshFile, FileMode.Open, FileAccess.Read))
            using (var reader = new BinaryReader(stream)) {
                raw = new DtMeshSetReader().Read(reader, DotRecastHelper.VERTS_PER_POLY);
            }
            using var navigation = new Navigation(raw, collision);
            navigation.Collision = collision;
            var query = new DtNavMeshQuery(navigation.NavMesh!);
            IDtQueryFilter walk = Navigation.WalkFilter();

            foreach (string[] f in list) {
                string kind = f[1];
                bool jump = f[5] == "1";
                IDtQueryFilter filter = jump ? navigation.StepJumpFilter : walk;
                var waypoints = new List<(Vector3 Position, bool Air)>();
                foreach (string w in f[7].Split(';', StringSplitOptions.RemoveEmptyEntries)) {
                    string[] c = w.Split(',');
                    waypoints.Add((ParsePoint(w), c[3] == "1"));
                }
                if (waypoints.Count == 0) {
                    continue;
                }
                var legs = new List<(string From, Vector3 Start, int Goal)>();
                foreach (string start in f[6].Split(';', StringSplitOptions.RemoveEmptyEntries)) {
                    string[] kv = start.Split('=');
                    legs.Add((kv[0], ParsePoint(kv[1]), 0));
                }
                for (int i = 1; i < waypoints.Count; i++) {
                    legs.Add(($"wp{i - 1}", waypoints[i - 1].Position, i));
                }
                if (f[4] == "1" && waypoints.Count > 1) {
                    legs.Add(($"wp{waypoints.Count - 1}", waypoints[^1].Position, 0));
                }

                foreach ((string from, Vector3 start, int goalIndex) in legs) {
                    Count(kind, "legs");
                    if (waypoints[goalIndex].Air) {
                        Count(kind, "legs-air");
                        continue;
                    }
                    Vector3 goal = waypoints[goalIndex].Position;
                    RcVec3f meshStart = DotRecastHelper.ToNavMeshSpace(start), meshGoal = DotRecastHelper.ToNavMeshSpace(goal);
                    query.FindNearestPoly(meshStart, AgentNavigation.NearestPolyExtents, walk, out long startRef, out RcVec3f startOn, out _);
                    query.FindNearestPoly(meshGoal, AgentNavigation.NearestPolyExtents, walk, out long goalRef, out _, out _);
                    if (startRef == 0) {
                        Count(kind, "legs-start-off-mesh");
                        continue;
                    }
                    bool cut = goalRef != 0 && startRef != goalRef && navigation.WayBackPart(startRef, jump) != navigation.WayBackPart(goalRef, jump);
                    if (!cut) {
                        Count(kind, "legs-not-cut");
                        continue;
                    }
                    Count(kind, "cut");
                    bool before = Hits(collision, start, goal);
                    List<RcVec3f>? path = AgentNavigation.SmoothPath(navigation.NavMesh!, query, filter, startRef, goalRef, startOn, meshGoal);
                    Vector3? edge = path is { Count: > 0 } ? navigation.NpcPosition(path[^1]) : null;
                    bool edgeHits = edge is { } e0 && Hits(collision, e0, goal);
                    // An edge flight that runs into collision the start's flight misses: the whole leg flies (both rules).
                    bool edgeBlocked = edgeHits && !before;
                    bool oldWalks = !edgeBlocked;
                    bool newWalks = edge is { } e1 && !edgeBlocked && (Vector3.Distance(e1, goal) < Vector3.Distance(start, goal) - WaypointReach
                        || before && !edgeHits && Vector3.Distance(e1, start) > WaypointReach);
                    bool flatWalks = edge is { } e4 && !edgeBlocked && Flat(e4, goal) < Flat(start, goal) - WaypointReach;
                    float flyBefore = Vector3.Distance(start, goal);
                    float flyOld = oldWalks && edge is { } e2 ? Vector3.Distance(e2, goal) : flyBefore;
                    float flyNew = newWalks ? Vector3.Distance(edge!.Value, goal) : flyBefore;
                    bool hitOld = oldWalks && edge is not null ? edgeHits : before;
                    bool hitNew = newWalks ? edgeHits : before;

                    Count(kind, newWalks ? "cut-walks-to-edge" : "cut-flies-whole");
                    if (edge is null) Count(kind, "cut-no-path");
                    else if (!edgeBlocked && !newWalks) Count(kind, "cut-edge-not-nearer");
                    if (edgeBlocked) Count(kind, "cut-edge-flight-blocked");
                    if (before) Count(kind, "hit-before");
                    if (hitNew) Count(kind, "hit-after");
                    if (before && !hitNew) Count(kind, "hit-fixed");
                    if (!before && hitNew) Count(kind, "hit-new");
                    if (flyNew < flyBefore - 1) Count(kind, "fly-shorter");
                    if (flyNew > flyBefore + 1) Count(kind, "fly-farther");
                    if (flyOld > flyBefore + 1) Count(kind, "old-fly-farther");
                    if (!before && hitOld) Count(kind, "old-hit-new");
                    if (flatWalks && Vector3.Distance(edge!.Value, goal) > flyBefore + 1) Count(kind, "flat-rule-fly-farther");

                    string edgeText = edge is { } e3 ? $"{e3.X:F0},{e3.Y:F0},{e3.Z:F0}" : "-";
                    cutRows.Add($"{map}\t{kind}\t{f[2]}\t{f[3]}\t{from}->wp{goalIndex}\tS={start.X:F0},{start.Y:F0},{start.Z:F0}"
                        + $"\tG={goal.X:F0},{goal.Y:F0},{goal.Z:F0}\tE={edgeText}\t{(newWalks ? "walk" : "fly")}"
                        + $"\tfly {flyBefore:F0}->{flyNew:F0} (old {flyOld:F0})\thit {before}->{hitNew} (old {hitOld})");
                }
            }
        }

        var sum = new List<string>();
        foreach (KeyValuePair<string, int> kv in counts) {
            sum.Add($"{kv.Key}\t{kv.Value}");
        }
        System.IO.File.WriteAllLines(Path.Combine(dir, "census-sum.txt"), sum);
        System.IO.File.WriteAllLines(Path.Combine(dir, "census-cut.tsv"), cutRows);
        TestContext.Out.WriteLine(string.Join("\n", sum));
    }
}
