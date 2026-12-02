using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.Parser.Flat;
using Maple2.File.Parser.MapXBlock;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// One pass over every xblock of the data pack (MS2_DATA_FOLDER) for the map data tests that read only a few entity
// kinds. A whole-pack parse holds about 10 GB while it runs, and one test run takes several of these tests, so they
// share this pass and keep only what they read: the trigger box and npc spawn point ids, the region markers and the
// safe zones as the mapper makes them, the first two bounding markers and the weapon cubes' values.
internal static class MapXBlockCensus {
    public record Map(HashSet<int> Boxes, HashSet<int> Spawns, List<Ms2RegionSpawn> Regions, List<Ms2SafeZone> SafeZones, List<Vector3> Corners,
        List<WeaponCube> Weapons);

    // A weapon cube (a prop with IsObjectWeapon), the values the ingest turns into ObjectWeapon.
    public record WeaponCube(float ActiveDistance, int RespawnTick, uint SpawnNpcId, uint SpawnNpcCount, float SpawnNpcRate, int SpawnNpcLifeTick);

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
            using var exported = new M2dReader(Path.Combine(root, "Resource/Exported.m2d"));
            var parser = new XBlockParser(exported, new FlatTypeIndex(exported));
            var found = new ConcurrentDictionary<string, Map>();
            foreach ((string xblock, var entities) in parser.Parallel()) {
                var map = new Map([], [], [], [], [], []);
                foreach (var entity in entities) {
                    // Each kind on its own, as the tests' own OfType walks did (an entity may be of more than one).
                    if (entity is IMS2TriggerBox box) {
                        map.Boxes.Add((int) box.TriggerObjectID);
                    }
                    if (entity is ISpawnPointNPC spawn) {
                        map.Spawns.Add((int) spawn.SpawnPointID);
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
                    if (entity is IMS2PhysXProp prop and IMS2MapProperties { IsObjectWeapon: true }) {
                        map.Weapons.Add(new WeaponCube(prop.ObjectWeaponActiveDistance, (int) prop.ObjectWeaponRespawnTick, prop.ObjectWeaponSpawnNpcCode,
                            prop.ObjectWeaponSpawnNpcCount, prop.ObjectWeaponSpawnNpcRate, (int) prop.ObjectWeaponSpawnNpcLifeTick));
                    }
                }
                found[xblock.ToLower()] = map;
            }
            maps = new Dictionary<string, Map>(found);
            loadedRoot = root;
            return maps;
        }
    }
}
