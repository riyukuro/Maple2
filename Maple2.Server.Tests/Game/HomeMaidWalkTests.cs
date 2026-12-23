using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Caching;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// Home maid wandering bounds: the static 62000000_ugc navmesh covers the full 25x25 floor, so a
// maid placed near the edge of a smaller home plot (e.g. 10x10) walked off the floor and through
// placed furniture, and expired maids kept wandering. Active home maids stay inside their current
// plot's walkable cells (avoiding occupied cubes and requiring solid floor cubes below z > 1),
// non-maid npcs (such as summoned pets) keep standard navigation, and expired maids stand idle.
[NonParallelizable]
public class HomeMaidWalkTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int MaidNpcId = 11000771;
    private const long MaidCubeUid = 1000000000001;
    private const int TickMs = 50;

    private static Dictionary<(int X, int Y, int Z), HomePlotWalkRules.CubeEntry> CubesOf(
        params (int X, int Y, int Z, long Id, bool Solid)[] entries) {
        var dict = new Dictionary<(int X, int Y, int Z), HomePlotWalkRules.CubeEntry>();
        foreach ((int x, int y, int z, long id, bool solid) in entries) {
            dict[(x, y, z)] = new HomePlotWalkRules.CubeEntry(id, solid);
        }
        return dict;
    }

    [TestCase(4, -495f, 45f)]
    [TestCase(10, -1395f, 45f)]
    [TestCase(25, -3645f, 45f)]
    public void PlotBounds_MatchHomeAreaWithMargin(int area, float expectedMin, float expectedMax) {
        Assert.That(HomePlotWalkRules.MinXY(area), Is.EqualTo(expectedMin).Within(0.01f));
        Assert.That(HomePlotWalkRules.MaxXY(area), Is.EqualTo(expectedMax).Within(0.01f));
        Assert.That(HomePlotWalkRules.InPlot(new Vector3(expectedMin, expectedMin, 149f), area), Is.True);
        Assert.That(HomePlotWalkRules.InPlot(new Vector3(expectedMax, expectedMax, 149f), area), Is.True);
        Assert.That(HomePlotWalkRules.InPlot(new Vector3(expectedMin - 1f, -1050f, 149f), area), Is.False);
        Assert.That(HomePlotWalkRules.InPlot(new Vector3(expectedMax + 1f, -1050f, 149f), area), Is.False);
    }

    [Test]
    public void PlanWalk_EdgeMaidOnTenByTenPlot_NeverLeavesPlot() {
        var origin = new Vector3(-1350f, -1050f, 149f); // cell (-9, -7, 1), left edge of 10x10 plot
        var cubes = CubesOf((-9, -7, 1, MaidCubeUid, false));
        var rng = new Random(42);
        Vector3 current = origin;
        int moved = 0;

        for (int i = 0; i < 500; i++) {
            List<Vector3>? path = HomePlotWalkRules.PlanWalk(current, origin, 300f, 10, 4, cubes, MaidCubeUid, rng);
            if (path is null) {
                continue;
            }
            Assert.That(path.Count, Is.GreaterThanOrEqualTo(2));
            foreach (Vector3 pt in path) {
                Assert.That(HomePlotWalkRules.InPlot(pt, 10), Is.True, $"waypoint {pt} left the 10x10 plot");
                Assert.That(pt.Z, Is.EqualTo(149f));
            }
            if (Vector3.Distance(current, path[^1]) > 10f) {
                moved++;
            }
            current = path[^1];
        }

        Assert.That(moved, Is.GreaterThan(50), "active maid should walk around open floor cells");
    }

    [Test]
    public void PlanWalk_AvoidsOccupiedCubesAndPathsAroundObstacles() {
        var origin = new Vector3(-1350f, -1050f, 149f); // cell (-9, -7, 1)
        // Wall of beds directly east of the maid at x = -8, y = -8..-6
        var cubes = CubesOf(
            (-9, -7, 1, MaidCubeUid, false),
            (-8, -8, 1, 2001, false),
            (-8, -7, 1, 2002, false),
            (-8, -6, 1, 2003, false));
        var rng = new Random(7);
        Vector3 current = origin;

        for (int i = 0; i < 300; i++) {
            List<Vector3>? path = HomePlotWalkRules.PlanWalk(current, origin, 300f, 10, 4, cubes, MaidCubeUid, rng);
            if (path is null) {
                continue;
            }
            foreach (Vector3 pt in path) {
                Assert.That(HomePlotWalkRules.InPlot(pt, 10), Is.True);
                (int cx, int cy, int cz) = HomePlotWalkRules.CellOf(pt);
                bool blocked = cubes.TryGetValue((cx, cy, cz), out var entry) && entry.CubeId != MaidCubeUid;
                Assert.That(blocked, Is.False, $"waypoint {pt} entered occupied cell ({cx},{cy},{cz})");
            }
            current = path[^1];
        }
    }

    [Test]
    public void PlanWalk_BoxedInMaidStaysInOwnTile() {
        var origin = new Vector3(-1350f, -1050f, 149f); // cell (-9, -7, 1)
        // Plot edge at x = -10, cubes on the other three sides
        var cubes = CubesOf(
            (-9, -7, 1, MaidCubeUid, false),
            (-9, -8, 1, 2001, false),
            (-9, -6, 1, 2002, false),
            (-8, -7, 1, 2003, false));
        var rng = new Random(13);
        Vector3 current = origin;

        for (int i = 0; i < 200; i++) {
            List<Vector3>? path = HomePlotWalkRules.PlanWalk(current, origin, 300f, 10, 4, cubes, MaidCubeUid, rng);
            if (path is null) {
                continue;
            }
            foreach (Vector3 pt in path) {
                Assert.That(pt.X, Is.InRange(-1395f, -1305f));
                Assert.That(pt.Y, Is.InRange(-1095f, -1005f));
            }
            current = path[^1];
        }
    }

    [Test]
    public void PlanWalk_UnwalkableStartReturnsNullInsteadOfWalkingThroughObstacles() {
        var origin = new Vector3(-1050f, -1050f, 149f); // cell (-7, -7, 1)
        var current = new Vector3(-1350f, -1050f, 149f); // cell (-9, -7, 1), off a 9x9 plot
        var cubes = CubesOf(
            (-7, -7, 1, MaidCubeUid, false),
            (-8, -7, 1, 2001, false)); // bed between current and origin

        List<Vector3>? path = HomePlotWalkRules.PlanWalk(current, origin, 300f, 9, 4, cubes, MaidCubeUid, new Random(1));
        Assert.That(path, Is.Null, "PlanWalk must not emit a straight obstacle-clipping recovery segment");
    }

    [Test]
    public void PlanWalk_SecondFloorMaidRequiresSolidSupportingCubeBelow() {
        var origin = new Vector3(-1200f, -1050f, 299f); // cell (-8, -7, 2)
        // (-8, -7, 1) and (-7, -7, 1) are solid floor blocks; (-8, -6, 1) is a non-solid prop (rug/lamp).
        var cubes = CubesOf(
            (-8, -7, 2, MaidCubeUid, false),
            (-8, -7, 1, 3001, true),
            (-7, -7, 1, 3002, true),
            (-8, -6, 1, 3003, false));
        var rng = new Random(99);
        Vector3 current = origin;
        bool reachedSolidNeighbor = false;

        for (int i = 0; i < 200; i++) {
            List<Vector3>? path = HomePlotWalkRules.PlanWalk(current, origin, 300f, 10, 4, cubes, MaidCubeUid, rng);
            if (path is null) {
                continue;
            }
            foreach (Vector3 pt in path) {
                (int cx, int cy, int cz) = HomePlotWalkRules.CellOf(pt);
                Assert.That(cz, Is.EqualTo(2));
                Assert.That(cubes.TryGetValue((cx, cy, 1), out var below) && below.IsSolid, Is.True,
                    $"second-floor waypoint {pt} at ({cx},{cy},2) lacks a solid floor cube below");
                Assert.That((cx, cy), Is.Not.EqualTo((-8, -6)), "non-solid cube below must not support second-floor walk");
                if (cx == -7 && cy == -7) {
                    reachedSolidNeighbor = true;
                }
            }
            current = path[^1];
        }

        Assert.That(reachedSolidNeighbor, Is.True, "maid should walk onto adjacent solid-supported second-floor tile");
    }

    // 25x25-spanning flat navmesh at map Z = 150 (navmesh Y = 1.5), covering [-3700, +3700] in X/Y.
    internal static Navigation Home25x25Navigation() {
        var option = new DtNavMeshCreateParams {
            verts = [0, 0, 0, 0, 0, 740, 740, 0, 740, 740, 0, 0],
            vertCount = 4,
            polys = [0, 1, 2, 3, 0xffff, 0xffff, 0xffff, 0xffff, 0xffff, 0xffff, 0xffff, 0xffff],
            polyAreas = [0],
            polyFlags = [1],
            polyCount = 1,
            nvp = 6,
            walkableHeight = 2,
            walkableRadius = 0.5f,
            walkableClimb = 0.5f,
            bmin = new RcVec3f(-37, 1.5f, -37),
            bmax = new RcVec3f(37, 2.5f, 37),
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

    private static (HomeFieldManager Field, FieldNpc MaidNpc, Home Home, Plot Plot) CreateHomeWithMaid(
        int area, int height, long expiryTime, NpcAction[]? actions = null, long maidUid = MaidCubeUid,
        params (sbyte X, sbyte Y, sbyte Z)[] extraCubes) {
        var test = new TestGameSession();
        test.Start();
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));

        var home = new Home { AccountId = test.Session.AccountId };
        home.SetArea(area);
        home.SetHeight(height);
        var group = new UgcMapGroup(1, 0, 0, new UgcMapGroup.Cost(0, 0, 0), new UgcMapGroup.Cost(0, 0, 0), new UgcMapGroup.Limits(height, area, 2, 3, 10, 0));
        var plot = new Plot(group) { Number = 1, OwnerId = home.AccountId, MapId = Constant.DefaultHomeMapId };
        home.Indoor = plot;

        var maidItem = TestGameSession.Metadata(50800007);
        if (maidUid != 0) {
            plot.Cubes[new Vector3B(-9, -7, 1)] = new PlotCube(maidItem, maidUid) {
                Position = new Vector3B(-9, -7, 1),
                Type = PlotCube.CubeType.Default,
            };
        }
        var bedItem = TestGameSession.Metadata(50200299);
        long nextUid = MaidCubeUid + 1;
        foreach ((sbyte x, sbyte y, sbyte z) in extraCubes) {
            plot.Cubes[new Vector3B(x, y, z)] = new PlotCube(bedItem, nextUid++) {
                Position = new Vector3B(x, y, z),
                Type = PlotCube.CubeType.Default,
            };
        }
        plot.MarkCubesChanged();

        var field = (HomeFieldManager) RuntimeHelpers.GetUninitializedObject(typeof(HomeFieldManager));
        foreach (string backing in new[] {
            "<ItemMetadata>k__BackingField",
            "<ItemDrop>k__BackingField",
            "<TableMetadata>k__BackingField",
            "<ServerTableMetadata>k__BackingField",
        }) {
            FieldInfo? fi = typeof(FieldManager).GetField(backing, Any);
            if (fi != null && test.Session.Field != null) {
                fi.SetValue(field, fi.GetValue(test.Session.Field));
            }
        }
        typeof(HomeFieldManager).GetField("<Home>k__BackingField", Any)!.SetValue(field, home);
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(field, Home25x25Navigation());
        typeof(FieldManager).GetField("<Players>k__BackingField", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldPlayer>());
        typeof(FieldManager).GetField("<Npcs>k__BackingField", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("<Pets>k__BackingField", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldPet>());
        typeof(FieldManager).GetField("<StringIdDeaths>k__BackingField", Any)!.SetValue(field, new Maple2.Server.Game.Util.NpcStringIdDeaths());
        typeof(FieldManager).GetField(nameof(FieldManager.Widgets), Any)!.SetValue(field, new Dictionary<string, Maple2.Server.Game.Model.Widget.Widget>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        typeof(FieldManager).GetField(nameof(FieldManager.Plots), Any)!.SetValue(field, new ConcurrentDictionary<int, Plot> { [1] = plot });

        Type maidSlotType = typeof(FieldManager).GetNestedType("MaidSlot", BindingFlags.NonPublic)!;
        object maidsDict = Activator.CreateInstance(typeof(ConcurrentDictionary<,>).MakeGenericType(typeof(long), maidSlotType))!;
        if (maidUid != 0) {
            var maid = new Maid {
                Uid = maidUid,
                OwnerId = home.AccountId,
                ItemId = 50800007,
                MaidId = MaidNpcId,
                CreationTime = 1_000_000,
                ExpiryTime = expiryTime,
            };
            object slot = Activator.CreateInstance(maidSlotType, maid)!;
            maidsDict.GetType().GetMethod("TryAdd")!.Invoke(maidsDict, [maidUid, slot]);
        }
        typeof(FieldManager).GetField("maids", Any)!.SetValue(field, maidsDict);

        var skillStorage = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(field, skillStorage);

        NpcMetadata baseNpc = AiStateTests.Npc(MaidNpcId);
        NpcMetadata maidNpcMeta = baseNpc with {
            AiPath = string.Empty,
            Basic = baseNpc.Basic with { Friendly = 2 },
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> {
                [BasicAttribute.Health] = 100,
                [BasicAttribute.MovementSpeed] = 100,
            }, [], [], [], []),
            Action = new NpcMetadataAction(540, 75, 180, actions ?? [new NpcAction("Walk_A", 10000)], 300, "Idle_A"),
        };
        string[] sequences = ["Idle_A", "Walk_A"];
        NpcMetadataStorage npcStorage = AiStateTests.NpcTable(sequences, maidNpcMeta);
        var animations = new LRUCache<string, AnimationMetadata>(10, 1);
        animations.AddReplace("test_model", new AnimationMetadata("test_model", sequences.Select((name, i) =>
            new AnimationSequenceMetadata(name, (short) (i + 1), 1f, [new AnimationKey("end", 1f)])).ToDictionary(s => s.Name)));
        typeof(NpcMetadataStorage).GetField("AniCache", Any)!.SetValue(npcStorage, animations);
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(field, npcStorage);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(field,
            AiStateTests.AiTable(new AiMetadata(string.Empty, [], [], [], [])));
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(field, 1_000_000L);

        var spawnPos = new Vector3(-1350f, -1050f, 150f);
        FieldNpc npc = field.SpawnNpc(maidNpcMeta, spawnPos, Vector3.Zero, disableAi: true, maidUid: maidUid)!;
        npc.Position = new Vector3(-1350f, -1050f, 149f);
        npc.Origin = npc.Position;
        npc.MovementState.Update(field.FieldTick); // end spawn state
        return (field, npc, home, plot);
    }

    private static void Tick(HomeFieldManager field, FieldNpc npc) {
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(field, field.FieldTick + TickMs);
        npc.Update(field.FieldTick);
    }

    // Lock-free cached snapshot: holding plot.EditLock on another thread must never block
    // TryGetWalkSpace, and repeated reads with unchanged cubes must return the exact same cached
    // dictionary reference with zero rebuilds.
    [Test]
    public void WalkSpaceSnapshot_NonBlockingWhileEditLockHeldAndReusesCachedReference() {
        long activeExpiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        (HomeFieldManager field, _, _, Plot plot) = CreateHomeWithMaid(area: 10, height: 4, expiryTime: activeExpiry, null, MaidCubeUid, (-8, -7, 1));

        using var lockHeld = new ManualResetEventSlim(false);
        using var releaseLock = new ManualResetEventSlim(false);
        var blocker = new Thread(() => {
            lock (plot.EditLock) {
                lockHeld.Set();
                releaseLock.Wait(TimeSpan.FromSeconds(5));
            }
        });
        blocker.Start();
        Assert.That(lockHeld.Wait(TimeSpan.FromSeconds(2)), Is.True);

        try {
            Assert.That(field.TryGetWalkSpace(out int area1, out int height1, out var cubes1), Is.True);
            Assert.That(field.TryGetWalkSpace(out int area2, out int height2, out var cubes2), Is.True);
            Assert.That((area1, height1), Is.EqualTo((10, 4)));
            Assert.That((area2, height2), Is.EqualTo((10, 4)));
            Assert.That(ReferenceEquals(cubes1, cubes2), Is.True, "unchanged plot must reuse the same cached snapshot reference");
            Assert.That(cubes1.ContainsKey((-8, -7, 1)), Is.True);
        } finally {
            releaseLock.Set();
            blocker.Join(TimeSpan.FromSeconds(2));
        }

        // Adding a cube and calling MarkCubesChanged publishes a new version and reference.
        int versionBefore = plot.CubeVersion;
        Assert.That(field.TryGetWalkSpace(out _, out _, out var before), Is.True);
        lock (plot.EditLock) {
            plot.Cubes[new Vector3B(-7, -7, 1)] = new PlotCube(TestGameSession.Metadata(50200299), MaidCubeUid + 99) {
                Position = new Vector3B(-7, -7, 1),
                Type = PlotCube.CubeType.Default,
            };
            plot.MarkCubesChanged();
        }
        Assert.That(plot.CubeVersion, Is.GreaterThan(versionBefore));
        Assert.That(field.TryGetWalkSpace(out _, out _, out var after), Is.True);
        Assert.That(ReferenceEquals(before, after), Is.False);
        Assert.That(after.ContainsKey((-7, -7, 1)), Is.True);
    }

    // Runtime test: fails on unfixed code where the static navmesh lets the edge-placed maid walk
    // past x = -1425 (off the 10x10 plot) and straight through adjacent beds.
    [Test]
    public void Runtime_ActiveMaidOnPlotEdge_WalksAndNeverLeavesHomePlot() {
        long activeExpiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        (HomeFieldManager field, FieldNpc maid, _, _) = CreateHomeWithMaid(
            area: 10, height: 4, expiryTime: activeExpiry, null, MaidCubeUid, (-8, -7, 1));

        float maxDist = 0f;
        Vector3 origin = maid.Origin;

        for (int step = 0; step < 1200; step++) {
            Tick(field, maid);

            Vector3 p = maid.Position;
            maxDist = Math.Max(maxDist, Vector3.Distance(p, origin));

            Assert.That(p.X, Is.InRange(-1425f, 75f), $"tick {step}: maid walked off plot X={p.X} (plot [-1425, 75])");
            Assert.That(p.Y, Is.InRange(-1425f, 75f), $"tick {step}: maid walked off plot Y={p.Y} (plot [-1425, 75])");
            Assert.That(HomePlotWalkRules.InPlot(p, 10), Is.True, $"tick {step}: maid {p} breached plot margin");
            (int cx, int cy, int cz) = HomePlotWalkRules.CellOf(p);
            Assert.That((cx, cy, cz), Is.Not.EqualTo((-8, -7, 1)), $"tick {step}: maid walked into occupied bed cell (-8,-7,1) at {p}");
        }

        Assert.That(maxDist, Is.GreaterThan(20f), "active maid should wander across open plot tiles");
    }

    // Runtime test: an expired maid stays idle on her cube and never walks (matching the original server).
    [Test]
    public void Runtime_ExpiredMaid_StandsIdleOnCube() {
        long expired = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600;
        (HomeFieldManager field, FieldNpc maid, _, _) = CreateHomeWithMaid(area: 10, height: 4, expiryTime: expired);

        Vector3 start = maid.Position;
        for (int step = 0; step < 400; step++) {
            Tick(field, maid);

            Assert.That(Vector3.Distance(maid.Position, start), Is.LessThan(0.01f),
                $"tick {step}: expired maid moved from {start} to {maid.Position}");
        }
    }

    // Runtime test: shrinking the home area mid-walk while the maid is walking on row -9 with a bed
    // at (-8,-7,1) immediately relocates her on the very next tick to a walkable cell inside 9x9
    // (never clamping her into the bed at (-8,-7,1)). Deterministically fails on unfixed code.
    [Test]
    public void Runtime_HomeShrinkMidWalk_RelocatesMaidOutOfVoidAndOccupiedCube() {
        long activeExpiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        (HomeFieldManager field, FieldNpc maid, Home home, _) = CreateHomeWithMaid(
            area: 10, height: 4, expiryTime: activeExpiry, null, MaidCubeUid, (-8, -7, 1));

        // Start a walk along row -9 so the maid is actively in ActorState.Walk outside 9x9 (x < -1245).
        maid.AiOff = true;
        maid.MovementState.TryMoveTo(new Vector3(-1350f, -900f, 149f), false, "Walk_A");
        Tick(field, maid);
        Assert.That(maid.MovementState.State, Is.EqualTo(ActorState.Walk));
        Assert.That(maid.Position.X, Is.LessThan(-1245f));

        // Shrink plot 10x10 -> 9x9 mid-walk (min X = -1245) while (-8,-7,1) is occupied by a bed.
        home.SetArea(9);
        Tick(field, maid);

        Assert.That(HomePlotWalkRules.InPlot(maid.Position, 9), Is.True,
            $"maid {maid.Position} stayed outside shrunk 9x9 plot after 1 tick");
        (int cx, int cy, int cz) = HomePlotWalkRules.CellOf(maid.Position);
        Assert.That((cx, cy, cz), Is.Not.EqualTo((-8, -7, 1)),
            $"maid {maid.Position} was clamped into occupied bed cell (-8,-7,1)");
    }

    // Runtime test: placing a cube onto the maid's path mid-walk stops her before entering that cell.
    [Test]
    public void Runtime_CubePlacedMidWalk_StopsMaidBeforeEnteringCube() {
        long activeExpiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        (HomeFieldManager field, FieldNpc maid, _, Plot plot) = CreateHomeWithMaid(
            area: 10, height: 4, expiryTime: activeExpiry, [new NpcAction("Idle_A", 10000)]);

        // Walk east from (-9,-7,1) = (-1350,-1050,149) through (-8,-7,1) to (-7,-7,1) = (-1050,-1050,149).
        maid.AiOff = true;
        maid.MovementState.TryMoveTo(new Vector3(-1050f, -1050f, 149f), false, "Walk_A");
        Tick(field, maid);
        Assert.That(maid.MovementState.State, Is.EqualTo(ActorState.Walk));

        // Player places a bed at (-8,-7,1) while the maid is still in (-9,-7,1).
        lock (plot.EditLock) {
            plot.Cubes[new Vector3B(-8, -7, 1)] = new PlotCube(TestGameSession.Metadata(50200299), MaidCubeUid + 77) {
                Position = new Vector3B(-8, -7, 1),
                Type = PlotCube.CubeType.Default,
            };
            plot.MarkCubesChanged();
        }

        for (int step = 0; step < 80; step++) {
            Tick(field, maid);
            (int cx, int cy, int cz) = HomePlotWalkRules.CellOf(maid.Position);
            Assert.That((cx, cy, cz), Is.Not.EqualTo((-8, -7, 1)),
                $"tick {step}: maid walked into newly placed bed cell (-8,-7,1) at {maid.Position}");
        }
    }

    // Runtime test: an idle maid (100% Idle_A) stranded on row -9 after shrinking 10x10 -> 9x9 is
    // immediately relocated inside 9x9 on the next tick and never placed inside an occupied bed.
    [Test]
    public void Runtime_IdleMaidStrandedByShrink_RelocatesOnNextTick() {
        long activeExpiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        (HomeFieldManager field, FieldNpc maid, Home home, _) = CreateHomeWithMaid(
            area: 10, height: 4, expiryTime: activeExpiry, [new NpcAction("Idle_A", 10000)], MaidCubeUid, (-8, -7, 1));

        Tick(field, maid);
        Assert.That(maid.MovementState.State, Is.Not.EqualTo(ActorState.Walk));
        Assert.That(maid.Position.X, Is.EqualTo(-1350f));

        home.SetArea(9);
        Tick(field, maid);

        Assert.That(HomePlotWalkRules.InPlot(maid.Position, 9), Is.True,
            $"idle maid {maid.Position} stayed off shrunk 9x9 plot");
        (int cx, int cy, int cz) = HomePlotWalkRules.CellOf(maid.Position);
        Assert.That((cx, cy, cz), Is.Not.EqualTo((-8, -7, 1)),
            $"idle maid {maid.Position} relocated into occupied bed cell (-8,-7,1)");
    }

    // Runtime test: GetRandomPatrolPoint for a placed maid on a HomeFieldManager never returns a point outside the plot.
    [Test]
    public void Runtime_GetRandomPatrolPoint_StaysInsideHomePlot() {
        long activeExpiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        (_, FieldNpc maid, _, _) = CreateHomeWithMaid(area: 10, height: 4, expiryTime: activeExpiry);

        for (int i = 0; i < 200; i++) {
            Vector3 pt = maid.Navigation!.GetRandomPatrolPoint();
            Assert.That(HomePlotWalkRules.InPlot(pt, 10), Is.True,
                $"sample {i}: GetRandomPatrolPoint returned {pt} outside 10x10 plot");
        }
    }

    // Scope test: a non-maid npc (MaidUid == 0, such as a summoned FieldPet following its owner
    // near the plot rim at x = -1410) keeps standard navmesh PathTo and walking without home-maid
    // cancellation or clamping.
    [Test]
    public void Runtime_NonMaidNpcNearHomeEdge_KeepsStandardNavigation() {
        long activeExpiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        (HomeFieldManager field, FieldNpc petLikeNpc, _, _) = CreateHomeWithMaid(
            area: 10, height: 4, expiryTime: activeExpiry, [new NpcAction("Idle_A", 10000)], maidUid: 0);

        var rimTarget = new Vector3(-1410f, -1050f, 149f);
        Assert.That(petLikeNpc.Navigation!.PathTo(rimTarget), Is.True,
            "non-maid npc / summoned pet must still path to owner standing within 30u of plot rim");

        petLikeNpc.AiOff = true;
        petLikeNpc.MovementState.TryMoveTo(rimTarget, false, "Walk_A");
        for (int step = 0; step < 30; step++) {
            Tick(field, petLikeNpc);
        }
        Assert.That(petLikeNpc.Position.X, Is.LessThan(-1395f),
            $"non-maid npc was clamped at {petLikeNpc.Position} instead of following to rim target {rimTarget}");
    }
}
