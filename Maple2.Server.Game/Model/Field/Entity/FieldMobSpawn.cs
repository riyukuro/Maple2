using System.Numerics;
using DotRecast.Core.Numerics;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using Maple2.Tools.DotRecast;
using Serilog;

namespace Maple2.Server.Game.Model;

/// <summary>
/// SpawnPoint on field with random NPCs.
/// </summary>
public class FieldMobSpawn : FieldEntity<MapMetadataSpawn> {
    // How far from the point the mobs stand: the half side of the region marker's box (Ms2RegionSpawn.SpawnDistance).
    public int SpawnDistance { get; init; } = Ms2RegionSpawn.DefaultSpawnDistance;

    private readonly WeightedSet<NpcMetadata> npcs;
    private readonly WeightedSet<ItemMetadata> pets;
    private readonly List<int> spawnedMobs;
    private readonly List<int> spawnedPets;
    private readonly List<Vector3> validSpawns;
    private readonly RespawnQueue respawns = new();
    private bool spawned;
    private int spawnId;
    private FieldAccelerationStructure? mapData;

    public FieldMobSpawn(FieldManager field, int objectId, MapMetadataSpawn metadata, WeightedSet<NpcMetadata> npcs, WeightedSet<ItemMetadata> pets) : base(field, objectId, metadata) {
        this.npcs = npcs;
        this.pets = pets;
        spawnedMobs = new List<int>(metadata.Population);
        spawnedPets = new List<int>(metadata.PetPopulation);
        spawnId = metadata.Id;
        if (Value.Cooldown <= 0) {
            Log.Logger.Information("No respawn for mapId:{MapId} spawnId:{SpawnId}", Field.MapId, Value.Id);
        }

        validSpawns = new();
    }

    // A mob of this spawn died: it alone comes back at its death + deadTime + Cooldown.
    public void Despawn(int objectId, float deadTime) {
        // Pets do not impact spawn cycle.
        spawnedPets.Remove(objectId);

        if (!spawnedMobs.Remove(objectId)) {
            return;
        }

        // Debug builds respawn at the same time as release builds, so a live check there shows the real timing.
        respawns.Died(Environment.TickCount64, deadTime, Value.Cooldown);
    }

    private List<Vector3> GetRandomSpawns(int count) {
        return SpawnPicker.Pick(validSpawns, count, Random.Shared, SpreadAround);
    }

    // A navmesh point within SpawnDistance of tile that a mob can walk to from it (so never on top of a
    // breakable), or the tile itself when the tile is off the mesh or the point is in a one-cube gap under a cube
    // (the mesh runs into such hollows; a tile there is never picked, see QuerySpawns). The point also stays within
    // SpawnDistance of the spawn's own position (a tile near the edge of the reach would put a point around it out of
    // the marker's box): a few tries, then the tile.
    private Vector3 SpreadAround(Vector3 tile) {
        for (int i = 0; i < SpreadTries; i++) {
            if (!Field.RandomPointNear(tile, SpawnDistance, out Vector3 point)) {
                return tile;
            }
            if (!WithinReach(Position, SpawnDistance, point)) {
                continue;
            }
            return mapData?.IsUnderCube(point with { Z = point.Z + NpcGround.Depth }) == true ? tile : point;
        }
        return tile;
    }

    private const int SpreadTries = 4;

    // Whether the point stands within the reach of the spawn's position, across (the box's height is not a reach).
    public static bool WithinReach(Vector3 center, int reach, Vector3 point) =>
        Vector2.DistanceSquared(new Vector2(center.X, center.Y), new Vector2(point.X, point.Y)) <= (float) reach * reach;

    private Vector3? GroundAt(Vector3 point) {
        if (Field.FindNearestPoly(point, out long nearestRef, out RcVec3f position) && nearestRef != 0) {
            return Field.Navigation.NpcPosition(position);
        }
        return null;
    }

