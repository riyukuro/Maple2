using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Maple2.File.Flat;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Parser.MapXBlock;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// One pass over every xblock of the data pack (MS2_DATA_FOLDER) for the map data tests that read only a few entity
// kinds. A whole-pack parse is large (about 10 GB with every core parsing at once), and one test run takes several of
// these tests, so they share this pass and keep only what they read: the trigger box and npc spawn point ids, the region markers and the
// safe zones as the mapper makes them, the first two bounding markers, the weapon cubes' values, the weapon cubes the
// ingest and the server's map storage keep, the ids of the trigger cameras, actors, meshes and breakables, the
// trigger skill blocks, the npc ids of each spawn point (by spawn id, and of every point) and each patrol's loop flag and waypoint count, and the
// trigger agents as the ingest maps them.
internal static class MapXBlockCensus {
    public record Map(HashSet<int> Boxes, HashSet<int> Spawns, List<Ms2RegionSpawn> Regions, List<Ms2SafeZone> SafeZones, List<Vector3> Corners,
        List<WeaponCube> Weapons, TriggerObjects Triggers, List<Vector3> KeptWeapons, List<TriggerSkill> Skills,
        Dictionary<int, List<int>> SpawnNpcs, Dictionary<string, Patrol> Patrols, List<Ms2TriggerAgent> Agents, List<int> PointNpcs);

    // A patrol (MS2PatrolData) by its entity name: whether it loops and how many waypoints it has.
    public record Patrol(bool IsLoop, int WayPoints);

    // A trigger skill block (MS2TriggerSkill), the trap a trigger turns on: its skill, level and place.
    public record TriggerSkill(int SkillId, short Level, Vector3 Position);

    // The ids a trigger script names: the trigger cameras, actors and meshes by TriggerObjectID, the breakables by
    // TriggerBreakableID (MS2BreakableNIF and MS2BreakableActor).
    public record TriggerObjects(HashSet<int> Cameras, HashSet<int> Actors, HashSet<int> Meshes, HashSet<int> Breakables);

    // A weapon cube (a prop with IsObjectWeapon), the values the ingest turns into ObjectWeapon.
    public record WeaponCube(float ActiveDistance, int RespawnTick, uint SpawnNpcId, uint SpawnNpcCount, float SpawnNpcRate, int SpawnNpcLifeTick,
        string Kind, Vector3 Position);

    private static readonly object Gate = new();
    private static string? loadedRoot;
    private static Dictionary<string, Map>? maps;

