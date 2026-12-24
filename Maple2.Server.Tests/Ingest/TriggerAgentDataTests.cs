using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Tests.Game;
using Maple2.Tools.DotRecast;
using Maple2.Server.Game.Trigger.Helpers;

namespace Maple2.Server.Tests.Ingest;

// The trigger agents of the data pack as the ingest maps them, and the trigger scripts that turn them on. An agent
// closes the server's navmesh only where the ingest kept its place (Navigation.SetAgent), so every agent must have
// one; the battlefields, scripts that turn agents on and spawn npcs, are listed with what their agents hold apart.
// Needs MS2_DATA_FOLDER (the data pack folder, with Xml.m2d and Resource/Exported.m2d) and optionally
// MS2_PLAYED_CLIENT_XML; without a pack every test here is ignored.
[NonParallelizable]
public class TriggerAgentDataTests {
    // A script that sets agents: the ids it turns on and off, and the spawn points it spawns.
    private record Script(string MapXBlock, string Name, HashSet<int> On, HashSet<int> Off, HashSet<int> Spawns);

    private static List<Script>? scripts;
    private static Dictionary<string, List<Ms2TriggerAgent>>? agents;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || !System.IO.File.Exists(Path.Combine(root, "Resource/Exported.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a client Data folder with Xml.m2d");
        }
        if (scripts != null) {
            return;
        }

        using var dataReader = new M2dReader(Path.Combine(root, "Xml.m2d"));
        M2dReader? playedReader = !string.IsNullOrEmpty(playedPath) && System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
        try {
            var mapper = new TriggerMapper(dataReader, playedReader);
            mapper.Process();
            var found = new List<Script>();
            foreach (TriggerMetadata metadata in mapper.Results) {
                var document = new XmlDocument();
                document.LoadXml(metadata.Xml);
                var script = new Script(metadata.MapXBlock.ToLower(), metadata.Name, [], [], []);
                foreach (XmlNode node in document.SelectNodes("//action")!) {
                    XmlAttributeCollection attributes = node.Attributes!;
                    switch (attributes["name"]?.Value) {
                        case "set_agent":
                            int[] ids = TriggerFunctionMapping.ParseIntArray(attributes["trigger_ids"]?.Value);
                            (TriggerFunctionMapping.ParseBool(attributes["visible"]?.Value) ? script.On : script.Off).UnionWith(ids);
                            break;
                        case "spawn_monster":
                            script.Spawns.UnionWith(TriggerFunctionMapping.ParseIntArray(attributes["spawn_ids"]?.Value));
                            break;
                    }
                }
                if (script.On.Count > 0 || script.Off.Count > 0) {
                    found.Add(script);
                }
            }
            scripts = found;
        } finally {
            playedReader?.Dispose();
        }

