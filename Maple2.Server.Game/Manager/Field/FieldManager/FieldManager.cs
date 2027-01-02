using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Validators;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Game.Pvp;
using Maple2.Model.Game.Ugc;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.DebugGraphics;
using Maple2.Server.Game.Manager.Field.DesignLab;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Widget;
using Maple2.Server.Game.Model.Field;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Game.Util.Sync;
using Maple2.Tools.DotRecast;
using Maple2.Tools.Extensions;
using Maple2.Tools.Scheduler;
using Serilog;

namespace Maple2.Server.Game.Manager.Field;

// FieldManager is instantiated by Autofac
// ReSharper disable once ClassNeverInstantiated.Global
public partial class FieldManager : IField {
    private static int _globalIdCounter = 10000000;
    private int localIdCounter = 50000000;
    private DateTime? fieldEmptySince;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public GameStorage GameStorage { get; init; } = null!;
    public ItemMetadataStorage ItemMetadata { get; init; } = null!;
    public MapMetadataStorage MapMetadata { get; init; } = null!;
    public MapDataStorage MapData { get; init; } = null!;
    public NpcMetadataStorage NpcMetadata { get; init; } = null!;
    public AiMetadataStorage AiMetadata { get; init; } = null!;
    public SkillMetadataStorage SkillMetadata { get; init; } = null!;
    public TableMetadataStorage TableMetadata { get; init; } = null!;
    public FunctionCubeMetadataStorage FunctionCubeMetadata { get; init; } = null!;
    public ServerTableMetadataStorage ServerTableMetadata { get; init; } = null!;
    public AchievementMetadataStorage AchievementMetadata { get; init; } = null!;
    public RideMetadataStorage RideMetadata { get; init; } = null!;
    public ItemStatsCalculator ItemStatsCalc { get; init; } = null!;
    public TriggerCache TriggerCache { get; init; } = null!;
    public NpcReadAhead? ReadAhead { get; init; }
    public Factory FieldFactory { get; init; } = null!;
    public IGraphicsContext DebugGraphicsContext { get; init; } = null!;
    private ConstantsTable Constants => ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    public readonly MapMetadata Metadata;
    public MapEntityMetadata Entities { get; init; }
    public Navigation Navigation { get; init; }
    public readonly PerformanceStageManager? PerformanceStage;
    public FieldAccelerationStructure? AccelerationStructure { get; private set; }
    // The map's hidden vibrate groups (shown by an AI's showVibrate, hidden again by hideVibrateAll).
    public AiVibrate Vibrate { get; private set; } = new([]);
    // Microgame 0x0114 (rock-paper-scissors): the pending invites and running games of this field.
    public Maple2.Model.Validators.RpsMatchTable Rps { get; } = new();
    // Microgame 0x0114 (couple dance): the pending invites and running dances of this field.
    public Maple2.Model.Validators.CoupleDanceMatchTable CoupleDance { get; } = new();
    private readonly UgcMapMetadata ugcMetadata;

    internal readonly EventQueue Scheduler;
    internal readonly FieldActor FieldActor;
    private readonly CancellationTokenSource cancel;
    private readonly Thread thread;
    private readonly List<(FieldPacketHandler handler, GameSession session, ByteReader reader)> queuedPackets;
    private bool initialized;

    public bool Disposed { get; private set; }

    private readonly ILogger logger = Log.Logger.ForContext<FieldManager>();

    public ItemDropManager ItemDrop { get; }

    public int MapId { get; init; }
    // The rank duel match this field was made for (Factory.CreateRankDuel); null in every other field.
    public RankDuelField? RankDuel { get; private set; }

    public void StartRankDuel(int matchId, long first, long second, Action<int> onEnd, Action<int>? onObservable = null) {
        RankDuel = new RankDuelField(this, matchId, first, second, Environment.TickCount64, onEnd, onObservable);
    }

    // The home OX quiz event this stadium room was made for (Factory.CreateUgcOxStadium); null in every other field.
    public UgcOxEvent? UgcOx { get; private set; }

    public void SetUgcOx(UgcOxEvent ox) {
        UgcOx = ox;
    }

    // The character whose design lab this room is (Factory.GetDesignLab); 0 in every other field.
    public long DesignLabOwner { get; private set; }

    // The cubes of a design lab room (script and build placed, no items); null in every other field, so no cube goes
    // anywhere else.
    public DesignLabCubes? DesignLabCubes { get; private set; }

    // Who besides the owner may be in a design lab room (its owner's party members); null in every other field.
    public DesignLabGuests? DesignLabGuests { get; private set; }

    public void SetDesignLabOwner(long characterId) {
        DesignLabOwner = characterId;
        if (characterId != 0 && DesignLabCubes == null) {
            DesignLabCubes = new DesignLabCubes(id => ItemMetadata.TryGet(id, out ItemMetadata? metadata) ? metadata : null, packet => Broadcast(packet));
        }
        if (characterId != 0) {
            DesignLabGuests ??= new DesignLabGuests(this);
        }
    }

    // The object id a script's cube packets name: the room's own actor (no player's place sound or guide).
    public int DesignLabActorId => FieldActor?.ObjectId ?? 0;

    // The script host of a design lab room, made by the owner's first script (UgdHandler); null in every other field.
    public DesignLabRoom? DesignLab { get; private set; }

    public DesignLabRoom OpenDesignLab(Func<string, bool> banned) => DesignLab ??= new DesignLabRoom(this, DesignLabOwner, banned);

    // A room where nothing rewards (DesignLabRules.NoRewards): the gates of exp, drops, pickups, conditions, mastery,
    // pet captures, reward contents, nests and the death penalty ask this.
    public bool NoRewards => DesignLabRules.NoRewards(FieldInstance?.Type ?? InstanceType.none);

    // The individual arena match this field was made for (Factory.CreateArena); null in every other field.
    public ArenaMatchField? Arena { get; private set; }

    public void StartArena(int matchId, IndividualArenaTable.Entry arena, IReadOnlyList<long> characters, Action<int> onEnd) {
        Arena = new ArenaMatchField(this, matchId, arena, characters, onEnd);
    }

    // The trigger's PvP zone (set_pvp_zone) while it runs and after (pvp_zone_ended); null before one is set. In a home,
    // the owner's PvP match while it runs (HomeFieldManager.StartPvp).
    public IPvpZoneField? PvpZone { get; protected set; }

    // The World's guild championship match this field was made for (Factory.CreateGuildPvp); null in every other field.
    public GuildPvpFieldMatch? GuildPvp { get; private set; }

    public void SetGuildPvp(GuildPvpFieldMatch match) {
        GuildPvp = match;
    }

    // A PvP zone of the script's type: 1 the Red Arena's face-offs, 2 the free-for-all, 3 Treasure Island's teams, 4 the
    // guild championship's rounds, 5 61000035's one punch round and 6 its item round (both free-for-all zones in their own mode). False for a type the
    // server does not build.
    public bool StartPvpZone(int type, int boxId, int prepareSeconds, int matchSeconds, int additionalEffectId, IReadOnlyList<int> boxIds,
                             Func<int, IEnumerable<FieldPlayer>> playersInBox) {
        ArenaMatchField? arena = Arena;
        Action<IReadOnlyList<long>, int> onEnd = (ranking, winners) => arena?.ZoneEnded(ranking, winners);
        long tick = Environment.TickCount64;
        IPvpZoneField? zone = type switch {
            // The Red Arena's box is its stage (65000001: box 102 around portal 1), empty when the zone starts: the
            // participants wait on the entry grate (box 101). They are every player in the field, and each face-off's
            // fighters are moved onto the stage.
            1 => new RedArenaZoneField(this, boxId, prepareSeconds, matchSeconds, additionalEffectId, () => playersInBox(0), onEnd, tick,
                stage: StagePosition(boxId)),
            2 => new PvpZoneField(this, boxId, prepareSeconds, matchSeconds, additionalEffectId, () => playersInBox(boxId), onEnd, tick,
                waiting: WaitingArea(boxId)),
            5 or 6 => new PvpZoneField(this, boxId, prepareSeconds, matchSeconds, additionalEffectId, () => playersInBox(boxId), onEnd, tick,
                waiting: WaitingArea(boxId), mode: type),
            3 => new TeamZoneField(this, boxId, prepareSeconds, matchSeconds, additionalEffectId, boxIds, playersInBox, onEnd, tick),
            4 => new GuildPvpZoneField(this, boxId, prepareSeconds, matchSeconds, additionalEffectId, boxIds, playersInBox, GuildPvp, tick),
            _ => null,
        };
        if (zone == null) {
            return false;
        }
        PvpZone = zone;
        if (PvpZoneState.StartCountdownSeconds(type, prepareSeconds) is int countdown and > 0) {
            Broadcast(MassiveEventPacket.PvpCountdown(countdown));
        }
        return true;
    }

    // A zone box's stage: the map's portal inside the box (its position and rotation), else the box's center; null
    // without the box.
    private (Vector3 Position, Vector3 Rotation)? StagePosition(int boxId) {
        if (TriggerObjects?.Boxes.TryGetValue(boxId, out TriggerBox? box) != true || box == null) {
            return null;
        }
        FieldPortal? portal = fieldPortals?.Values.Where(entry => box.Contains(entry.Value.Position))
            .OrderBy(entry => entry.Value.Id).FirstOrDefault();
        return StageSpotOf(box.Metadata, portal?.Value.Position, portal?.Value.Rotation ?? Vector3.Zero);
    }

    // The stage's spot: the portal's ground position at the box's centre height (65000001's portal 1 lies under the
    // stage floor, 2875 against the floor's 3300, so its own height could put a fighter under the stage; the box's
    // centre, 3350, is just above the floor, which the client falls onto). The box's centre without a portal.
    public static (Vector3 Position, Vector3 Rotation) StageSpotOf(Ms2TriggerBox box, Vector3? portal, Vector3 rotation) {
        return portal is { } position ? (position with { Z = box.Position.Z }, rotation) : (box.Position, Vector3.Zero);
    }

    // A spot on the floor: the nearest navmesh point to the position, else the position itself (a map portal's spot,
    // which a portal move lands on anyway).
    public Vector3 StageSpot(Vector3 position) {
        return Navigation != null && FindNearestPoly(position, out long nearestRef, out RcVec3f point) && nearestRef != 0
            ? DotRecastHelper.FromNavMeshSpace(point)
            : position;
    }

    // A free-for-all zone's waiting area: the smallest trigger box but the zone's own that holds the map's player spawn
    // (65000002: box 102, the platform above the mine, while the zone's box 101 is the whole map), and the anchor of its
    // floor: the map's portal inside the zone's box outside the waiting box (65000002: portal 2 on the mine's floor).
    // Null without both.
    private (TriggerBox Box, Vector3 Floor)? WaitingArea(int zoneBoxId) {
        if (TriggerObjects?.Boxes.TryGetValue(zoneBoxId, out TriggerBox? zone) != true || zone == null || fieldPlayerSpawnPoints == null) {
            return null;
        }
        List<Vector3> spawns = fieldPlayerSpawnPoints.Values.Select(spawn => spawn.Position).ToList();
        TriggerBox? waiting = TriggerObjects.Boxes.Values
            .Where(box => box.Id != zoneBoxId && spawns.Any(spawn => box.Contains(spawn)))
            .OrderBy(box => box.Metadata.Dimensions.X * box.Metadata.Dimensions.Y * box.Metadata.Dimensions.Z)
            .FirstOrDefault();
        FieldPortal? floor = waiting == null ? null : fieldPortals?.Values
            .Where(portal => zone.Contains(portal.Value.Position) && !waiting.Contains(portal.Value.Position))
            .OrderBy(portal => portal.Value.Id).FirstOrDefault();
        return waiting != null && floor != null ? (waiting, floor.Value.Position) : null;
    }

