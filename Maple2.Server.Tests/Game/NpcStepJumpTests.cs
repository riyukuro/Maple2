using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Recast.Toolset.Builder;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Packets;
using Maple2.Tools.DotRecast;
using static Maple2.Model.Metadata.AiMetadata;

namespace Maple2.Server.Tests.Game;

[NonParallelizable]
public class NpcStepJumpTests : NpcCastFixture {
    private const int Step = 15;
    private static readonly string[] Walker = ["Idle_A", "Attack_Idle_A", "Walk_A", "Run_A", "Jump_A"];
    private static readonly Dictionary<string, (string Name, float Time)[]> EndKeys =
        Walker.ToDictionary(name => name, _ => new[] { ("end", 1f) });

    private DtNavMesh? customMesh;
    private FieldCollision? customCollision;

    [SetUp]
    public void ResetMesh() {
        customMesh = null;
        customCollision = null;
    }

    protected override Navigation BuildNavigation() =>
        new(customMesh ?? SteppedTerraces(), customCollision);

    // Builds a single-tile navmesh from rectangular horizontal platforms in game coordinates (x0..x1, y0..y1, z).
    // Note: MapRotation maps game (x, y, z) -> navmesh (x/100, z/100, -y/100).
    private static DtNavMesh BuildPlatforms(params (float X0, float X1, float Y0, float Y1, float Z)[] platforms) {
        var worldVerts = new List<RcVec3f>();
        foreach (var (x0, x1, y0, y1, z) in platforms) {
            worldVerts.Add(DotRecastHelper.ToNavMeshSpace(new Vector3(x0, y0, z)));
            worldVerts.Add(DotRecastHelper.ToNavMeshSpace(new Vector3(x0, y1, z)));
            worldVerts.Add(DotRecastHelper.ToNavMeshSpace(new Vector3(x1, y1, z)));
            worldVerts.Add(DotRecastHelper.ToNavMeshSpace(new Vector3(x1, y0, z)));
        }
        return BuildFromQuads(worldVerts);
    }

    private static DtNavMesh BuildFromQuads(List<RcVec3f> quadVerts) {
        const float cs = 0.05f;
        const float ch = 0.05f;
        RcVec3f bmin = new(float.MaxValue, float.MaxValue, float.MaxValue);
        RcVec3f bmax = new(float.MinValue, float.MinValue, float.MinValue);
        foreach (RcVec3f v in quadVerts) {
            bmin = new RcVec3f(MathF.Min(bmin.X, v.X), MathF.Min(bmin.Y, v.Y), MathF.Min(bmin.Z, v.Z));
            bmax = new RcVec3f(MathF.Max(bmax.X, v.X), MathF.Max(bmax.Y, v.Y), MathF.Max(bmax.Z, v.Z));
        }
        bmin = new RcVec3f(bmin.X - 0.5f, bmin.Y - 0.5f, bmin.Z - 0.5f);
        bmax = new RcVec3f(bmax.X + 0.5f, bmax.Y + 1.0f, bmax.Z + 0.5f);

        int nverts = quadVerts.Count;
        int npolys = nverts / 4;
        var verts = new int[nverts * 3];
        for (int i = 0; i < nverts; i++) {
            verts[i * 3] = (int) MathF.Round((quadVerts[i].X - bmin.X) / cs);
            verts[i * 3 + 1] = (int) MathF.Round((quadVerts[i].Y - bmin.Y) / ch);
            verts[i * 3 + 2] = (int) MathF.Round((quadVerts[i].Z - bmin.Z) / cs);
        }

        const int nvp = 6;
        var polys = new int[npolys * nvp * 2];
        Array.Fill(polys, 0xffff);
        for (int p = 0; p < npolys; p++) {
            int o = p * nvp * 2;
            polys[o] = p * 4;
            polys[o + 1] = p * 4 + 1;
            polys[o + 2] = p * 4 + 2;
            polys[o + 3] = p * 4 + 3;
        }

        var option = new DtNavMeshCreateParams {
            verts = verts,
            vertCount = nverts,
            polys = polys,
            polyAreas = new int[npolys],
            polyFlags = Enumerable.Repeat(1, npolys).ToArray(),
            polyCount = npolys,
            nvp = nvp,
            walkableHeight = 1.4f,
            walkableRadius = 0.3f,
            walkableClimb = 0.7f,
            bmin = bmin,
            bmax = bmax,
            cs = cs,
            ch = ch,
            buildBvTree = true,
            offMeshConVerts = [],
            offMeshConRad = [],
            offMeshConDir = [],
            offMeshConAreas = [],
            offMeshConFlags = [],
            offMeshConUserID = [],
        };
        DtMeshData? data = DtNavMeshBuilder.CreateNavMeshData(option);
        Assert.That(data, Is.Not.Null);
        var mesh = new DtNavMesh();
        Assert.That(mesh.Init(data!, nvp, 0).Succeeded(), Is.True);
        return mesh;
    }

    // Three stepped 1-block terraces along +X:
    //   A: x=-75..375 (cells 0..2), y=-75..75, z=0
    //   B: x=375..825 (cells 3..5), y=-75..75, z=150
    //   C: x=825..1275 (cells 6..8), y=-75..75, z=300
    // Plus a 2-block cliff D beside A:
    //   D: x=-75..375 (cells 0..2), y=75..375 (cells 1..2), z=300 (adjacent to A at z=0, dz=300)
    private static DtNavMesh SteppedTerraces() => BuildPlatforms(
        (-75f, 375f, -75f, 75f, 0f),
        (375f, 825f, -75f, 75f, 150f),
        (825f, 1275f, -75f, 75f, 300f),
        (-75f, 375f, 75f, 375f, 300f)
    );