        agents = MapXBlockCensus.Maps()!.Where(pair => pair.Value.Agents.Count > 0).ToDictionary(pair => pair.Key, pair => pair.Value.Agents);
    }

    // Every agent of every map keeps the base of its cube and its scale, the place it closes the navmesh at.
    [Test]
    public void EveryAgent_KeepsItsPlace() {
        List<Ms2TriggerAgent> all = agents!.Values.SelectMany(list => list).ToList();
        TestContext.Out.WriteLine($"{all.Count} agents on {agents.Count} maps, {all.Count(agent => agent.Enabled)} on before a trigger sets them, " +
                                  $"scales {string.Join(", ", all.GroupBy(agent => agent.Scale).OrderBy(group => group.Key).Select(group => $"{group.Key} x{group.Count()}"))}");
        Assert.That(all, Is.Not.Empty);
        List<string> placeless = agents.SelectMany(pair => pair.Value.Where(agent => agent.Position == null || !(agent.Scale > 0))
            .Select(agent => $"{pair.Key}: {agent.TriggerId}")).ToList();
        Assert.That(placeless, Is.Empty, string.Join("\n", placeless.Take(40)));

        // Agents on from the start that no script of their map turns off stay closed for the field's life; listed.
        foreach ((string map, List<Ms2TriggerAgent> list) in agents.OrderBy(pair => pair.Key)) {
            HashSet<int> turnedOff = scripts!.Where(script => script.MapXBlock == map).SelectMany(script => script.Off).ToHashSet();
            List<int> kept = list.Where(agent => agent.Enabled && !turnedOff.Contains(agent.TriggerId)).Select(agent => agent.TriggerId).Order().ToList();
            if (kept.Count > 0) {
                TestContext.Out.WriteLine($"  on for good: {map}: {kept.Count} ({string.Join(",", kept.Take(12))}{(kept.Count > 12 ? ",..." : "")})");
            }
        }
    }

    // The agents a script sets are agents of its own map (else set_agent closes nothing and the clients are sent an
    // id they do not have). Ids no agent of the map has are listed by map.
    [Test]
    public void EverySetAgent_NamesAnAgentOfItsMap() {
        int named = 0;
        var unknown = new SortedDictionary<string, SortedSet<int>>();
        foreach (Script script in scripts!) {
            HashSet<int> mapAgents = agents!.GetValueOrDefault(script.MapXBlock)?.Select(agent => agent.TriggerId).ToHashSet() ?? [];
            foreach (int id in script.On.Concat(script.Off)) {
                named++;
                if (!mapAgents.Contains(id)) {
                    (unknown.TryGetValue($"{script.MapXBlock}/{script.Name}", out SortedSet<int>? ids) ? ids : unknown[$"{script.MapXBlock}/{script.Name}"] = []).Add(id);
                }
            }
        }
        TestContext.Out.WriteLine($"{scripts!.Count} scripts set agents, {named} ids named, {unknown.Values.Sum(ids => ids.Count)} not on their map:");
        foreach ((string script, SortedSet<int> ids) in unknown) {
            TestContext.Out.WriteLine($"  {script}: {string.Join(",", ids)}");
        }
        Assert.That(named, Is.GreaterThan(0));
    }

    // The battlefields: scripts that turn agents on and spawn npcs. Tria Battlefield's tria_seige is one; each is
    // listed with its agents and spawn points, and its agents have a place.
    [Test]
    public void Battlefields_TurnOnAgentsThatHaveAPlace() {
        List<Script> battlefields = scripts!.Where(script => script.On.Count > 0 && script.Spawns.Count > 0).OrderBy(script => script.MapXBlock).ToList();
        TestContext.Out.WriteLine($"{battlefields.Count} scripts turn agents on and spawn npcs:");
        var placeless = new List<string>();
        foreach (Script script in battlefields) {
            Dictionary<int, Ms2TriggerAgent> mapAgents = (agents!.GetValueOrDefault(script.MapXBlock) ?? []).GroupBy(agent => agent.TriggerId)
                .ToDictionary(group => group.Key, group => group.First());
            int placed = script.On.Count(id => mapAgents.TryGetValue(id, out Ms2TriggerAgent? agent) && agent.Position != null);
            TestContext.Out.WriteLine($"  {script.MapXBlock}/{script.Name}: agents on {script.On.Count} ({placed} placed), off {script.Off.Count}, " +
                                      $"map agents {mapAgents.Count} ({mapAgents.Values.Count(agent => agent.Enabled)} enabled), spawn points {script.Spawns.Count}");
            placeless.AddRange(script.On.Where(id => mapAgents.TryGetValue(id, out Ms2TriggerAgent? agent) && agent.Position == null)
                .Select(id => $"{script.MapXBlock}/{script.Name}: {id}"));
        }
        Assert.That(battlefields.Select(script => script.Name), Has.Some.EqualTo("tria_seige").IgnoreCase);
        Assert.That(placeless, Is.Empty, string.Join("\n", placeless.Take(40)));
    }

    // The battlefield walls on their own navmeshes (MS2_NAVMESH_FOLDER): each wall, agents chained a block or so apart
    // on one floor, closes the ground under it, so the two sides of it are cut off while it is on and joined while it
    // is off. A wide hall poly (centre far from the agents) and a bridge's floor under its agents close too.
    [TestCase("52000068_qd")]
    [TestCase("52000069_qd")]
    [TestCase("52010038_qd")]
    [TestCase("02000349_bf")]
    [TestCase("52000076_qd")]
    [TestCase("02000401_bf")]
    public void BattlefieldWalls_CutTheirSidesOff(string map) {
        List<Ms2TriggerAgent> list = (agents!.GetValueOrDefault(map) ?? []).Where(agent => agent.Position != null).ToList();
        Assert.That(list, Is.Not.Empty, map);
        using Navigation navigation = NpcReachLabelTests.LoadMap(map);
        DtNavMesh mesh = navigation.NavMesh!;
        var failed = new List<string>();
        foreach (List<Ms2TriggerAgent> wall in Walls(list)) {
            Vector3[] at = wall.Select(agent => agent.Position!.Value).ToArray();
            string name = $"{wall.Min(agent => agent.TriggerId)}-{wall.Max(agent => agent.TriggerId)} ({wall.Count})";
            var closed = new HashSet<long>();
            int bare = 0;
            foreach (Ms2TriggerAgent agent in wall) {
                long[] polys = Navigation.PolysInBox(mesh, agent.Position!.Value, Constant.BlockSize * agent.Scale);
                bare += polys.Length == 0 ? 1 : 0;
                closed.UnionWith(polys);
            }
            // Across the wall: its long side runs along x or y; the sides are probed out from its middle, then along its length.
            float minX = at.Min(p => p.X), maxX = at.Max(p => p.X), minY = at.Min(p => p.Y), maxY = at.Max(p => p.Y);
            Vector3 middle = new((minX + maxX) / 2, (minY + maxY) / 2, at.Min(p => p.Z));
            Vector3 across = maxX - minX >= maxY - minY ? Vector3.UnitY : Vector3.UnitX;
            ((Vector3 At, long Ref) a, (Vector3 At, long Ref) b)? sides =
                Sides(navigation, closed, middle, across, Math.Max(maxX - minX, maxY - minY) / 2);
            foreach (Ms2TriggerAgent agent in wall) {
                navigation.SetAgent(agent.TriggerId, agent.Position, agent.Scale, true);
            }
            bool cutOn = sides is { } on && navigation.AgentsCutOff(on.a.At, on.b.At);
            foreach (Ms2TriggerAgent agent in wall) {
                navigation.SetAgent(agent.TriggerId, agent.Position, agent.Scale, false);
            }
            bool joinedOff = sides is { } off && navigation.WayBackPart(off.a.Ref, false) == navigation.WayBackPart(off.b.Ref, false);
            TestContext.Out.WriteLine($"  {map} {name}: middle {middle}, {bare} agents over no ground, {closed.Count} polys closed, sides {sides?.a.At} / {sides?.b.At}, cut off when on {cutOn}, joined when off {joinedOff}");
            if (sides is null || !cutOn || !joinedOff) {
                failed.Add($"{map} {name}");
            }
        }
        Assert.That(failed, Is.Empty, string.Join("\n", failed));
    }

    // A map's agents as walls: chained when within a block and a half on the plane and a block or two up or down.
    private static List<List<Ms2TriggerAgent>> Walls(List<Ms2TriggerAgent> list) {
        var walls = new List<List<Ms2TriggerAgent>>();
        var left = new List<Ms2TriggerAgent>(list.OrderBy(agent => agent.TriggerId));
        while (left.Count > 0) {
            var wall = new List<Ms2TriggerAgent> { left[0] };
            left.RemoveAt(0);
            for (int i = 0; i < wall.Count; i++) {
                Vector3 p = wall[i].Position!.Value;
                List<Ms2TriggerAgent> near = left.Where(agent => Vector2.Distance(new Vector2(agent.Position!.Value.X, agent.Position.Value.Y), new Vector2(p.X, p.Y))
                    <= 1.5f * Constant.BlockSize * Math.Max(1, Math.Max(agent.Scale, wall[i].Scale)) && Math.Abs(agent.Position.Value.Z - p.Z) <= 2 * Constant.BlockSize).ToList();
                wall.AddRange(near);
                left.RemoveAll(near.Contains);
            }
            walls.Add(wall);
        }
        return walls;
    }

    // The nearest ground on each side of a wall, out along the given way, on a poly the wall does not close: from its middle,
    // else from the places along it, out to a block past its ends. A closed poly can take all the ground beside the middle:
    // west of the walls 8001-8006 of 02000401_bf one poly reaches 750 out, and only the strips at the wall's ends stay open.
    private static ((Vector3, long), (Vector3, long))? Sides(Navigation navigation, HashSet<long> closed, Vector3 middle, Vector3 across, float halfLength) {
        var query = new DtNavMeshQuery(navigation.NavMesh!);
        IDtQueryFilter filter = Navigation.WalkFilter();
        var along = new Vector3(across.Y, across.X, 0);
        (Vector3, long)? Side(float sign) {
            for (float shift = 0; shift <= halfLength + Constant.BlockSize; shift += Constant.BlockSize / 4f) {
                if ((From(middle + shift * along, sign) ?? From(middle - shift * along, sign)) is { } found) {
                    return found;
                }
            }
            return null;
        }
        (Vector3, long)? From(Vector3 start, float sign) {
            for (float reach = 2 * Constant.BlockSize; reach <= 12 * Constant.BlockSize; reach += Constant.BlockSize / 2) {
                Vector3 probe = start + sign * reach * across;
                if (query.FindNearestPoly(navigation.MeshPoint(probe), AgentNavigation.NearestPolyExtents, filter, out long polyRef, out RcVec3f nearest, out _).Succeeded()
                    && polyRef != 0 && !closed.Contains(polyRef)) {
                    Vector3 ground = DotRecastHelper.FromNavMeshSpace(nearest);
                    if (Vector2.Distance(new Vector2(ground.X, ground.Y), new Vector2(probe.X, probe.Y)) < Constant.BlockSize / 2) {
                        return (probe, polyRef);
                    }
                }
            }
            return null;
        }
        return Side(-1) is { } a && Side(1) is { } b ? (a, b) : null;
    }
}