    // By lower-case xblock name; null when MS2_DATA_FOLDER does not hold Resource/Exported.m2d.
    public static IReadOnlyDictionary<string, Map>? Maps() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Resource/Exported.m2d"))) {
            return null;
        }
        lock (Gate) {
            if (maps != null && loadedRoot == root) {
                return maps;
            }
            var parser = ExportedXBlocks.Parser(Path.Combine(root, "Resource/Exported.m2d"));
            var mapper = new MapEntityMapper(parser);
            var found = new Dictionary<string, Map>();
            // A few maps at a time, each cut down to its Map on the thread that parsed it: with every core parsing and
            // one thread cutting, the parsed maps wait in the merge buffer and the pass held about 10 GB.
            foreach ((string xblock, Map map) in parser.Parallel()
                         .WithDegreeOfParallelism(Math.Min(4, Environment.ProcessorCount))
                         .Select(pass => (pass.xblock, Census(mapper, pass.xblock, pass.entities)))) {
                found[xblock.ToLower()] = map;
            }
            maps = found;
            loadedRoot = root;
            // Give the pass's heap back: the collector keeps a heap it grew committed after the objects are gone, and
            // the tests after this one would grow the process on top of it.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            return maps;
        }
    }

    private static Map Census(MapEntityMapper mapper, string xblock, IEnumerable<IMapEntity> entities) {
        var map = new Map([], [], [], [], [], [], new TriggerObjects([], [], [], []), [], [], [], [], [], []);
        var weaponEntities = new List<IMapEntity>();
        var agentEntities = new List<IMapEntity>();
        foreach (var entity in entities) {
            // Each kind on its own, as the tests' own OfType walks did (an entity may be of more than one).
            if (entity is IMS2TriggerBox box) {
                map.Boxes.Add((int) box.TriggerObjectID);
            }
            if (entity is ISpawnPointNPC spawn) {
                map.Spawns.Add((int) spawn.SpawnPointID);
                map.SpawnNpcs[(int) spawn.SpawnPointID] = spawn.NpcList.Keys
                    .Select(key => int.TryParse(key, out int npcId) ? npcId : 0).Where(npcId => npcId != 0).ToList();
                // Every point's npcs, one entry per point: points of one spawn id (all those of id 0) overwrite each
                // other in SpawnNpcs.
                map.PointNpcs.AddRange(map.SpawnNpcs[(int) spawn.SpawnPointID]);
            }
            if (entity is IMS2PatrolData patrol) {
                map.Patrols[patrol.EntityName] = new Patrol(patrol.IsLoop, patrol.WayPoints.Count);
            }
            if (entity is IMS2RegionSpawnBase region) {
                map.Regions.Add(MapEntityMapper.RegionSpawnOf(region));
            }
            if (entity is IMS2SafeZone zone) {
                map.SafeZones.Add(MapEntityMapper.SafeZoneOf(zone));
            }
            if (entity is IMS2Bounding bounding && map.Corners.Count < 2) {
                map.Corners.Add(bounding.Position);
            }
            if (entity is IMS2TriggerCamera camera) {
                map.Triggers.Cameras.Add((int) camera.TriggerObjectID);
            }
            if (entity is IMS2TriggerActor triggerActor) {
                map.Triggers.Actors.Add((int) triggerActor.TriggerObjectID);
            }
            if (entity is IMS2TriggerAgent) {
                agentEntities.Add(entity);
            }
            if (entity is IMS2TriggerMesh mesh) {
                map.Triggers.Meshes.Add((int) mesh.TriggerObjectID);
            }
            if (entity is IMS2TriggerSkill skill) {
                map.Skills.Add(new TriggerSkill((int) skill.skillID, (short) skill.skillLevel, skill.Position));
            }
            if (entity is IMS2BreakableNIF nif) {
                map.Triggers.Breakables.Add((int) nif.TriggerBreakableID);
            }
            if (entity is IMS2BreakableActor breakableActor) {
                map.Triggers.Breakables.Add((int) breakableActor.TriggerBreakableID);
            }
            if (entity is IMS2PhysXProp prop and IMS2MapProperties { IsObjectWeapon: true }) {
                map.Weapons.Add(new WeaponCube(prop.ObjectWeaponActiveDistance, (int) prop.ObjectWeaponRespawnTick, prop.ObjectWeaponSpawnNpcCode,
                    prop.ObjectWeaponSpawnNpcCount, prop.ObjectWeaponSpawnNpcRate, (int) prop.ObjectWeaponSpawnNpcLifeTick, entity.GetType().Name,
                    prop.Position));
                weaponEntities.Add(entity);
            }
        }
        // The weapon cubes through the ingest's own mapping (MapEntityMapper.ParseMap) and the server's map
        // storage (MapEntityStorage.ObjectWeaponOf), the cubes HandleLiftupObject can find.
        foreach (MapEntity mapped in mapper.ParseMap(xblock, weaponEntities)) {
            if (Maple2.Database.Storage.MapEntityStorage.ObjectWeaponOf(mapped.Block) is { } kept) {
                map.KeptWeapons.Add(kept.Position);
            }
        }
        // The trigger agents through the ingest's own mapping, as the server's field takes them.
        foreach (MapEntity mapped in mapper.ParseMap(xblock, agentEntities)) {
            if (mapped.Block is Ms2TriggerAgent agent) {
                map.Agents.Add(agent);
            }
        }
        return map;
    }
}
