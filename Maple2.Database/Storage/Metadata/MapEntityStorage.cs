using System.Numerics;
using Maple2.Database.Context;
using Maple2.Model.Common;
using Maple2.Model.Metadata;
using Maple2.Tools.Collision;

namespace Maple2.Database.Storage;

public class MapEntityStorage(MetadataContext context) : MetadataStorage<string, MapEntityMetadata>(context, CACHE_SIZE) {
    private const int CACHE_SIZE = 2000; // ~1.3k total maps in the KMS data, ~1.6k in the GMS2 data

    // The weapon cube a map block holds: an object weapon prop, or a trigger cube that is one too.
    public static ObjectWeapon? ObjectWeaponOf(MapBlock block) => block switch {
        ObjectWeapon objectWeapon => objectWeapon,
        Ms2TriggerCube { Weapon: { } weapon } => weapon,
        _ => null,
    };

    // A liftable target counts the cell the client finds for the box's position (FUN_1408a1430: each axis
    // (int) (p / 150), cut toward zero), the cell a drop is compared with (PutDownLiftableAction). Rounding to the
    // nearest cell, as Vector3 -> Vector3B does, moves a box at or past half a cell, or below zero, one cell away.
    public static Vector3B LiftableTargetCell(Vector3 position) =>
        new((int) (position.X / 150f), (int) (position.Y / 150f), (int) (position.Z / 150f));

    private const float MAP_LIMIT = sbyte.MaxValue * 150f;
    private static readonly Prism LargeBoundingBox = new(new BoundingBox(
        new Vector2(-MAP_LIMIT, -MAP_LIMIT),
        new Vector2(MAP_LIMIT, MAP_LIMIT)),
        -MAP_LIMIT, MAP_LIMIT * 2);

    // Two item spawn points of one xblock can carry the same spawn id: 02000360_bf and 63000033_cs (the same
    // entities) name one EventSpawnPointItem14 and the next EventSpawnPointItem15, both with id 14, so no point has
    // id 15. A dictionary Add threw there and neither field could be made. Chosen here: the point whose entity name
    // sorts first keeps the id (EventSpawnPointItem14, the one its name matches), whatever order the rows come back
    // in; the other point is left out, as id 15 already is, and the trigger's create_item skips the ids it lacks.
    public static void AddEventItemSpawn(Dictionary<int, EventSpawnPointItem> spawns, Dictionary<int, string> names,
                                         string name, EventSpawnPointItem spawn) {
        if (names.TryGetValue(spawn.SpawnPointId, out string? kept) && string.CompareOrdinal(kept, name) <= 0) {
            return;
        }
        spawns[spawn.SpawnPointId] = spawn;
        names[spawn.SpawnPointId] = name;
    }

    // The xblocks that have rows, for the check at the start.
    public HashSet<string> GetXBlocks() {
        return Read(context => context.MapEntity.Select(entity => entity.XBlock).Distinct().ToHashSet());
    }