    private static (bool Reached, int Jumps) QueryPath(DtNavMesh mesh, IDtQueryFilter filter, Vector3 from, Vector3 to) {
        var query = new DtNavMeshQuery(mesh);
        IDtQueryFilter walk = Navigation.WalkFilter();
        query.FindNearestPoly(DotRecastHelper.ToNavMeshSpace(from), AgentNavigation.NearestPolyExtents, walk, out long startRef, out RcVec3f startPos, out _);
        query.FindNearestPoly(DotRecastHelper.ToNavMeshSpace(to), AgentNavigation.NearestPolyExtents, walk, out long endRef, out RcVec3f endPos, out _);
        if (startRef == 0 || endRef == 0) {
            return (false, 0);
        }
        List<long> polys = [];
        query.FindPath(startRef, endRef, startPos, endPos, filter, ref polys, new DtFindPathOption(0, float.MaxValue));
        bool reached = polys.Count > 0 && polys[^1] == endRef;
        var jumpIdx = new HashSet<int>();
        AgentNavigation.SmoothPath(mesh, query, filter, startRef, endRef, startPos, endPos, jumpIdx);
        return (reached, jumpIdx.Count);
    }

    internal readonly record struct ParsedControl(int ObjectId, byte Flags, Vector3 Pos, Vector3 Vel, ActorState State, short Seq, short Serial, bool JumpAbs, Vector3 JumpTo);

    internal static List<ParsedControl> ParseNpcControls(List<byte[]> packets) {
        var result = new List<ParsedControl>();
        foreach (byte[] packet in packets) {
            var r = new ByteReader(packet, 0);
            if (r.Read<SendOp>() != SendOp.NpcControl) {
                continue;
            }
            short count = r.ReadShort();
            for (int i = 0; i < count; i++) {
                short len = r.ReadShort();
                byte[] block = r.ReadBytes(len);
                var b = new ByteReader(block, 0);
                int objId = b.ReadInt();
                byte flags = b.ReadByte();
                Vector3 pos = b.Read<Vector3S>();
                b.ReadShort(); // rot
                Vector3 vel = b.Read<Vector3S>();
                b.ReadShort(); // animSpeed
                ActorState state = b.Read<ActorState>();
                short seq = b.ReadShort();
                short serial = b.ReadShort();
                bool jumpAbs = false;
                Vector3 jumpTo = default;
                if (seq is NpcControlPacket.ANI_JUMP_A or NpcControlPacket.ANI_JUMP_B) {
                    jumpAbs = b.ReadBool();
                    if (jumpAbs) {
                        b.Read<Vector3>();
                        jumpTo = b.Read<Vector3>();
                        b.ReadFloat();
                        b.ReadFloat();
                    } else {
                        jumpTo = b.Read<Vector3>();
                    }
                }
                result.Add(new ParsedControl(objId, flags, pos, vel, state, seq, serial, jumpAbs, jumpTo));
            }
        }
        return result;
    }