    private void InitializeSpawns() {
        if (validSpawns.Count > 0) {
            return;
        }

        if (!Field.MapMetadata.TryGet(Field.MapId, out MapMetadata? map)) {
            Log.Logger.Error("Failed to get map xblock name for map {MapId}", Field.MapId);

            validSpawns.Add(Position);

            return;
        }

        if (!Field.MapData.TryGet(map.XBlock, out mapData)) {
            Log.Logger.Error("Failed to get map xblock name for map {MapId}", Field.MapId);

            validSpawns.Add(Position);

            return;
        }

        // A spawn of reach 0 (an empty box) stands on its point: no tile around it, the walkable spot under it.
        if (SpawnDistance > 0) {
            foreach (FieldEntity entity in mapData.QuerySpawnsList(Position, SpawnDistance)) {
                validSpawns.Add(entity.Position);
            }
        }

        if (validSpawns.Count > 0) {
            return;
        }

        // No ground cube in reach (the point stands on a mesh's floor, or every tile in reach is under a cube): the
        // walkable spots around the point, past the ones in a hollow under a cube while any other is left.
        FieldAccelerationStructure structure = mapData;
        validSpawns.AddRange(SpawnPicker.GroundSpots(Position, (float) Constant.BlockSize, SpawnDistance, GroundAt,
            spot => structure.IsUnderCube(spot with { Z = spot.Z + NpcGround.Depth })));
        if (validSpawns.Count == 0) {
            Log.Logger.Warning("No spawn tile or walkable spot for spawn {SpawnId} in map {MapId}", spawnId, Field.MapId);

            validSpawns.Add(Position);
        }
    }

    public override void Update(long tickCount) {
        int spawnMobCount;
        if (!spawned) {
            spawnMobCount = Value.Population - spawnedMobs.Count; // the whole group on field entry
        } else {
            spawnMobCount = respawns.Take(tickCount, Value.Population - spawnedMobs.Count);
        }
        if (spawnMobCount <= 0) {
            return;
        }

        spawned = true;
        InitializeSpawns();

        int target = spawnedMobs.Count + spawnMobCount;
        // Each time the group is full again the row brings the pets it is missing, up to its pet population. A pet that
        // left (tamed, say) comes back the next time a monster of the row respawns and fills the group; a row whose
        // monsters nobody kills keeps it gone.
        int petCount = target >= Value.Population ? PetHabitatRules.PetsToBring(Value.PetSpawnRate, Value.PetPopulation, pets.Count, spawnedPets.Count) : 0;
        spawnMobCount += petCount;

        List<Vector3> pickedSpawns = GetRandomSpawns(spawnMobCount);
        int spawnIndex = 0;
        for (int i = spawnedMobs.Count; i < target; i++) {
            FieldNpc? fieldNpc = Field.SpawnNpc(npcs.Get(), pickedSpawns[spawnIndex++], Rotation, owner: this);
            if (fieldNpc == null) {
                // The place is tried again one Cooldown later (another npc of the set may be picked then).
                respawns.Died(tickCount, 0, Value.Cooldown);
                continue;
            }

            spawnedMobs.Add(fieldNpc.ObjectId);

            Field.Broadcast(FieldPacket.AddNpc(fieldNpc));
            Field.Broadcast(ProxyObjectPacket.AddNpc(fieldNpc));
        }

        for (int i = 0; i < petCount; i++) {
            // Any stats are computed after pet is captured since that's when rarity is determined.
            var pet = new Item(pets.Get());
            // When the picks run short the extra pets stack on the last pick.
            FieldPet? fieldPet = Field.SpawnPet(pet, pickedSpawns[Math.Min(spawnIndex++, pickedSpawns.Count - 1)], Rotation, owner: this);
            if (fieldPet == null) {
                continue; // the next pet of the row is still tried
            }

            spawnedPets.Add(fieldPet.ObjectId);

            Field.Broadcast(FieldPacket.AddPet(fieldPet));
            Field.Broadcast(ProxyObjectPacket.AddPet(fieldPet));
        }
    }

    private Vector3 GetRandomSpawn() {
        int spawnX = Random.Shared.Next((int) Position.X - SpawnDistance, (int) Position.X + SpawnDistance);
        int spawnY = Random.Shared.Next((int) Position.Y - SpawnDistance, (int) Position.Y + SpawnDistance);
        return new Vector3(spawnX, spawnY, Position.Z);
    }
}