    public MapEntityMetadata? Get(string xblock) {
        if (Cache.TryGet(xblock, out MapEntityMetadata? mapEntity)) {
            return mapEntity;
        }

        return ReadOnce(xblock, context => {
            if (Cache.TryGet(xblock, out MapEntityMetadata? held)) {
                return held;
            }

            var breakables = new Dictionary<Guid, Breakable>();
            var liftables = new Dictionary<Guid, Liftable>();
            var liftableTargetBoxes = new Dictionary<Vector3B, LiftableTargetBox>();
            var objectWeapons = new Dictionary<Vector3B, ObjectWeapon>();
            var portals = new Dictionary<int, Portal>();
            var playerSpawns = new List<SpawnPointPC>();
            var npcSpawns = new List<SpawnPointNPC>();
            var regionSpawns = new Dictionary<int, Ms2RegionSpawn>();
            var regionSkills = new List<Ms2RegionSkill>();
            var safeZones = new List<Ms2SafeZone>();
            var cubeSkills = new List<Ms2CubeSkill>();
            var eventNpcSpawns = new Dictionary<int, EventSpawnPointNPC>();
            var eventItemSpawns = new Dictionary<int, EventSpawnPointItem>();
            var eventItemNames = new Dictionary<int, string>();
            TaxiStation? taxi = null;
            Prism? bounding = null;
            var breakableActors = new Dictionary<Guid, BreakableActor>();
            var interacts = new Dictionary<Guid, InteractObject>();
            var triggerModels = new Dictionary<int, TriggerModel>();
            var triggers = new List<Ms2Trigger>();
            Dictionary<string, int> triggerEntities = TriggerEntities();
            var patrols = new List<MS2PatrolData>();
            foreach (MapEntity entity in context.MapEntity.Where(entity => entity.XBlock == xblock)) {
                if (ObjectWeaponOf(entity.Block) is { } objectWeapon) {
                    objectWeapons[objectWeapon.Position] = objectWeapon;
                }
                switch (entity.Block) {
                    case Breakable breakable:
                        breakables[entity.Guid] = breakable;
                        break;
                    case BreakableActor breakableActor:
                        breakableActors[entity.Guid] = breakableActor;
                        break;
                    case Liftable liftable:
                        liftables[entity.Guid] = liftable;
                        break;
                    case LiftableTargetBox liftableTargetBox:
                        liftableTargetBoxes[LiftableTargetCell(liftableTargetBox.Position)] = liftableTargetBox;
                        break;
                    case Portal portal:
                        portals[portal.Id] = portal;
                        break;
                    case Ms2RegionSpawn regionSpawn:
                        regionSpawns[regionSpawn.Id] = regionSpawn;
                        break;
                    case Ms2CubeSkill cubeSkill:
                        cubeSkills.Add(cubeSkill);
                        break;
                    case Ms2RegionSkill regionSkill:
                        regionSkills.Add(regionSkill);
                        break;
                    case Ms2SafeZone safeZone:
                        safeZones.Add(safeZone);
                        break;
                    case SpawnPointPC playerSpawn:
                        playerSpawns.Add(playerSpawn);
                        break;
                    case SpawnPointNPC npcSpawn:
                        if (npcSpawn is EventSpawnPointNPC eventNpcSpawn) {
                            eventNpcSpawns.Add(eventNpcSpawn.SpawnPointId, eventNpcSpawn);
                        } else {
                            npcSpawns.Add(npcSpawn);
                        }
                        break;
                    case EventSpawnPointItem eventItemSpawn:
                        AddEventItemSpawn(eventItemSpawns, eventItemNames, entity.Name, eventItemSpawn);
                        break;
                    case TaxiStation taxiStation:
                        // One station a map; of several the last one read is used.
                        taxi = taxiStation;
                        break;
                    case TriggerModel triggerModel:
                        triggerModels.Add(triggerModel.Id, triggerModel);
                        break;
                    case Ms2InteractActor or Ms2InteractDisplay or Ms2InteractMesh or Ms2SimpleUiObject or Ms2Telescope:
                        interacts.Add(entity.Guid, (InteractObject) entity.Block);
                        break;
                    case Ms2TriggerActor or Ms2TriggerAgent or Ms2TriggerBox or Ms2TriggerCamera or Ms2TriggerCube or Ms2TriggerEffect or
                        Ms2TriggerLadder or Ms2TriggerMesh or Ms2TriggerRope or Ms2TriggerSkill or Ms2TriggerSound:
                        triggers.Add((Ms2Trigger) entity.Block);
                        AddTriggerEntity(triggerEntities, entity.Guid, (Ms2Trigger) entity.Block);
                        break;
                    case Ms2Bounding mapBounding:
                        var box = new BoundingBox(
                            new Vector2(mapBounding.Position1.X, mapBounding.Position1.Y),
                            new Vector2(mapBounding.Position2.X, mapBounding.Position2.Y)
                        );
                        float baseHeight = Math.Min(mapBounding.Position1.Z, mapBounding.Position2.Z);
                        float height = Math.Abs(mapBounding.Position2.Z - mapBounding.Position1.Z);
                        bounding = new Prism(box, baseHeight, height);
                        break;
                    case MS2PatrolData patrol:
                        patrols.Add(patrol);
                        break;
                }
            }

            var row = new MapEntityMetadata {
                Breakables = breakables,
                Liftables = liftables,
                LiftableTargetBoxes = liftableTargetBoxes,
                ObjectWeapons = objectWeapons,
                Portals = portals,
                PlayerSpawns = playerSpawns,
                NpcSpawns = npcSpawns,
                EventNpcSpawns = eventNpcSpawns,
                EventItemSpawns = eventItemSpawns,
                RegionSpawns = regionSpawns,
                RegionSkills = regionSkills,
                CubeSkills = cubeSkills,
                SafeZones = safeZones,
                Taxi = taxi,
                BoundingBox = bounding ?? LargeBoundingBox,
                BreakableActors = breakableActors,
                Interacts = interacts,
                TriggerModels = triggerModels,
                Trigger = new TriggerStorage(triggers, triggerEntities),
                Patrols = patrols,
            };
            Cache.AddReplace(xblock, row);
            return row;
        });
    }

    // The triggers whose show and hide move their entity's colliders, by the entity's id as FieldEntityId writes it.
    internal static Dictionary<string, int> TriggerEntities() => new(StringComparer.OrdinalIgnoreCase);

    internal static void AddTriggerEntity(Dictionary<string, int> entities, Guid entity, Ms2Trigger trigger) {
        if (trigger is Ms2TriggerMesh or Ms2TriggerRope or Ms2TriggerLadder) {
            entities[entity.ToString("N")] = trigger.TriggerId;
        }
    }

    public bool Contains(string xblock) {
        return Get(xblock) != null;
    }
}