    private List<ParsedControl> RunTicks(long ms) {
        var all = new List<ParsedControl>();
        for (long t = 0; t < ms; t += Step) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Field.FieldTick + Step);
            npc.Update(Field.FieldTick);
            if (Sent(SendOp.NpcControl, out List<byte[]> pkts) > 0) {
                all.AddRange(ParseNpcControls(pkts));
            }
        }
        return all;
    }

    [Test]
    public void StepLinks_ConnectOneBlockStepsUpAndDown_NotTwoBlockCliffs() {
        DtNavMesh raw = SteppedTerraces();
        DtNavMesh augmented = NavMeshStepLinks.Build(raw, null, 0f);
        IDtQueryFilter jump = Navigation.JumpFilter();
        IDtQueryFilter walk = Navigation.WalkFilter();

        // 1-block up, 1-block down, and 2 stacked 1-block steps up/down all connect via JumpFilter.
        Assert.That(QueryPath(augmented, jump, new(150, 0, 0), new(600, 0, 150)), Is.EqualTo((true, 1)));
        Assert.That(QueryPath(augmented, jump, new(600, 0, 150), new(150, 0, 0)), Is.EqualTo((true, 1)));
        Assert.That(QueryPath(augmented, jump, new(150, 0, 0), new(1050, 0, 300)), Is.EqualTo((true, 2)));
        Assert.That(QueryPath(augmented, jump, new(1050, 0, 300), new(150, 0, 0)), Is.EqualTo((true, 2)));

        // 2-block cliff (z=0 directly beside z=300) is NOT linked.
        Assert.That(QueryPath(augmented, jump, new(150, 0, 0), new(150, 150, 300)).Reached, Is.False);

        // WalkFilter and LinkedPolys ignore off-mesh jump links (friendly npcs, breakables, patrols unchanged).
        Assert.That(QueryPath(augmented, walk, new(150, 0, 0), new(600, 0, 150)).Reached, Is.False);
        var query = new DtNavMeshQuery(augmented);
        query.FindNearestPoly(DotRecastHelper.ToNavMeshSpace(new Vector3(150, 0, 0)), AgentNavigation.NearestPolyExtents, walk, out long refA, out _, out _);
        query.FindNearestPoly(DotRecastHelper.ToNavMeshSpace(new Vector3(600, 0, 150)), AgentNavigation.NearestPolyExtents, walk, out long refB, out _, out _);
        Assert.That(AgentNavigation.LinkedPolys(augmented, refA), Does.Not.Contain(refB));
    }

    [Test]
    public void StepLinks_DoesNotMutateSourcePolys_AndCachesSharedMeshConcurrently() {
        DtNavMesh source = SteppedTerraces();
        DtMeshData srcData = source.GetTile(0).data;
        int[] beforeFirstLinks = srcData.polys.Select(p => p.firstLink).ToArray();

        DtNavMesh augmented = NavMeshStepLinks.Build(source, null, 0f);
        Assert.That(augmented, Is.Not.SameAs(source));
        Assert.That(srcData.polys.Select(p => p.firstLink).ToArray(), Is.EqualTo(beforeFirstLinks),
            "NavMeshStepLinks.Build must not mutate source DtPoly.firstLink in place");
        Assert.That(ReferenceEquals(srcData.polys[0], augmented.GetTile(0).data.polys[0]), Is.False,
            "augmented mesh must clone DtPoly instances");

        // Concurrent cache builds for the same map key share one build and one immutable DtNavMesh instance.
        string key = $"test_step_cache_{Guid.NewGuid():N}";
        int loadCount = 0;
        Task<DtNavMesh>[] tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            Navigation.GetOrBuildCached(key, null, () => {
                Interlocked.Increment(ref loadCount);
                Thread.Sleep(15);
                return SteppedTerraces();
            })
        )).ToArray();
        DtNavMesh[] results = Task.WhenAll(tasks).GetAwaiter().GetResult();
        Assert.That(loadCount, Is.EqualTo(1));
        DtNavMesh shared = results[0];
        foreach (DtNavMesh mesh in results) {
            Assert.That(mesh, Is.SameAs(shared));
        }

        // Concurrent DtNavMeshQuery calls on the shared cached mesh all succeed without race errors.
        Task<(bool Reached, int Jumps)>[] queries = Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
            QueryPath(shared, Navigation.JumpFilter(), new(150, 0, 0), new(1050, 0, 300))
        )).ToArray();
        foreach (var result in Task.WhenAll(queries).GetAwaiter().GetResult()) {
            Assert.That(result, Is.EqualTo((true, 2)));
        }
    }

    [Test]
    public void StepLinks_BlockedByWallRailingOrCeiling() {
        DtNavMesh raw = BuildPlatforms(
            (-75f, 375f, -75f, 75f, 0f),
            (375f, 825f, -75f, 75f, 150f)
        );

        // Baseline: without obstacles the two terraces connect via 1 jump link (non-vacuous check).
        DtNavMesh unobstructed = NavMeshStepLinks.Build(raw, null, 0f);
        Assert.That(QueryPath(unobstructed, Navigation.JumpFilter(), new(150, 0, 0), new(600, 0, 150)), Is.EqualTo((true, 1)));

        // A thin wall/railing sitting on the upper edge (x=375, z=150..250) blocks jumping across the 1-block step.
        var railing = new FieldCollision.Box(
            Center: new Vector3(375f, 0f, 200f),
            AxisX: Vector3.UnitX, AxisY: Vector3.UnitY, AxisZ: Vector3.UnitZ,
            Half: new Vector3(10f, 100f, 50f));
        var wallCollision = new FieldCollision([(2, 0, -1), (3, 0, 0)], [railing], []);
        DtNavMesh withWall = NavMeshStepLinks.Build(raw, wallCollision, 0f);
        Assert.That(QueryPath(withWall, Navigation.JumpFilter(), new(150, 0, 0), new(600, 0, 150)).Reached, Is.False);

        // A ceiling/overhang directly over the lower cell (2, 0, z=150..300) blocks jumping up.
        var ceilingCollision = new FieldCollision([(2, 0, -1), (2, 0, 1), (3, 0, 0)], [], []);
        DtNavMesh withCeiling = NavMeshStepLinks.Build(raw, ceilingCollision, 0f);
        Assert.That(QueryPath(withCeiling, Navigation.JumpFilter(), new(150, 0, 0), new(600, 0, 150)).Reached, Is.False);

        // A low bridge/overhang slab box at z=120..150 directly over lower cell (2, 0) blocks jumping up.
        var lowSlab = new FieldCollision.Box(
            Center: new Vector3(300f, 0f, 135f),
            AxisX: Vector3.UnitX, AxisY: Vector3.UnitY, AxisZ: Vector3.UnitZ,
            Half: new Vector3(75f, 75f, 15f));
        var lowSlabCollision = new FieldCollision([(2, 0, -1), (3, 0, 0)], [lowSlab], []);
        DtNavMesh withLowSlab = NavMeshStepLinks.Build(raw, lowSlabCollision, 0f);
        Assert.That(QueryPath(withLowSlab, Navigation.JumpFilter(), new(150, 0, 0), new(600, 0, 150)).Reached, Is.False);

        // A horizontal mesh ceiling triangle at z=180 directly over lower cell (2, 0) blocks jumping up.
        var meshRoof = new FieldCollision.Triangle(
            new Vector3(200f, -100f, 180f),
            new Vector3(400f, -100f, 180f),
            new Vector3(300f, 150f, 180f));
        var meshCeilingCollision = new FieldCollision([(2, 0, -1), (3, 0, 0)], [], [meshRoof]);
        DtNavMesh withMeshCeiling = NavMeshStepLinks.Build(raw, meshCeilingCollision, 0f);
        Assert.That(QueryPath(withMeshCeiling, Navigation.JumpFilter(), new(150, 0, 0), new(600, 0, 150)).Reached, Is.False);

        // A disabled polygon flag is skipped by FindLinks via walkFilter.PassFilter.
        DtNavMesh disabledMesh = BuildPlatforms(
            (-75f, 375f, -75f, 75f, 0f),
            (375f, 825f, -75f, 75f, 150f)
        );
        disabledMesh.GetTile(0).data.polys[1].flags = SampleAreaModifications.SAMPLE_POLYFLAGS_DISABLED;
        DtNavMesh afterDisabled = NavMeshStepLinks.Build(disabledMesh, null, 0f);
        Assert.That(afterDisabled.GetTile(0).data.header.offMeshConCount, Is.Zero);
    }

    [Test]
    public void StepLinks_SkipsAlreadyWalkableRamp() {
        // Two connected polys forming a walkable ramp between cell (0,0,z=0) and cell (2,0,z=150):
        // flat lower (-75..75, z=0), sloped ramp (75..225, z=0..150), flat upper (225..375, z=150).
        // Adjacent cells (0,0,z=0) and (1,0,z=75) differ by 75 (< MinStepHeight), and a continuous 1-cell ramp
        // from (0,0,z=0) to (1,0,z=150) has direct line-of-sight on the walk mesh so Raycast skips it.
        var quadVerts = new List<RcVec3f> {
            DotRecastHelper.ToNavMeshSpace(new Vector3(-75f, -75f, 0f)),
            DotRecastHelper.ToNavMeshSpace(new Vector3(-75f, 75f, 0f)),
            DotRecastHelper.ToNavMeshSpace(new Vector3(75f, 75f, 0f)),
            DotRecastHelper.ToNavMeshSpace(new Vector3(75f, -75f, 0f)),

            DotRecastHelper.ToNavMeshSpace(new Vector3(75f, -75f, 0f)),
            DotRecastHelper.ToNavMeshSpace(new Vector3(75f, 75f, 0f)),
            DotRecastHelper.ToNavMeshSpace(new Vector3(225f, 75f, 150f)),
            DotRecastHelper.ToNavMeshSpace(new Vector3(225f, -75f, 150f)),
        };
        DtNavMesh ramp = BuildFromQuads(quadVerts);
        DtNavMesh augmented = NavMeshStepLinks.Build(ramp, null, 0f);
        Assert.That(augmented.GetTile(0).data.header.offMeshConCount, Is.Zero);
    }

    [Test]
    public void StepJumpPacket_MatchesClientRelativeJumpLayout() {
        StartCaster(Walker, EndKeys);
        var from = new Vector3(300, 0, -1);
        var to = new Vector3(450, 0, 149);
        ByteWriter writer = NpcControlPacket.StepJump(npc, from, to);

        var r = new ByteReader(writer.ToArray(), 0);
        Assert.That(r.Read<SendOp>(), Is.EqualTo(SendOp.NpcControl));
        Assert.That(r.ReadShort(), Is.EqualTo(1));
        short blockLen = r.ReadShort();
        byte[] block = r.ReadBytes(blockLen);
        Assert.That(r.Available, Is.Zero);

        var b = new ByteReader(block, 0);
        Assert.That(b.ReadInt(), Is.EqualTo(npc.ObjectId));
        Assert.That(b.ReadByte(), Is.EqualTo(npc.ControlFlags));
        Vector3 wirePos = b.Read<Vector3S>();
        Assert.That(Vector3.Distance(wirePos, from), Is.LessThan(0.01f));
        b.ReadShort(); // rot
        Vector3 wireVel = b.Read<Vector3S>();
        Assert.That(wireVel.Length(), Is.LessThan(0.01f));
        Assert.That(b.ReadShort(), Is.EqualTo(100));
        Assert.That(b.Read<ActorState>(), Is.EqualTo(ActorState.None));
        Assert.That(b.ReadShort(), Is.EqualTo(NpcControlPacket.ANI_JUMP_A));
        Assert.That(b.ReadShort(), Is.EqualTo(npc.SequenceCounter));
        Assert.That(b.ReadBool(), Is.False); // relative jump form
        Assert.That(b.Read<Vector3>(), Is.EqualTo(to));
        Assert.That(b.Available, Is.Zero);
    }

    [Test]
    public void Chase_FollowsPlayerUpAndDownOneBlockSteps() {
        NpcMetadata baseMeta = AiStateTests.Npc(CasterId);
        CasterMetadata = baseMeta with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 150, 300, [new NpcAction("Walk_A", 10000)], 600, ""),
            Distance = baseMeta.Distance with { Sight = 2000, SightHeightUp = 600, SightHeightDown = 600, LastSightRadius = 2000, LastSightHeightUp = 600, LastSightHeightDown = 600 },
        };
        StartCaster(Walker, EndKeys);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.AiTable(
            new AiMetadata("AI_StateTest.xml", [], [new TraceNode("trace", [], 4000, 0, "", 0, 80, 0, 0, false)], [], [])));
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.AiState))!.SetValue(npc, new AiState(npc, "AI_StateTest.xml"));

        // Place mob on lower terrace A (z=-1) and player 1 block up on terrace B (z=150).
        Assert.That(npc.Navigation!.UpdatePosition(new Vector3(150, 0, -1)), Is.True);
        test.Session.Player.Position = new Vector3(600, 0, 150);
        test.TakeSent();

        List<ParsedControl> up1 = RunTicks(4000);
        Assert.That(npc.Position.Z, Is.EqualTo(149f).Within(2f), "mob should climb 1 block up onto terrace B");
        Assert.That(Vector3.Distance(npc.Position, test.Session.Player.Position), Is.LessThan(120f));
        List<ParsedControl> jumpsUp1 = up1.Where(c => c.Seq == NpcControlPacket.ANI_JUMP_A).ToList();
        Assert.That(jumpsUp1, Has.Count.EqualTo(1));
        Assert.That(jumpsUp1[0].JumpAbs, Is.False);
        Assert.That(jumpsUp1[0].State, Is.EqualTo(ActorState.None));
        Assert.That(jumpsUp1[0].JumpTo.Z - jumpsUp1[0].Pos.Z, Is.EqualTo(150f).Within(2f));

        // Player steps up another 1 block to terrace C (z=300).
        test.Session.Player.Position = new Vector3(1050, 0, 300);
        List<ParsedControl> up2 = RunTicks(4000);
        Assert.That(npc.Position.Z, Is.EqualTo(299f).Within(2f), "mob should climb 2nd 1-block step onto terrace C");
        Assert.That(up2.Any(c => c.Seq == NpcControlPacket.ANI_JUMP_A && c.JumpTo.Z > c.Pos.Z + 140f), Is.True);

        // Player steps back down 2 stacked 1-block steps to terrace A (z=0).
        test.Session.Player.Position = new Vector3(150, 0, 0);
        List<ParsedControl> down = RunTicks(6000);
        Assert.That(npc.Position.Z, Is.EqualTo(-1f).Within(2f), "mob should follow player back down both 1-block steps");
        Assert.That(Vector3.Distance(npc.Position, test.Session.Player.Position), Is.LessThan(120f));
        Assert.That(down.Count(c => c.Seq == NpcControlPacket.ANI_JUMP_A && c.JumpTo.Z < c.Pos.Z - 140f), Is.EqualTo(2));
    }

    [Test]
    public void Chase_DoesNotJumpTwoBlockCliff() {
        NpcMetadata baseMeta = AiStateTests.Npc(CasterId);
        CasterMetadata = baseMeta with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 150, 300, [new NpcAction("Walk_A", 10000)], 600, ""),
            Distance = baseMeta.Distance with { Sight = 2000, SightHeightUp = 600, SightHeightDown = 600, LastSightRadius = 2000, LastSightHeightUp = 600, LastSightHeightDown = 600 },
        };
        StartCaster(Walker, EndKeys);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.AiTable(
            new AiMetadata("AI_StateTest.xml", [], [new TraceNode("trace", [], 4000, 0, "", 0, 80, 0, 0, false)], [], [])));
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.AiState))!.SetValue(npc, new AiState(npc, "AI_StateTest.xml"));

        Assert.That(npc.Navigation!.UpdatePosition(new Vector3(150, 0, -1)), Is.True);
        // Terrace D is 2 blocks up (z=300) right beside terrace A (z=0) with no 1-block step.
        test.Session.Player.Position = new Vector3(150, 225, 300);
        test.TakeSent();

        List<ParsedControl> controls = RunTicks(3000);
        Assert.That(npc.Position.Z, Is.EqualTo(-1f).Within(2f), "mob must not climb a 2-block cliff");
        Assert.That(controls.Any(c => c.Seq == NpcControlPacket.ANI_JUMP_A), Is.False);
    }

    // A target one step up is in reach for a mob that takes step jumps: the out-of-reach drop (6 s) does not fire for it,
    // while a target on the 2-block cliff beside it is dropped as out of reach.
    [TestCase(false)]
    [TestCase(true)]
    public void OutOfReach_StepJumpLinksCountAsReach(bool cliff) {
        NpcMetadata baseMeta = AiStateTests.Npc(CasterId);
        CasterMetadata = baseMeta with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 150, 300, [new NpcAction("Walk_A", 10000)], 600, ""),
            Distance = baseMeta.Distance with { Sight = 2000, SightHeightUp = 600, SightHeightDown = 600, LastSightRadius = 2000, LastSightHeightUp = 600, LastSightHeightDown = 600 },
        };
        StartCaster(Walker, EndKeys);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.AiTable(
            new AiMetadata("AI_StateTest.xml", [], [new StandbyNode("standby", [], 1200, 0, "", Vector3.Zero, 1, 0, 0, false)], [], [])));
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.AiState))!.SetValue(npc, new AiState(npc, "AI_StateTest.xml"));
        typeof(FieldNpc).GetField("<Owner>k__BackingField", Any)!.SetValue(npc, RuntimeHelpers.GetUninitializedObject(typeof(FieldMobSpawn)));

        // The mob stands on terrace A; the player is on terrace B (one step up) or on cliff D (two blocks up).
        Assert.That(npc.Navigation!.UpdatePosition(new Vector3(150, 0, -1)), Is.True);
        Assert.That(npc.Navigation.CanStepJump, Is.True);
        test.Session.Player.Position = cliff ? new Vector3(150, 225, 300) : new Vector3(600, 0, 150);
        test.TakeSent();

        RunTicks(500);
        Assert.That(npc.BattleState.TargetId, Is.Not.Zero);
        Assert.That(npc.Navigation.OutOfWalkReach(test.Session.Player.Position), Is.EqualTo(cliff));
        RunTicks(6600);
        if (cliff) {
            Assert.That(npc.BattleState.TargetId, Is.Zero);
            Assert.That(npc.BattleState.LostReason, Is.EqualTo("target out of reach"));
        } else {
            Assert.That(npc.BattleState.TargetId, Is.Not.Zero, "a target one step up is kept past the 6 s out-of-reach drop");
        }
    }

    [Test]
    public void FriendlyTownNpc_DoesNotUseStepJumpLinks() {
        NpcMetadata baseMeta = AiStateTests.Npc(CasterId);
        CasterMetadata = baseMeta with {
            Basic = baseMeta.Basic with { Friendly = 2 },
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 150, 300, [new NpcAction("Walk_A", 10000)], 600, ""),
        };
        StartCaster(Walker, EndKeys);
        npc.BattleState.CanBattle = false;
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, null);

        Assert.That(npc.Navigation!.CanStepJump, Is.False);
        Assert.That(npc.Navigation.UpdatePosition(new Vector3(150, 0, -1)), Is.True);
        npc.MovementState.TryMoveTo(new Vector3(600, 0, 150), false, "Walk_A", 1);
        test.TakeSent();

        List<ParsedControl> controls = RunTicks(3000);
        Assert.That(npc.Position.Z, Is.EqualTo(-1f).Within(2f), "friendly town npcs (Friendly == 2) must not jump blocks");
        Assert.That(controls.Any(c => c.Seq == NpcControlPacket.ANI_JUMP_A), Is.False);
    }

    [Test]
    public void CombatAllyFriendlyOne_FollowsUpOneBlockStep() {
        NpcMetadata baseMeta = AiStateTests.Npc(CasterId);
        CasterMetadata = baseMeta with {
            Basic = baseMeta.Basic with { Friendly = 1 },
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 150, 300, [new NpcAction("Walk_A", 10000)], 600, ""),
            Distance = baseMeta.Distance with { Sight = 2000, SightHeightUp = 600, SightHeightDown = 600, LastSightRadius = 2000, LastSightHeightUp = 600, LastSightHeightDown = 600 },
        };
        StartCaster(Walker, EndKeys);
        Assert.That(npc.Navigation!.CanStepJump, Is.True);
        Assert.That(npc.Navigation.UpdatePosition(new Vector3(150, 0, -1)), Is.True);
        npc.MovementState.TryMoveTo(new Vector3(600, 0, 150), false, "Run_A", 1);
        test.TakeSent();

        List<ParsedControl> controls = RunTicks(4000);
        Assert.That(npc.Position.Z, Is.EqualTo(149f).Within(2f), "Friendly == 1 combat ally should cross 1-block step");
        Assert.That(controls.Count(c => c.Seq == NpcControlPacket.ANI_JUMP_A && !c.JumpAbs), Is.EqualTo(1));
    }

    [Test]
    public void MapPatrolMob_DoesNotUseStepJumpLinks_UnlessInBattle() {
        NpcMetadata baseMeta = AiStateTests.Npc(CasterId);
        CasterMetadata = baseMeta with {
            Basic = baseMeta.Basic with { Friendly = 0, Class = 1 },
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 150, 300, [new NpcAction("Walk_A", 10000)], 600, ""),
        };
        StartCaster(Walker, EndKeys);
        // Assign a map patrol (scriptPatrol == false) with Patrol != null.
        var patrol = new MS2PatrolData("patrol-test", "PatrolTest", false, 150, true, [
            new MS2WayPoint("w0", true, new Vector3(150, 0, 0), Vector3.Zero, "Walk_A", "", 0, false),
            new MS2WayPoint("w1", true, new Vector3(600, 0, 150), Vector3.Zero, "Walk_A", "", 0, false),
        ]);
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.Patrol))!.SetValue(npc, patrol);
        npc.BattleState.CanBattle = false;
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, null);
        Assert.That(npc.OnScriptPath, Is.False);
        Assert.That(npc.BattleState.InBattle, Is.False);
        Assert.That(npc.Navigation!.CanStepJump, Is.False, "map patrol mob out of battle must not take step jump shortcuts");

        Assert.That(npc.Navigation.UpdatePosition(new Vector3(150, 0, -1)), Is.True);
        typeof(FieldNpc).GetField("idleTask", Any)!.SetValue(npc, npc.MovementState.TryMoveTo(new Vector3(600, 0, 150), false, "Walk_A", 1));
        test.TakeSent();
        List<ParsedControl> controls = RunTicks(2500);
        Assert.That(npc.Position.Z, Is.EqualTo(-1f).Within(2f));
        Assert.That(controls.Any(c => c.Seq == NpcControlPacket.ANI_JUMP_A), Is.False);

        // Once the patrolling mob enters battle, it can take step jump links to chase.
        npc.BattleState.CanBattle = true;
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, test.Session.Player);
        Assert.That(npc.BattleState.InBattle, Is.True);
        Assert.That(npc.Navigation.CanStepJump, Is.True);
    }

    // A friendly npc a trigger's MoveNpc walks along a path goes over the blocks by their jump links, out of battle too.
    // GMS2 retail, Root of Darkness (52000076): Lennon (21900093, friendly 1) on the script's path 2002_AB comes down
    // the block route with relative jumps (seq -2) at (2700,150,6899), (2550,150,6749) and (2550,0,6599). Before, the
    // patrol shut the jump links off and the leg flew a straight line through the blocks.
    [Test]
    public void ScriptPathAlly_FollowsUpOneBlockStep() {
        NpcMetadata baseMeta = AiStateTests.Npc(CasterId);
        CasterMetadata = baseMeta with {
            Basic = baseMeta.Basic with { Friendly = 1 },
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 150, 300, [new NpcAction("Walk_A", 10000)], 600, ""),
        };
        StartCaster(Walker, EndKeys);
        npc.BattleState.CanBattle = false;
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, null);
        Assert.That(npc.Navigation!.UpdatePosition(new Vector3(150, 0, -1)), Is.True);
        npc.SetPatrolData(new MS2PatrolData("patrol-test", "PatrolTest", false, 150, false, [
            new MS2WayPoint("w0", true, new Vector3(600, 0, 150), Vector3.Zero, "Run_A", "", 0, false),
        ]), byScript: true);
        Assert.That(npc.OnScriptPath, Is.True);
        Assert.That(npc.BattleState.InBattle, Is.False);
        Assert.That(npc.Navigation.CanStepJump, Is.True, "a script's path keeps the jump links");
        test.TakeSent();

        List<ParsedControl> controls = RunTicks(5000);
        Assert.That(npc.Position.Z, Is.EqualTo(149f).Within(2f));
        Assert.That(controls.Count(c => c.Seq == NpcControlPacket.ANI_JUMP_A && !c.JumpAbs), Is.EqualTo(1), "one relative jump up the step");
    }

    [Test]
    public void ZeroSpeedMob_DoesNotStepJump() {
        NpcMetadata baseMeta = AiStateTests.Npc(CasterId);
        CasterMetadata = baseMeta with {
            Basic = baseMeta.Basic with { Friendly = 0, Class = 1 },
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 0 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 150, 300, [new NpcAction("Walk_A", 10000)], 600, ""),
        };
        StartCaster(Walker, EndKeys);
        npc.BattleState.CanBattle = false;
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, null);
        Assert.That(npc.Navigation!.UpdatePosition(new Vector3(300, 0, -1)), Is.True);
        // Assign idleTask so DoIdleBehavior does not overwrite the walk; tick once so MoveTo builds the jump path
        // with walkSegmentSet == false, then position the rooted mob right on the path's jump takeoff vertex.
        typeof(FieldNpc).GetField("idleTask", Any)!.SetValue(npc, npc.MovementState.TryMoveTo(new Vector3(600, 0, 150), false, "Run_A", 0));
        RunTicks(Step);

        var jumps = (HashSet<int>?) typeof(AgentNavigation).GetField("jumpIndices", Any)!.GetValue(npc.Navigation);
        Assert.That(jumps, Is.Not.Null.And.Not.Empty, "path across the 1-block step must include a jump takeoff");
        int jumpIdx = jumps!.Min();
        typeof(AgentNavigation).GetField("currentPathIndex", Any)!.SetValue(npc.Navigation, jumpIdx);
        typeof(AgentNavigation).GetField("currentPathProgress", Any)!.SetValue(npc.Navigation, 0f);
        Vector3 takeoff = npc.Field.Navigation.NpcPosition(npc.Navigation.currentPath![jumpIdx]);
        npc.Position = takeoff;
        test.TakeSent();

        List<ParsedControl> controls = RunTicks(1500);
        Assert.That(npc.MovementState.Speed, Is.EqualTo(0f));
        Assert.That(npc.Position.Z, Is.EqualTo(-1f).Within(2f), "rooted mob with Speed == 0 must not jump");
        Assert.That(controls.Any(c => c.Seq == NpcControlPacket.ANI_JUMP_A), Is.False);
    }

    [Test]
    public void StepJump_FinishesArcBeforeHandlingTargetLossOrMidArcAggro() {
        Assert.That(MovementState.StepJumpDuration, Is.GreaterThanOrEqualTo(0.55f));

        // Part A: chase target is lost (chaseOver == true) 150 ms into a step jump.
        NpcMetadata baseMeta = AiStateTests.Npc(CasterId);
        CasterMetadata = baseMeta with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 150, 300, [new NpcAction("Walk_A", 10000)], 600, ""),
            Distance = baseMeta.Distance with { Sight = 2000, SightHeightUp = 600, SightHeightDown = 600, LastSightRadius = 2000, LastSightHeightUp = 600, LastSightHeightDown = 600 },
        };
        StartCaster(Walker, EndKeys);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.AiTable(
            new AiMetadata("AI_StateTest.xml", [], [new TraceNode("trace", [], 4000, 0, "", 0, 80, 0, 0, false)], [], [])));
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.AiState))!.SetValue(npc, new AiState(npc, "AI_StateTest.xml"));

        Assert.That(npc.Navigation!.UpdatePosition(new Vector3(150, 0, -1)), Is.True);
        test.Session.Player.Position = new Vector3(600, 0, 150);
        test.TakeSent();

        // Advance until the 1-block step jump begins.
        long waited = 0;
        while (!npc.MovementState.IsStepJumping && waited < 3000) {
            RunTicks(Step);
            waited += Step;
        }
        Assert.That(npc.MovementState.IsStepJumping, Is.True, "mob should enter step jump while chasing up");

        // Tick 150 ms into the arc, then drop battle target (simulates target death / leash end -> chaseOver).
        RunTicks(150);
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, null);
        npc.BattleState.CanBattle = false;

        // Still mid-arc at 300 ms and 495 ms: must NOT cancel walk or repath from mid-air (arc hold >= 550 ms).
        RunTicks(150);
        Assert.That(npc.MovementState.IsStepJumping, Is.True);
        Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Walk));
        Assert.That(typeof(FieldNpc).GetField("idleTask", Any)!.GetValue(npc), Is.Null,
            "DoIdleBehavior must not start a return walk while a step jump is in flight");
        RunTicks(195);
        Assert.That(npc.MovementState.IsStepJumping, Is.True, "step jump hold margin must last past 495 ms");

        // After completing the 550 ms hold, mob lands on terrace B (z=149) cleanly before ending chase.
        RunTicks(120);
        Assert.That(npc.MovementState.IsStepJumping, Is.False);
        Assert.That(npc.Position.Z, Is.EqualTo(149f).Within(2f), "mob must finish arc at landing block before cancelling chase");

        // Part B: idle/returning mob (via DoIdleBehavior returning to Origin on terrace A) is aggroed 150 ms into a step jump down.
        StartCaster(Walker, EndKeys);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.AiTable(
            new AiMetadata("AI_StateTest.xml", [], [new TraceNode("trace", [], 4000, 0, "", 0, 80, 0, 0, false)], [], [])));
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.AiState))!.SetValue(npc, new AiState(npc, "AI_StateTest.xml"));
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, null);
        npc.BattleState.CanBattle = false;
        npc.Origin = new Vector3(150, 0, -1);

        Assert.That(npc.Navigation!.UpdatePosition(new Vector3(600, 0, 149)), Is.True);
        // Set returning-to-origin task directly on FieldNpc.idleTask (same path as DoIdleBehavior return).
        typeof(FieldNpc).GetField("idleTask", Any)!.SetValue(npc, npc.MovementState.TryMoveTo(new Vector3(150, 0, -1), false, "Walk_A", 1));
        test.TakeSent();

        waited = 0;
        while (!npc.MovementState.IsStepJumping && waited < 3000) {
            RunTicks(Step);
            waited += Step;
        }
        Assert.That(npc.MovementState.IsStepJumping, Is.True, "returning mob should enter step jump down");

        // Aggro mid-arc (150 ms in) with player standing back up on terrace B.
        RunTicks(150);
        npc.BattleState.CanBattle = true;
        test.Session.Player.Position = new Vector3(600, 0, 150);
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, test.Session.Player);

        // Must stay in step jump until landing on terrace A (z=-1), not cancel mid-air.
        RunTicks(150);
        Assert.That(npc.MovementState.IsStepJumping, Is.True);
        Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.Walk));

        RunTicks(270); // total 570 ms: landed on terrace A (z=-1) before AI retargets.
        Assert.That(npc.MovementState.IsStepJumping, Is.False);
        Assert.That(npc.Position.Z, Is.EqualTo(-1f).Within(2f), "returning mob aggroed mid-arc must finish landing first");
    }

    [Test]
    public void BossStationaryAndIdleOnlyMobs_DoNotUseStepJumpLinks() {
        // Boss (Friendly == 0 && Class >= 3) must not take 1-block step jump links.
        NpcMetadata baseMeta = AiStateTests.Npc(CasterId);
        CasterMetadata = baseMeta with {
            Basic = baseMeta.Basic with { Friendly = 0, Class = 3 },
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 150, 300, [new NpcAction("Walk_A", 10000)], 600, ""),
            Distance = baseMeta.Distance with { Sight = 2000, SightHeightUp = 600, SightHeightDown = 600, LastSightRadius = 2000, LastSightHeightUp = 600, LastSightHeightDown = 600 },
        };
        StartCaster(Walker, EndKeys);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.AiTable(
            new AiMetadata("AI_StateTest.xml", [], [new TraceNode("trace", [], 4000, 0, "", 0, 80, 0, 0, false)], [], [])));
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.AiState))!.SetValue(npc, new AiState(npc, "AI_StateTest.xml"));
        Assert.That(npc.Value.IsBoss, Is.True);
        Assert.That(npc.Navigation!.CanStepJump, Is.False);
        Assert.That(npc.Navigation.UpdatePosition(new Vector3(150, 0, -1)), Is.True);
        test.Session.Player.Position = new Vector3(600, 0, 150);
        test.TakeSent();
        List<ParsedControl> bossControls = RunTicks(3000);
        Assert.That(npc.Position.Z, Is.EqualTo(-1f).Within(2f), "boss mobs must not take 1-block step jump links");
        Assert.That(bossControls.Any(c => c.Seq == NpcControlPacket.ANI_JUMP_A), Is.False);

        // Stationary mob (WalkSpeed == 0 && RunSpeed == 0) must not take step jump links.
        CasterMetadata = baseMeta with {
            Basic = baseMeta.Basic with { Friendly = 0, Class = 1 },
            Action = new NpcMetadataAction(0, 0, 0, [new NpcAction("Idle_A", 10000)], 0, ""),
        };
        StartCaster(Walker, EndKeys);
        Assert.That(npc.Navigation!.CanStepJump, Is.False);

        // Idle-only hostile mob lacking Walk_A and Run_A animations must not take step jump links.
        CasterMetadata = baseMeta with {
            Basic = baseMeta.Basic with { Friendly = 0, Class = 1 },
            Action = new NpcMetadataAction(0, 150, 300, [new NpcAction("Idle_A", 10000)], 0, ""),
        };
        StartCaster(["Idle_A", "Idle_B"], new Dictionary<string, (string Name, float Time)[]> {
            ["Idle_A"] = [("end", 1f)],
            ["Idle_B"] = [("end", 1f)],
        });
        Assert.That(npc.Navigation!.CanStepJump, Is.False);

        // Normal hostile mob with Walk_A/Run_A (even without Jump_A in its animation table, like 260 of 261
        // jumping mobs on the original server) is eligible.
        StartCaster(["Idle_A", "Attack_Idle_A", "Walk_A", "Run_A"], new Dictionary<string, (string Name, float Time)[]> {
            ["Idle_A"] = [("end", 1f)],
            ["Attack_Idle_A"] = [("end", 1f)],
            ["Walk_A"] = [("end", 1f)],
            ["Run_A"] = [("end", 1f)],
        });
        Assert.That(npc.Navigation!.CanStepJump, Is.True);
    }

    [Test]
    public void StepJump_ZeroesCadenceVelocity_NoDuplicateControlOnTakeoff() {
        NpcMetadata baseMeta = AiStateTests.Npc(CasterId);
        CasterMetadata = baseMeta with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 150, 300, [new NpcAction("Walk_A", 10000)], 600, ""),
            Distance = baseMeta.Distance with { Sight = 2000, SightHeightUp = 600, SightHeightDown = 600, LastSightRadius = 2000, LastSightHeightUp = 600, LastSightHeightDown = 600 },
        };
        StartCaster(Walker, EndKeys);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.AiTable(
            new AiMetadata("AI_StateTest.xml", [], [new TraceNode("trace", [], 4000, 0, "", 0, 80, 0, 0, false)], [], [])));
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.AiState))!.SetValue(npc, new AiState(npc, "AI_StateTest.xml"));

        // Run from terrace A (150, 0, -1) toward player on terrace B (600, 0, 150) so cadenceVelocity is non-zero before takeoff.
        Assert.That(npc.Navigation!.UpdatePosition(new Vector3(150, 0, -1)), Is.True);
        test.Session.Player.Position = new Vector3(600, 0, 150);
        test.TakeSent();

        List<ParsedControl>? takeoffTickControls = null;
        long waited = 0;
        while (waited < 3000) {
            List<ParsedControl> tickControls = RunTicks(Step);
            waited += Step;
            if (tickControls.Any(c => c.Seq == NpcControlPacket.ANI_JUMP_A)) {
                takeoffTickControls = tickControls;
                break;
            }
        }

        Assert.That(takeoffTickControls, Is.Not.Null, "chasing mob should emit StepJump");
        // Without cadenceVelocity = Vector3.Zero in StartStepJump, ControlSent() records the pre-jump run velocity
        // so UpdateControl immediately emits a redundant vel=0 NpcControl block on the takeoff tick.
        Assert.That(takeoffTickControls, Has.Count.EqualTo(1),
            "takeoff tick must send only the StepJump packet, not a duplicate cadence-stop NpcControl");
        var cadence = (NpcControlCadence) typeof(MovementState).GetField("controlCadence", Any)!.GetValue(npc.MovementState)!;
        Assert.That(cadence.SentMoving, Is.False, "StartStepJump sends vel = 0 so cadence must record SentMoving == false");

        // No extra NpcControl should fire during the first 150 ms (< 200 ms battle cadence) after takeoff.
        List<ParsedControl> earlyArcControls = RunTicks(150);
        Assert.That(earlyArcControls, Is.Empty, "no premature NpcControl block should fire within 150 ms of StepJump");
    }
}
