using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Io;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Tools.DotRecast;

namespace Maple2.Server.Tests.Game;

// The home reset on a real map's navmesh (02020068, a field the sweep of monster spawns found among the most cut up),
// with its step-jump links: a monster on a part no path joins to its spawn goes back to it, and one whose way home
// needs a 1-block step jump walks home with no reset. Reads the map's navmesh from MS2_NAVMESH_FOLDER (else the build
// output's Navmeshes); skipped without it.
public class NpcHomeResetDataTests : NpcCastFixture {
    private const string XBlock = "02020068_bf";
    private Navigation? navigation;

    protected override Navigation BuildNavigation() => navigation!;

    [SetUp]
    public void LoadMesh() {
        string? folder = Environment.GetEnvironmentVariable("MS2_NAVMESH_FOLDER");
        string file = Path.Combine(string.IsNullOrEmpty(folder) ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Navmeshes") : folder,
            XBlock + ".navmesh");
        if (!System.IO.File.Exists(file)) {
            Assert.Ignore($"no {XBlock}.navmesh (MS2_NAVMESH_FOLDER)");
        }
        DtNavMesh raw;
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read))
        using (var reader = new BinaryReader(stream)) {
            raw = new DtMeshSetReader().Read(reader, DotRecastHelper.VERTS_PER_POLY);
        }
        navigation = new Navigation(raw);
    }

    // The field disposes it too; disposing twice is harmless.
    [TearDown]
    public void DisposeMesh() => navigation?.Dispose();

    private record Poly(long Ref, RcVec3f Centre, int Walk, int Step);

    // The ground polys whose centre finds the poly itself as the nearest one, with their walk and step-jump parts.
    private List<Poly> Polys() {
        DtNavMesh mesh = navigation!.NavMesh!;
        var query = new DtNavMeshQuery(mesh);
        IDtQueryFilter walk = Navigation.WalkFilter();
        var polys = new List<Poly>();
        for (int t = 0; t < mesh.GetMaxTiles(); t++) {
            DtMeshTile tile = mesh.GetTile(t);
            if (tile?.data?.header == null) {
                continue;
            }
            long baseRef = mesh.GetPolyRefBase(tile);
            for (int p = 0; p < tile.data.header.polyCount; p++) {
                DtPoly poly = tile.data.polys[p];
                if (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND) {
                    continue;
                }
                float x = 0, y = 0, z = 0;
                for (int v = 0; v < poly.vertCount; v++) {
                    x += tile.data.verts[poly.verts[v] * 3];
                    y += tile.data.verts[poly.verts[v] * 3 + 1];
                    z += tile.data.verts[poly.verts[v] * 3 + 2];
                }
                var centre = new RcVec3f(x / poly.vertCount, y / poly.vertCount, z / poly.vertCount);
                long polyRef = baseRef | (long) p;
                if (query.FindNearestPoly(centre, AgentNavigation.NearestPolyExtents, walk, out long nearest, out _, out _).Failed() || nearest != polyRef) {
                    continue;
                }
                polys.Add(new Poly(polyRef, centre, navigation!.WayBackPart(polyRef, false), navigation!.WayBackPart(polyRef, true)));
            }
        }
        return polys;
    }

    private void StartAt(Poly home) {
        SpawnAt = navigation!.NpcPosition(home.Centre);
        NpcMetadata walker = AiStateTests.Npc(CasterId);
        CasterMetadata = walker with { Action = walker.Action with { WalkSpeed = 60, RunSpeed = 150 } };
        StartCaster(NpcHomeResetTests.Walker);
        test.Session.Player.Position = npc.Position;
        RunTo(Field.FieldTick + 500);
        Assert.That(npc.BattleState.InBattle, Is.True);
    }

    private void MoveAndEndBattle(Poly to) {
        Assert.That(npc.Navigation!.UpdatePosition(navigation!.NpcPosition(to.Centre)), Is.True);
        test.Session.Player.Position = new Vector3(0, 100000, 0);
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, null);
    }

    private void RunTo(long until) {
        for (long tick = Field.FieldTick + 100; tick <= until; tick += 100) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            npc.Update(tick);
        }
    }

    private static float Ground(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y));

    [Test]
    public void OnAPartWithNoWayHome_GoesBackToItsSpawn() {
        List<Poly> polys = Polys();
        int main = polys.GroupBy(poly => poly.Step).MaxBy(group => group.Count())!.Key;
        int other = polys.Where(poly => poly.Step != main).GroupBy(poly => poly.Step).MaxBy(group => group.Count())!.Key;
        Poly home = polys.First(poly => poly.Step == main);
        Poly far = polys.First(poly => poly.Step == other);

        StartAt(home);
        Vector3 spawn = npc.Origin;
        MoveAndEndBattle(far);
        Assert.That(npc.Navigation!.HomeCutOff(), Is.True, "no path home, step jumps or not");

        RunTo(Field.FieldTick + 30000);

        Assert.That(Ground(npc.Position, spawn), Is.LessThan(50), $"at its spawn, not stranded at {npc.Position}");
        Assert.That(test.Errors, Is.Empty);
    }

    // Two places of one step-jump part on different walk parts: a monster that takes step jumps has a way home.
    [Test]
    public void AWayHomeOverAStepJump_IsNoReset() {
        List<Poly> polys = Polys();
        IGrouping<int, Poly> part = polys.GroupBy(poly => poly.Step).Where(group => group.Select(poly => poly.Walk).Distinct().Count() > 1)
            .MaxBy(group => group.Count())!;
        int mainWalk = part.GroupBy(poly => poly.Walk).MaxBy(group => group.Count())!.Key;
        (Poly home, Poly far) = part.Where(poly => poly.Walk == mainWalk)
            .SelectMany(home => part.Where(poly => poly.Walk != mainWalk).Select(far => (home, far)))
            .First(pair => Ground(navigation!.NpcPosition(pair.home.Centre), navigation!.NpcPosition(pair.far.Centre)) > 600);

        StartAt(home);
        Vector3 spawn = npc.Origin;
        MoveAndEndBattle(far);
        Assert.That(npc.Navigation!.CanStepJump, Is.True);
        Assert.That(npc.Navigation.HomeCutOff(), Is.False, "the way home takes a step jump");

        float largestStep = 0;
        Vector3 last = npc.Position;
        for (int i = 0; i < 300; i++) {
            RunTo(Field.FieldTick + 100);
            largestStep = MathF.Max(largestStep, Ground(npc.Position, last));
            last = npc.Position;
        }

        Assert.Multiple(() => {
            Assert.That(largestStep, Is.LessThan(300), $"no reset (spawn {spawn}, now {npc.Position})");
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // The reach checks take the npc's own filter: a goal whose way takes a 1-block step jump is neither cut off nor out of
    // reach for a monster that takes step jumps (outside a patrol: a patrolling monster takes none, CanStepJump, and
    // GoalCutOff's only caller is a patrol leg, so its answers in play read the walk parts as before).
    [Test]
    public void GoalAcrossAStepJump_StepJumperOutsideAPatrol_IsNeitherCutOffNorOutOfReach() {
        List<Poly> polys = Polys();
        IGrouping<int, Poly> part = polys.GroupBy(poly => poly.Step).Where(group => group.Select(poly => poly.Walk).Distinct().Count() > 1)
            .MaxBy(group => group.Count())!;
        int mainWalk = part.GroupBy(poly => poly.Walk).MaxBy(group => group.Count())!.Key;
        (Poly home, Poly far) = part.Where(poly => poly.Walk == mainWalk)
            .SelectMany(home => part.Where(poly => poly.Walk != mainWalk).Select(far => (home, far)))
            .First(pair => Ground(navigation!.NpcPosition(pair.home.Centre), navigation!.NpcPosition(pair.far.Centre)) > 600);

        StartAt(home);
        Assert.That(npc.Navigation!.CanStepJump, Is.True);
        Vector3 goal = navigation!.NpcPosition(far.Centre);
        Assert.Multiple(() => {
            Assert.That(npc.Navigation.GoalCutOff(goal), Is.False, "a step jump joins them");
            Assert.That(npc.Navigation.OutOfWalkReach(goal), Is.False, "a step jump joins them");
        });
    }
}