    // A random floor spot within radius of a point (the navmesh), the point itself without one.
    public Vector3 FloorSpotAround(Vector3 point, int radius) {
        if (Navigation == null || !FindNearestPoly(point, out long nearestRef, out RcVec3f start) || nearestRef == 0) {
            return point;
        }
        float distance = radius * DotRecastHelper.MapRotation.GetRightAxis().Length(); // to navmesh space
        DtStatus status = Navigation.Crowd.GetNavMeshQuery().FindRandomPointAroundCircle(nearestRef, start, distance,
            Navigation.Crowd.GetFilter(0), new RcRand(), out _, out RcVec3f randomPoint);
        return status.Failed() ? DotRecastHelper.FromNavMeshSpace(start) : DotRecastHelper.FromNavMeshSpace(randomPoint);
    }

    // The Maple Survival game of a survival map (CreateFieldGame MapleSurvival); null before one is made.
    public SurvivalGameField? Survival { get; private set; }

    public void StartSurvival() {
        Survival = new SurvivalGameField(this, Players.Values);
    }

    // The BonusGame notice wins the bonus_game_reward trigger condition waits for.
    public BonusGameWins BonusGameWins { get; } = new();

    // The Hide and Seek game of a hide-and-seek map (CreateFieldGame HideAndSeek); null before one is made.
    public HideAndSeekField? HideAndSeek { get; private set; }

    public void StartHideAndSeek(int triggerId) {
        // A new game (the script's reset) takes back what the old one gave the players still here.
        HideAndSeek?.Close();
        HideAndSeek = new HideAndSeekField(this, triggerId);
    }

    // The guild vs game of a guild vs game map (CreateFieldGame GuildVsGame, or its first arrival); null before.
    public GuildVsGameField? GuildVsGame { get; private set; }

    public GuildVsGameField StartGuildVsGame() {
        return GuildVsGame ??= new GuildVsGameField(this);
    }

    // Whether a player's hostile skills reach another player here: the rank duel's fight, the PvP zone's or the
    // survival game's, a Hide and Seek seeker's on a hider, or the open PvP of a pk field. On a pk field the client's
    // rule (pc.cpp:3112) also vetoes any of them: no one is hostile to themselves, to a party member, or when either
    // side holds a pvpOnOff buff. Under KR that covers the survival game on the Mushtopia maps.
    public bool PlayerHostile(FieldPlayer caster, FieldPlayer target) {
        bool pk = PkField;
        if (pk && !PkFieldRules.Hostile(caster == target, caster.Session.Party.Id, target.Session.Party.Id,
                caster.Buffs.PvpOnOff, target.Buffs.PvpOnOff)) {
            return false;
        }
        return RankDuel?.Hostile(caster, target) == true || PvpZone?.Hostile(caster, target) == true || Survival?.Hostile(caster, target) == true
               || HideAndSeek?.Hostile(caster, target) == true || (pk && !FieldGameRuns);
    }

    private bool PkField => Metadata.Property?.PkMode == true;

    // A pk field's open PvP past the vetoes above (PkFieldRules: the party ids and the buff sums the buff managers
    // keep, so a hit reads one bool). Under KR the pk fields are 03000059, Mushtopia (82000000, 82000001, 82000006,
    // 82000012) and test maps. Chosen here: while a field game runs (a PvP zone, survival, rank duel or Hide and Seek)
    // only its own rule makes players hostile, so the survival game's fallen players and onlookers stay out of it;
    // the client's rule takes no field game into account.
    private bool FieldGameRuns => PvpZone != null || Survival != null || RankDuel != null || HideAndSeek != null;

    // A player killed another on a pk field outside the field's games (a PvP zone, survival, rank duel or Hide and
    // Seek count their own kills): shadow_world_kill for the killer and shadow_world_die for the victim (trophies
    // 21300001 and 21300002), and the kill log: the field gets mode 0 (killer and victim names). The client prints
    // the killer's and the victim's chat line itself from mode 0 (UIPvPKillLogDialog::AddKill, strings 0x973 and
    // 0x972), so no mode 1 notice is sent for the kill itself (it doubled the line).
    // Mode 1 is the streak notice: the client shows its text as a system notice with the System_KillSlayer sound
    // (CSceneStateGame::OnPlayerKillNotice), and the strings s_shadowworld_player_kill_slayer ("{0} is on a streak")
    // and _ruler ("{0}, conqueror of the shadow world", client ids 2411 and 2412) are used by no client code, so the
    // server sends them, with the counts of the server constants userKillSlayerCount (5) and userKillRulerCount (10).
    // Chosen here, as the free-for-all's slayer and ruler (PvpZoneState): the streak is the killer's pk kills since
    // its last death in the field, the notice goes to the field when the streak reaches a count (the ruler first),
    // the killer's name is the argument; userKillDuration (10000) is not used (nothing says what it times).
    public bool PkKill(FieldPlayer killer, FieldPlayer victim) {
        if (!PkField || killer == victim || FieldGameRuns) {
            return false;
        }
        string killerName = killer.Value.Character.Name;
        string victimName = victim.Value.Character.Name;
        killer.Session.ConditionUpdate(ConditionType.shadow_world_kill);
        victim.Session.ConditionUpdate(ConditionType.shadow_world_die);
        Broadcast(PlayerKillNoticePacket.Kill(killerName, victimName));
        // The streak notices are the shadow world's (s_shadowworld_*): only on a field of that continent.
        if (Metadata.Property.Continent == Continent.ShadowWorld) {
            victim.PkStreak = 0;
            // A dead player's dot can still kill (SkillUtils.HoldsFor): its streak ended with its death and starts with
            // the kills after its revive.
            if (killer.IsDead) {
                return true;
            }
            killer.PkStreak++;
            if (PkStreakNotice(killer.PkStreak, killer.Session.ServerTableMetadata.ConstantsTable) is { } notice) {
                Broadcast(PlayerKillNoticePacket.Notice(new InterfaceText(notice, killerName)));
            }
        }
        return true;
    }

    public static StringCode? PkStreakNotice(int streak, ConstantsTable constants) {
        if (constants.userKillRulerCount > 0 && streak == constants.userKillRulerCount) {
            return StringCode.s_shadowworld_player_kill_ruler;
        }
        if (constants.userKillSlayerCount > 0 && streak == constants.userKillSlayerCount) {
            return StringCode.s_shadowworld_player_kill_slayer;
        }
        return null;
    }
    public int RoomId { get; init; }
    public int DungeonId { get; init; }
    public int Size { get; init; }
    // Default, Dungeon for a dungeon room's field, Random for a random room portal's room (FieldEnterPacket sends it:
    // the client refuses a channel change and an OpenMassive portal outside a Default field).
    public FieldType FieldType { get; internal set; }
    public InstanceFieldMetadata FieldInstance { get; private set; }
    public readonly AiManager Ai;
    public IFieldRenderer? DebugRenderer { get; private set; }

    public FieldManager(MapMetadata metadata, UgcMapMetadata ugcMetadata, MapEntityMetadata entities, NpcMetadataStorage npcMetadata, long ownerId = 0) {
        Metadata = metadata;
        MapId = metadata.Id;
        this.ugcMetadata = ugcMetadata;
        Entities = entities;
        TriggerObjects = new TriggerCollection(entities);

        Scheduler = new EventQueue(logger);
        FieldActor = new FieldActor(this, NextLocalId(), metadata, npcMetadata); // pulls from argument because member NpcMetadata is null here
        cancel = new CancellationTokenSource();
        thread = new Thread(UpdateLoop);
        queuedPackets = new();
        Ai = new AiManager(this);
        RoomId = NextGlobalId();

        FieldInstance = new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0);

        ItemDrop = new ItemDropManager(this);

        Navigation = new Navigation(metadata.XBlock);
        Navigation.StartAgents(entities.Trigger.Agents);

        if (MapId is Constant.PerformanceMapId) {
            PerformanceStage = new PerformanceStageManager(this);
        }

        FieldType = FieldType.Default;
    }

    // Init is separate from constructor to allow properties to be injected first.
    public virtual void Init() {
        if (initialized) {
            return;
        }

        initialized = true;
        FieldTick = Environment.TickCount64;

        if (MapData.TryGet(Metadata.XBlock, out FieldAccelerationStructure? accelerationStructure)) {
            AccelerationStructure = accelerationStructure;
            Navigation.EnableStepLinks(accelerationStructure.Collision);
            Vibrate = new AiVibrate(accelerationStructure.VibrateEntities.ToArray());
        } else {
            Navigation.EnableStepLinks(null);
            logger.Error("Failed to load acceleration structure for map {MapId}", MapId);
        }

        if (ServerTableMetadata.InstanceFieldTable.Entries.TryGetValue(Metadata.Id, out InstanceFieldMetadata? instanceField)) {
            FieldInstance = instanceField;
        }

        if (ugcMetadata.Plots.Count > 0) {
            using GameStorage.Request db = GameStorage.Context();
            foreach (Plot plot in db.LoadPlotsForMap(MapId)) {
                AddLoadedPlot(plot);
            }
        }

        // Create default to place liftable cubes
        if (MapId is not Constant.DefaultHomeMapId) {
            Plots[0] = new Plot(new UgcMapGroup(0,
                0,
                0,
                new UgcMapGroup.Cost(0, 0, 0),
                new UgcMapGroup.Cost(0, 0, 0),
                new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0)));
        }

        AddMapBreakables();
        foreach ((Guid guid, Liftable liftable) in Entities.Liftables) {
            AddLiftable(guid.ToString("N"), liftable);
        }
        foreach ((Guid guid, InteractObject interact) in Entities.Interacts) {
            AddInteract(guid.ToString("N"), interact);
        }

        foreach (SpawnPointNPC spawnPointNpc in Entities.NpcSpawns) {
            AddSpawnPointNpc(spawnPointNpc);
        }
        // Masked npcs no map places stand at their unmasked partner's point (QuestMaskRules.PartnerSpawns).
        TableMetadata.QuestMaskNpcTable.Fields.TryGetValue(MapId, out IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>? questMasks);
        foreach (SpawnPointNPC spawnPointNpc in QuestMaskRules.PartnerSpawns(questMasks, Entities.NpcSpawns, Entities.EventNpcSpawns.Values)) {
            AddSpawnPointNpc(spawnPointNpc);
        }

        foreach (SpawnPointPC spawnPoint in Entities.PlayerSpawns) {
            int fieldId = spawnPoint.SpawnPointId;
            if (fieldPlayerSpawnPoints.ContainsKey(fieldId)) {
                // Duplicate spawn point id (ex. unassigned ID), use next local id
                fieldId = NextLocalId();
            }
            fieldPlayerSpawnPoints[fieldId] = new FieldPlayerSpawnPoint(this, NextLocalId(), spawnPoint, fieldId);
        }

        foreach (TriggerModel trigger in Entities.TriggerModels.Values) {
            AddTrigger(trigger);
        }

        foreach (Portal portal in Entities.Portals.Values) {
            SpawnPortal(portal);
        }

        ReadAhead?.Add(LaterNpcs());
        StartTriggers();

        foreach (MapMetadataSpawn spawn in Metadata.Spawns) {
            if (!Entities.RegionSpawns.TryGetValue(spawn.Id, out Ms2RegionSpawn? regionSpawn)) {
                continue;
            }

            var npcIds = new HashSet<int>();
            foreach (string tag in spawn.Tags) {
                if (NpcMetadata.TryLookupTag(tag, out IReadOnlyCollection<int>? tagNpcIds)) {
                    foreach (int tagNpcId in tagNpcIds) {
                        npcIds.Add(tagNpcId);
                    }
                }
                if (NpcMetadata.TryLookupSubTag(tag, out IReadOnlyCollection<int>? subTagNpcIds)) {
                    foreach (int tagNpcId in subTagNpcIds) {
                        npcIds.Add(tagNpcId);
                    }
                }
            }

            // The bonus map hats of the regions are the timeEventData type 2 portals (UpdateRoomEvents).
            if (npcIds.Count > 0 && spawn.Population > 0) {
                AddMobSpawn(spawn, regionSpawn, npcIds);
            }
        }

        // The npcs a running SpawnNpc game event puts at a region spawn of this field. An event that starts or ends
        // while the field runs is not followed: the field only reads them when it is made.
        foreach (SpawnNpcEvent eventNpc in EventNpcRules.ForField(ServerTableMetadata.GameEventTable.Entries.Values, MapId, DateTime.Now)) {
            if (!Entities.RegionSpawns.TryGetValue(eventNpc.SpawnPointId, out Ms2RegionSpawn? npcSpawn) ||
                !NpcMetadata.TryGet(eventNpc.NpcId, out NpcMetadata? npcMetadata)) {
                logger.Debug("[SpawnNpc] event npc {NpcId} at spawn {SpawnPointId} of {MapId} not found", eventNpc.NpcId, eventNpc.SpawnPointId, MapId);
                continue;
            }

            FieldNpc? fieldNpc = SpawnNpc(npcMetadata, npcSpawn.Position, npcSpawn.Rotation);
            if (fieldNpc != null) {
                fieldNpc.EventShopId = eventNpc.ShopId;
            }
        }

        SpawnBirthdayNpcs(DateTime.Now.DayOfWeek);

        foreach (Ms2RegionSkill regionSkill in Entities.RegionSkills) {
            if (!SkillMetadata.TryGet(regionSkill.SkillId, regionSkill.Level, out SkillMetadata? skill)) {
                continue;
            }

            AddSkill(skill, regionSkill.Interval, regionSkill.Position, regionSkill.Rotation);
        }

        foreach (Ms2CubeSkill cubeSkill in Entities.CubeSkills) {
            if (!SkillMetadata.TryGet(cubeSkill.SkillId, cubeSkill.Level, out SkillMetadata? skill)) {
                continue;
            }

            AddCubeSkill(skill, cubeSkill.Position, cubeSkill.Rotation);
        }

        foreach (BannerTable.Entry entry in TableMetadata.BannerTable.Entries) {
            if (entry.MapId != MapId) {
                continue;
            }

            using GameStorage.Request db = GameStorage.Context();

            FieldUgcBanner ugcBanner = new(this, entry.Id, MapId, db.FindBannerSlotsByBannerId(entry.Id));
            Banners[entry.Id] = ugcBanner;

            lock (ugcBanner.Slots) {
                UgcRules.SetLiveBannerSlot(ugcBanner.Slots, DateTimeOffset.UtcNow, TimeZoneInfo.Local);
            }
        }

        InitWorldChampion();

        Scheduler.Start();
        thread.Start();
        DebugRenderer = DebugGraphicsContext.FieldAdded(this);
    }

    // The npcs that come while the field runs: a trigger's, a point's later ones, a cube's and this map's world bosses.
    // Those of the region spawns are added where their rules pick them (AddMobSpawn).
    internal IEnumerable<int> LaterNpcs() {
        return Entities.EventNpcSpawns.Values.Concat(Entities.NpcSpawns)
            .SelectMany(spawn => spawn is EventSpawnGroupNPC group
                ? group.Groups.SelectMany(entry => entry.NpcIds)
                : spawn.NpcList.Select(entry => entry.NpcId))
            .Concat(Entities.ObjectWeapons.Values.Select(weapon => weapon.SpawnNpcId))
            .Concat(ServerTableMetadata.TimeEventTable.WorldBoss.Values
                .Where(boss => boss.TargetMapIds.Contains(MapId))
                .SelectMany(boss => boss.NpcIds.Take(1)));
    }

    /// <summary>
    /// Generates an ObjectId unique across all map instances.
    /// </summary>
    /// <returns>Returns a globally unique ObjectId</returns>
    public static int NextGlobalId() => Interlocked.Increment(ref _globalIdCounter);

    /// <summary>
    /// Generates an ObjectId unique to this specific map instance.
    /// </summary>
    /// <returns>Returns a local ObjectId</returns>
    private int NextLocalId() => Interlocked.Increment(ref localIdCounter);

    // Use this to keep systems in sync. Do not use Environment.TickCount directly
    public long FieldTick { get; private set; }

    /// <summary>
    /// FieldTick truncated to 32-bit int. Use this when sending tick values to the client or when
    /// int tick values are required (e.g., TimeSync packets, performance stage).
    /// This properly handles overflow to match Environment.TickCount behavior.
    /// </summary>
    public int FieldTickInt => FieldTick.Truncate32();

    // Takes a packet for the next batch. The lock is only held for the list, never while a handler runs: a receive
    // thread does not wait for the field here.
    public void QueuePacket(FieldPacketHandler handler, GameSession session, ByteReader reader) {
        lock (queuedPackets) {
            // A field that has ended handles nothing more.
            if (!packetsEnded) {
                session.QueuedForField.Add(FieldQueueLimit.Size(reader));
                queuedPackets.Add((handler, session, reader));
                return;
            }
        }
        ArrayPool<byte>.Shared.Return(reader.Buffer);
    }

    // The packet waits no more: it was handled or is dropped.
    private static void PacketDone(GameSession session, ByteReader reader) {
        session.QueuedForField.Remove(FieldQueueLimit.Size(reader));
        ArrayPool<byte>.Shared.Return(reader.Buffer);
    }

    // After the field's thread has ended: what still waits is dropped, and what comes later too.
    private void EndPackets() {
        // A field built without its constructor, as the tests make one.
        if (queuedPackets is null) {
            return;
        }
        lock (PacketBatchGate) {
            lock (queuedPackets) {
                packetsEnded = true;
                foreach ((FieldPacketHandler _, GameSession session, ByteReader reader) in queuedPackets) {
                    PacketDone(session, reader);
                }
                queuedPackets.Clear();
            }
        }
    }

    // Held while a batch of packets runs. Made on first use (a field built without its constructor, as the tests make one).
    internal object PacketBatchGate => LazyInitializer.EnsureInitialized(ref packetBatchGate);
    private object? packetBatchGate;
    private bool packetsEnded;
    // A number for each update that runs packets, of all fields (FieldQueueCount.TakeShare).
    private static long packetUpdates;
    private List<(FieldPacketHandler handler, GameSession session, ByteReader reader)>? packetBatch;

    // Runs action between two packet batches: a batch ProcessPackets runs ends first (up to timeout; false then, and
    // action is not run). On the field thread inside a batch it runs at once (the lock is its own).
    internal bool AfterPacketBatch(TimeSpan timeout, Action action) {
        if (!Monitor.TryEnter(PacketBatchGate, timeout)) {
            return false;
        }
        try {
            action();
        } finally {
            Monitor.Exit(PacketBatchGate);
        }
        return true;
    }

    // The look at a save that is written also runs its end and what waited for it (GameSession.SavePending), which may
    // throw. Thrown out of the batch, the next update would handle all of it a second time.
    private bool HoldsPackets(GameSession session) {
        try {
            return session.HoldsPackets();
        } catch (Exception ex) {
            (logger ?? Log.Logger).Error(ex, "The end of a save failed for account ID {AccountId}", session.AccountId);
            return false;
        }
    }

    private void ProcessPackets() {
        lock (PacketBatchGate) {
            List<(FieldPacketHandler handler, GameSession session, ByteReader reader)> batch = packetBatch ??= [];
            // Taken out first: what arrives while the handlers run is for the next batch.
            lock (queuedPackets) {
                batch.AddRange(queuedPackets);
                queuedPackets.Clear();
            }

            List<(FieldPacketHandler handler, GameSession session, ByteReader reader)>? held = null;
            HashSet<GameSession>? waiting = null;
            long update = Interlocked.Increment(ref packetUpdates);
            watch?.Mark("packets");
            foreach ((FieldPacketHandler handler, GameSession session, ByteReader reader) packet in batch) {
                // Its save is being written or the map it moves to is being made: what the player asks next waits for
                // the end, in order, so the field's thread never waits for either itself. And past its share of this
                // update (FieldQueueLimit.PerUpdate), for the next one; not when the player left for another field in this
                // batch: the rest would be handled here beside what that field handles.
                if (waiting?.Contains(packet.session) == true || HoldsPackets(packet.session)
                    || !packet.session.QueuedForField.TakeShare(update) && packet.session.Field == this && PacketBudget.Enforce) {
                    (held ??= []).Add(packet);
                    (waiting ??= []).Add(packet.session);
                    continue;
                }
                try {
                    // A session that made the save of its move: what a later packet gives (an item row is stored at once)
                    // or takes would not be saved, and the next server loads the saved state.
                    if (packet.session.State is SessionState.Disconnected || packet.session.DropsPackets) {
                        continue;
                    }
                    // The copy's buffer is rented and can be longer than the packet: the handler's reader ends at the packet.
                    int length = packet.reader is FieldPacketReader copy ? copy.PacketLength - copy.Position : packet.reader.Available;
                    packet.handler.Handle(packet.session, new BoundedPacketReader(packet.reader, length));
                } catch (PacketOverreadException ex) {
                    if (packet.session.DropLog.ShouldLog(DateTime.UtcNow, out int drops)) {
                        logger.Warning("Dropped packet {OpCode} in {Handler}: read of {Wanted} bytes with {Left} left ({Session}, account {AccountId}, {Drops} dropped since the last line)",
                            $"0x{(ushort) packet.handler.OpCode:X4}", packet.handler.GetType().Name, ex.Wanted, ex.Left, packet.session, packet.session.AccountId, drops);
                    }
                } catch (Exception ex) {
                    if (ex is IndexOutOfRangeException) {
                        logger.Error("Error processing packet {OpCode} for account ID {AccountId}. Packet: {Packet}", packet.handler.OpCode, packet.session.AccountId, packet.ToString());
                    } else {
                        logger.Error(ex, "Error processing handler {Handler} for account ID {AccountId}. Packet: {Packet}", packet.handler.OpCode, packet.session.AccountId, packet.ToString());
                    }
                } finally {
                    PacketDone(packet.session, packet.reader);
                    watch?.Mark(packet.handler.GetType().Name);
                }
            }

            batch.Clear();
            if (held != null) {
                // Before what came meanwhile.
                lock (queuedPackets) {
                    queuedPackets.InsertRange(0, held);
                }
            }
        }
    }

    private void UpdateLoop() {
        // The World calls this thread makes get the field's short deadline (WorldCallDeadline).
        WorldCallDeadline.MarkFieldThread();
        watch = FieldUpdateWatch.Create();
        // In a dump, a debugger or top -H each field's thread says whose it is.
        Thread.CurrentThread.Name = $"Field {MapId}";
        while (!cancel.IsCancellationRequested) {
            if (!(DebugRenderer?.IsActive ?? false)) {
                RunUpdate();
            }

            // Environment.TickCount has ~16ms precision so sleep until next update
            Thread.Sleep(15);
        }
    }

    private DropLogLimiter? updateErrorLog;
    // Only the loop has one, and only with its setting (FieldUpdateWatch).
    private FieldUpdateWatch? watch;

    // One update of the loop. A throw (a trigger, the field's own steps) is logged and the loop goes on: uncaught, it
    // ended the field's thread and, as an unhandled exception on a thread of its own, the whole channel process. An
    // entity's own throw is caught per entity (UpdateEach). The log is limited (a thrower that fails every tick
    // logs its first lines, then one line a minute with the count).
    internal void RunUpdate() {
        watch?.Begin();
        SendHold.Begin(); // each player's packets of this update go out together
        try {
            Update();
        } catch (Exception ex) {
            DropLogLimiter limiter = LazyInitializer.EnsureInitialized(ref updateErrorLog);
            if (limiter.ShouldLog(DateTime.UtcNow, out int count)) {
                (logger ?? Log.Logger).Error(ex, "Field update failed MapId={MapId} RoomId={RoomId} ({Count} since the last line)", MapId, RoomId, count);
            }
        } finally {
            SendHold.End();
        }
        if (watch?.End() is { } slow) {
            (logger ?? Log.Logger).Warning("Slow field update MapId={MapId} RoomId={RoomId} Players={Players}: {What}", MapId, RoomId, Players.Count, slow);
        }
    }

    // Changes a World call (a gRPC thread) makes to the field's state, run by the field's own thread at the start of
    // its next update, with or without players: the Scheduler runs only while the field has players, and its state
    // (the plots' cubes, the navigation crowd, the NPCs) is not safe to change from another thread.
    private ConcurrentQueue<Action>? fieldActions;
    // Made on first use (a field a test made without its constructor has it too).
    private ConcurrentQueue<Action> FieldActions => LazyInitializer.EnsureInitialized(ref fieldActions);

    public void RunOnField(Action action) => FieldActions.Enqueue(action);

    // The caller is the field's own thread.
    internal bool OnFieldThread => thread != null && Thread.CurrentThread == thread;
    // The field's loop runs, so an action RunOnField queues will be run.
    internal bool LoopRuns => thread is { IsAlive: true } && cancel is { IsCancellationRequested: false };

    // A close waited its whole time for this thread (RunOnFieldAndWait): later closes on the field go on beside it at
    // once (a server stop closes its sessions one by one) until the loop runs its actions again.
    private volatile bool stuck;
    // Short steps of the waits for the field's thread, which recheck that it will still come.
    private static readonly TimeSpan ThreadWaitStep = TimeSpan.FromMilliseconds(50);

    // Runs action on the field's thread at the start of its next update, so after the packet batch and the update that
    // run now, and waits for it up to timeout. Runs it at once on the field's thread itself, or when the loop does not
    // run (a field being disposed; true). It runs action on this thread instead, false returned, when the thread will
    // not take it: past timeout (a handler stuck there), the field marked stuck by an earlier wait, or the loop
    // stopping meanwhile (true then); the queued one then does nothing.
    // A throw of action is thrown here.
    internal bool RunOnFieldAndWait(TimeSpan timeout, Action action) {
        if (OnFieldThread || !LoopRuns) {
            action();
            return true;
        }
        if (stuck) {
            action();
            return false;
        }

        int claimed = 0;
        var done = new ManualResetEventSlim();
        ExceptionDispatchInfo? error = null;
        RunOnField(() => {
            if (Interlocked.Exchange(ref claimed, 1) != 0) {
                return;
            }
            try {
                action();
            } catch (Exception ex) {
                error = ExceptionDispatchInfo.Capture(ex);
            } finally {
                done.Set();
            }
        });

        long end = Environment.TickCount64 + (long) timeout.TotalMilliseconds;
        try {
            while (!done.Wait(ThreadWaitStep)) {
                bool expired = Environment.TickCount64 >= end;
                bool stopped = !LoopRuns;
                if (!expired && !stopped) {
                    continue;
                }
                if (Interlocked.Exchange(ref claimed, 1) == 0) {
                    if (expired) {
                        stuck = true;
                    }
                    action();
                    return stopped && !expired;
                }
                done.Wait(); // the field thread took it just now: it ends first
                break;
            }
        } finally {
            done.Dispose(); // set, or never to be: the queued one does nothing once claimed here
        }
        error?.Throw();
        return true;
    }

    // Each action logged on a throw; the others still run.
    internal void RunFieldActions() {
        stuck = false;
        while (FieldActions.TryDequeue(out Action? action)) {
            try {
                action();
            } catch (Exception ex) {
                (logger ?? Log.Logger).Error(ex, "Field action failed MapId={MapId} RoomId={RoomId}", MapId, RoomId);
            }
        }
    }

    public void Update() {
        RunFieldActions();
        watch?.Mark("actions");
        ProcessPackets();
        watch?.Mark("packets");

        if (Players.IsEmpty) {
            return;
        }

        Scheduler.InvokeAll();
        watch?.Mark("scheduler");

        FieldTick = Environment.TickCount64;
        FieldTrigger.UpdateAll(fieldTriggers.Values, FieldTick);
        watch?.Mark("triggers");

        UpdateEach(Players.Values);
        watch?.Mark("players");
        UpdateEach(Npcs.Values);
        UpdateEach(Mobs.Values);
        UpdateEach(Pets.Values);
        watch?.Mark("npcs");
        UpdateEach(fieldBreakables.Values);
        UpdateEach(fieldLiftables.Values);
        UpdateEach(fieldInteracts.Values);
        UpdateEach(fieldFunctionInteracts.Values);
        UpdateEach(fieldAdBalloons.Values);
        UpdateChests(FieldTick);
        UpdateInteractEvents(DateTime.Now);
        UpdateTriggerEvents(DateTime.Now);
        UpdateRoomEvents(DateTime.Now);
        UpdateEach(hongBaos.Values);
        UpdateEach(fieldItems.Values);
        UpdateEach(fieldMobSpawns.Values);
        UpdateEach(fieldSpawnPointNpcs.Values);
        UpdateEach(fieldSkills.Values);
        UpdateEach(cubeSkills.Values);
        UpdateHomeTraps();
        UpdateEach(fieldPortals.Values);
        UpdateEach(fieldReactors.Values);
        UpdateBanners();
        ExpireMicrogames();

        UpdateRoomTimer(FieldTick);
        PerformanceStage?.Update();
        RankDuel?.Update(FieldTick);
        PvpZone?.Update(FieldTick);
        Survival?.Update(FieldTick);
        HideAndSeek?.Update(FieldTick);
        DesignLabGuests?.Update();
        DesignLab?.Update();
        (Widgets.GetValueOrDefault("RainbowMonster") as RainbowMonsterWidget)?.Update(FieldTick);
        watch?.Mark("objects");
    }

    private DropLogLimiter? entityErrorLog;

    // Updates each entity on its own: one that throws is logged (limited like the field's own failures) and, for an
    // npc, its running tasks are dropped; the entities after it still update in this tick.
    protected internal void UpdateEach<T>(ICollection<T> entities) where T : IUpdatable {
        foreach (T entity in entities) {
            try {
                entity.Update(FieldTick);
            } catch (Exception ex) {
                EntityUpdateFailed(entity, ex);
            }
        }
    }

    private void EntityUpdateFailed(IUpdatable entity, Exception ex) {
        DropLogLimiter limiter = LazyInitializer.EnsureInitialized(ref entityErrorLog);
        bool logged = limiter.ShouldLog(DateTime.UtcNow, out int count);
        if (logged) {
            int objectId = entity switch {
                IFieldObject fieldObject => fieldObject.ObjectId,
                FieldReactor reactor => reactor.ObjectId,
                _ => 0,
            };
            int npcId = (entity as FieldNpc)?.Value?.Id ?? 0;
            (logger ?? Log.Logger).Error(ex, "Entity update failed {Type} ObjectId={ObjectId} NpcId={NpcId} MapId={MapId} RoomId={RoomId} ({Count} since the last line)",
                entity.GetType().Name, objectId, npcId, MapId, RoomId, count);
        }
        // A dead npc keeps its dead state; only a live one is put back to idle.
        if (entity is FieldNpc { IsDead: false } npc) {
            try {
                npc.MovementState?.ResetTasks();
            } catch (Exception) when (!logged) {
                // Held back with the throw it follows (the same limit).
            } catch (Exception resetEx) {
                (logger ?? Log.Logger).Debug(resetEx, "Npc task reset failed ObjectId={ObjectId}", npc.ObjectId);
            }
        }
    }

    // A home's trap cubes and the npcs of its cubes.
    protected virtual void UpdateHomeTraps() { }

    protected virtual void UpdateRoomTimer(long tickCount) => RoomTimer?.Update(tickCount);

    // A player that holds on to an npc (state 32 naming the npc) sits on the npc's hold node (StateHold, stateholddata.cpp:204-245):
    // the position it syncs is the node's world position, which a carry can take out of the map's box. That position is
    // not the player's own move, so it is neither a fall nor a return. A hold on a player or a mount follows a holder
    // that is checked itself, and any other state is checked as before. The npc must be alive: a client whose hold target
    // is dead leaves the hold (StateHold::vfunc_3, stateholddata.cpp, IsDead -> fallback state) and a hold never starts on a
    // dead actor (WorldService::FindNearestActor, worldservice_1.cpp:5143), while a dead npc stays in the field until removed.
    public bool IsHeldOnNpc(FieldPlayer player) => player.State == ActorState.Hold && LivingNpc(player.StateActorId) != null;

    public FieldNpc? LivingNpc(int objectId) {
        return objectId != 0 && (Npcs.TryGetValue(objectId, out FieldNpc? npc) || Mobs.TryGetValue(objectId, out npc)) && !npc.IsDead ? npc : null;
    }

    // The skills that push or pull the players near them.
    public ForceZones ForceZones => LazyInitializer.EnsureInitialized(ref forceZones);
    private ForceZones? forceZones;

    // How fast the map object goes that the client says it stands on; 0 for one the map does not have there.
    public float ObjectSpeed(StateSync sync) =>
        sync.Flag5Unknown2 is { Length: > 0 } name && fieldBreakables.TryGetValue(name, out FieldBreakable? stood)
        && !MoveRules.TooFar(stood.Value.Position, sync.Position, Math.Abs(stood.Value.MoveDistance) + MoveRules.LongStep)
            ? MoveRules.ObjectSpeed(stood.Value.MoveDistance, stood.Value.MoveDuration, stood.Value.MoveRoundType) : 0;

    // Whether a place lies farther outside the map's box than any place of a map (MoveRules.FarOutside), to a side or above;
    // below it a player falls, and is returned (EnsurePlayerPosition).
    public bool FarOutside(Vector3 position) {
        if (Entities.BoundingBox.Polygon is not { } box) {
            return false;
        }
        Maple2.Tools.Collision.Range x = box.AxisProjection(Vector2.UnitX), y = box.AxisProjection(Vector2.UnitY);
        float side = Math.Max(Math.Max(x.Min - position.X, position.X - x.Max), Math.Max(y.Min - position.Y, position.Y - y.Max));
        return !(Math.Max(side, position.Z - Entities.BoundingBox.Height.Max) <= MoveRules.FarOutside);
    }

    // Whether a wall of the map's collision stands between two places, at the height of a player's body.
    public bool WallBetween(Vector3 from, Vector3 to) =>
        Navigation?.Collision is { IsEmpty: false } collision && collision.Blocked(from, to, radius: 10, bodyHeight: 100, step: 50, out _);

    public void EnsurePlayerPosition(FieldPlayer player) {
        // A rank duel onlooker is put at the zero point by its own client on Pvp 0x13 false
        // (CPvpRankDuelComponent, SetPosition(Point3::ZERO) with state flag 1): that is where it watches from, not a fall.
        bool inBox = Entities.BoundingBox.Contains(player.Position, 0.001f);
        if (inBox) {
            player.FallReturnSent = false;
        }
        if (inBox || IsHeldOnNpc(player) || IsOnlooker(player)) {
            return;
        }

        if (Maple2.Model.Validators.FallDamageRules.OutOfBoundsHurts(Metadata.Limit.FallDamage)) {
            player.FallDamage(Constants.FallBoundingAddedDistance);
        }
        Vector3 back = player.LastGroundPosition.Align() + new Vector3(0, 0, 150f);
        // The last ground is the last fall return cube the client reported standing on (never a point of the fall). It is
        // used when it is inside the box and on the navigation mesh, and only once until the client stands on a fall
        // return cube again: a floor a trigger hid after that (a collapsing floor) would otherwise take the player back
        // into the same fall, with fall damage, on every return. A spent last ground leaves the nearest safe zone, else a
        // player spawn. A sync still outside the box right after the return is from before the move and gets the same
        // return again.
        bool lastGroundUsable = Entities.BoundingBox.Contains(player.LastGroundPosition, 0.001f) && ValidPosition(back)
            && (!player.LastGroundSpent || player.FallReturnSent);
        Ms2SafeZone? zone = SafeZoneRules.FallReturnZone(Entities.SafeZones, player.LastGroundPosition, lastGroundUsable, player.Position, ValidPosition);
        if (zone != null) {
            player.MoveToPosition(zone.Position, zone.Rotation);
            return;
        }
        // No ground and no safe zone (most maps have none): the field's player spawn. The return to the zero point did
        // not move a player who never stood on this field, who then fell for ever (riyukuro/MS2Godot#214).
        if ((player.LastGroundPosition == Vector3.Zero || !lastGroundUsable) && TryGetPlayerSpawn(-1, out FieldPlayerSpawnPoint? spawn)) {
            // A spawn is a data entry point, placed without a navigation mesh check as field entry does (a spawn over
            // water, or one a little above its floor). A spawn with no floor under it inside the box goes through the
            // mesh check, so it cannot drop the player into a new fall on every sync.
            if (FloorInBox(spawn.Position)) {
                player.PlaceAt(spawn.Position, spawn.Rotation);
            } else {
                player.MoveToPosition(spawn.Position, spawn.Rotation);
            }
            return;
        }
        player.MoveToPosition(back, default);
        player.LastGroundSpent = true;
        player.FallReturnSent = true;
    }

    // The point's column has a floor inside the bounding box: the highest floor from half a block above the point down
    // to the box's bottom, with the floor point itself in the box.
    private bool FloorInBox(Vector3 position) {
        float down = position.Z - Entities.BoundingBox.Height.Min;
        return down >= 0
            && Navigation.Collision?.GroundAt(position.X, position.Y, position.Z, Constant.BlockSize / 2, down) is float floor
            && Entities.BoundingBox.Contains(new Vector3(position.X, position.Y, floor), 0.001f);
    }

    public bool ValidPosition(Vector3 position) {
        return FindNearestPoly(position, out long nearestRef, out _) && nearestRef != 0;
    }

    // The floor nearest to the point, within reach (game units across and 100 up or down), that a player at the map's
    // first player spawn can walk to; the point itself when there is none or the map has no player spawn.
    public Vector3 NearestPlayerFloor(Vector3 point, float reach) {
        SpawnPointPC? playerSpawn = Entities.PlayerSpawns.FirstOrDefault();
        if (Navigation == null || playerSpawn == null || !FindNearestPoly(playerSpawn.Position, out long originRef, out _) || originRef == 0) {
            return point;
        }
        var extents = new RcVec3f(reach / 100f, 1f, reach / 100f);
        return AgentNavigation.NearestLinkedPoint(Navigation.Crowd.GetNavMeshQuery(), Navigation.Crowd.GetFilter(0), originRef,
            DotRecastHelper.ToNavMeshSpace(point), extents, out RcVec3f floor)
            ? Navigation.NpcPosition(floor)
            : point;
    }

    public bool FindNearestPoly(Vector3 point, out long nearestRef, out RcVec3f position) {
        if (point.X is float.NaN or float.PositiveInfinity or float.NegativeInfinity || point.Y is float.NaN or float.PositiveInfinity or float.NegativeInfinity || point.Z is float.NaN or float.PositiveInfinity or float.NegativeInfinity) {
            nearestRef = 0;
            position = default;
            logger.Error("Invalid point {Point} in field {MapId}", point, MapId);
            return false;
        }
        RcVec3f pointToNavMesh = DotRecastHelper.ToNavMeshSpace(point);
        return FindNearestPoly(pointToNavMesh, out nearestRef, out position);
    }

    public bool FindNearestPoly(RcVec3f point, out long nearestRef, out RcVec3f position, [CallerMemberName] string caller = "") {
        if (point.X is float.NaN or float.PositiveInfinity or float.NegativeInfinity || point.Y is float.NaN or float.PositiveInfinity or float.NegativeInfinity || point.Z is float.NaN or float.PositiveInfinity or float.NegativeInfinity) {
            nearestRef = 0;
            position = default;
            logger.Error("Invalid point {Point} in field {MapId} called by {Caller}", point, MapId, caller);
            return false;
        }

        DtStatus status = Navigation.Crowd.GetNavMeshQuery().FindNearestPoly(point, AgentNavigation.NearestPolyExtents, Navigation.Crowd.GetFilter(0), out nearestRef, out position, out _);
        if (status.Failed()) {
            logger.Warning("Failed to find nearest poly from position {Source} in field {MapId}", point, MapId);
            return false;
        }

        return true;
    }

    // A random navmesh point within the radius (game units) of the center, reached only over polys linked to the
    // center's own poly (AgentNavigation.RandomPointNear); false when the center is off the mesh.
    public bool RandomPointNear(Vector3 center, float radius, out Vector3 point) {
        point = center;
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z)) {
            return false;
        }
        if (!AgentNavigation.RandomPointNear(Navigation.Crowd.GetNavMeshQuery(), Navigation.Crowd.GetFilter(0),
                DotRecastHelper.ToNavMeshSpace(center), radius / 100f, new RcRand(), out RcVec3f found)) {
            return false;
        }
        point = Navigation.NpcPosition(found);
        return true;
    }

    public bool TryGetPlayerById(long characterId, [NotNullWhen(true)] out FieldPlayer? player) {
        foreach (FieldPlayer fieldPlayer in Players.Values) {
            if (fieldPlayer.Value.Character.Id == characterId) {
                player = fieldPlayer;
                return true;
            }
        }

        player = null;
        return false;
    }

    public bool TryGetActor(int objectId, [NotNullWhen(true)] out IActor? actor) {
        if (Players.TryGetValue(objectId, out FieldPlayer? player)) {
            actor = player;
            return true;
        }

        if (Npcs.TryGetValue(objectId, out FieldNpc? npc)) {
            actor = npc;
            return true;
        }

        if (Mobs.TryGetValue(objectId, out FieldNpc? mob)) {
            actor = mob;
            return true;
        }

        if (Pets.TryGetValue(objectId, out FieldPet? pet)) {
            actor = pet;
            return true;
        }

        actor = null;

        return false;
    }

    public IEnumerable<IActor> GetActorsBySpawnId(int spawnId) {
        foreach (FieldNpc npc in Npcs.Values) {
            if (npc.SpawnPointId == spawnId) {
                yield return npc;
            }
        }

        foreach (FieldNpc mob in Mobs.Values) {
            if (mob.SpawnPointId == spawnId) {
                yield return mob;
            }
        }

        foreach (FieldPet pet in Pets.Values) {
            if (pet.SpawnPointId == spawnId) {
                yield return pet;
            }
        }
    }

    public bool TryGetPlayer(int objectId, [NotNullWhen(true)] out FieldPlayer? player) {
        return Players.TryGetValue(objectId, out player);
    }

    public bool TryGetPlayer(string name, [NotNullWhen(true)] out FieldPlayer? player) {
        player = Players.Values.FirstOrDefault(p => p.Value.Character.Name == name);
        return player != null;
    }

    // Portal id 0 is no portal: an xblock portal without an id is read as id 0, and a portal, a trigger, a quest or a
    // script without a target portal names 0 too. Every caller gets "no such portal" for it, not the field's id-less
    // portal (a hidden marker outside the train in Blaknov No. 1: Cabin, riyukuro/MS2Godot#214). No id-less portal
    // in the data has a target map, so none of them is a portal a player uses.
    public bool TryGetPortal(int portalId, [NotNullWhen(true)] out FieldPortal? portal) {
        if (portalId <= 0) {
            portal = null;
            return false;
        }
        portal = fieldPortals.Values.FirstOrDefault(p => p.Value.Id == portalId);
        return portal != null;
    }

    public bool TryGetPlayerSpawn(int id, [NotNullWhen(true)] out FieldPlayerSpawnPoint? playerSpawnPoint) {
        // Get random spawn point if id is -1
        if (id < 0) {
            List<FieldPlayerSpawnPoint> enabledSpawns = fieldPlayerSpawnPoints.Values.Where(spawn => spawn.Enable).ToList();
            playerSpawnPoint = enabledSpawns.Count > 0 ? enabledSpawns[Random.Shared.Next(enabledSpawns.Count)] : null;
            return playerSpawnPoint != null;
        }
        return fieldPlayerSpawnPoints.TryGetValue(id, out playerSpawnPoint);
    }

    public List<FieldPlayerSpawnPoint> GetPlayerSpawns() {
        return fieldPlayerSpawnPoints.Values.ToList();
    }

    public bool TryGetItem(int objectId, [NotNullWhen(true)] out FieldItem? fieldItem) {
        return fieldItems.TryGetValue(objectId, out fieldItem);
    }

    public bool TryGetBreakable(string entityId, [NotNullWhen(true)] out FieldBreakable? fieldBreakable) {
        return fieldBreakables.TryGetValue(entityId, out fieldBreakable);
    }

    public bool TryGetBreakable(int triggerId, [NotNullWhen(true)] out FieldBreakable? fieldBreakable) {
        return triggerBreakable.TryGetValue(triggerId, out fieldBreakable);
    }

    public bool TryGetLiftable(string entityId, [NotNullWhen(true)] out FieldLiftable? fieldLiftable) {
        return fieldLiftables.TryGetValue(entityId, out fieldLiftable);
    }

    public ICollection<FieldInteract> EnumerateInteract() => fieldInteracts.Values;
    public ICollection<FieldFunctionInteract> EnumerateFunctionInteract() => fieldFunctionInteracts.Values;
    public ICollection<FieldLiftable> EnumerateLiftables() => fieldLiftables.Values;
    public FieldInteract? FindBillboard(long boardUid) {
        return fieldAdBalloons.Values.FirstOrDefault(interact => interact.Object is InteractBillBoardObject billboard && billboard.BoardUid == boardUid);
    }
    public bool TryGetInteract(string entityId, [NotNullWhen(true)] out FieldInteract? fieldInteract) {
        return fieldInteracts.TryGetValue(entityId, out fieldInteract) || fieldAdBalloons.TryGetValue(entityId, out fieldInteract) || fieldChests.TryGetValue(entityId, out fieldInteract);
    }

    public IEnumerable<FieldInteract> GetInteractObjectsBySpawnId(int spawnId) {
        return fieldInteracts.Values.Where(interact => interact.SpawnId == spawnId)
            .Concat(fieldAdBalloons.Values.Where(interact => interact.SpawnId == spawnId))
            .Concat(fieldChests.Values.Where(interact => interact.SpawnId == spawnId));
    }

    public bool UsePortal(GameSession session, int portalId, string password) {
        if (!TryGetPortal(portalId, out FieldPortal? fieldPortal)) {
            return false;
        }
        // A quest's summoned portal is its owner's: only the owner is sent it (PortalPacket.Add to the owner), so no
        // other client has it to use, and another's use took the other player into the quest map and removed the portal.
        if (fieldPortal is FieldQuestPortal questPortal && questPortal.Owner != session.Player) {
            return false;
        }

        // The client never uses a disabled portal (the action key and the mouse pick skip it, actionkeyobject.cpp:887,
        // mouseinteract.cpp:406) and waits for no answer to a portal use, so the use is refused without one. A portal
        // with its own quest mask, or a row in the portal quest mask table, is enabled by the player's quests instead
        // (QuestMaskRules.PortalOpen).
        QuestMaskNpcTable.Mask? tableMask = session.TableMetadata.QuestMaskPortalTable.Find(MapId, portalId);
        if (!QuestMaskRules.PortalOpen(fieldPortal.Value, fieldPortal.Enabled, session.Quest.MaskState, tableMask)) {
            logger.Debug("Refused use of disabled portal {PortalId} by {CharacterId}", portalId, session.CharacterId);
            return false;
        }

        if (!string.IsNullOrEmpty(fieldPortal.Password) && password != fieldPortal.Password) {
            session.Send(NoticePacket.Message(StringCode.s_home_password_mismatch, NoticePacket.Flags.Alert));
            return false;
        }
        // A design lab script's portal: out of the lab or to a cell of the room (DesignLabRoom.UsePortal).
        if (DesignLab?.UsePortal(session, fieldPortal) == true) {
            return true;
        }

        // The client sends no move through a portal into a map whose requireQuest is not rewarded, and waits for no answer.
        // (A field built without the map storage, as in a unit test, has no target map to read.)
        int requireQuest = fieldPortal.Value.TargetMapId != 0 && MapMetadata != null && MapMetadata.TryGet(fieldPortal.Value.TargetMapId, out MapMetadata? targetMap)
            ? targetMap.Limit.RequireQuest : 0;
        if (!FieldEntryRules.PortalQuestAllowed(fieldPortal.Value.Type, fieldPortal.Value.TargetMapId, requireQuest,
                questId => session.Quest.TryGetQuest(questId, out Quest? quest) && quest.State == QuestState.Completed)) {
            logger.Debug("Refused portal {PortalId} into map {MapId} by {CharacterId}: quest {QuestId} not rewarded",
                portalId, fieldPortal.Value.TargetMapId, session.CharacterId, requireQuest);
            return false;
        }

        if (fieldPortal.RandomRoom is { } randomRoom) {
            return UseRoomPortal(session, fieldPortal, randomRoom.MaxUserCount, randomRoom.AutoClosing, randomRoom.DurationTick);
        }
        if (fieldPortal.MassiveMaxCount is { } massiveMaxCount) {
            // A full OpenMassive portal takes nobody more, so it closes; its room has no time limit and goes
            // when it is empty.
            return UseRoomPortal(session, fieldPortal, massiveMaxCount, true, 0);
        }

        // MoveByPortal (same map)
        Portal srcPortal = fieldPortal;
        switch (srcPortal.Type) {
            case PortalType.UgcOx:
                return EnterUgcOx(session);
            case PortalType.InHome:
                Plot? fieldPlot = session.Housing.GetFieldPlot();
                PlotCube? cubePortal = fieldPlot?.Cubes.Values.FirstOrDefault(x => x.Interact?.PortalSettings is not null && x.Interact.PortalSettings.PortalObjectId == fieldPortal.ObjectId);
                if (cubePortal is null) {
                    return false;
                }

                switch (cubePortal.Interact!.PortalSettings!.Destination) {
                    case CubePortalDestination.PortalInHome:
                        PlotCube? destinationCube = fieldPlot?.Cubes.Values.FirstOrDefault(x => x.Interact?.PortalSettings is not null && x.Interact.PortalSettings.PortalName == cubePortal.Interact.PortalSettings.DestinationTarget);
                        if (destinationCube is null) {
                            return false;
                        }

                        // KMS2 turns the player the way the destination cube stands (its yaw, as its portal's in FieldPortal).
                        var facing = new Vector3(0, 0, destinationCube.Rotation);
                        session.Send(PortalPacket.MoveByPortal(session.Player, destinationCube.Position, facing, flyCamera: true));
                        return true;
                    case CubePortalDestination.SelectedMap:
                        session.Migrate(srcPortal.TargetMapId);
                        return true;
                    case CubePortalDestination.FriendHome:
                        Home? home = GetHome(session, fieldPortal);
                        if (home is null) {
                            session.Send(FieldEnterPacket.Error(MigrationError.s_move_err_no_server));
                            return false;
                        }

                        // The same check as a visit-home request: block list, private home, password.
                        if (!HomeEntry.TryEnter(session, home, password ?? string.Empty)) {
                            return false;
                        }

                        session.Migrate(home.Indoor.MapId, home.Indoor.OwnerId);
                        return true;
                }
                return false;
            case PortalType.LeaveDungeon:
                //TODO: Migrate back to original channel
                int leaveTo = session.ReturnMapId();
                session.WhenMapReady(leaveTo, 0, 0, () => session.SendFieldEnter(session.PrepareFieldByPortal(leaveTo)));
                return true;
            case PortalType.DungeonReturnToLobby:
                // The hat realms' leave portals are this type with no target map, in a random room portal's room (the
                // client sends their use like any portal's, PortalAction::UsePortal): there they lead back to the
                // portal's field and spot. Before, the use was refused and the realm could not be left.
                if (PortalRoom && this is not DungeonFieldManager) {
                    session.ReturnField();
                    return true;
                }
                if (this is not DungeonFieldManager dungeonField || dungeonField.Lobby is null) {
                    logger.Warning("DungeonReturnToLobby portal used in non-dungeon map {MapId}", MapId);
                    return false;
                }
                session.SendFieldEnter(session.PrepareFieldByPortal(dungeonField.Lobby.MapId, portalId: 2, roomId: dungeonField.Lobby.RoomId));
                return true;
            case PortalType.FieldToHome:
                // The door of an outdoor plot: the same check as a visit-home request.
                Home? plotHome = GetHome(session, fieldPortal);
                if (plotHome is null) {
                    session.Send(EnterUgcMapPacket.CannotVisitThatCharacterHome());
                    return false;
                }
                if (!HomeEntry.TryEnter(session, plotHome, password ?? string.Empty)) {
                    return false;
                }

                // Made or refused, the move is answered (GameToGame or its error): the portal's own target
                // (the home map, 62000000) is not entered here, which took a refused visitor into their own home.
                session.Migrate(Constant.DefaultHomeMapId, fieldPortal.HomeId);
                return true;
        }

        // A quest's portal is used once. One that leads to another map goes when the move is made (below): a refused
        // move leaves it for another try.
        if (srcPortal.Type == PortalType.Quest && (srcPortal.TargetMapId == MapId || srcPortal.TargetMapId == 0)) {
            RemovePortal(fieldPortal.ObjectId);
        }

        if (srcPortal.TargetMapId == MapId) {
            // Target portal 0 is no portal (TryGetPortal).
            if (TryGetPortal(srcPortal.TargetPortalId, out FieldPortal? dstPortal)) {
                Vector3 position = dstPortal.Position;
                Vector3 rotation = dstPortal.Rotation;

                if (dstPortal.Value.ActionType is PortalActionType.Touch) {
                    // add one blocks or use offset in the direction of front axis
                    float offset = Constant.BlockSize;
                    if (dstPortal.Value.FrontOffset != 0) {
                        offset = dstPortal.Value.FrontOffset;
                    }

                    Vector3 forward = dstPortal.Transform.FrontAxis;

                    position += forward * offset;
                    position = PortalRules.OutOfBox(position, dstPortal.Position, dstPortal.Rotation, dstPortal.Value.Dimension, dstPortal.Value.Offset);
                }
                session.Send(PortalPacket.MoveByPortal(session.Player, position, rotation, flyCamera: true));
            }

            return true;
        }

        if (srcPortal.TargetMapId == 0) {
            // A contents guide portal leads back to where the dispatch into this field came from (LeaveGuideField).
            if (srcPortal.Type == PortalType.ContentsGuide) {
                session.LeaveGuideField();
            } else {
                session.ReturnField();
            }
            return true;
        }

        // A portal to a map with no metadata (KR 2000132's 23120 to 2200002, 3000043's 11 to 3000281) leads nowhere. The
        // client refuses one its own data lacks and sends nothing (PortalAction::FUN_140956370, its box 0x99D), so this
        // is a backstop: a use sent anyway, or a map only the client's data has. No answer; the error answer showed "An
        // unknown error has occurred while moving the server. Code=255". (A field built without the map storage has
        // nothing to look in.)
        if (MapMetadata != null && !MapMetadata.TryGet(srcPortal.TargetMapId, out _)) {
            logger.Warning("Portal {PortalId} of map {FieldMapId} used by {CharacterId}: map {MapId} has no metadata, not moved",
                portalId, MapId, session.CharacterId, srcPortal.TargetMapId);
            return false;
        }

        session.WhenMapReady(srcPortal.TargetMapId, 0, fieldPortal.RoomId, () => MoveThroughPortal(session, fieldPortal));
        return true;
    }

    private void MoveThroughPortal(GameSession session, FieldPortal fieldPortal) {
        Portal srcPortal = fieldPortal;
        // A quest's portal is used once: gone while its map was made.
        if (srcPortal.Type == PortalType.Quest && !fieldPortals.ContainsKey(fieldPortal.ObjectId)) {
            return;
        }

        // The spot the portal was used at is the return field's spot while the player is away (a logout comes back
        // to it); a refused move keeps the one there was.
        Character character = session.Player.Value.Character;
        Vector3 spotBefore = character.ReturnPosition;
        if (FieldEntryRules.KeepsSpotLeaving(MapId, character.ReturnMaps.IsEmpty ? 0 : character.ReturnMaps.Peek(), srcPortal.TargetMapId, srcPortal.ActionType,
                this is DungeonFieldManager)) {
            character.ReturnPosition = session.Player.Position;
        }
        // A portal to a room (a bonus map) leads into that room, not into the map's shared field. The quest "map"
        // condition is counted by the field entry that follows (GameSession.EnterField), not here: a count here
        // too made each move by portal count twice.
        bool entered = session.PrepareFieldByPortal(srcPortal.TargetMapId, portalId: srcPortal.TargetPortalId, roomId: fieldPortal.RoomId);
        void Ended(bool went) {
            if (!entered) {
                character.ReturnPosition = spotBefore;
            }
            // Used up by the move, also by one that goes to another server (no field entered here, the session is leaving).
            if (went && srcPortal.Type == PortalType.Quest) {
                RemovePortal(fieldPortal.ObjectId);
            }
        }
        // The spot stays while the save of a move to another server is written: a second copy stores it too.
        if (entered || !session.WhenMoveEnds(Ended)) {
            Ended(entered || (session.FieldChangeMigrated && session.State is (SessionState.ChangeMap or SessionState.Disconnected)));
        }

        session.SendFieldEnter(entered);
    }

    // The portal's own room is made at the first entry, with durationTick on the clock when above 0; it takes
    // maxUserCount players (0 = no limit), and with autoClosing the portal goes when it is full. An ended room
    // closes its portal.
    // Makes the field of a room portal's room; null = the channel's field factory (a test gives its own field).
    internal Func<int, FieldManager?>? RoomFieldMaker { get; set; }

    // made: the room was asked for already (beside this thread), so one that is not there could not be made.
    private bool UseRoomPortal(GameSession session, FieldPortal fieldPortal, int maxUserCount, bool autoClosing, int durationTick, bool made = false) {
        if (!made && fieldPortal.RoomField == null && !RandomRoomRules.Full(fieldPortal.RoomEntered, maxUserCount)
            && session.WhenMade(fieldPortal, () => MakeRoom(fieldPortal, durationTick), () => {
                if (!fieldPortals.ContainsKey(fieldPortal.ObjectId)) {
                    session.Send(FieldEnterPacket.Error(MigrationError.s_move_err_dungeon_not_exist));
                    return;
                }
                UseRoomPortal(session, fieldPortal, maxUserCount, autoClosing, durationTick, made: true);
            })) {
            return true;
        }

        FieldManager? roomField;
        bool close;
        lock (fieldPortal) {
            if (RandomRoomRules.Full(fieldPortal.RoomEntered, maxUserCount)) {
                session.Send(FieldEnterPacket.Error(MigrationError.s_move_err_member_limit));
                return false;
            }
            if (fieldPortal.RoomField is { Retired: true }) {
                RemovePortal(fieldPortal.ObjectId);
                session.Send(FieldEnterPacket.Error(MigrationError.s_move_err_dungeon_not_exist));
                return false;
            }
            if (fieldPortal.RoomField == null) {
                if (made || MakeRoom(fieldPortal, durationTick) == null) {
                    session.RefuseFieldEnter($"no room for Map:{fieldPortal.Value.TargetMapId} of portal {fieldPortal.Value.Id}");
                    return false;
                }
            }

            roomField = fieldPortal.RoomField;
            fieldPortal.RoomEntered++;
            close = autoClosing && RandomRoomRules.Full(fieldPortal.RoomEntered, maxUserCount);
        }

        // The portal's spot is the return field's spot while the player is in the room, as for a move by portal:
        // leaving the room (its portal, the pause menu, the expired clock) comes back to it.
        Character character = session.Player.Value.Character;
        Vector3 spotBefore = character.ReturnPosition;
        if (roomField.PortalRoom && FieldEntryRules.KeepsSpotLeaving(MapId, character.ReturnMaps.IsEmpty ? 0 : character.ReturnMaps.Peek(),
                roomField.MapId, fieldPortal.Value.ActionType, this is DungeonFieldManager)) {
            character.ReturnPosition = session.Player.Position;
        }
        // The "map" condition is counted by the field entry that follows (GameSession.EnterField).
        bool entered = session.PrepareFieldByPortal(roomField.MapId, roomId: roomField.RoomId);
        if (!entered) {
            character.ReturnPosition = spotBefore;
            lock (fieldPortal) {
                fieldPortal.RoomEntered--;
            }
        } else if (close) {
            // Closed by the entry that filled the room, not before it: a refused one gives its place back.
            RemovePortal(fieldPortal.ObjectId);
        }
        session.SendFieldEnter(entered);
        return entered;
    }

    // The one room of the portal, made by the first who asks. Null: it could not be made.
    private FieldManager? MakeRoom(FieldPortal fieldPortal, int durationTick) {
        lock (fieldPortal.RoomMaking) {
            if (fieldPortal.RoomField != null) {
                return fieldPortal.RoomField;
            }
            FieldManager? created = RoomFieldMaker != null ? RoomFieldMaker(fieldPortal.Value.TargetMapId) : FieldFactory.Create(fieldPortal.Value.TargetMapId);
            if (created == null) {
                return null;
            }
            created.Init();
            if (fieldPortal.RandomRoom != null) {
                // A random room (room_random.xml, FieldType 1 "Random Rooms like Pocket Realms"): left back to the
                // portal's field, and no channel change or OpenMassive portal inside it.
                created.PortalRoom = true;
                created.FieldType = FieldType.Random;
            }
            if (durationTick > 0) {
                created.SetRoomTimer(RoomTimerType.Clock, durationTick);
            }
            fieldPortal.RoomField = created;
            return created;
        }
    }

    // A lifted weapon cube is away until its respawn time: nobody lifts it again before, and a player who enters
    // meanwhile is told (ResponseCube 27).
    private readonly ConcurrentDictionary<Vector3B, long> liftedCubes = new();

    public bool LiftupCube(in Vector3B coordinates, [NotNullWhen(true)] out LiftupWeapon? liftupWeapon, out int respawnTick) {
        respawnTick = 0;
        long now = Environment.TickCount64;
        if (!Entities.ObjectWeapons.TryGetValue(coordinates, out ObjectWeapon? objectWeapon)
            || objectWeapon.ItemIds.Length == 0
            || TriggerObjects?.HidesWeapon(coordinates) == true
            || (liftedCubes.TryGetValue(coordinates, out long until) && LiftupRules.IsAway(until, now))) {
            liftupWeapon = null;
            return false;
        }

        int itemId = objectWeapon.ItemIds[Random.Shared.Next(objectWeapon.ItemIds.Length)];
        if (!ItemMetadata.TryGet(itemId, out ItemMetadata? item) || !(item.Skill?.WeaponId > 0)) {
            liftupWeapon = null;
            return false;
        }

        liftupWeapon = new LiftupWeapon(objectWeapon, itemId, item.Skill.WeaponId, item.Skill.WeaponLevel);
        liftedCubes[coordinates] = now + objectWeapon.RespawnTick;
        respawnTick = LiftupRules.ClientTick(now + objectWeapon.RespawnTick);

        // The cube's npcs (SpawnNpcCount of them) leave after SpawnNpcLifeTick (LiftupRules.SpawnLife).
        if (objectWeapon.SpawnNpcId != 0 && Random.Shared.NextSingle() < objectWeapon.SpawnNpcRate
            && NpcMetadata.TryGet(objectWeapon.SpawnNpcId, out NpcMetadata? metadata)) {
            TimeSpan life = LiftupRules.SpawnLife(objectWeapon.SpawnNpcLifeTick);
            for (int i = 0; i < objectWeapon.SpawnNpcCount; i++) {
                FieldNpc? fieldNpc = SpawnNpc(metadata, objectWeapon.Position, objectWeapon.Rotation);
                if (fieldNpc == null) {
                    continue;
                }
                Broadcast(FieldPacket.AddNpc(fieldNpc));
                Broadcast(ProxyObjectPacket.AddNpc(fieldNpc));
                if (life > TimeSpan.Zero) {
                    RemoveNpc(fieldNpc.ObjectId, life);
                }
            }
        }

        return true;
    }

    // An object's npc spawn on its use (InteractRules.PickSpawn): Count npcs of the picked entry, each at a random
    // spot within its Radius put on the navmesh, or at the object itself with no radius (the survival maps' boat
    // docks stand on water, where the nearest navmesh point is ashore), removed after LifeTime.
    public void SpawnInteractNpcs(FieldInteract interact) {
        InteractObjectMetadataSpawn[] spawns = interact.Value.Spawn;
        if (spawns.Length == 0) {
            return;
        }
        int pick = InteractRules.PickSpawn(spawns.Select(spawn => spawn.Probability).ToArray(), Random.Shared.Next(InteractRules.SpawnRollRange));
        if (pick < 0 || !NpcMetadata.TryGet(spawns[pick].Id, out NpcMetadata? metadata)) {
            return;
        }

        InteractObjectMetadataSpawn picked = spawns[pick];
        for (int i = 0; i < picked.Count; i++) {
            Vector3 position = interact.Position;
            if (picked.Radius > 0) {
                position = StageSpot(AiSummon.Position(interact.Position, Vector3.Zero, Vector3.Zero, new Vector3(picked.Radius, picked.Radius, 0), Random.Shared));
            }
            FieldNpc? fieldNpc = SpawnNpc(metadata, position, interact.Rotation);
            if (fieldNpc == null) {
                continue;
            }
            Broadcast(FieldPacket.AddNpc(fieldNpc));
            Broadcast(ProxyObjectPacket.AddNpc(fieldNpc));
            fieldNpc.Update(Environment.TickCount64);

            TimeSpan lifeTime = AiSummon.LifeTime(picked.LifeTime);
            if (lifeTime > TimeSpan.Zero) {
                RemoveNpc(fieldNpc.ObjectId, lifeTime);
            }
        }
    }

    // moves: the players to send (patrol_condition_user); null sends every player.
    public void MovePlayerAlongPath(string pathName, Func<FieldPlayer, bool>? moves = null) {
        MS2PatrolData? patrolData = Entities.Patrols.FirstOrDefault(p => p.Name == pathName);
        if (patrolData is null) {
            return;
        }

        foreach (FieldPlayer player in Players.Values) {
            if (moves != null && !moves(player)) {
                continue;
            }
            if (!NpcMetadata.TryGet(Constant.DummyNpc(player.Value.Character.Gender), out NpcMetadata? npcMetadata)) {
                continue;
            }

            FieldNpc? dummyNpc = SpawnNpc(npcMetadata, player.Position, player.Rotation);
            if (dummyNpc is null) {
                continue;
            }
            Broadcast(FieldPacket.AddNpc(dummyNpc));
            Broadcast(ProxyObjectPacket.AddNpc(dummyNpc));

            dummyNpc.SetPatrolData(patrolData);
            dummyNpc.MovementState.CleanupPatrolData(player);
            player.ServerLeads(dummyNpc);
            player.Session.Send(FollowNpcPacket.FollowNpc(dummyNpc.ObjectId));
        }
    }

    // An npc's attack that breaks (BrokenOffence above 0) shakes or breaks the vibrate objects its area meets. The
    // client sends Vibrate only for its own player's tags (CMagic::FUN_141462490 adds a tag only for MyPC or the
    // rider of its ridee, magicdata.cpp:1592-1624), so an npc's are the server's to send: the official server sends
    // one packet per object the attack's box meets, at the caster's position, at the attack point (Pamokan's
    // 50100869 in Ignicore, 02000317). Whether the object breaks is the client's (its defence against the offence); a
    // broken one is sent nothing until it stands again (TakesVibrate). sent, when given, keeps the objects sent to, so
    // the cast's flying shots (VibrateSweep) send them nothing more.
    public void VibrateAttack(SkillRecord cast, in Maple2.Tools.Collision.Prism area, HashSet<int>? sent = null) {
        if (cast.Attack.Range.Type == SkillRegion.None || BreakingShapes(cast.Attack) is not { Length: > 0 } shapes) {
            return;
        }
        ReadOnlySpan<FieldVibrateEntity> vibrates = AccelerationStructure!.VibrateEntities;
        var bounded = new VibrateRules.Area(area);
        Vector3 position = cast.Caster.Position;
        for (int i = 0; i < shapes.Length; i++) {
            if (VibrateRules.Meets(shapes[i], bounded) && TakesVibrate(vibrates[i], cast.Attack.BrokenOffence)) {
                sent?.Add(i);
                Broadcast(VibratePacket.Attack(vibrates[i].Id.Id, cast, position));
            }
        }
    }

    // A swept shot's step (SkillState.Fire): the objects its box meets, each once per shot (sent keeps them), at the
    // caster's position as it is then. The official server sends an npc shot's packets over its flight, one cast uid,
    // the caster's position moving with the caster (60016031 over 3 s, 50100505 over 4 s).
    public void VibrateSweep(SkillRecord shot, in Maple2.Tools.Collision.Prism box, ref HashSet<int>? sent) {
        if (BreakingShapes(shot.Attack) is not { Length: > 0 } shapes) {
            return;
        }
        ReadOnlySpan<FieldVibrateEntity> vibrates = AccelerationStructure!.VibrateEntities;
        var bounded = new VibrateRules.Area(box);
        Vector3 position = shot.Caster.Position;
        for (int i = 0; i < shapes.Length; i++) {
            if (VibrateRules.Meets(shapes[i], bounded) && sent?.Contains(i) != true && TakesVibrate(vibrates[i], shot.Attack.BrokenOffence)) {
                (sent ??= []).Add(i);
                Broadcast(VibratePacket.Attack(vibrates[i].Id.Id, shot, position));
            }
        }
    }

    // A region skill's attack (FieldSkill.Fire): the objects any of its cells' areas meets, each once per attack, as
    // the region's DamageRecord names it (no cast uid, the region's position). A player's region the client tags
    // itself (VibrateHandler), so only an npc's or the map's is sent here.
    public void VibrateRegion(DamageRecord damage, ReadOnlySpan<Maple2.Tools.Collision.Prism> areas) {
        if (damage.AttackMetadata.Range.Type == SkillRegion.None || BreakingShapes(damage.AttackMetadata) is not { Length: > 0 } shapes) {
            return;
        }
        ReadOnlySpan<FieldVibrateEntity> vibrates = AccelerationStructure!.VibrateEntities;
        Span<bool> met = shapes.Length <= 1024 ? stackalloc bool[shapes.Length] : new bool[shapes.Length];
        foreach (Maple2.Tools.Collision.Prism area in areas) {
            var bounded = new VibrateRules.Area(area);
            for (int i = 0; i < shapes.Length; i++) {
                if (!met[i] && VibrateRules.Meets(shapes[i], bounded)) {
                    met[i] = true;
                }
            }
        }
        for (int i = 0; i < shapes.Length; i++) {
            if (met[i] && TakesVibrate(vibrates[i], damage.AttackMetadata.BrokenOffence)) {
                Broadcast(VibratePacket.Attack(vibrates[i].Id.Id, damage));
            }
        }
    }

    // Whether the server sends the object a Vibrate now: it is shown and not broken (AiVibrate.IsBroken; the official
    // server sends a broken object nothing until it stands again). The one it sends records the break, if it breaks it.
    private bool TakesVibrate(FieldVibrateEntity vibrate, int offence) {
        if (Vibrate.IsHidden(vibrate.Id.Id) || Vibrate.IsBroken(vibrate.Id.Id, FieldTick)) {
            return false;
        }
        Vibrate.Hit(vibrate, offence, FieldTick);
        return true;
    }

    // Whether the attack can break any of the map's vibrate objects: it breaks (BrokenOffence above 0) and the map
    // has objects.
    public bool BreaksAny(SkillMetadataAttack attack) => BreakingShapes(attack) is { Length: > 0 };

    // The map's vibrate object shapes when the attack breaks (BrokenOffence above 0) and the map has any.
    private VibrateRules.ObjectShape[]? BreakingShapes(SkillMetadataAttack attack) {
        if (attack.BrokenOffence <= 0 || AccelerationStructure is not { } structure || structure.VibrateEntities.IsEmpty) {
            return null;
        }
        return VibrateRules.Shapes(structure);
    }

    // The OX quiz portal of a home (RequestMoveField mode 0 after the client's s2c 5 box): into the event's stadium,
    // first come first served up to the host's most entrants. The host comes back through it after a pause.
    private bool EnterUgcOx(GameSession session) {
        if (this is not HomeFieldManager home || FieldFactory.FindUgcOx(home.OwnerId) is not { } ox) {
            return false;
        }
        // A new entrant pays the entry fee here, as its entry goes in (the client's move box warned it is not
        // refundable; only a cancel before the start gives it back).
        UgcOxEnter enter = ox.Enter(session.CharacterId, fee => session.Currency.TryTakeMeso(fee));
        switch (enter) {
            case UgcOxEnter.NoFee:
                session.Send(NoticePacket.Message("s_ugcox_enter_fail_entry_fee_lack"));
                return false;
            case UgcOxEnter.Full:
                session.Send(NoticePacket.Message(StringCode.s_ugcox_enter_fail_full));
                return false;
            case UgcOxEnter.Closed:
                // The game started: the client has no text for a closed entry, so the use is refused without one.
                return false;
        }
        if (enter == UgcOxEnter.New) {
            // Stored before the move (outside the event's lock), so a pot never holds a fee that the entrant's stored
            // wallet still has. A refused store takes the entry out again; the fee goes back unless the event ended
            // meanwhile, whose settlement gave it back.
            if (!session.TrySavePurchase(_ => true, undo: () => {
                    if (ox.Unenter(session.CharacterId) is var unpaid and > 0) {
                        session.Currency.ReturnMeso(unpaid);
                    }
                }, out _)) {
                logger.Warning("OX quiz of {HostCharacterId}: the entry fee of {CharacterId} was not stored, no entry", ox.HostCharacterId, session.CharacterId);
                session.Send(NoticePacket.Message(StringCode.s_common_error_unknown));
                return false;
            }
            logger.Information("OX quiz of {HostCharacterId}: {CharacterId} paid the entry fee of {Fee} mesos",
                ox.HostCharacterId, session.CharacterId, ox.Settings.Fee);
        }
        logger.Information("OX quiz of {HostCharacterId}: {CharacterId} enters ({Enter})", ox.HostCharacterId, session.CharacterId, enter);
        // An entrant comes in on the stage, in the stage box: the script hands out the game records to that box at its
        // start and ends the game when no one stands there. The host comes back to the spectator spot.
        if (session.PrepareFieldByPortal(UgcOxRules.StadiumMapId, UgcOxRules.EntryPortalId(enter), ox.StadiumRoomId)) {
            session.Send(FieldEnterPacket.Request(session.Player));
            return true;
        }
        // The move failed: a new entrant did not get in, so its entry and its fee go back (UgcOxEvent.Unenter).
        if (enter == UgcOxEnter.New && ox.Unenter(session.CharacterId) is var fee and > 0) {
            session.Currency.ReturnMeso(fee);
            session.SaveRefund();
            logger.Information("OX quiz of {HostCharacterId}: {CharacterId} could not move in; the entry fee of {Fee} mesos was given back",
                ox.HostCharacterId, session.CharacterId, fee);
        }
        session.SendFieldEnter(false);
        return true;
    }

    // The home a door or a friend-home portal leads to. Null for none, and past the limit on home visits.
    private static Home? GetHome(GameSession session, FieldPortal fieldPortal) {
        if (CharacterLimits.RefuseHomeVisit(session, Environment.TickCount64)) {
            return null;
        }
        using GameStorage.Request db = session.GameStorage.Context();
        Home? home = db.GetHome(fieldPortal.HomeId);
        return home;
    }

    #region DebugUtils
    public void BroadcastAiMessage(ByteWriter packet) {
        foreach ((int objectId, FieldPlayer player) in Players) {
            if (player.DebugAi) {
                player.Session.Send(packet);
            }
        }
    }

    public void BroadcastAiType(GameSession requester) {
        foreach ((int objectId, FieldNpc npc) in Npcs) {
            npc.SendDebugAiInfo(requester);
        }

        foreach ((int objectId, FieldPet npc) in Pets) {
            npc.SendDebugAiInfo(requester);
        }
    }
    #endregion

    public void Broadcast(ByteWriter packet, GameSession? sender = null) {
        if (!initialized) {
            return;
        }

        byte[]? shared = null;
        foreach (FieldPlayer fieldPlayer in Players.Values) {
            if (fieldPlayer.Session == sender) continue;
            fieldPlayer.Session.SendShared(shared ??= packet.ToArray());
        }
    }

    // As Broadcast, to the players whose connection agreed on the extension only.
    public void Broadcast(ByteWriter packet, ServerExtension extension, GameSession? sender = null) {
        if (!initialized) {
            return;
        }

        byte[]? shared = null;
        foreach (FieldPlayer fieldPlayer in Players.Values) {
            if (fieldPlayer.Session == sender || !fieldPlayer.Session.Extensions.Has(extension)) continue;
            fieldPlayer.Session.SendShared(shared ??= packet.ToArray());
        }
    }

    public void BroadcastNpcControl(FieldNpc npc) {
        if (!initialized) {
            return;
        }

        byte[]? control = null;
        byte[]? talk = null;
        foreach (FieldPlayer fieldPlayer in Players.Values) {
            NpcScriptManager? npcScript = fieldPlayer.Session.NpcScript;
            if (npcScript is not null && npcScript.Npc is not null && npcScript.Npc.Value.Id == npc.Value.Id && npc.Value.Metadata.LookAtTarget.UseTalkMotion) {
                fieldPlayer.Session.SendShared(talk ??= NpcControlPacket.Talk(npc).ToArray());
                continue;
            }

            fieldPlayer.Session.SendShared(control ??= NpcControlPacket.Control(npc).ToArray());
        }
    }

    // Set by the first Dispose: a second one (a room timer and the factory's dispose loop at once) returns.
    private int disposing;

    public void Dispose() {
        // From here on nobody is let in, whoever closes the field.
        lock (entryLock) {
            Retired = true;
        }
        // Dispose waits for the field's thread to end, so the thread itself cannot run it: a room timer or a dungeon
        // lobby whose time ran out (RoomTimer.Update, DungeonFieldManager.UpdateRoomTimer) closes the field from its
        // update. Joined there, the thread waited for itself and the field never closed. It goes to the pool instead.
        if (OnFieldThread) {
            Task.Run(Dispose);
            return;
        }
        if (Disposed || Interlocked.Exchange(ref disposing, 1) != 0) {
            return;
        }
        // A design lab room's cubes go with it; the owner's next room starts empty.
        DesignLabCubes?.Close();
        // An arena match whose field goes before its zone ended: the World lets its characters go.
        Arena?.Close();
        // A guild vs game match whose field goes before its game ended (no one came, or all left): the World frees
        // both guilds now, not at the match's lifetime.
        GuildVsGame?.End();

        logger.Debug("Disposing FieldManager {MapId}", MapId);

        DebugGraphicsContext.FieldRemoved(this);
        try {
            cancel.Cancel();
        } catch (Exception e) {
            logger.Error(e, "Failed to cancel FieldManager thread, cancel.Cancel() threw an exception. Disposed: {Disposed}", Disposed);
        }
        // The loop reads the token until it ends: it is disposed after the join.
        thread.Join();
        EndPackets();
        cancel.Dispose();
        // The lab's script state and all it made go with the room. A failure there must not stop the rest of the
        // dispose (or the thread that disposes fields).
        try {
            DesignLab?.Close();
        } catch (Exception e) {
            logger.Error(e, "Failed to close the design lab of {MapId}", MapId);
        }
        Navigation.Dispose();

        Disposed = true;
        logger.Debug("Disposed FieldManager {MapId}", MapId);
    }
}
