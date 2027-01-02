using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour.Crowd;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Model.Widget;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Game.Util.Sync;
using Maple2.Tools;
using Maple2.Tools.Collision;
using Maple2.Tools.DotRecast;
using Maple2.Tools.Extensions;
using Maple2.Tools.VectorMath;
using Maple2.Server.World.Service;
using Serilog;
using WorldTimeEventRequest = Maple2.Server.World.Service.TimeEventRequest;

namespace Maple2.Server.Game.Manager.Field;

public partial class FieldManager {
    // Actors
    public ConcurrentDictionary<int, FieldPlayer> Players { get; } = [];
    // Players spawned here (PrepareField) who have not entered yet (OnAddPlayer) nor left: the client is loading
    // the map. Key: object id.
    private readonly ConcurrentDictionary<int, byte> arriving = [];
    private readonly object entryLock = new();
    // Moves that have this field as their target and have not spawned their player yet (TryReserveEntry).
    private int reservedEntries;
    // The field closes or is closed: nobody is let in any more, and the factory answers with another field. Set by
    // a retire (the factory's dispose loop, a home whose model house was applied since it was loaded, a dungeon
    // room's reset), by a room whose time ran out, and by Dispose itself.
    private bool retired;
    public bool Retired {
        get => retired || Disposed;
        private set => retired = value;
    }

    // Players in the field or on the way in. Read under entryLock.
    private bool InUse => !Players.IsEmpty || OnTheWayIn;
    private bool OnTheWayIn => reservedEntries > 0 || !arriving.IsEmpty;

    // Retires the field when nobody is in it nor on the way in; false (nothing changed) otherwise. An entry takes the
    // same lock, so it is either counted here or refused there.
    public bool TryRetire() {
        lock (entryLock) {
            if (InUse) {
                return false;
            }
            Retired = true;
            return true;
        }
    }

    // Retires all these fields (a dungeon's lobby and stages) when nobody is in any of them nor on the way in, else
    // none of them. Only this takes the entry locks of several fields, and always in the same order.
    public static bool TryRetireAll(IEnumerable<FieldManager> fields) {
        FieldManager[] all = fields.Distinct().OrderBy(field => field.RoomId).ToArray();
        int locked = 0;
        try {
            foreach (FieldManager field in all) {
                Monitor.Enter(field.entryLock);
                locked++;
            }
            if (all.Any(field => field.InUse)) {
                return false;
            }
            foreach (FieldManager field in all) {
                field.Retired = true;
            }
            return true;
        } finally {
            while (locked > 0) {
                Monitor.Exit(all[--locked].entryLock);
            }
        }
    }

    // A move reserves its place before the player leaves the old field: from here to ReleaseEntry the field does not
    // retire. false: the field closes, and the move asks the factory again (or is refused with the player still in
    // the old field). Whoever reserved releases once SpawnPlayer has put the player among the arriving ones.
    public bool TryReserveEntry() {
        lock (entryLock) {
            if (Retired) {
                return false;
            }
            reservedEntries++;
            return true;
        }
    }

    public void ReleaseEntry() {
        lock (entryLock) {
            reservedEntries--;
        }
    }

    // The players an ended room has sent back (object ids).
    private HashSet<int>? sentBack;

    /// <summary>
    /// A room whose time ran out: nobody is let in from now on, its players are sent back once each, and the field is
    /// disposed. A player whose client still loads the map is waited for and sent back at its entry, so the caller
    /// (the field's update) calls again until this is true. A player who leaves instead of entering leaves the empty
    /// field to the factory's dispose loop. So is one whose map to go back to is still being made, or whose move is
    /// not decided or was refused (GameSession.SendOut makes it again): both run on this field's thread, and a player
    /// left in a field that ended had no way out but to close the client.
    /// </summary>
    internal bool CloseRoom(Action<FieldPlayer> sendBack) {
        bool waiting;
        lock (entryLock) {
            Retired = true;
            // Read before the players: one who enters after this line is still waited for.
            waiting = OnTheWayIn;
        }
        sentBack ??= [];
        foreach (FieldPlayer player in Players.Values) {
            if (sentBack.Add(player.ObjectId)) {
                player.Session.SendOut(() => sendBack(player));
            }
        }
        if (waiting || Players.Values.Any(player => player.Session.Field == this && (player.Session.WaitsForMap || player.Session.SentOut))) {
            return false;
        }
        Dispose();
        return true;
    }
    public ConcurrentDictionary<int, FieldNpc> Npcs { get; } = [];
    public ConcurrentDictionary<int, FieldNpc> Mobs { get; } = [];
    public ConcurrentDictionary<int, FieldPet> Pets { get; } = [];
    // Set by the limit_spawn_npc_count trigger action: trigger spawns stop once the field holds this many monsters. 0 = no limit.
    public int TriggerMobLimit { get; set; }
    // The string ids of the monsters that died here (npc_is_dead_by_string_id).
    public NpcStringIdDeaths StringIdDeaths { get; } = new();

    // Entities
    private readonly ConcurrentDictionary<string, FieldBreakable> fieldBreakables = new();
    private readonly ConcurrentDictionary<string, FieldLiftable> fieldLiftables = new();
    // Held for every change of a put-down liftable (put down, taken, run out) and while a player is given them, so that
    // each player gets each one once. The edit lock of plot 0 is taken inside it, never around it.
    private object? liftLock;
    internal object LiftLock => LazyInitializer.EnsureInitialized(ref liftLock);
    private readonly ConcurrentDictionary<string, FieldInteract> fieldInteracts = new();
    private readonly ConcurrentDictionary<string, FieldFunctionInteract> fieldFunctionInteracts = new();
    private readonly ConcurrentDictionary<string, FieldInteract> fieldAdBalloons = new();
    private readonly ConcurrentDictionary<string, FieldInteract> fieldChests = new();
    private readonly ConcurrentDictionary<int, FieldInstrument> fieldInstruments = new();
    private readonly ConcurrentDictionary<int, FieldItem> fieldItems = new();
    private readonly ConcurrentDictionary<int, FieldMobSpawn> fieldMobSpawns = new();
    private readonly ConcurrentDictionary<string, FieldSpawnPointNpc> fieldSpawnPointNpcs = new();
    private readonly ConcurrentDictionary<int, FieldPlayerSpawnPoint> fieldPlayerSpawnPoints = new();
    private readonly ConcurrentDictionary<int, FieldSpawnGroup> fieldSpawnGroups = new();
    private readonly ConcurrentDictionary<int, FieldSkill> fieldSkills = new();
    // The regions removed lately with the field tick of their removal (HasFieldSkill).
    private readonly ConcurrentDictionary<int, (FieldSkill Skill, long RemovedTick)> removedSkills = new();
    private readonly ConcurrentDictionary<int, FieldSkill> cubeSkills = new();
    private readonly ConcurrentDictionary<int, FieldPortal> fieldPortals = new();

    private readonly ConcurrentDictionary<int, HongBao> hongBaos = new();
    private readonly ConcurrentDictionary<int, FieldReactor> fieldReactors = new();
    private readonly object reactorAddLock = new(); // the cell and limit tests and the add are one step

    public IEnumerable<FieldSkill> DebugFieldSkills => fieldSkills.Values;

    // Whether a region skill the caster placed, of this skill and level, is still in the field.
    // A region removed within the hit window (SkillHitRules.HitWindowMs) still counts: a region is
    // removed soon after its last fire (SplashTiming.Linger), before the client's tags of that fire have met anything.
    public bool HasFieldSkill(IActor caster, int skillId, short level) => FieldSkillsOf(caster, skillId, level).Any();

    // Whether any region of the caster is in the field or was removed within the hit window.
    public bool HasAnyFieldSkill(IActor caster) {
        foreach ((_, FieldSkill skill) in fieldSkills) {
            if (skill.Caster == caster) {
                return true;
            }
        }
        foreach ((_, (FieldSkill skill, long removedTick)) in removedSkills) {
            if (skill.Caster == caster && !SkillHitRules.TooLate(FieldTick, removedTick)) {
                return true;
            }
        }
        return false;
    }

    // The regions HasFieldSkill counts, those in the field first.
    public IEnumerable<FieldSkill> FieldSkillsOf(IActor caster, int skillId, short level) {
        bool Matches(FieldSkill skill) => skill.Caster == caster && skill.Value.Id == skillId && skill.Value.Level == level;
        foreach (FieldSkill skill in fieldSkills.Values.Where(Matches)) {
            yield return skill;
        }
        foreach ((int objectId, (FieldSkill skill, long removedTick)) in removedSkills) {
            if (SkillHitRules.TooLate(FieldTick, removedTick)) {
                removedSkills.TryRemove(objectId, out _);
            } else if (Matches(skill)) {
                yield return skill;
            }
        }
    }
    public IEnumerable<FieldSkill> DebugCubeSkills => cubeSkills.Values;

    private int worldBossObjectId;
    // The time event row and run of that boss; run 0 is the debug command's spawn on this field alone.
    private (int MetadataId, int EventId) worldBossRun;
    // Environment.TickCount64 until which that run keeps the field open without players (TimeEventRules.BossHoldsField).
    private long worldBossHoldEnd;

    private string? background;
    private readonly ConcurrentDictionary<FieldProperty, IFieldProperty> fieldProperties = new();

    public RoomTimer? RoomTimer { get; private set; }
    // A room a random room portal made (the hat realms, the shadow gates): its map names itself as the return field
    // (80000010 returns to 80000010), so entering it saves no return field and leaving it goes back to the portal's.
    public bool PortalRoom { get; internal set; }
    // The Dark Stream run of the field, from the script's start_game on.
    public DarkStreamGame? DarkStream { get; set; }
    // The Spring Farm arcade game of the field, from the script's start_game on.
    public SpringFarmGame? SpringFarm { get; set; }
    // The Boom Boom Ocean and Three Two One arcade games of the field, from the script's start_game on.
    public BoomBoomOceanGame? BoomBoomOcean { get; set; }
    public ThreeTwoOneGame? ThreeTwoOne { get; set; }


    #region Helpers
    public ICollection<FieldNpc> EnumerateNpcs() => Npcs.Values.Concat(Mobs.Values).ToList();
    public IReadOnlyDictionary<int, FieldPlayer> GetPlayers() {
        return Players;
    }
    public ICollection<FieldPortal> GetPortals() => fieldPortals.Values;
    #endregion

    #region Spawn
    // Where a player arriving at a portal stands: in front of it, spread over its random radius, and out of the box of a
    // touch portal. No navmesh is asked: a map's arrival spot need not be walkable (the OX quiz stage has no navmesh).
    public static Vector3 PortalArrival(Portal portal) {
        Vector3 position = portal.Position.Offset(portal.FrontOffset, portal.Rotation);
        if (portal.RandomRadius > 0) {
            position += new Vector3(Random.Shared.Next(-portal.RandomRadius, portal.RandomRadius), Random.Shared.Next(-portal.RandomRadius, portal.RandomRadius), 0);
        }
        if (portal.ActionType is PortalActionType.Touch) {
            position = PortalRules.OutOfBox(position, portal.Position, portal.Rotation, portal.Dimension, portal.Offset);
        }
        return position;
    }

    public FieldPlayer SpawnPlayer(GameSession session, Player player, int portalId = -1, in Vector3 position = default, in Vector3 rotation = default) {
        // TODO: Not sure what the difference is between instance ids.
        player.Character.MapId = MapId;
        player.Character.InstanceMapId = MapId;
        player.Character.RoomId = RoomId;
        player.Character.DungeonId = DungeonId;

        var fieldPlayer = new FieldPlayer(session, player) {
            Position = position,
            Rotation = rotation,
        };
        session.Stats.ResetActor(fieldPlayer);
        session.Buffs.ResetActor(fieldPlayer);
        session.Animation.ResetActor(fieldPlayer);
        fieldPlayer.Moves.Entered(Environment.TickCount64);

        // Use Portal if needed. Portal id 0 is no portal (a portal or a move without a target portal): the xblock's
        // portals without an id are read as id 0, such as the hidden marker outside Blaknov No. 1: Cabin (2000336), and
        // an arrival there fell for ever (riyukuro/MS2Godot#214). The original server sent the player spawn then.
        if (fieldPlayer.Position == default && portalId > 0 && Entities.Portals.TryGetValue(portalId, out Portal? portal)) {
            fieldPlayer.Position = PortalArrival(portal);
            fieldPlayer.Rotation = portal.Rotation;
        }

        // Use SpawnPoint if needed.
        if (fieldPlayer.Position == default) {
            if (TryGetPlayerSpawn(-1, out FieldPlayerSpawnPoint? spawn)) {
                fieldPlayer.Position = spawn.Position + new Vector3(0, 0, 25);
                fieldPlayer.Rotation = spawn.Rotation;
            }
        }

        if (FieldEntryRules.SavesReturnMap(FieldInstance.Type, FieldInstance.SaveField, this is DungeonFieldManager, Metadata.Property.EnterReturnId, PortalRoom)) {
            int returnBefore = player.Character.ReturnMaps.IsEmpty ? 0 : player.Character.ReturnMaps.Peek();
            if (!FieldEntryRules.KeepsReturnSpot(returnBefore, Metadata.Property.EnterReturnId)) {
                player.Character.ReturnPosition = default;
            }
            player.Character.ReturnMaps.Push(Metadata.Property.EnterReturnId);
        }
        // Placed: an arrival in the return field (by its spot or not) ends the spot.
        if (FieldEntryRules.EndsReturnSpot(MapId, player.Character.ReturnMaps.IsEmpty ? 0 : player.Character.ReturnMaps.Peek(),
                this is DungeonFieldManager)) {
            player.Character.ReturnPosition = default;
        }
        // The way back of a dispatch lasts only in the field it led to (FieldEntryRules.KeepsDispatch).
        if (!FieldEntryRules.KeepsDispatch(player.Character.Dispatch, MapId)) {
            player.Character.Dispatch = null;
        }

        lock (entryLock) {
            arriving[fieldPlayer.ObjectId] = 0;
        }
        return fieldPlayer;
    }

    // The birthdaytable npcs of this field (BirthdayTable), read when the field is made like the event npcs: on a day
    // inside the table's day range. An npc without metadata (its feature off) is not spawned.
    public void SpawnBirthdayNpcs(DayOfWeek day) {
        BirthdayTable birthday = ServerTableMetadata.BirthdayTable;
        if (!birthday.Fields.TryGetValue(MapId, out BirthdayTable.Field? field) || !birthday.Active(day)) {
            return;
        }
        foreach (BirthdayTable.Npc birthdayNpc in field.Npcs) {
            if (!NpcMetadata.TryGet(birthdayNpc.NpcId, out NpcMetadata? npcMetadata)) {
                logger.Debug("[SpawnNpc] birthday npc {NpcId} of {MapId} not found", birthdayNpc.NpcId, MapId);
                continue;
            }
            SpawnNpc(npcMetadata, birthdayNpc.Position, birthdayNpc.Rotation);
        }
    }

    public FieldNpc? SpawnNpc(NpcMetadata npc, Vector3 position, Vector3 rotation, bool disableAi = false, FieldMobSpawn? owner = null, SpawnPointNPC? spawnPointNpc = null, string spawnAnimation = "", long maidUid = 0, bool playerSummon = false, long cubeUid = 0) {
        // The played client creates no NPC it has no data for (PlayedClientNpcs).
        if (!PlayedClientNpcs.CanSpawn(npc)) {
            logger.Debug("[SpawnNpc] NPC {NpcId} is not in the played client's NPC data, not spawned", npc.Id);
            return null;
        }

        // A home cube's npc stands at its cube's own position (KMS2: FieldAddNpc of a placed turret at z 600 and 900).
        Vector3 spawnPosition = cubeUid != 0 ? position : NpcStand(SpawnPointPosition(position, spawnPointNpc, npc.Id));
        DtCrowdAgent agent = Navigation.AddAgent(npc, spawnPosition);

        AnimationMetadata? animation = NpcMetadata.GetAnimation(npc.Model.Name);
        string aiPath = disableAi ? string.Empty : npc.AiPath;
        var fieldNpc = new FieldNpc(this, NextLocalId(), agent, new Npc(npc, animation), aiPath, patrolDataUUID: spawnPointNpc?.PatrolData, spawnAnimation: spawnAnimation) {
            Owner = owner,
            Position = spawnPosition,
            Rotation = rotation,
            // A mob wanders around the tile it spawned on, not around its spawner's centre: the group spreads up to
            // SpawnDistance (250) from the centre, so a MoveArea circle around the centre sent edge mobs 2-3x their
            // MoveArea away from where they stood (on the original server fresh spawns stay within MoveArea of their own spawn).
            Origin = spawnPosition,
            SpawnPointId = owner?.Value.Id ?? 0,
            MaidUid = maidUid,
            CubeUid = cubeUid,
            PlayerSummon = playerSummon,
            SpawnBuffsPending = npc.Property.Buffs.Length > 0,
        };
        DropSpawnOffBrokenBreakables(fieldNpc);

        // The room's npcStatFactorByPlayerCount row, taken once at spawn: an npc keeps its stats when players join or
        // leave later. A player's summon is never scaled (pets do not come through here).
        if (!playerSummon) {
            int factorId = NpcStatFactorRules.FactorId((this as DungeonFieldManager)?.DungeonMetadata.PlayerCountFactorId ?? 0, FieldInstance.NpcStatFactorId);
            NpcStatFactorMetadata? factor = NpcStatFactorRules.Find(ServerTableMetadata.NpcStatFactorTable, factorId, npc.Basic.Class,
                NpcStatFactorRules.PlayerCount(Size, Players.Count));
            if (factor != null) {
                fieldNpc.Stats.SetNpcStats(NpcStatFactorRules.Apply(npc.Stat.Stats, factor));
            }
        }

        if (npc.Basic.Friendly > 0) {
            Npcs[fieldNpc.ObjectId] = fieldNpc;
            AddPassageGate(fieldNpc);
        } else {
            Mobs[fieldNpc.ObjectId] = fieldNpc;
            if (!playerSummon) {
                ShadowGauge?.Count(fieldNpc.ObjectId);
            }
        }

        return fieldNpc;
    }

    // Where an npc spawned at the position stands: over the map's collision floor under it (NpcGround.FloorStand),
    // else, with no collision there, NpcGround.SpawnStand over the navmesh under it.
    public Vector3 NpcStand(Vector3 position) {
        if (Navigation.Collision?.GroundAt(position.X, position.Y, position.Z, NpcGround.SpawnReachUp, NpcGround.SpawnReachDown) is float floor) {
            return position with { Z = NpcGround.FloorStand(position.Z, floor) };
        }
        if (!FindNearestPoly(position, out long polyRef, out RcVec3f point) || polyRef == 0) {
            return position;
        }
        return position with { Z = NpcGround.SpawnStand(position.Z, Navigation.NpcPosition(point).Z) };
    }

    // Where an npc dropped onto the floor under the position stands (an AI teleport or off-mesh jump landing, whose
    // authored points sit 1 to 150 units over the floor: Erda TypeB at +150, Kandura at +130, Devorak at +100): one
    // unit under the collision floor within SpawnReachUp (75) above and FloorReachDown (150, one block) below, except
    // when the point sits at the base of a solid block immediately overhead (e.g. Pathos at z 1350 under the 1350..1500
    // Colosseum floor, which must not drop onto a sub-arena floor 150 below), else the point itself when collision is
    // loaded with no floor in that window (stacked-stage teleports, skyward escape jumps, or open air); with no
    // collision loaded, the navmesh standing height only when the nearest poly lies directly under the point, within
    // the same vertical window, and with no overhead floor block directly above.
    public Vector3 NpcFloor(Vector3 position) {
        if (Navigation.Collision is { } collision) {
            if (collision.GroundAt(position.X, position.Y, position.Z, NpcGround.SpawnReachUp, NpcGround.FloorReachDown) is not float floor) {
                return position;
            }
            if (floor < position.Z
                && collision.Inside(position with { Z = position.Z + NpcGround.Depth }, skin: 0)
                && collision.GroundAt(position.X, position.Y, position.Z, Constant.BlockSize, 0) is float overhead
                && overhead > position.Z) {
                return position;
            }
            return position with { Z = floor - NpcGround.Depth };
        }
        if (FindNearestPoly(position, out long polyRef, out RcVec3f point) && polyRef != 0) {
            Vector3 stand = Navigation.NpcPosition(point);
            float floor = stand.Z + NpcGround.Depth;
            float dx = stand.X - position.X;
            float dy = stand.Y - position.Y;
            if (dx * dx + dy * dy <= NpcGround.Cell * NpcGround.Cell
                && position.Z - floor <= NpcGround.FloorReachDown
                && floor - position.Z <= NpcGround.SpawnReachUp) {
                if (floor < position.Z && HasNavmeshFloorOverhead(position)) {
                    return position;
                }
                return position with { Z = stand.Z };
            }
        }
        return position;
    }

    private bool HasNavmeshFloorOverhead(Vector3 position) {
        if (!FindNearestPoly(position with { Z = position.Z + Constant.BlockSize }, out long upRef, out RcVec3f upPoint) || upRef == 0) {
            return false;
        }
        Vector3 upStand = Navigation.NpcPosition(upPoint);
        float upFloor = upStand.Z + NpcGround.Depth;
        float dx = upStand.X - position.X;
        float dy = upStand.Y - position.Y;
        return dx * dx + dy * dy <= NpcGround.Cell * NpcGround.Cell
            && upFloor > position.Z
            && upFloor - position.Z <= Constant.BlockSize;
    }

    // NPCs spawned by a GM (create window 0x24, `npc` command). The field holds GmCreateRules.MaxNpcPerField
    // of them alive at most; returns how many were spawned.
    private readonly HashSet<int> gmNpcs = [];

    public int SpawnGmNpcs(NpcMetadata npc, int requested, Func<int, Vector3> position, Vector3 rotation, bool disableAi = false) {
        lock (gmNpcs) {
            gmNpcs.RemoveWhere(objectId => !Npcs.ContainsKey(objectId) && !Mobs.ContainsKey(objectId));
            int count = GmCreateRules.PlanNpc(requested, gmNpcs.Count);
            int spawned = 0;
            for (int i = 0; i < count; i++) {
                FieldNpc? fieldNpc = SpawnNpc(npc, position(i), rotation, disableAi: disableAi);
                if (fieldNpc == null) {
                    continue;
                }

                gmNpcs.Add(fieldNpc.ObjectId);
                Broadcast(FieldPacket.AddNpc(fieldNpc));
                Broadcast(ProxyObjectPacket.AddNpc(fieldNpc));
                fieldNpc.Update(Environment.TickCount64);
                spawned++;
            }
            return spawned;
        }
    }

    public FieldNpc? SpawnNpc(NpcMetadata npc, SpawnPointNPC spawnPointNpc) {
        return SpawnNpc(npc, spawnPointNpc.Position, spawnPointNpc.Rotation, disableAi: false, owner: null, spawnPointNpc: spawnPointNpc);
    }

    // Where an npc of a spawn point comes: a random point within the point's SpawnRadius that the npc can walk to from
    // the point (so never on top of a breakable: AgentNavigation.RandomPointNear), else the point itself.
    private Vector3 SpawnPointPosition(Vector3 position, SpawnPointNPC? spawnPointNpc, int npcId) {
        if (!(spawnPointNpc?.SpawnRadius > 0)) {
            return position;
        }
        if (RandomPointNear(position, spawnPointNpc.SpawnRadius, out Vector3 randomizedPosition)) {
            logger.Debug("[SpawnNpc] Applied spawn radius {Radius} to NPC {NpcId} at SpawnPoint {SpawnPointId}, moved from {Original} to {Final}",
                spawnPointNpc.SpawnRadius, npcId, spawnPointNpc.SpawnPointId, position, randomizedPosition);
            return randomizedPosition;
        }
        logger.Warning("[SpawnNpc] Spawn point {Position} is off the navmesh for NPC {NpcId}, spawn radius not applied", position, npcId);
        return position;
    }

    // A wild pet a spawn point names (its npc has a pet row): it comes as a field pet, at the point's spawn radius.
    public FieldPet? SpawnPet(Item pet, SpawnPointNPC spawnPointNpc) {
        Vector3 position = SpawnPointPosition(spawnPointNpc.Position, spawnPointNpc, pet.Metadata.Property.PetId);
        FieldPet? fieldPet = SpawnPet(pet, position, spawnPointNpc.Rotation);
        if (fieldPet != null) {
            fieldPet.SpawnPointId = spawnPointNpc.SpawnPointId;
        }
        return fieldPet;
    }

    public FieldPet? SpawnPet(Item pet, Vector3 position, Vector3 rotation, FieldMobSpawn? owner = null, FieldPlayer? player = null) {
        if (!NpcMetadata.TryGet(pet.Metadata.Property.PetId, out NpcMetadata? npc)) {
            logger.Error("Failed to get npc metadata for pet id {PetId}", pet.Metadata.Property.PetId);
            return null;
        }

        if (!ItemMetadata.TryGetPet(pet.Metadata.Property.PetId, out PetMetadata? petMetadata)) {
            logger.Error("Failed to get pet metadata for pet id {PetId}", pet.Metadata.Property.PetId);
            return null;
        }

        // A pet stands where a spawned npc would (NpcStand): one under the block top its owner stands on.
        position = NpcStand(position);
        DtCrowdAgent agent = Navigation.AddAgent(npc, position);

        // We use GlobalId if there is an owner because players can move between maps.
        int objectId = player != null ? NextGlobalId() : NextLocalId();
        AnimationMetadata? animation = NpcMetadata.GetAnimation(npc.Model.Name);

        string aiPath = FieldPet.AiPath(player != null, petMetadata.Type, Constants.PetBattleAiPath);
        var fieldPet = new FieldPet(this, objectId, agent, new Npc(npc, animation), pet, petMetadata, aiPath, player) {
            Owner = owner,
            Position = position,
            Rotation = rotation,
            // A wild pet of a mob spawn wanders around the tile it spawned on, as the spawn's mobs do (SpawnNpc); a
            // summoned pet has no spawn owner and follows its player.
            Origin = position,
        };
        Pets[fieldPet.ObjectId] = fieldPet;

        return fieldPet;
    }

    public FieldPortal SpawnPortal(Portal portal, Vector3 position = default, Vector3 rotation = default) {
        portal = PortalRules.InField(portal, MapId);
        var fieldPortal = new FieldPortal(this, NextLocalId(), portal) {
            Position = position != default ? position : portal.Position,
            Rotation = rotation != default ? rotation : portal.Rotation,
        };
        fieldPortals[fieldPortal.ObjectId] = fieldPortal;

        return fieldPortal;
    }

    public FieldPortal SpawnPortal(Portal portal, int roomId, Vector3 position = default, Vector3 rotation = default) {
        portal = PortalRules.InField(portal, MapId);
        var fieldPortal = new FieldPortal(this, NextLocalId(), portal) {
            Position = position != default ? position : portal.Position,
            Rotation = rotation != default ? rotation : portal.Rotation,
            RoomId = roomId,
        };
        fieldPortals[fieldPortal.ObjectId] = fieldPortal;

        return fieldPortal;
    }

    public FieldQuestPortal SpawnPortal(QuestSummonPortal metadata, FieldNpc npc, FieldPlayer owner) {
        // Retail rotates NPC-summoned quest portals to (0, 0, -CameraHAngle) (default -45 degrees, 0 on maps with
        // <camera hangle="0"> such as 52000033; CFieldData::m_fCameraHAngle, commonfiles/fielddata.cpp:558, 733).
        // The client builds the 200x50x350 enter box rotated by Rotation.Z (Unk_PortalBox::FUN_14169b080,
        // client/ms2/portal.cpp:109-134), so -CameraHAngle squares both the flat portal face and its enter box with
        // the map's isometric camera rather than turning them with the NPC's facing.
        var rotation = new Vector3(0, 0, -Metadata.Property.CameraHAngle);
        var portal = new Portal(NextLocalId(), metadata.MapId, metadata.PortalId, PortalType.Quest, PortalActionType.Interact,
            npc.Position.Offset(Constants.QuestPortalDistanceFromNpc, npc.Rotation), rotation,
            new Vector3(Constants.QuestPortalDistanceFromNpc, Constants.QuestPortalDimensionY,
            Constants.QuestPortalDimensionZ), Constants.QuestPortalDistanceFromNpc,
            0, true, false, true);
        // Retail sets FieldPortal StartTick (m_nEventTime) to requestTick + QuestPortalSummonTime (600 ms in
        // constants.xml, unit_1402ab440_constantsblocks.cpp:1067) so CPortal::UpdateTooltip (client/ms2/portal.cpp:
        // 281-297) hides the portal while the summon effect plays and CQuestManager::IsPortalSummonRequestActive
        // (questmanager_2.cpp:1644-1651) is active on [requestTick, requestTick + QuestPortalSummonTime]. EndTick
        // (m_nEndTime, :245-272) counts from requestTick + QuestPortalKeepTime (300 s -> 300,000 ms, :1063).
        long requestTick = FieldTick;
        var fieldPortal = new FieldQuestPortal(owner, this, NextLocalId(), portal) {
            Position = portal.Position,
            Rotation = portal.Rotation,
            RequestTick = requestTick,
            EndTick = requestTick + (long) TimeSpan.FromSeconds(Constants.QuestPortalKeepTime).TotalMilliseconds,
            StartTick = requestTick + Constants.QuestPortalSummonTime,
            Model = Constants.QuestPortalKeepNif,
        };
        fieldPortals[fieldPortal.ObjectId] = fieldPortal;

        return fieldPortal;
    }

    public FieldPortal? SpawnCubePortal(PlotCube plotCube) {
        int targetMapId = MapId;
        long targetHomeAccountId = 0;
        CubePortalSettings? cubePortalSettings = plotCube.Interact?.PortalSettings;
        if (cubePortalSettings is null) {
            return null;
        }

        if (!string.IsNullOrEmpty(cubePortalSettings.DestinationTarget)) {
            switch (cubePortalSettings.Destination) {
                case CubePortalDestination.PortalInHome:
                    targetMapId = Constant.DefaultHomeMapId;
                    break;
                // A target stored before HomeEditRules.PortalAllowed checked it may not be a number: no portal then.
                case CubePortalDestination.SelectedMap:
                    if (!int.TryParse(cubePortalSettings.DestinationTarget, out targetMapId)) {
                        return null;
                    }
                    break;
                case CubePortalDestination.FriendHome:
                    targetMapId = Constant.DefaultHomeMapId;
                    if (!long.TryParse(cubePortalSettings.DestinationTarget, out targetHomeAccountId)) {
                        return null;
                    }
                    break;
            }
        }
        // KMS2 (recorded, every cube portal): a box of one block, half a block under the cube's position. The client moves the
        // box of a spawned portal up (SpawnedOffset), so it holds a character standing in the cube.
        Vector3 position = plotCube.Position - new Vector3(0, 0, Constant.BlockSize / 2f);
        var portal = new Portal(NextLocalId(), targetMapId, -1, PortalType.InHome, cubePortalSettings.Method, position, new Vector3(0, 0, plotCube.Rotation), new Vector3(Constant.BlockSize), 0, 0, Visible: true, MinimapVisible: false, Enable: true, Offset: PortalRules.SpawnedOffset);
        FieldPortal fieldPortal = SpawnPortal(portal);
        fieldPortal.HomeId = targetHomeAccountId;
        cubePortalSettings.PortalObjectId = fieldPortal.ObjectId;

        return fieldPortal;
    }

    public FieldPortal? SpawnFieldToHomePortal(PlotCube plotCube, long targetHomeAccountId) {
        if (plotCube.Metadata.Install is { IndoorPortal: false }) {
            return null;
        }

        var transform = new Transform {
            Position = plotCube.Position,
            RotationAnglesDegrees = new Vector3(0, 0, plotCube.Rotation),
        };

        Vector3 newPosition = plotCube.Position;
        newPosition -= transform.FrontAxis * 75;
        newPosition.Z -= 75;

        var portal = new Portal(NextLocalId(), Constant.DefaultHomeMapId, -1, PortalType.FieldToHome, PortalActionType.Interact, newPosition, new Vector3(0, 0, plotCube.Rotation), new Vector3(75, 75, 75), 0, 0, Visible: true, MinimapVisible: false, Enable: true);
        FieldPortal fieldPortal = SpawnPortal(portal);
        fieldPortal.HomeId = targetHomeAccountId;

        return fieldPortal;
    }

    public FieldItem SpawnItem(IActor owner, Item item, short dropKind = ItemDropKind.PlayerDrop, long msDuration = FieldItem.PlayerDropDurationMs,
                           long receiverId = 0) {
        lock (item) {
            using GameStorage.Request db = GameStorage.Context();
            db.SaveItems(0, item);
        }

        var fieldItem = new FieldItem(this, NextLocalId(), item, msDuration) {
            Owner = owner,
            Position = owner.Position,
            Rotation = owner.Rotation,
            ReceiverId = receiverId,
            Type = DropType.Player,
            DropKind = dropKind,
            // A caught pet was recorded with this flag set; without it the client drops the item at a random place near its
            // source (dropitem.cpp:493).
            FixedPosition = dropKind == ItemDropKind.Pet,
        };
        fieldItems[fieldItem.ObjectId] = fieldItem;

        return fieldItem;
    }

    public FieldItem SpawnItem(Vector3 position, Vector3 rotation, Item item, IFieldEntity? owner, long characterId = 0, bool fixedPosition = false,
                               short dropKind = ItemDropKind.None, long msDuration = 0) {
        var fieldItem = new FieldItem(this, NextLocalId(), item, msDuration) {
            Owner = owner,
            Position = position,
            Rotation = rotation,
            FixedPosition = fixedPosition,
            ReceiverId = characterId,
            Type = characterId > 0 ? DropType.Default : DropType.Player,
            DropKind = dropKind,
        };
        fieldItems[fieldItem.ObjectId] = fieldItem;

        return fieldItem;
    }

    // The drops lying on the field (a summoned pet looks for one to pick, FieldPet). Walks the dictionary itself: Values
    // would take every lock and copy all drops on each idle routine of each summoned pet.
    public IEnumerable<FieldItem> EnumerateItems() {
        foreach (KeyValuePair<int, FieldItem> pair in fieldItems) {
            yield return pair.Value;
        }
    }

    // Whether an item of this id dropped for the character still lies on the field.
    public bool HasItemFor(long characterId, int itemId) {
        return fieldItems.Values.Any(fieldItem => fieldItem.ReceiverId == characterId && fieldItem.Value.Id == itemId);
    }

    public void DropItem(IActor owner, Item item) {
        FieldItem fieldItem = SpawnItem(owner, item);
        Broadcast(FieldPacket.DropItem(fieldItem));
    }

    public void DropItem(Vector3 position, Vector3 rotation, Item item, IFieldEntity? owner = null, long characterId = 0, bool fixedPosition = false,
                         short dropKind = ItemDropKind.None, long msDuration = 0) {
        // No loot in a room without rewards (npcs, breakables, interact objects, gathering, triggers); a player's own
        // item put back at them stays.
        if (NoRewards && owner is not FieldPlayer) {
            return;
        }
        FieldItem fieldItem = SpawnItem(position, rotation, item, owner, characterId, fixedPosition, dropKind, msDuration);
        Broadcast(FieldPacket.DropItem(fieldItem));
    }

    // The breakables of the map: the actor ones and the MS2BreakableNIF ones (moving platforms, boxes; the client makes
    // a breakable object of each and changes its state only from the Breakable packet). Both are shown, hidden and
    // broken by the triggers and by hits the same way, keyed by their entity id as the client names them.
    public void AddMapBreakables() {
        foreach ((Guid guid, BreakableActor breakable) in Entities.BreakableActors) {
            AddBreakable(guid.ToString("N"), breakable, BreakableCycle.Ms(breakable.MoveTimeOffset));
        }
        foreach ((Guid guid, Breakable breakable) in Entities.Breakables) {
            AddBreakable(guid.ToString("N"), new BreakableActor(breakable.Visible, breakable.Id, breakable.HideTime, breakable.ResetTime,
                breakable.GlobalDropBoxId, breakable.Position, breakable.Rotation, MoveDistance: breakable.MoveDistance,
                ShapeDimensions: breakable.ShapeDimensions, MoveDuration: breakable.MoveDuration, MoveStopStart: breakable.MoveStopStart,
                MoveStopEnd: breakable.MoveStopEnd, MoveRoundType: breakable.MoveRoundType,
                IndividualDropBoxId: breakable.IndividualDropBoxId), BreakableCycle.Ms(breakable.MoveTimeOffset));
        }
    }

    public FieldBreakable? AddBreakable(string entityId, BreakableActor breakable, int moveTimeOffset = 0) {
        if (fieldBreakables.ContainsKey(entityId)) {
            return null;
        }

        var fieldBreakable = new FieldBreakable(this, NextLocalId(), entityId, breakable, moveTimeOffset) {
            Position = breakable.Position,
            Rotation = breakable.Rotation,
        };

        fieldBreakables.TryAdd(entityId, fieldBreakable);
        if (breakable.Id != 0) {
            triggerBreakable.TryAdd(breakable.Id, fieldBreakable);
        }
        return fieldBreakable;
    }

    // The top of a breakable an npc can be left on (map units): within half a block's diagonal across of the
    // breakable's position (its own block; a neighbouring breakable's top is a block away), at most a block high;
    // the floor it is put on is within a block and a half across, beside the breakable.
    public const float BREAKABLE_TOP_RADIUS = 110f;
    public const float BREAKABLE_TOP_HEIGHT = 150f;
    public const float BREAKABLE_FLOOR_REACH = 165f;

    // Npcs left standing on the top of a breakable that broke or went away are put on the floor beside it and sent
    // to the clients (AgentNavigation.FloorBelowBreakable): the client keeps a live npc where the server says. The
    // floor point becomes the npc's origin, which its patrol and return home aim at: the top is out of reach now.
    public void DropNpcsOffBreakable(FieldBreakable breakable) {
        foreach (FieldNpc npc in Mobs.Values.Concat(Npcs.Values)) {
            if (npc.IsDead || !DropOffBreakable(npc, breakable)) {
                continue;
            }

            npc.MovementState.DropWalkSegment();
            npc.SendControl = true;
        }
    }

    // An npc spawned while a breakable under its spawn point is broken or hidden starts on the floor beside it,
    // as one left on the top when it broke: a respawn would stand on the top that is gone.
    private void DropSpawnOffBrokenBreakables(FieldNpc npc) {
        foreach (FieldBreakable breakable in fieldBreakables.Values) {
            if (breakable.State is BreakableState.Break or BreakableState.Hide && DropOffBreakable(npc, breakable)) {
                return;
            }
        }
    }

    private static bool DropOffBreakable(FieldNpc npc, FieldBreakable breakable) {
        if (npc.Navigation is null) {
            return false;
        }
        Vector3 offset = npc.Position - breakable.Position;
        if (offset.X * offset.X + offset.Y * offset.Y > BREAKABLE_TOP_RADIUS * BREAKABLE_TOP_RADIUS) {
            return false;
        }
        if (!npc.Navigation.DropOffBreakable(breakable.Position, BREAKABLE_TOP_RADIUS, BREAKABLE_TOP_HEIGHT, BREAKABLE_FLOOR_REACH, out Vector3 floor)) {
            return false;
        }

        npc.Origin = floor;
        return true;
    }

    public FieldLiftable? AddLiftable(string entityId, Liftable liftable) {
        if (fieldLiftables.ContainsKey(entityId)) {
            return null;
        }

        var fieldLiftable = new FieldLiftable(this, NextLocalId(), entityId, liftable) {
            Position = liftable.Position,
            Rotation = liftable.Rotation,
        };

        if (!fieldLiftables.TryAdd(entityId, fieldLiftable)) {
            return null;
        }
        return fieldLiftable;
    }

    private static readonly ConcurrentDictionary<(int MapId, int InteractId), byte> missingInteracts = new();

    public FieldInteract? AddInteract(string entityId, InteractObject interact) {
        if (!TableMetadata.InteractObjectTable.Entries.TryGetValue(interact.InteractId, out InteractObjectMetadata? metadata)) {
            // Once for a map and id: a map is made again for every channel, room and dungeon run.
            if (missingInteracts.TryAdd((MapId, interact.InteractId), 0)) {
                logger.Warning("Map {MapId}: interact object {EntityId} not made, interactobject.xml has no row {InteractId}", MapId, entityId, interact.InteractId);
            }
            return null;
        }
        IInteractObject interactObject = interact switch {
            Ms2InteractMesh mesh => new InteractMeshObject(entityId, mesh),
            Ms2Telescope telescope => new InteractTelescopeObject(entityId, telescope),
            Ms2SimpleUiObject ui => new InteractUiObject(entityId, ui),
            Ms2InteractDisplay display when metadata.Type == InteractType.DisplayImage => new InteractDisplayImage(entityId, display),
            Ms2InteractDisplay poster when metadata.Type == InteractType.GuildPoster => new InteractGuildPosterObject(entityId, poster),
            Ms2InteractActor actor => new InteractGatheringObject(entityId, actor),
            _ => throw new ArgumentException($"Unsupported Type: {metadata.Type}"),
        };

        return AddInteract(interact, interactObject);
    }

    public FieldInteract? AddInteract(InteractObject interactData, IInteractObject interactObject, InteractObjectMetadata? metadata = null) {
        if (metadata == null && !TableMetadata.InteractObjectTable.Entries.TryGetValue(interactData.InteractId, out metadata)) {
            return null;
        }

        var fieldInteract = new FieldInteract(this, NextLocalId(), interactObject.EntityId, metadata, interactObject) {
            Position = interactData.Position,
            Rotation = interactData.Rotation,
        };

        //TODO: Add treasure chests
        switch (interactObject) {
            case InteractBillBoardObject billboard:
                fieldAdBalloons[billboard.EntityId] = fieldInteract;
                break;
            default:
                fieldInteracts[interactObject.EntityId] = fieldInteract;
                break;
        }

        return fieldInteract;
    }

    /// <summary>The GM object create dialog (InteractObject 9, see DebugInteract): the object is added where the GM stands.</summary>
    public FieldInteract? AddDebugInteractObject(int interactId, string model, string asset, string normal, string reactable,
                                                 Vector3 position, Vector3 rotation) {
        if (!TableMetadata.InteractObjectTable.Entries.TryGetValue(interactId, out InteractObjectMetadata? interactObjectMetadata)) {
            return null;
        }

        int objectId = NextLocalId();
        InteractMeshObject interactObject = DebugInteract.Create(objectId, interactId, model, asset, normal, reactable, position, rotation);
        var fieldInteract = new FieldInteract(this, objectId, interactObject.EntityId, interactObjectMetadata, interactObject) {
            Transform = new Transform {
                Position = position,
                RotationAnglesDegrees = rotation,
            },
        };
        fieldChests[interactObject.EntityId] = fieldInteract;
        Broadcast(InteractObjectPacket.Add(fieldInteract.Object));
        return fieldInteract;
    }

    public FieldMobSpawn? AddMobSpawn(MapMetadataSpawn metadata, Ms2RegionSpawn regionSpawn, ICollection<int> npcIds) {
        var spawnNpcs = new WeightedSet<NpcMetadata>();
        foreach (int npcId in npcIds) {
            if (!NpcMetadata.TryGet(npcId, out NpcMetadata? npc)) {
                continue;
            }
            // The npcs of the row's tags that the client's rule keeps, at its weights (RegionSpawnRules).
            if (RegionSpawnRules.Weight(npc.Basic, metadata.Tags, metadata.MinDifficulty, metadata.MaxDifficulty) is not { } spawnWeight) {
                continue;
            }
            spawnNpcs.Add(npc, spawnWeight);
        }

        // Each npc's pet: its petspawninfo row, else the pet of its model the client lists for this field (PetHabitatRules).
        var spawnPets = new WeightedSet<ItemMetadata>();
        IReadOnlyList<int>? fieldPets = metadata.PetSpawnRate > 0 ? TableMetadata.FieldMetaTable.FieldPets?.GetValueOrDefault(MapId) : null;
        foreach ((NpcMetadata npc, int weight) in spawnNpcs) {
            if (PetHabitatRules.PetOf(npc, metadata.PetIds, fieldPets, PetModel) is not { } petId) {
                continue;
            }

            // Not a pet the data has no pet row for: petspawninfo names 100 that never came out, and SpawnPet brings none of them.
            if (!ItemMetadata.TryGetPet(petId, out ItemMetadata? pet) || !ItemMetadata.TryGetPet(petId, out PetMetadata? _)) {
                continue;
            }

            spawnPets.Add(pet, weight);
        }

        if (spawnNpcs.Count <= 0) {
            logger.Warning("No valid Npcs found from: {NpcIds}", string.Join(",", npcIds));
            return null;
        }

        ReadAhead?.Add(spawnNpcs.Select(entry => entry.Item1.Id).Concat(spawnPets.Select(entry => entry.Item1.Property.PetId)));

        var fieldMobSpawn = new FieldMobSpawn(this, NextLocalId(), metadata, spawnNpcs, spawnPets) {
            Position = regionSpawn.Position,
            Rotation = regionSpawn.UseRotAsSpawnDir ? regionSpawn.Rotation : default,
            SpawnDistance = regionSpawn.SpawnDistance,
        };

        fieldMobSpawns[fieldMobSpawn.ObjectId] = fieldMobSpawn;
        return fieldMobSpawn;
    }

    // The model of a pet's npc (PetMetadata.NpcId), null when the pet or its npc is unknown.
    private string? PetModel(int petId) {
        return ItemMetadata.TryGetPet(petId, out PetMetadata? pet) && NpcMetadata.TryGet(pet.NpcId, out NpcMetadata? npc) ? npc.Model.Name : null;
    }

    // The spawn points the field's combine spawn groups name (CombineSpawnRules.GroupSpawnIds), read on the first add.
    private HashSet<int>? groupSpawnIds;

    // The combine spawn groups the field's own trigger scripts start (start_combine_spawn), read only for a map the
    // table lists no group for.
    private IEnumerable<int> StartedCombineSpawnGroups() {
        if (ServerTableMetadata.CombineSpawnTable.Groups.ContainsKey(MapId) || TriggerCache == null) {
            yield break;
        }
        foreach (TriggerModel model in Entities.TriggerModels.Values) {
            if (!TriggerCache.TryGet(Metadata.XBlock, model.Name.ToLower(), out Trigger.Helpers.Trigger? trigger)) {
                continue;
            }
            foreach (int groupId in trigger.StartedCombineSpawnGroups()) {
                yield return groupId;
            }
        }
    }

    public FieldSpawnPointNpc AddSpawnPointNpc(SpawnPointNPC metadata) {
        if (groupSpawnIds == null) {
            var npcSpawns = Entities.NpcSpawns.Select(spawn => spawn.SpawnPointId).ToHashSet();
            groupSpawnIds = CombineSpawnRules.GroupSpawnIds(ServerTableMetadata.CombineSpawnTable, MapId, npcSpawns.Contains, StartedCombineSpawnGroups());
        }
        var fieldSpawnPointNpc = new FieldSpawnPointNpc(this, NextLocalId(), metadata, groupSpawnIds.Contains(metadata.SpawnPointId)) {
            Position = metadata.Position,
            Rotation = metadata.Rotation,
        };

        fieldSpawnPointNpcs[metadata.EntityId] = fieldSpawnPointNpc;
        fieldSpawnPointNpc.SpawnOnCreate();
        return fieldSpawnPointNpc;
    }

    // Set once a trigger starts a combine spawn group of another map here (a copy map such as 82000000): that map
    // has no map chests, so this field drops its own and reads no more.
    private bool combineSpawnFromOtherMap;

    public void ToggleCombineSpawn(SpawnGroupMetadata metadata, bool enable) {
        if (enable && metadata.MapId != MapId && !combineSpawnFromOtherMap) {
            combineSpawnFromOtherMap = true;
            StopMapChests();
        }
        if (!fieldSpawnGroups.TryGetValue(metadata.GroupId, out FieldSpawnGroup? fieldSpawnGroup)) {
            fieldSpawnGroup = new FieldSpawnGroup(this, NextLocalId(), metadata);
            fieldSpawnGroups[metadata.GroupId] = fieldSpawnGroup;
        }

        fieldSpawnGroup.ToggleActive(enable);
    }

    #region Map chests
    private static readonly object GoldChestLock = new();
    // Map id to the golden chest interact ids of the map's golden chest trophy, in point order.
    private static IReadOnlyDictionary<int, int[]>? goldChestIds;

    private bool mapChestsRead;
    private long nextMapChestTick;
    private List<int> woodChestPoints = [];
    private Dictionary<int, int> goldChestPoints = new();

    private static IReadOnlyDictionary<int, int[]> GoldChestIds(AchievementMetadataStorage storage) {
        lock (GoldChestLock) {
            if (goldChestIds != null) {
                return goldChestIds;
            }

            var result = new Dictionary<int, int[]>();
            foreach (AchievementMetadata achievement in storage.GetAll()) {
                if (!MapChestRules.TryTrophyMap(achievement.Name, out int mapId) || result.ContainsKey(mapId) || achievement.Grades.Count == 0) {
                    continue;
                }
                int[] ids = MapChestRules.TrophyChestIds(achievement.Grades.OrderBy(grade => grade.Key).First().Value.Condition);
                if (ids.Length > 0) {
                    result[mapId] = ids;
                }
            }
            goldChestIds = result;
            return result;
        }
    }

    // The map's chest points. A dungeon, a home or a map whose points belong to combine spawn groups has none.
    private void ReadMapChests() {
        mapChestsRead = true;
        if (this is DungeonFieldManager or HomeFieldManager || AchievementMetadata == null
            || ServerTableMetadata.CombineSpawnTable.Groups.ContainsKey(MapId) || combineSpawnFromOtherMap) {
            return;
        }

        // The points a timeEventData type 4 row of the map holds are its own: no guessed chest goes there. A row that
        // never runs (no prob, or past its endTime) leaves them to the map chests.
        DateTime now = DateTime.Now;
        HashSet<int> eventPoints = InteractEventStates()
            .Where(state => state.Row.Probability > 0
                            && (FieldInteractEventRules.CurrentRun(state.Row, now) != null || FieldInteractEventRules.NextRun(state.Row, now) != null))
            .SelectMany(state => state.Points).ToHashSet();
        woodChestPoints = Entities.RegionSpawns.Keys
            .Where(id => MapChestRules.SpawnKind(id) == MapChestRules.Kind.Wood && !eventPoints.Contains(id)).ToList();
        if (GoldChestIds(AchievementMetadata).TryGetValue(MapId, out int[]? ids)) {
            goldChestPoints = MapChestRules.GoldChests(Entities.RegionSpawns.Keys, ids)
                .Where(entry => !eventPoints.Contains(entry.Key)).ToDictionary(entry => entry.Key, entry => entry.Value);
        }
    }

    // Chests are updated here: an opened one is removed once it hides. Every MapChestRules.Cycle the map
    // chests left are removed and a new set is added: every golden chest and some of the wooden ones.
    private void UpdateChests(long tickCount) {
        // Only the map treasure chests: the objects of combine spawn groups and of AI nodes stay as they were.
        foreach (FieldInteract chest in fieldChests.Values) {
            if (chest.Chest == MapChestRules.Kind.None && chest.TimeEventId == 0) {
                continue;
            }
            chest.Update(tickCount);
            if (chest.State == InteractState.Hidden && fieldChests.TryRemove(chest.EntityId, out _)) {
                Broadcast(InteractObjectPacket.Remove(chest.EntityId));
            }
        }

        if (!mapChestsRead) {
            ReadMapChests();
        }
        if ((woodChestPoints.Count == 0 && goldChestPoints.Count == 0) || tickCount < nextMapChestTick) {
            return;
        }
        nextMapChestTick = tickCount + (long) MapChestRules.Cycle.TotalMilliseconds;

        foreach (FieldInteract chest in fieldChests.Values) {
            if (chest.Chest != MapChestRules.Kind.None && chest.TimeEventId == 0 && fieldChests.TryRemove(chest.EntityId, out _)) {
                Broadcast(InteractObjectPacket.Remove(chest.EntityId));
            }
        }
        foreach ((int spawnId, int interactId) in goldChestPoints.OrderBy(entry => entry.Key)) {
            SpawnMapChest(spawnId, interactId, MapChestRules.Kind.Gold);
        }
        foreach (int spawnId in MapChestRules.PickWood(woodChestPoints, Random.Shared)) {
            SpawnMapChest(spawnId, MapChestRules.WoodInteractId, MapChestRules.Kind.Wood);
        }
    }

    private void StopMapChests() {
        woodChestPoints = [];
        goldChestPoints = new Dictionary<int, int>();
        foreach (FieldInteract chest in fieldChests.Values) {
            if (chest.Chest != MapChestRules.Kind.None && chest.TimeEventId == 0 && fieldChests.TryRemove(chest.EntityId, out _)) {
                Broadcast(InteractObjectPacket.Remove(chest.EntityId));
            }
        }
    }

    // The timeEventData type 4 rows of the map (FORK.md "Field interact events"): each puts its interact object on
    // some of its points at every run start and takes them away at the end of lifeTime. The field reads them at its
    // first update (the run alive then is placed for what is left of it) and they stop with the field.
    private sealed class InteractEventState {
        public required FieldInteractEventMetadata Row { get; init; }
        public required List<int> Points { get; init; }
        public DateTime? NextRun;
        // The objects of the row's run on the field and when each leaves.
        public readonly Dictionary<string, DateTime> Objects = new();
    }

    private List<InteractEventState>? interactEvents;
    private List<string>? interactEventsGone;

    // The run of each row last placed on the map (MapId, row id: the run's grid start), kept by the factory for the
    // channel: a field disposed when empty and made again in the same run does not place that run a second time.
    private ConcurrentDictionary<(int MapId, int RowId), DateTime>? interactEventRunsPlaced;
    internal ConcurrentDictionary<(int MapId, int RowId), DateTime> InteractEventRunsPlaced {
        get => interactEventRunsPlaced ??= new ConcurrentDictionary<(int MapId, int RowId), DateTime>();
        set => interactEventRunsPlaced = value;
    }

    private List<InteractEventState> InteractEventStates() {
        if (interactEvents != null) {
            return interactEvents;
        }
        interactEvents = [];
        // Only the map's one field of the channel: no dungeon, home, rank duel or arena field, and no instanced map but
        // one of channelScale (one field a channel). Of the KR rows, solo map 02000179 holds 4 (its chests stay the
        // guessed map chests) and channelScale map 63000002 holds 5.
        if (this is DungeonFieldManager or HomeFieldManager || RankDuel != null || Arena != null
            || (ServerTableMetadata.InstanceFieldTable.Entries.TryGetValue(MapId, out InstanceFieldMetadata? instance)
                && instance.Type != InstanceType.channelScale)) {
            return interactEvents;
        }
        IEnumerable<FieldInteractEventMetadata> rows = ServerTableMetadata.TimeEventTable.FieldInteractEvent?.Values ?? [];
        HashSet<int> mapPoints = Entities.RegionSpawns.Keys.ToHashSet();
        // A golden chest point holds a row only when the row's interact id is one of the map's golden chest trophy
        // ids, so no trophy id leaves the map. In the KR data every one is (812 rows on golden chest points); on 4 maps
        // the rows give the ids to the points in another order than the guess (MapChestRules.GoldChests).
        int[] trophyIds = AchievementMetadata != null && GoldChestIds(AchievementMetadata).TryGetValue(MapId, out int[]? goldIds) ? goldIds : [];
        foreach (FieldInteractEventMetadata row in rows.Where(row => row.MapIds.Contains(MapId)).OrderBy(row => row.Id)) {
            if (!TableMetadata.InteractObjectTable.Entries.ContainsKey(row.InteractId)) {
                continue;
            }
            List<int> points = FieldInteractEventRules.Points(row, Metadata.Spawns, mapPoints);
            if (trophyIds.Length > 0 && !trophyIds.Contains(row.InteractId)) {
                points.RemoveAll(id => MapChestRules.SpawnKind(id) == MapChestRules.Kind.Gold);
            }
            if (points.Count > 0) {
                interactEvents.Add(new InteractEventState { Row = row, Points = points });
            }
        }
        return interactEvents;
    }

    internal void UpdateInteractEvents(DateTime now) {
        foreach (InteractEventState state in InteractEventStates()) {
            if (state.Objects.Count > 0) {
                List<string> gone = interactEventsGone ??= [];
                gone.Clear();
                foreach ((string entityId, DateTime leaves) in state.Objects) {
                    if (now >= leaves || !fieldChests.ContainsKey(entityId)) {
                        gone.Add(entityId);
                    }
                }
                foreach (string entityId in gone) {
                    DateTime leaves = state.Objects[entityId];
                    state.Objects.Remove(entityId);
                    if (now >= leaves && fieldChests.TryGetValue(entityId, out FieldInteract? interact) && interact.TimeEventId == state.Row.Id
                        && fieldChests.TryRemove(entityId, out _)) {
                        Broadcast(InteractObjectPacket.Remove(entityId));
                    }
                }
            }

            if (state.NextRun == null) {
                // The first update: the run alive now, for what is left of its life (unless the map placed it
                // already, in a field disposed since), then the grid.
                if (FieldInteractEventRules.CurrentRun(state.Row, now) is { } current
                    && !(InteractEventRunsPlaced.TryGetValue((MapId, state.Row.Id), out DateTime placed) && placed == current)) {
                    RunInteractEvent(state, now, current, current + state.Row.LifeTime);
                }
                state.NextRun = NextInteractEventRun(state.Row, now) ?? DateTime.MaxValue;
                continue;
            }
            if (now < state.NextRun) {
                continue;
            }
            // A run that came due while the field was empty (not updated) gets what is left of it, or of the later
            // run alive now; RunInteractEvent places nothing once it is over.
            DateTime start = FieldInteractEventRules.DueRun(state.NextRun.Value, FieldInteractEventRules.CurrentRun(state.Row, now));
            RunInteractEvent(state, now, start, start + state.Row.LifeTime);
            state.NextRun = NextInteractEventRun(state.Row, now) ?? DateTime.MaxValue;
        }
    }

    // The next run start, late by a random part of randomTime (as World reads randomTime for the world bosses).
    private static DateTime? NextInteractEventRun(FieldInteractEventMetadata row, DateTime now) =>
        FieldInteractEventRules.NextRun(row.StartTime, row.EndTime, row.CycleTime, row.RandomTime, now, Random.Shared.NextDouble());

    // A run started at start (its eventDuration window is read at the start); its objects leave at leaves.
    private void RunInteractEvent(InteractEventState state, DateTime now, DateTime start, DateTime leaves) {
        // What the last run left goes first.
        foreach (string entityId in state.Objects.Keys.ToList()) {
            if (fieldChests.TryGetValue(entityId, out FieldInteract? interact) && interact.TimeEventId == state.Row.Id
                && fieldChests.TryRemove(entityId, out _)) {
                Broadcast(InteractObjectPacket.Remove(entityId));
            }
        }
        state.Objects.Clear();
        // The run counts as placed whether or not it puts anything (its prob roll is not made again).
        InteractEventRunsPlaced[(MapId, state.Row.Id)] = FieldInteractEventRules.CurrentRun(state.Row, now) ?? start;
        if (leaves <= now || !FieldInteractEventRules.InWindow(state.Row, start)
            || !FieldInteractEventRules.Runs(state.Row.Probability, Random.Shared.Next(100))) {
            return;
        }

        // Free points: no object on them, one point per entity name (two points in one name block are one place).
        var free = new List<int>();
        var names = new HashSet<string>();
        foreach (int spawnId in state.Points) {
            if (Entities.RegionSpawns.TryGetValue(spawnId, out Ms2RegionSpawn? spawn)) {
                string name = MapChestRules.EntityName(spawn.Position.X, spawn.Position.Y, spawn.Position.Z);
                if (!fieldChests.ContainsKey(name) && names.Add(name)) {
                    free.Add(spawnId);
                }
            }
        }
        int count = FieldInteractEventRules.Count(state.Row, state.Points.Count);
        foreach (int spawnId in FieldInteractEventRules.Pick(free, count, Random.Shared)) {
            if (SpawnInteractEventObject(state.Row, spawnId) is { } entityId) {
                state.Objects[entityId] = leaves;
            }
        }
    }

    private string? SpawnInteractEventObject(FieldInteractEventMetadata row, int spawnId) {
        if (!Entities.RegionSpawns.TryGetValue(spawnId, out Ms2RegionSpawn? spawn) ||
            !TableMetadata.InteractObjectTable.Entries.TryGetValue(row.InteractId, out InteractObjectMetadata? metadata)) {
            return null;
        }
        MapChestRules.Kind kind = MapChestRules.SpawnKind(spawnId);
        string name = MapChestRules.EntityName(spawn.Position.X, spawn.Position.Y, spawn.Position.Z);
        if (fieldChests.ContainsKey(name)) {
            return null;
        }
        var interactObject = new InteractMeshObject(name, new Ms2InteractMesh(row.InteractId, spawn.Position, spawn.Rotation)) {
            Model = string.IsNullOrEmpty(row.Model) ? MapChestRules.Model : row.Model,
            Asset = !string.IsNullOrEmpty(row.Asset) ? row.Asset : kind == MapChestRules.Kind.Gold ? MapChestRules.GoldAsset : MapChestRules.WoodAsset,
            NormalState = string.IsNullOrEmpty(row.Normal) ? MapChestRules.NormalState : row.Normal,
            Reactable = string.IsNullOrEmpty(row.Reactable) ? MapChestRules.ReactableState : row.Reactable,
        };
        var fieldInteract = new FieldInteract(this, NextLocalId(), interactObject.EntityId, metadata, interactObject) {
            Transform = new Transform {
                Position = spawn.Position,
                RotationAnglesDegrees = spawn.Rotation,
            },
            SpawnId = spawn.Id,
            // A chest point keeps the map chest's ways: opened once, then it hides; a gold one counts its first open.
            Chest = kind,
            TimeEventId = row.Id,
            InitialState = InteractState.Reactable,
        };
        fieldChests[interactObject.EntityId] = fieldInteract;
        Broadcast(InteractObjectPacket.Add(fieldInteract.Object));
        return interactObject.EntityId;
    }

    private void SpawnMapChest(int spawnId, int interactId, MapChestRules.Kind kind) {
        if (!Entities.RegionSpawns.TryGetValue(spawnId, out Ms2RegionSpawn? spawn) ||
            !TableMetadata.InteractObjectTable.Entries.TryGetValue(interactId, out InteractObjectMetadata? metadata)) {
            return;
        }
        string name = MapChestRules.EntityName(spawn.Position.X, spawn.Position.Y, spawn.Position.Z);
        var interactObject = new InteractMeshObject(name, new Ms2InteractMesh(
            interactId, spawn.Position, spawn.Rotation)) {
            Model = MapChestRules.Model,
            Asset = kind == MapChestRules.Kind.Gold ? MapChestRules.GoldAsset : MapChestRules.WoodAsset,
            NormalState = MapChestRules.NormalState,
            Reactable = MapChestRules.ReactableState,
        };
        var fieldInteract = new FieldInteract(this, NextLocalId(), interactObject.EntityId, metadata, interactObject) {
            Transform = new Transform {
                Position = spawn.Position,
                RotationAnglesDegrees = spawn.Rotation,
            },
            SpawnId = spawn.Id,
            Chest = kind,
            InitialState = InteractState.Reactable,
        };
        fieldChests[interactObject.EntityId] = fieldInteract;
        Broadcast(InteractObjectPacket.Add(fieldInteract.Object));
    }
    #endregion

    public FieldNpc? SpawnWorldBoss(WorldBossMetadata metadata, int eventId) {
        if (metadata.NpcIds.Length == 0 || metadata.SpawnPointIds.Length == 0) {
            logger.Warning("[WorldBoss] Metadata {Id} has no NpcIds or SpawnPointIds", metadata.Id);
            return null;
        }

        if (metadata.Unique && worldBossObjectId != 0) {
            // The boss that stands here (still fought from the run before, or the debug command's) is this run's boss: the
            // World lists this channel for the new run, and hears of that run when the boss goes.
            if (eventId != 0 && worldBossRun.MetadataId == metadata.Id && GetWorldBossNpc() != null) {
                HoldForRun(metadata, eventId);
            }
            logger.Warning("[WorldBoss] Unique boss {Id} already present in map {MapId}, skipping spawn", metadata.Id, MapId);
            return null;
        }

        // TimeEventData.Xml only uses 1 npc and spawnpointid for each event
        if (!NpcMetadata.TryGet(metadata.NpcIds.First(), out NpcMetadata? npcMetadata)) {
            logger.Warning("[WorldBoss] NPC {NpcId} not found", metadata.NpcIds.First());
            return null;
        }

        if (!Entities.RegionSpawns.TryGetValue(metadata.SpawnPointIds.First(), out Ms2RegionSpawn? regionSpawn)) {
            logger.Warning("[WorldBoss] RegionSpawn {SpawnPointId} not found in map {MapId}", metadata.SpawnPointIds.First(), MapId);
            return null;
        }

        FieldNpc? npc = SpawnNpc(npcMetadata, regionSpawn.Position, regionSpawn.Rotation);
        if (npc == null) {
            return null;
        }

        HoldForRun(metadata, eventId);
        worldBossObjectId = npc.ObjectId;
        // The kill notice (s_hunting_kill_boss) is the boss kill message every field boss death sends
        // (FieldNpc.SendKillNotices); a second notice here showed it twice.
        npc.WorldBossDeathCallback = _ => ForgetWorldBoss();
        Broadcast(FieldPacket.AddNpc(npc));
        // The client's minimap makes its icons from the proxy objects.
        Broadcast(ProxyObjectPacket.AddNpc(npc));
        logger.Information("[WorldBoss] Spawned {NpcId} (objectId={ObjectId}) for event {EventId} in map {MapId}", metadata.NpcIds[0], npc.ObjectId, eventId, MapId);
        return npc;
    }

    private void HoldForRun(WorldBossMetadata metadata, int eventId) {
        worldBossRun = (metadata.Id, eventId);
        worldBossHoldEnd = Environment.TickCount64 + (long) (metadata.LifeTime + Constant.WorldBossLeaveDelay + Constant.WorldBossMonitorInterval).TotalMilliseconds;
    }

    // The boss died, left or goes with its field: the World hears of it once. Returns its object id, 0 when it was gone.
    internal int ForgetWorldBoss() {
        int objectId = Interlocked.Exchange(ref worldBossObjectId, 0);
        if (objectId != 0) {
            ReportWorldBossGone(worldBossRun.MetadataId, worldBossRun.EventId);
        }
        return objectId;
    }

    public FieldNpc? GetWorldBossNpc() {
        if (worldBossObjectId == 0) return null;
        Mobs.TryGetValue(worldBossObjectId, out FieldNpc? npc);
        return npc;
    }

    // Called from World calls and the idle monitor (other threads): the boss id is taken once, so two despawns that
    // meet remove the boss once.
    public void DespawnWorldBoss() {
        int objectId = ForgetWorldBoss();
        if (objectId != 0) {
            RemoveNpc(objectId);
        }
    }

    // The boss of a run died, left or is not here at the run's close: the World takes this channel off the boss's list
    // (the world map's marks and its portal).
    internal void ReportWorldBossGone(int metadataId, int eventId) {
        if (eventId == 0) {
            return; // the debug command's boss: the World does not list it
        }
        FieldFactory.World.Tell(new WorldTimeEventRequest {
            WorldBossGone = new WorldTimeEventRequest.Types.WorldBossGone {
                MetadataId = metadataId,
                EventId = eventId,
                Channel = GameServer.GetChannel(),
            },
        });
    }

    // Whether the field stays open without players: a player's ad balloon that still runs, or the living boss of a run.
    // The boss is announced to every player for its LifeTime, and only the announce spawns it: a field closed in between
    // came back without it. Only for the run's time and while the boss is fought: a World that stopped during the run
    // never closes it, and the empty field would stay until the next run.
    private bool StaysOpen => fieldAdBalloons.Values.Any(fieldInteract => fieldInteract.Object is InteractBillBoardObject billboard
                                                                          && DateTime.Now.ToEpochSeconds() < billboard.ExpirationTime)
                              || worldBossRun.EventId != 0 && GetWorldBossNpc() is { } boss
                                                             && TimeEventRules.BossHoldsField(worldBossHoldEnd, boss.LastDamageTick, Environment.TickCount64);

    public void ToggleNpcSpawnPoint(int spawnId) {
        List<FieldSpawnPointNpc> spawns = fieldSpawnPointNpcs.Values.Where(spawn => spawn.Value.SpawnPointId == spawnId).ToList();
        foreach (FieldSpawnPointNpc spawn in spawns) {
            spawn.TriggerSpawn();
        }
    }

    public void SpawnInteractObject(SpawnInteractObjectMetadata metadata) {
        if (!Entities.RegionSpawns.TryGetValue(metadata.RegionSpawnId, out Ms2RegionSpawn? boxSpawn) ||
            !TableMetadata.InteractObjectTable.Entries.TryGetValue(metadata.InteractId, out InteractObjectMetadata? interactObjectMetadata)) {
            return;
        }
        Vector3B position = boxSpawn.Position;

        var interactObject = new InteractMeshObject($"EventCreate_{position.ConvertToInt()}", new Ms2InteractMesh(
            metadata.InteractId, boxSpawn.Position, boxSpawn.Rotation)) {
            Asset = metadata.Asset,
            Model = metadata.Model,
            NormalState = metadata.Normal,
            Reactable = metadata.Reactable,
            Scale = metadata.Scale,
        };

        var fieldInteract = new FieldInteract(this, NextLocalId(), interactObject.EntityId, interactObjectMetadata, interactObject) {
            Transform = new Transform {
                Position = boxSpawn.Position,
                RotationAnglesDegrees = boxSpawn.Rotation,
            },
            SpawnId = boxSpawn.Id,
            // The Add packet says reactable, so it starts so: it is never updated before it is opened.
            InitialState = InteractState.Reactable,
        };
        fieldChests[interactObject.EntityId] = fieldInteract;
        Broadcast(InteractObjectPacket.Add(fieldInteract.Object));
    }

    /// <summary>An AI createInteractObject node: the object is added where the npc stands and removed after lifeTime.</summary>
    public FieldInteract? AddAiInteractObject(AiMetadata.CreateInteractObjectNode node, Vector3 position, Vector3 rotation) {
        if (!TableMetadata.InteractObjectTable.Entries.TryGetValue(node.InteractID, out InteractObjectMetadata? interactObjectMetadata)) {
            logger.Warning("CreateInteractObject: no interact object {Id}", node.InteractID);
            return null;
        }

        int objectId = NextLocalId();
        InteractMeshObject interactObject = AiInteract.Create(objectId, node, position, rotation);
        var fieldInteract = new FieldInteract(this, objectId, interactObject.EntityId, interactObjectMetadata, interactObject) {
            Transform = new Transform {
                Position = position,
                RotationAnglesDegrees = rotation,
            },
            // As a combine spawn group's object: the Add packet says reactable.
            InitialState = InteractState.Reactable,
        };
        fieldChests[interactObject.EntityId] = fieldInteract;
        Broadcast(InteractObjectPacket.Add(fieldInteract.Object));

        TimeSpan lifeTime = AiInteract.LifeTime(node.LifeTime);
        if (lifeTime > TimeSpan.Zero) {
            Scheduler.Schedule(() => {
                if (fieldChests.TryRemove(interactObject.EntityId, out _)) {
                    Broadcast(InteractObjectPacket.Remove(interactObject.EntityId));
                }
            }, lifeTime);
        }
        return fieldInteract;
    }

    // A trigger skill block without an interval of its own fires this often.
    public const int TriggerSkillInterval = 150;

    public void AddSkill(Ms2TriggerSkill triggerSkill, in Vector3 position, in Vector3 rotation = default, int triggerId = 0) {
        if (!SkillMetadata.TryGet(triggerSkill.SkillId, triggerSkill.Level, out SkillMetadata? skillMetadata)) {
            logger.Warning("Invalid skill: {Id}", triggerSkill.SkillId);
            return;
        }

        // The block's count is how many times it fires; 0 (the default, and most of these blocks) has no limit: the
        // region fires until a trigger turns it off.
        // Its interval is the block's own (Spring Beach's springs: 5000 ms), and the first fire comes when it is
        // placed, not one interval later: a trigger that turns a 5 s spring off after 3 s still sees it fire.
        int fireCount = triggerSkill.Count > 0 ? triggerSkill.Count : int.MaxValue;
        int interval = triggerSkill.Interval > 0 ? triggerSkill.Interval : TriggerSkillInterval;
        var fieldSkill = new FieldSkill(this, NextLocalId(), FieldActor, skillMetadata, interval, fireCount, position) {
            FiresAtOnce = true,
            Position = position,
            Rotation = rotation,
            TriggerId = triggerId,
        };

        fieldSkills[fieldSkill.ObjectId] = fieldSkill;
        Forces(fieldSkill);
        Broadcast(RegionSkillPacket.Add(fieldSkill));
    }

    public void AddSkill(SkillMetadata metadata, int interval, in Vector3 position, in Vector3 rotation = default, int triggerId = 0) {
        var fieldSkill = new FieldSkill(this, NextLocalId(), FieldActor, metadata, interval, position) {
            Position = position,
            Rotation = rotation,
            TriggerId = triggerId,
        };

        fieldSkills[fieldSkill.ObjectId] = fieldSkill;
        Forces(fieldSkill);
        Broadcast(RegionSkillPacket.Add(fieldSkill));
    }

    public void AddSkill(IActor caster, SkillEffectMetadata effect, Vector3[] points, in Vector3 rotation = default) {
        if (effect.Splash == null) {
            logger.Error("Cannot add a skill without a splash to the field: {Skills}", string.Join(',', effect.Skills.Select(skill => skill.Id)));
            return;
        }

        foreach (SkillEffectMetadata.Skill skill in effect.Skills) {
            short level = SkillCastRules.LinkedLevel(caster, skill);
            if (!GlobalCastRules.TryGetSkill(SkillMetadata, skill.Id, level, out SkillMetadata? metadata)) {
                continue;
            }

            if (metadata.State is { SplashMaxCount: > 0 } state) {
                foreach (int objectId in RegionsOverLimit(fieldSkills.Values.Where(held => !held.Spent).Select(held => (held.ObjectId, held.Caster.ObjectId, held.Value.Id)),
                             caster.ObjectId, metadata.Id, state.SplashMaxCount)) {
                    RemoveSkill(objectId);
                }
            }
            int fireCount = effect.FireCount > 0 ? effect.FireCount : -1;
            var fieldSkill = new FieldSkill(this, NextLocalId(), caster, metadata, fireCount, effect.Splash, points) {
                Position = points[0],
                Rotation = rotation,
            };

            fieldSkills[fieldSkill.ObjectId] = fieldSkill;
            Forces(fieldSkill);
            Broadcast(RegionSkillPacket.Add(fieldSkill));
        }
    }

    // stateAttr splashMaxCount (SkillMetadataState.SplashMaxCount): a caster holds at most that many regions of the
    // skill. The client loads it and shows no use, so the rule is chosen here: placing one more ends the caster's
    // oldest regions of that skill (the lowest object ids, given out in placing order) until one place is left.
    // KR: 11 skills, as 10400292 (2, placed by the priest's 10400291) and 10800202 (6, placed by 10800201).
    internal static List<int> RegionsOverLimit(IEnumerable<(int ObjectId, int CasterId, int SkillId)> regions, int casterId, int skillId, int max) {
        if (max <= 0) {
            return [];
        }
        List<int> held = regions.Where(region => region.CasterId == casterId && region.SkillId == skillId)
            .Select(region => region.ObjectId).Order().ToList();
        return held.Take(Math.Max(0, held.Count - (max - 1))).ToList();
    }

    // The caster's attack that names skills in splashActiveSkillID hit (Actor.TargetAttack): every region of those
    // skills the caster placed that fires only when made to fires once (FieldSkill.Invoke). Returns how many fired.
    public int InvokeSplashes(IActor caster, IReadOnlyCollection<int> skillIds) {
        int fired = 0;
        foreach (FieldSkill fieldSkill in fieldSkills.Values) {
            if (fieldSkill.ManualOnly && fieldSkill.Caster.ObjectId == caster.ObjectId && skillIds.Contains(fieldSkill.Value.Id)
                && fieldSkill.Invoke()) {
                fired++;
            }
        }
        return fired;
    }

    // Where an npc's region of the attack goes when it is put at the point: the cells of the attack's cube magic path
    // around the point, each on the floor of its column when the map has collision (NpcSplashRules.CubeCells, OnFloor);
    // the point alone when the attack has no cube path. Empty when no cell has a floor.
    public Vector3[] NpcRegionPoints(SkillMetadataAttack attack, Vector3 point, Vector3 rotation) {
        if (attack.CubeMagicPathId == 0
            || !TableMetadata.MagicPathTable.Entries.TryGetValue(attack.CubeMagicPathId, out IReadOnlyList<MagicPath>? cube)
            || cube.Count == 0) {
            return [point];
        }

        Vector3[] cells = NpcSplashRules.CubeCells(point, cube, rotation);
        if (Navigation?.Collision is not { IsEmpty: false } collision) {
            return cells;
        }
        return NpcSplashRules.OnFloor(cells,
            cell => collision.GroundAt(cell.X, cell.Y, cell.Z, NpcSplashRules.CubeFloorReach, NpcSplashRules.CubeFloorReach));
    }

    public void AddSkill(SkillRecord record) {
        SkillMetadataAttack attack = record.Attack;
        if (!TableMetadata.MagicPathTable.Entries.TryGetValue(attack.CubeMagicPathId, out IReadOnlyList<MagicPath>? cubeMagicPaths)) {
            logger.Error("No CubeMagicPath found for {CubeMagicPath})", attack.CubeMagicPathId);
            return;
        }

        Vector3[] cubePoints;
        if (attack.CubeMagicPathId != 0) {
            // TODO: If this is a CubeMagicPath, we always align the height. Ideally we can detect the floor instead.
            record.Position = record.Position.AlignHeight();
            cubePoints = new Vector3[cubeMagicPaths.Count];
            for (int i = 0; i < cubeMagicPaths.Count; i++) {
                MagicPath magicPath = cubeMagicPaths[i];
                Vector3 rotation = default;
                if (magicPath.Rotate) {
                    rotation = record.Rotation;
                }

                Vector3 position = record.Position + magicPath.FireOffset.Rotate(rotation);
                cubePoints[i] = magicPath.IgnoreAdjust ? position : position.Align();
            }
        } else {
            cubePoints = [record.Position];
        }

        // Condition-Skills are expected to be handled separately.
        foreach (SkillEffectMetadata effect in attack.Skills.Where(effect => effect.Splash != null)) {
            if (effect.Splash == null) {
                logger.Fatal("Invalid Splash-Skill being handled: {Effect}", effect);
                continue;
            }

            AddSkill(record.Caster, effect, cubePoints, record.Rotation);
        }
    }

    private static bool FightsNpc(FieldNpc attacker, FieldNpc target) {
        NpcMetadataBasic own = attacker.Value.Metadata.Basic;
        NpcMetadataBasic other = target.Value.Metadata.Basic;
        return !target.IsScriptMarker && NpcTargetRules.FightsNpc(own.Friendly, own.AttackGroup, other.Friendly, other.DefenseGroup);
    }

    private static bool SidesWithPlayers(FieldNpc npc) => npc.Value.Metadata.Basic.Friendly == 1 && !npc.IsScriptMarker && !npc.IsCorpse;

    // The players a skill can reach: every player but a rank duel's onlookers.
    private IEnumerable<FieldPlayer> TargetPlayers => Players.Values.Where(player => !IsOnlooker(player));

    internal bool IsOnlooker(FieldPlayer player) => RankDuel?.IsOnlooker(player.Value.Character.Id) == true;

    // The living actors on the center's hostile or friendly side (as its skills pick them, GetTargetPool) whose
    // position lies between minRange and maxRange of its own; the center itself is not counted, nor the npcs on a
    // player's side (both chosen here).
    public int CountAround(IActor center, float minRange, float maxRange, bool hostile) {
        Vector3 origin = center.Position;
        var prism = new Prism(new Circle(new Vector2(origin.X, origin.Y), maxRange), origin.Z - maxRange, maxRange * 2);
        return GetTargetPool(center, [prism], hostile ? ApplyTargetType.Hostile : ApplyTargetType.Friendly, int.MaxValue, [center])
            .Count(actor => !actor.IsDead && actor.ObjectId != center.ObjectId && (hostile || center is not FieldPlayer || actor is not FieldNpc { Value.Metadata.Basic.Friendly: 1 }) &&
                            Vector3.Distance(origin, actor.Position) is var distance && distance >= minRange && distance <= maxRange);
    }

    private IEnumerable<IActor> GetTargetPool(IActor caster, Prism[] prisms, ApplyTargetType targetType, int limit, ICollection<IActor>? ignore) {
        return prisms.Filter(TargetSource(caster, targetType), limit, ignore);
    }

    // The actors of the kinds a caster's range takes (ApplyTargetType), wherever they stand. The client's target
    // filter (FilterTarget, basecollision.cpp:784) leaves out the holders of an enabled hide buff (Motion hide, the
    // assassin's Dark Sight 10800051) unless the range's applyTarget, with the caster's forceApplyTarget ORed in, has
    // bit 4 (RegionBuff 5, RegionBuff2 6 and 7 have it); every search here goes through it.
    private IEnumerable<IActor> TargetSource(IActor caster, ApplyTargetType targetType) {
        IEnumerable<IActor> source = TargetKinds(caster, targetType);
        if (caster is FieldNpc { CubeUid: not 0 } && this is HomeFieldManager home) {
            source = source.Where(actor => actor is not FieldPlayer player || home.Traps.Reaches(player));
        }
        return TakesHidden(caster, targetType) ? source : source.Where(actor => !IsHidden(actor));
    }

    private static int ForceApplyTarget(IActor caster) => caster is FieldPlayer { Buffs: not null } player ? player.Buffs.ForceApplyTarget() : 0;

    public static bool TakesHidden(IActor caster, ApplyTargetType targetType) => (((int) targetType | ForceApplyTarget(caster)) & 4) != 0;

    public static bool IsHidden(IActor actor) => actor.Buffs is { } held && held.Hidden();

    private IEnumerable<IActor> TargetKinds(IActor caster, ApplyTargetType targetType) {
        // A rank duel's onlookers take no part: their skills reach no one, and no one's reach them.
        if (caster is FieldPlayer onlooker && IsOnlooker(onlooker)) {
            return [];
        }
        // A friendly npc (e.g. a cannon a player fires by InteractNpc) sides with the players: its hostile
        // targets are the mobs it fights (NpcTargetRules.FightsNpc) and its friendly targets the players.
        if (caster is FieldNpc { Value.Metadata.Basic.Friendly: > 0 } friendlyCaster and not FieldPet) {
            switch (targetType) {
                case ApplyTargetType.Hostile:
                    return Mobs.Values.Where(mob => FightsNpc(friendlyCaster, mob));
                case ApplyTargetType.Friendly:
                    return TargetPlayers;
            }
        }
        // A player's buffs may widen what the skill takes (forceApplyTarget, as the client's target filter
        // FilterTarget ORs it into the query): bit 2 adds the friendly players to a hostile skill (a boss's charm
        // makes the holder hit its allies), bit 1 adds the mobs to a friendly one.
        int force = ForceApplyTarget(caster);
        // applyTarget is a flag set in the client's filter (FilterTarget, basecollision.cpp:784): 1 hostile, 2 friendly,
        // 4 takes the untargetable (TakesHidden), 8 pets. So 3 and 7 are both kinds, 5 hostile and 6 friendly (each plus
        // bit 4 for 5, 6 and 7): a player's range takes the union of the hostile and the friendly pool, which is every
        // mob and player for 7 (the object weapons of the lifted cubes are 5: KR 99901033). A monster's 3 and 7 (damage
        // and debuff rows: bubbles, mines, boss attacks) take its hostile pool like 1, never the mobs around it; its 5
        // and 6, and any other caster's, keep the players.
        if (targetType is ApplyTargetType.Player1 or ApplyTargetType.Player4 && caster is FieldNpc) {
            return TargetKinds(caster, ApplyTargetType.Hostile);
        }
        if (targetType is ApplyTargetType.Player1 or ApplyTargetType.RegionBuff or ApplyTargetType.RegionBuff2 or ApplyTargetType.Player4
            && caster is FieldPlayer) {
            bool hostile = targetType is ApplyTargetType.Player1 or ApplyTargetType.RegionBuff or ApplyTargetType.Player4;
            bool friendly = targetType is ApplyTargetType.Player1 or ApplyTargetType.RegionBuff2 or ApplyTargetType.Player4;
            IEnumerable<IActor> pools = hostile ? TargetKinds(caster, ApplyTargetType.Hostile) : [];
            if (friendly) {
                // A range of both kinds is one that harms (the lifted cubes' weapons): it leaves out the npcs on the
                // players' side, as before (chosen here).
                pools = pools.Concat(TargetKinds(caster, ApplyTargetType.Friendly)
                    .Where(actor => targetType is ApplyTargetType.RegionBuff2 || actor is not FieldNpc));
            }
            return pools.DistinctBy(actor => actor.ObjectId);
        }
        switch (targetType) {
            case ApplyTargetType.Friendly:
                if (caster is FieldNpc) {
                    return Mobs.Values;
                } else if (caster is FieldPlayer friendlyPlayer) {
                    // The client's friendly filter (FilterTarget, basecollision.cpp:784) takes a player only while the
                    // caster's hostility test (PC::vfunc_122) gives 0: on a pk field an enemy gets no heal. Chosen here: in a
                    // field game off a pk field the friendly pool stays every player (the client test there is not the game's).
                    IEnumerable<FieldPlayer> friends = PkField
                        ? TargetPlayers.Where(player => !PlayerHostile(friendlyPlayer, player))
                        : TargetPlayers;
                    // The filter also takes the npcs of the players' own team (its friendly value is 1; one of 2 is never a
                    // target, PCBase::vfunc_116): the original's packets name an escorted npc in a priest's holy region.
                    // The players come first, so an npc takes no place of theirs in the target count (chosen here).
                    IEnumerable<IActor> side = friends.Cast<IActor>().Concat(Npcs.Values.Where(SidesWithPlayers));
                    return (force & 1) != 0 ? side.Concat(Mobs.Values) : side;
                }
                Log.Debug("Unhandled ApplyTargetType:{Entity} for {caster.GetType()}", targetType, caster.GetType());
                return [];
            case ApplyTargetType.Hostile:
                // A summoned battle pet's hostiles are the monsters; a wild pet's, the players.
                if (caster is FieldPet { Battles: true }) {
                    return Mobs.Values;
                }
                if (caster is FieldPet) {
                    return TargetPlayers;
                }
                if (caster is FieldNpc monster) {
                    // The players and the friendly npcs the monster fights (a barrier a script waits on to fall).
                    return TargetPlayers.Cast<IActor>().Concat(Npcs.Values.Where(npc => FightsNpc(monster, npc)));
                } else if (caster is FieldPlayer casterPlayer) {
                    if ((force & 2) != 0) {
                        return Mobs.Values.Cast<IActor>().Concat(TargetPlayers);
                    }
                    // In a rank duel's fight or a PvP zone the other side's players are hostile too; in Hide and Seek
                    // the seekers' skills reach the hiders; on a pk field the players the pk rule makes hostile.
                    if (FieldGameRuns || PkField) {
                        return Mobs.Values.Cast<IActor>()
                            .Concat(TargetPlayers.Where(player => PlayerHostile(casterPlayer, player)));
                    }
                    return Mobs.Values;
                }
                Log.Debug("Unhandled ApplyTargetType:{Entity} for {caster.GetType()}", targetType, caster.GetType());
                return [];
            case ApplyTargetType.HungryMobs:
                return Pets.Values.Where(pet => pet.OwnerId == 0);
            case ApplyTargetType.RegionBuff:
            case ApplyTargetType.RegionBuff2:
                return TargetPlayers;
            default:
                Log.Debug("Unhandled SkillEntity:{Entity}", targetType);
                return [];
        }
    }

    // Whether a splash's areas touch the caster's own hit box (SkillUtils.HitShape: a rider's is the ride's box).
    public static bool AreaHasCaster(Prism[] prisms, IActor caster) => prisms.Any(prism => prism.Intersects(SkillUtils.HitShape(caster)));

    public IEnumerable<IActor> GetTargets(IActor caster, Prism[] prisms, SkillMetadataRange range, int targetCount, ICollection<IActor>? ignore = null, TargetSort? sort = null) {
        if (targetCount <= 0) {
            return [];
        }

        // Caster is always excluded from the pool; re-added explicitly per IncludeCaster semantics
        ICollection<IActor> poolIgnore = ignore != null ? [.. ignore, caster] : [caster];

        // A buff's region lies in its holder's field, which its caster may not be in.
        bool takesCaster = caster.Field == this && TakesCaster(caster, range) && (!ServerTableMetadata.FeatureTable.IsOn(SplashIncludeCasterFeature)
            || AreaHasCaster(prisms, caster));
        switch (takesCaster ? range.IncludeCaster : IncludeCasterType.Exclude) {
            case IncludeCasterType.Priority: {
                    // Caster guaranteed as first target; pool fills remaining slots
                    IActor[] pool = SelectTargets(caster, prisms, range, targetCount - 1, poolIgnore, sort).ToArray();
                    return Enumerable.Repeat<IActor>(caster, 1).Concat(pool);
                }
            case IncludeCasterType.Last: {
                    // Pool fills all slots; caster appended only if fewer than targetCount were found
                    IActor[] pool = SelectTargets(caster, prisms, range, targetCount, poolIgnore, sort).ToArray();
                    return pool.Length < targetCount ? pool.Concat(Enumerable.Repeat<IActor>(caster, 1)) : pool;
                }
            default: // Exclude
                return SelectTargets(caster, prisms, range, targetCount, poolIgnore, sort);
        }
    }

    // The client's search (CBaseCollision::Detect, basecollision.cpp:240-300) reads this feature for its caster: off
    // (KR), the caster it finds is put first before the shape is tested, wherever he stands; on, only once the shape
    // hits him.
    public const string SplashIncludeCasterFeature = "SplashIncludeCaster";

    // Whether a range's includeCaster may add its caster. The client's search (CBaseCollision::Detect) puts the caster
    // first only when he passes the same target filter as the others (FilterTarget, basecollision.cpp:784, on the
    // range's applyTarget with the caster's forceApplyTarget ORed in): the friendly bit takes him, but the hostile bit
    // alone takes him only when his own team is 2 (PCBase::vfunc_122 compares teams; an npc's team is its friendly
    // value), so a monster's hostile splash with includeCaster (60036032, Lazy Stumpy's) does not hit the monster.
    // The same filter leaves out a hidden caster unless the flags have bit 4 (TargetSource).
    // The hungry mob bit (8) takes a wild pet, and nothing else unless a friendly or hostile bit does: a player's
    // snare (93000002, includeCaster 1) does not take its player, as the client's query never returns him.
    // Chosen here: a range of no kind keeps the caster as before.
    private static bool TakesCaster(IActor caster, SkillMetadataRange range) {
        int flags = (int) range.ApplyTarget | ForceApplyTarget(caster);
        if ((flags & 4) == 0 && IsHidden(caster)) {
            return false;
        }
        if ((flags & (int) ApplyTargetType.HungryMobs) != 0 && caster is FieldPet { OwnerId: 0 }) {
            return true;
        }
        if ((flags & (int) ApplyTargetType.Friendly) != 0) {
            return true;
        }
        if ((flags & (int) ApplyTargetType.Hostile) == 0) {
            return (flags & (int) ApplyTargetType.HungryMobs) == 0;
        }
        return caster is FieldNpc { Value.Metadata.Basic.Friendly: 2 };
    }

    // The range's pool in its prisms; with a target choice (Select) or a search frame (sort) the whole pool is
    // filtered and put in order before the target count is taken, as the client's search does.
    private IEnumerable<IActor> SelectTargets(IActor caster, Prism[] prisms, SkillMetadataRange range, int limit, ICollection<IActor>? ignore, TargetSort? sort) {
        if (!range.Select.Active() && sort == null && !range.Filters()) {
            return GetTargetPool(caster, prisms, range.ApplyTarget, limit, ignore);
        }
        IEnumerable<IActor> pool = GetTargetPool(caster, prisms, range.ApplyTarget, int.MaxValue, ignore)
            .Where(target => !RangeTargetSelect.Excludes(range, target));
        if (!range.Select.Active() && sort == null) {
            return pool.Take(limit);
        }
        return PlayersFirst(caster, RangeTargetSelect.Apply(range.Select, caster, pool, range.Type, sort)).Take(limit);
    }

    // A player's sorted targets with the npcs on the players' side after everyone else, so an npc takes no place of
    // theirs in the target count under a sort either (TargetKinds; chosen here).
    private static IEnumerable<IActor> PlayersFirst(IActor caster, IEnumerable<IActor> sorted) =>
        caster is FieldPlayer ? sorted.OrderBy(actor => actor is FieldNpc npc && SidesWithPlayers(npc)) : sorted;

    public IEnumerable<IActor> GetTargets(SkillRecord record, ICollection<IActor>? ignore = null) {
        Prism[] prisms = [record.Attack.GetPrism(record.ImpactPosition, record.Rotation.Z)];
        TargetSort sort = record.Attack.GetTargetSort(record.ImpactPosition, record.Rotation.Z);
        return GetTargets(record.Caster, prisms, record.Attack.Range, record.Attack.TargetCount, ignore, sort);
    }

    // The actors a player's target packet names (Skill sub 1): found[i] is the actor of ids[i], or null when it is
    // not one the cast's range takes (TargetSource's kinds, living or a corpse as Prism.Filter takes them,
    // RangeTargetSelect.Excludes, and a target choice of mode 2 that keeps only the passing ones; mode 3 depends on
    // the whole pool and is let through), or is the caster while the range leaves it out. The field's actors are gone
    // through once for the whole packet.
    public void FindTargets(SkillRecord record, ReadOnlySpan<int> ids, IActor?[] found) {
        IActor caster = record.Caster;
        SkillMetadataRange range = record.Attack.Range;
        foreach (IActor actor in TargetSource(caster, range.ApplyTarget)) {
            if (actor.ObjectId == caster.ObjectId || actor.IsDead && actor is not FieldNpc { IsCorpse: true }) {
                continue;
            }
            int index = ids.IndexOf(actor.ObjectId);
            if (index < 0 || RangeTargetSelect.Excludes(range, actor)
                || range.Select is { Mode: 2 } select && !RangeTargetSelect.Passes(select, caster, actor)) {
                continue;
            }
            for (; index < ids.Length; index++) {
                if (ids[index] == actor.ObjectId) {
                    found[index] = actor;
                }
            }
        }
        if (range.IncludeCaster != IncludeCasterType.Exclude && TakesCaster(caster, range) && !caster.IsDead && !(caster is FieldPlayer player && IsOnlooker(player))) {
            for (int index = 0; index < ids.Length; index++) {
                if (ids[index] == caster.ObjectId) {
                    found[index] = caster;
                }
            }
        }
    }

    // An arrow step's hits (StateSkill FUN_1417e9d20, DetectWithMatrixRotation): the range's actors in the query box
    // but the caster, less the ones the step leaves out (hit already, or off the step's own box), then the range's
    // target choice, once, and the step's order, as the client's search applies its exclusion before both.
    public List<IActor> GetStepTargets(IActor caster, Prism query, SkillMetadataRange range, Func<IActor, bool> hits, TargetSort sort) {
        IEnumerable<IActor> pool = GetTargetPool(caster, [query], range.ApplyTarget, int.MaxValue, [caster])
            .Where(target => target.ObjectId != caster.ObjectId && hits(target) && !RangeTargetSelect.Excludes(range, target));
        return PlayersFirst(caster, RangeTargetSelect.Apply(range.Select, caster, pool, SkillRegion.Box, sort)).ToList();
    }

    // The client's bounce search: a cylinder of the arrow's bounce radius, 150 high, around the last hit; nearest first.
    private const float BounceSearchHeight = 150f;

    public IReadOnlyList<IActor> GetBounceTargets(SkillRecord record, IActor from) {
        Vector3 origin = from.Position;
        var prism = new Prism(new Circle(new Vector2(origin.X, origin.Y), record.Attack.Arrow.BounceRadius), origin.Z, BounceSearchHeight);
        return GetTargetPool(record.Caster, [prism], record.Attack.Range.ApplyTarget, int.MaxValue, [record.Caster])
            .Where(target => !RangeTargetSelect.Excludes(record.Attack.Range, target))
            .OrderBy(target => Vector3.DistanceSquared(target.Position, origin))
            .ToList();
    }

    public void RemoveSkill(int objectId) {
        if (fieldSkills.Remove(objectId, out FieldSkill? removed)) {
            ForceZones.End(objectId, Environment.TickCount64);
            // drop the ones past the hit window here too, so a field nobody breaks anything in keeps only 5 s of them
            foreach ((int oldId, (_, long removedTick)) in removedSkills) {
                if (SkillHitRules.TooLate(FieldTick, removedTick)) {
                    removedSkills.TryRemove(oldId, out _);
                }
            }
            removedSkills[objectId] = (removed, FieldTick);
            Broadcast(RegionSkillPacket.Remove(objectId));
        }
    }

    public void RemoveSkillByTriggerId(int triggerId) {
        foreach (FieldSkill fieldSkill in fieldSkills.Values.Where(skill => skill.TriggerId == triggerId)) {
            fieldSkills.Remove(fieldSkill.ObjectId, out _);
            ForceZones.End(fieldSkill.ObjectId, Environment.TickCount64);
            Broadcast(RegionSkillPacket.Remove(fieldSkill.ObjectId));
        }
    }

    // The client takes a region skill's push from its first motion.
    private void Forces(FieldSkill skill) {
        if (skill.Value.Data.Motions is [{ MotionProperty.PushSpeed: > 0 } first, ..]) {
            ForceZones.Add(skill, first.MotionProperty, Environment.TickCount64, skill.Points);
        }
    }

    // Cube skills are server-side only and do not need to be broadcast to clients.
    // They are static map hazards that persist for the lifetime of the field, ticking at the map's interval.
    private void AddCubeSkill(SkillMetadata metadata, in Vector3 position, in Vector3 rotation = default) {
        Vector3 adjustedPosition = position;
        adjustedPosition.Z += FieldAccelerationStructure.BLOCK_SIZE;
        var fieldSkill = new FieldSkill(this, NextLocalId(), FieldActor, metadata,
            (int) CubeSkillRules.Interval(Metadata.Property.CubeSkillIntervalTime, Constants.GlobalCubeSkillIntervalTime).TotalMilliseconds, adjustedPosition) {
            Position = adjustedPosition,
            Rotation = rotation,
            Source = SkillSource.Cube,
            CubePosition = SplashTiming.TilePoint(position),
        };
        cubeSkills[fieldSkill.ObjectId] = fieldSkill;
        Forces(fieldSkill);
    }
    #endregion

    public void AddFieldProperty(IFieldProperty fieldProperty) {
        fieldProperties[fieldProperty.Type] = fieldProperty;
        Broadcast(FieldPropertyPacket.Add(fieldProperty));
    }

    public void RemoveFieldProperty(FieldProperty fieldProperty) {
        fieldProperties.Remove(fieldProperty, out _);
        Broadcast(FieldPropertyPacket.Remove(fieldProperty));
    }

    // Takes the teams' name tag marks away when the field has them (a field built without its properties, as in tests,
    // has none).
    public void ClearUserTagSymbol() {
        if (fieldProperties?.ContainsKey(FieldProperty.UserTagSymbol) == true) {
            RemoveFieldProperty(FieldProperty.UserTagSymbol);
        }
    }

    // The sight radius of the field's SightRange property, or null when sight is not limited (no default is added; a
    // field built without its properties, as in tests, has none).
    public float? SightRange => fieldProperties != null && fieldProperties.TryGetValue(FieldProperty.SightRange, out IFieldProperty? property)
        && property is FieldPropertySightRange sightRange ? sightRange.Range : null;

    public IFieldProperty GetFieldProperty(FieldProperty type) {
        if (fieldProperties.TryGetValue(type, out IFieldProperty? fieldProperty)) {
            return fieldProperty;
        }
        fieldProperty = new FieldPropertySightRange();
        AddFieldProperty(fieldProperty);
        return fieldProperty;
    }

    public void SetBackground(string ddsPath) {
        background = ddsPath;
        Broadcast(FieldPropertyPacket.Background(background));
    }

    /// <summary>
    /// An AI createRandomRoom node (the ShadowGate npcs, at their death): an Event portal at the npc for
    /// durationSeconds, to a room of the randomroom row. The room itself is made at the first entry
    /// (UseRandomRoomPortal).
    /// </summary>
    public FieldPortal? SpawnRandomRoomPortal(int randomRoomId, int durationSeconds, Vector3 position, Vector3 rotation) {
        RoomRandomTable table = ServerTableMetadata.RoomRandomTable;
        if (!table.RandomRooms.TryGetValue(randomRoomId, out RandomRoomMetadata? randomRoom)) {
            logger.Warning("createRandomRoom: no randomroom {Id} in room_random.xml", randomRoomId);
            return null;
        }
        if (!RandomRoomRules.Opens(randomRoom.Prob, Random.Shared.Next(RandomRoomRules.ProbScale))) {
            return null;
        }

        int totalWeight = RandomRoomRules.TotalWeight(randomRoom.Refs);
        int? roomId = totalWeight > 0 ? RandomRoomRules.PickRoom(randomRoom.Refs, Random.Shared.Next(totalWeight)) : null;
        if (roomId is null || !table.Rooms.TryGetValue(roomId.Value, out RandomRoomFieldMetadata? room) || room.FieldIds.Length == 0) {
            logger.Warning("createRandomRoom: randomroom {Id} gives no room with a field ({RoomId})", randomRoomId, roomId);
            return null;
        }

        // Every shipped room has one field; with more, one is picked.
        int mapId = room.FieldIds[Random.Shared.Next(room.FieldIds.Length)];
        var portal = new Portal(NextLocalId(), mapId, -1, PortalType.Event, PortalActionType.Interact, position, rotation,
            new Vector3(200, 200, 250), 0, 0, true, false, true);
        FieldPortal fieldPortal = SpawnPortal(portal);
        fieldPortal.Model = room.AssetName;
        fieldPortal.EndTick = FieldTick + (long) TimeSpan.FromSeconds(Math.Max(durationSeconds, 1)).TotalMilliseconds;
        fieldPortal.RandomRoom = room;
        Broadcast(PortalPacket.Add(fieldPortal));
        return fieldPortal;
    }

    public void SetRoomTimer(RoomTimerType type, int duration) {
        SetRoomTimer(type, duration, expiresRoom: true);
    }

    public void SetRoomTimer(RoomTimerType type, int duration, bool expiresRoom) {
        RoomTimer = new RoomTimer(this, type, duration, expiresRoom);
    }

    protected void SetRoomTimer(RoomTimer timer) {
        RoomTimer = timer;
    }

    // A red envelope's shares, not on the field yet: nobody can claim one until AddHongBao.
    public HongBao CreateHongBao(FieldPlayer owner, int sourceItemId, int itemId, int totalUser, int durationSec, int itemCount) =>
        new(this, owner, sourceItemId, NextLocalId(), itemId, totalUser, FieldTick, durationSec, itemCount);

    // Opens the envelope to the others on the field once its opener has a share (ownerAmount).
    public void AddHongBao(HongBao hongBao, int ownerAmount) {
        if (!hongBaos.TryAdd(hongBao.ObjectId, hongBao)) {
            logger.Error("Failed to add hongbao {ObjectId}", hongBao.ObjectId);
            return;
        }
        Broadcast(PlayerHostPacket.UseHongBao(hongBao, ownerAmount));
    }

    // False when the cell already holds a reactor (the client checks the same by name). A character may place any
    // number of them, as the client lets it (CanCreateReactor); the field holds at most MaxPerField.
    public bool TryAddReactor(ReactorTable.Entry metadata, Vector3 position, long ownerId, [NotNullWhen(true)] out FieldReactor? reactor) {
        (int X, int Y, int Z) cell = ReactorRules.Cell(position);
        string name = ReactorRules.Name(ReactorRules.CellKey(cell));
        Vector3 center = ReactorRules.CellCenter(cell);
        reactor = null;
        lock (reactorAddLock) {
            if (metadata.States.Length == 0 || fieldReactors.Values.Any(other => other.Name == name)) {
                return false;
            }
            if (fieldReactors.Count >= ReactorRules.MaxPerField) {
                return false;
            }
            if (!CanPlaceReactor(center)) {
                return false;
            }

            reactor = new FieldReactor(this, NextLocalId(), name, metadata, center, default, ownerId);
            if (!fieldReactors.TryAdd(reactor.ObjectId, reactor)) {
                reactor = null;
                return false;
            }
        }

        Broadcast(ReactorPacket.Add(reactor.ObjectId, reactor.Name, metadata.Id, reactor.Position, reactor.Rotation,
            reactor.StateIndex, reactor.StateTime, reactor.Connected));
        return true;
    }

    // The placement tests of the client's CheckReactorPlacement that the server can repeat.
    private bool CanPlaceReactor(Vector3 center) {
        IEnumerable<Vector3> interacts = fieldInteracts.Values.Select(interact => interact.Position)
            .Concat(fieldFunctionInteracts.Values.Select(interact => interact.Position))
            .Concat(fieldAdBalloons.Values.Select(interact => interact.Position))
            .Concat(fieldChests.Values.Select(interact => interact.Position));
        if (!ReactorRules.IsClear(center, interacts)) {
            return false;
        }
        // Friendly NPCs (kind 2) that are alive, by the centre of their own cell.
        IEnumerable<Vector3> npcs = Npcs.Values
            .Where(npc => !npc.IsDead && npc.Value.Metadata.Basic.Friendly == 2)
            .Select(npc => ReactorRules.CellCenter(ReactorRules.Cell(npc.Position)));
        if (!ReactorRules.IsClear(center, npcs)) {
            return false;
        }
        if (fieldPortals.Values.Any(portal => ReactorRules.InBox(center, portal.Position, portal.Value.Dimension))) {
            return false;
        }
        // The client samples the ground under the cell; the server asks for walkable ground there.
        return ValidPosition(center);
    }

    public void RemoveReactor(int objectId) {
        if (fieldReactors.TryRemove(objectId, out _)) {
            Broadcast(ReactorPacket.Remove(objectId));
        }
    }

    public bool TryGetReactor(int objectId, [NotNullWhen(true)] out FieldReactor? reactor) {
        return fieldReactors.TryGetValue(objectId, out reactor);
    }

    public void RemoveHongBao(int objectId) {
        hongBaos.TryRemove(objectId, out _);
    }

    public bool TryGetHongBao(int objectId, [NotNullWhen(true)] out HongBao? hongBao) {
        return hongBaos.TryGetValue(objectId, out hongBao);
    }


    #region Player Managed
    // GuideObject is not added to the field, it will be managed by |GameSession.State|
    public FieldGuideObject SpawnGuideObject(IActor<Player> owner, IGuideObject guideObject, Vector3 position = default) {
        if (position == default) {
            position = owner.Position;
        }
        var fieldGuideObject = new FieldGuideObject(this, NextLocalId(), guideObject) {
            CharacterId = owner.Value.Character.Id,
            Position = position,
            // rotation?
        };

        return fieldGuideObject;
    }

    public FieldInstrument SpawnInstrument(IActor<Player> owner, InstrumentMetadata instrument) {
        var fieldInstrument = new FieldInstrument(this, NextLocalId(), instrument) {
            OwnerId = owner.ObjectId,
            Position = owner.Position + new Vector3(0, 0, 1),
            Rotation = owner.Rotation,
        };

        fieldInstruments[fieldInstrument.ObjectId] = fieldInstrument;

        return fieldInstrument;
    }

    public FieldPortal SpawnEventPortal(FieldPlayer player, int fieldId, int portalDurationTick, string password, int maxCount) {
        var portal = new Portal(NextLocalId(), fieldId, -1, PortalType.Event, PortalActionType.Interact, player.Position, player.Rotation, new Vector3(200, 200, 250), 0, 0, true, false, true);
        FieldPortal fieldPortal = SpawnPortal(portal);
        fieldPortal.Model = "Eff_Com_Portal_E";
        fieldPortal.Password = password;
        fieldPortal.OwnerName = player.Value.Character.Name;
        fieldPortal.EndTick = Environment.TickCount64 + portalDurationTick;
        fieldPortal.MassiveMaxCount = maxCount;
        Broadcast(PortalPacket.Add(fieldPortal));
        return fieldPortal;
    }

    // The home OX quiz event's portal (type UgcOx) at the host's place: the client's use of it sends HomeAction 10
    // sub 5, and its RequestMoveField after the s2c 5 box comes back to UsePortal. The look is the event portal's.
    public FieldPortal SpawnUgcOxPortal(FieldPlayer host) {
        var portal = new Portal(NextLocalId(), UgcOxRules.StadiumMapId, UgcOxRules.SpectatorPortalId, PortalType.UgcOx, PortalActionType.Interact,
            host.Position, host.Rotation, new Vector3(200, 200, 250), 0, 0, true, false, true);
        FieldPortal fieldPortal = SpawnPortal(portal);
        fieldPortal.Model = "Eff_Com_Portal_E";
        fieldPortal.OwnerName = host.Value.Character.Name;
        Broadcast(PortalPacket.Add(fieldPortal));
        return fieldPortal;
    }

    // plot: the plot the cube is placed in, which owns a mannequin's items; without it no mannequin is set up.
    // announce false: the cube's records (its FunctionCube state, a mannequin's doll) wait for ShowPlacedCube, which
    // sends the state after the cube's place. The client reads a state record only for a cube it has (CFunctionCubeService::
    // ReadCubeState, functioncubeobject.cpp:2603-2625), so a record sent before the place was dropped and a placed
    // nest showed its growth only at the next field entry.
    public FieldFunctionInteract? AddFieldFunctionInteract(PlotCube cube, Plot? plot = null, bool announce = true) {
        if (cube.Interact == null) {
            return null;
        }
        var fieldInteract = new FieldFunctionInteract(this, NextLocalId(), cube.Interact, cube.Id) {
            Position = cube.Position,
            Rotation = new Vector3(0, 0, cube.Rotation),
            ItemId = cube.ItemId,
            PlotNumber = plot?.Number,
        };

        fieldFunctionInteracts[cube.Interact.Id] = fieldInteract;

        if (announce) {
            Broadcast(FunctionCubePacket.AddFunctionCube(cube.Interact));
        }

        if (plot != null && FittingDollRules.Allowed(plot.MapId) && cube.Interact.Metadata.FittingDoll is { } dollData) {
            AddFittingDoll(cube, plot, dollData, announce);
        }

        return fieldInteract;
    }

    // A cube added with announce false, to the field's players: place is its CubePacket.PlaceCube or ReplaceCube.
    // A mannequin's doll goes before its cube. The client then makes the doll with the cube (CubeMapInformationService::
    // CreateCube, 0x1410bd080). With the cube first it makes a stand-in of the animation "Empty", which no client has,
    // and swaps it for the doll; when the stand-in is gone before the client finds that out, it reads the freed asset and
    // crashes (AnimationService::HandleCacheResponse). The state record goes after the cube, see AddFieldFunctionInteract.
    public void ShowPlacedCube(PlotCube cube, ByteWriter place) {
        bool function = cube.Interact != null && fieldFunctionInteracts.ContainsKey(cube.Interact.Id);
        if (function && cube.Interact!.Metadata.FittingDoll is not null && fittingDolls.TryGetValue(cube.Id, out FieldFittingDoll? doll)) {
            Broadcast(FittingDollPacket.Load(doll, doll.Items.Values));
        }
        Broadcast(place);
        if (function) {
            Broadcast(FunctionCubePacket.AddFunctionCube(cube.Interact!));
        }
    }

    public bool RemoveFieldFunctionInteract(string entityId) {
        if (!fieldFunctionInteracts.TryRemove(entityId, out FieldFunctionInteract? removed)) {
            return false;
        }
        if (fittingDolls.TryRemove(removed.CubeId, out FieldFittingDoll? doll)) {
            // A put on or take off that holds the lock finishes first; one that waits for it finds the doll gone.
            lock (doll.Lock) {
                doll.Removed = true;
            }
            Broadcast(FittingDollPacket.Remove(doll));
        }
        return true;
    }

    #region Fitting dolls
    private readonly ConcurrentDictionary<long, FieldFittingDoll> fittingDolls = new();

    private void AddFittingDoll(PlotCube cube, Plot plot, FunctionCubeMetadata.FittingDollData data, bool announce) {
        var doll = new FieldFittingDoll(NextLocalId(), cube, plot, data);
        using (GameStorage.Request db = GameStorage.Context()) {
            foreach (Item item in db.GetItemGroups(cube.Id, ItemGroup.FittingDoll).GetValueOrDefault(ItemGroup.FittingDoll) ?? []) {
                doll.Items[(EquipSlot) item.Slot] = item;
            }
        }
        fittingDolls[cube.Id] = doll;
        if (announce) {
            Broadcast(FittingDollPacket.Load(doll, doll.Items.Values));
        }
    }

    public FieldFittingDoll? GetFittingDoll(long cubeUid) => fittingDolls.GetValueOrDefault(cubeUid);
    #endregion

    #region Maids
    // A placed maid by cube uid and its npc's object id, 0 until the field thread has spawned the npc.
    private sealed class MaidSlot(Maid maid) {
        public Maid Maid { get; } = maid;
        public int NpcObjectId;
    }
    private readonly ConcurrentDictionary<long, MaidSlot> maids = new();

    // The maid of a maid cube placed on plot: its row, made on the first placement, and its npc on the cube. The
    // slot is held at once; the npc is spawned on the field thread (the crowd is not thread safe). The FieldMaid
    // add goes first: the client looks the npc's maid up by the maid uid of its FieldAddNpc.
    // announce: the maid is new to its owner's list under this uid (moved from its storage item), as a hired one is.
    public void AddMaid(PlotCube cube, Plot plot, bool announce = false) {
        int maidId = MaidRules.MaidId(cube.Metadata, plot.IsPlanner);
        if (maidId == 0 || maids.ContainsKey(cube.Id)) {
            return;
        }
        if (!TableMetadata.MaidTable.Entries.TryGetValue(maidId, out MaidTable.Entry? entry) || !NpcMetadata.TryGet(entry.NpcId, out NpcMetadata? npc)) {
            logger.Warning("No maid data for maid {MaidId} of cube {CubeUid}", maidId, cube.Id);
            return;
        }
        // The client draws a maid as a friendly npc; a hostile one would be a mob that can be hit and killed.
        if (npc.Basic.Friendly <= 0) {
            logger.Warning("Maid npc {NpcId} of maid {MaidId} is not friendly, not placed", npc.Id, maidId);
            return;
        }

        Maid? maid;
        bool hired = false;
        using (GameStorage.Request db = GameStorage.Context()) {
            maid = db.GetMaid(cube.Id);
            if (maid == null) {
                maid = db.CreateMaid(MaidRules.Hire(cube, maidId, plot.OwnerId, DateTime.UtcNow.ToEpochSeconds(), Constants.PeriodOfMaidEmployment));
                hired = maid != null;
            }
        }
        if (maid == null) {
            // Another field may have made the row first (the create then fails on its key): read it again.
            using GameStorage.Request db = GameStorage.Context();
            maid = db.GetMaid(cube.Id);
        }
        if (maid == null) {
            logger.Warning("Failed to load the maid of cube {CubeUid}", cube.Id);
            return;
        }

        var slot = new MaidSlot(maid);
        if (!maids.TryAdd(cube.Id, slot)) {
            return;
        }
        Vector3 position = cube.Position;
        var rotation = new Vector3(0, 0, cube.Rotation);
        Scheduler.Schedule(() => {
            if (!maids.TryGetValue(slot.Maid.Uid, out MaidSlot? current) || current != slot) {
                return; // removed before the field thread got to it
            }
            // No AI script: active maids wander within the home plot's walkable floor cells via their
            // action routines, and expired maids stand idle on their furnishing.
            FieldNpc? fieldNpc = SpawnNpc(npc, position, rotation, disableAi: true, maidUid: slot.Maid.Uid);
            if (fieldNpc == null) {
                maids.TryRemove(new KeyValuePair<long, MaidSlot>(slot.Maid.Uid, slot));
                return;
            }
            slot.NpcObjectId = fieldNpc.ObjectId;
            Broadcast(FieldMaidPacket.Add(slot.Maid));
            Broadcast(FieldPacket.AddNpc(fieldNpc));
            Broadcast(ProxyObjectPacket.AddNpc(fieldNpc));
            if (hired || announce) {
                SendToMaidOwner(slot.Maid.OwnerId, UserMaidPacket.Add(slot.Maid));
                if (MaidRules.IsCrafting(slot.Maid)) {
                    SendToMaidOwner(slot.Maid.OwnerId, MaidCraftItemPacket.Add(slot.Maid));
                }
            }
        });
    }

    // The npc goes first, then the maid, in one field-thread action: the client keeps no npc that names a gone maid.
    public void RemoveMaid(long cubeUid) {
        if (!maids.TryRemove(cubeUid, out MaidSlot? removed)) {
            return;
        }
        Scheduler.Schedule(() => {
            if (removed.NpcObjectId == 0) {
                return; // never spawned, so never sent
            }
            RemoveNpcNow(removed.NpcObjectId);
            Broadcast(FieldMaidPacket.Remove(cubeUid));
        });
        // The owner's maid windows drop the cube uid (a picked-up maid comes back under its storage item uid).
        SendToMaidOwner(removed.Maid.OwnerId, UserMaidPacket.Remove(cubeUid));
        if (MaidRules.IsCrafting(removed.Maid)) {
            SendToMaidOwner(removed.Maid.OwnerId, MaidCraftItemPacket.Remove(cubeUid));
        }
    }

    // Removes the maids whose cube is no longer on any plot of the field (a plot forfeited or expired, its cubes
    // swapped out by a reload).
    public void SyncMaids() {
        IEnumerable<long> cubeIds = Plots.Values.SelectMany(plot => plot.Cubes.Values).Select(cube => cube.Id);
        foreach (long cubeUid in MaidRules.Orphans(maids.Keys, cubeIds)) {
            RemoveMaid(cubeUid);
        }
    }

    public Maid? GetMaid(long cubeUid) => maids.TryGetValue(cubeUid, out MaidSlot? slot) ? slot.Maid : null;

    // The object id of a placed maid's npc, 0 while it is not spawned.
    public int GetMaidNpcObjectId(long cubeUid) => maids.TryGetValue(cubeUid, out MaidSlot? slot) ? slot.NpcObjectId : 0;

    // Saves a placed maid after a change on the field thread and sends it again: FieldMaid add to the field (the npc
    // dialog and the name read it), UserMaid update to its owner when the owner is here (the maid windows read it).
    // The caller has changed the maid on the field thread.
    public bool SaveMaid(Maid maid) {
        using (GameStorage.Request db = GameStorage.Context()) {
            if (!db.SaveMaid(maid)) {
                logger.Warning("Failed to save maid {MaidUid}", maid.Uid);
                return false;
            }
        }
        ShowMaid(maid);
        return true;
    }

    // Stores the contract end this field's copy of a placed maid was given, from the end it had. False when another
    // channel's copy changed it first (or the row is gone): the copy then has the stored end.
    public bool SaveMaidExpiry(Maid maid, long from) {
        using (GameStorage.Request db = GameStorage.Context()) {
            if (db.SetMaidExpiry(maid.Uid, from, maid.ExpiryTime)) {
                return true;
            }
        }
        maid.ExpiryTime = from;
        ReloadMaidExpiry(maid);
        return false;
    }

    // Reads the stored contract end into this field's copy of a placed maid, as ReloadMaidCraft does the craft.
    public void ReloadMaidExpiry(Maid maid) {
        using GameStorage.Request db = GameStorage.Context();
        maid.ExpiryTime = db.GetMaid(maid.Uid)?.ExpiryTime ?? maid.ExpiryTime;
    }

    // Sends a placed maid whose stored change the field and the owner do not know yet (SaveMaid).
    public void ShowMaid(Maid maid) {
        if (GetMaidNpcObjectId(maid.Uid) != 0) {
            Broadcast(FieldMaidPacket.Add(maid));
        }
        SendToMaidOwner(maid.OwnerId, UserMaidPacket.Update(maid));
    }

    // Changes the running craft of a placed maid (recipe 0: none) from the one this field's copy holds, as one
    // update that tests the stored craft: another channel may have the same home open with its own copy of the
    // maid. True when the row changed; the copy then holds the new craft. False when it did not (another channel
    // changed the craft first, or the row is gone): the copy then holds the stored craft, read again.
    public bool SetMaidCraft(Maid maid, int recipeId, long startTime, int duration) {
        using GameStorage.Request db = GameStorage.Context();
        if (db.SetMaidCraft(maid.Uid, maid.CraftRecipeId, maid.CraftStartTime, recipeId, startTime, duration)) {
            (maid.CraftRecipeId, maid.CraftStartTime, maid.CraftDuration) = (recipeId, startTime, duration);
            return true;
        }
        (int RecipeId, long StartTime, int Duration)? stored = db.GetMaidCraft(maid.Uid);
        if (stored == null) {
            logger.Warning("Failed to set the craft of maid {MaidUid}: no row", maid.Uid);
        } else {
            (maid.CraftRecipeId, maid.CraftStartTime, maid.CraftDuration) = stored.Value;
        }
        return false;
    }

    // Reads the stored craft into this field's copy of a placed maid: the copy is loaded with the home and does
    // not see a craft another channel started since. False when the row is gone or cannot be read; the copy
    // then stays as it is.
    public bool ReloadMaidCraft(Maid maid) {
        using GameStorage.Request db = GameStorage.Context();
        (int RecipeId, long StartTime, int Duration)? stored = db.GetMaidCraft(maid.Uid);
        if (stored == null) {
            return false;
        }
        (maid.CraftRecipeId, maid.CraftStartTime, maid.CraftDuration) = stored.Value;
        return true;
    }

    private void SendToMaidOwner(long ownerId, ByteWriter packet) {
        foreach (FieldPlayer player in Players.Values) {
            if (player.Session.AccountId == ownerId) {
                player.Session.Send(packet);
            }
        }
    }
    #endregion

    public FieldFunctionInteract? TryGetFieldFunctionInteract(string entityId) {
        return fieldFunctionInteracts.TryGetValue(entityId, out FieldFunctionInteract? fieldFunctionInteract) ? fieldFunctionInteract : null;
    }
    #endregion

    #region Remove
    public virtual bool RemovePlayer(int objectId, [NotNullWhen(true)] out FieldPlayer? fieldPlayer) {
        // A player who leaves while the map loads (a disconnect, another warp) is no longer on the way in.
        arriving.TryRemove(objectId, out _);
        if (Players.TryRemove(objectId, out fieldPlayer)) {
            CommitPlot(fieldPlayer.Session);
            fieldPlayer.Session.Ride.LeaveField(this);
            // Its last synced state stays the skill state for ever: a region that depends on it ends here.
            foreach (FieldSkill region in fieldSkills.Values) {
                region.HolderLeft(fieldPlayer);
            }
            foreach (FieldPet pet in Pets.Values) {
                pet.TamerLeft(fieldPlayer);
            }
            foreach (FieldReactor reactor in fieldReactors.Values) {
                reactor.Leave(fieldPlayer.Session.CharacterId);
            }
            // A function cube the leaver holds in use goes back to its default state, as on a dialog close.
            long leaverId = fieldPlayer.Session.CharacterId;
            foreach (FieldFunctionInteract interact in fieldFunctionInteracts.Values) {
                InteractCube cube = interact.InteractCube;
                if (!FunctionCubeCloseRule.Releases(interact.Value.ControlType, cube.State, cube.Metadata.DefaultState, cube.InteractingCharacterId, leaverId)) {
                    continue;
                }
                cube.State = cube.Metadata.DefaultState;
                cube.InteractingCharacterId = 0;
                Broadcast(FunctionCubePacket.UpdateFunctionCube(cube));
                Broadcast(FunctionCubePacket.UseFurniture(leaverId, cube));
            }
            // An RPS invite or game ends with the leaver; the partner gets mode 6 with the leaver as actor, which
            // closes its boxes and takes it out of the game state (statemicrogame.cpp FUN_140b887d0).
            long rpsPartner = Rps.Remove(leaverId);
            if (rpsPartner != 0 && TryGetPlayerById(rpsPartner, out FieldPlayer? rpsPlayer)) {
                rpsPlayer.Session.Send(MicrogamePacket.Failed(leaverId, RpsRules.ReasonFailed));
            }
            // The same for a couple dance invite or dance, with mode 0x14 (microgamemanagercli.cpp).
            long dancePartner = CoupleDance.Remove(leaverId, out int danceEventId);
            if (dancePartner != 0 && TryGetPlayerById(dancePartner, out FieldPlayer? dancePlayer)) {
                dancePlayer.Session.Send(MicrogamePacket.CoupleDanceFailed(danceEventId, leaverId, CoupleDanceRules.ReasonFailed));
            }
            Broadcast(FieldPacket.RemovePlayer(objectId));
            Broadcast(ProxyObjectPacket.RemovePlayer(objectId));
            // A duelist who leaves the rank duel loses it.
            RankDuel?.Leave(fieldPlayer);
            PvpZone?.Leave(fieldPlayer);
            Survival?.Leave(fieldPlayer);
            HideAndSeek?.Leave(fieldPlayer);
            ArcadeLeave(fieldPlayer);
            Arena?.Left(this);
            // The design lab's owner leaving ends its running script; the room's last player leaving ends its caption mode.
            DesignLab?.Leave(fieldPlayer);
            DesignLab?.PlayerLeft();
            // Last, and guarded: a failed send to the world must not cut the leave short.
            try {
                fieldPlayer.FlushHealth();
            } catch (Exception ex) {
                logger.Warning(ex, "Held health of {CharacterId} not sent on leave", fieldPlayer.Session.CharacterId);
            }

            return true;
        }

        return false;
    }

    // deliver gives the item to the looter before the field hears of the pickup: the original server sends the
    // looter's meso or inventory update first, then FieldPickupItem, then FieldRemoveItem. When deliver throws, it gave
    // nothing: the item is put back where it lies. Before, it was off the field and with nobody.
    public bool PickupItem(FieldPlayer looter, int objectId, [NotNullWhen(true)] out Item? item, Action<Item>? deliver = null) {
        // In a room without rewards only what was put back at the looter is picked up (ItemPickupHandler: a full bag),
        // never another player's item or one the room spawned.
        if (NoRewards && fieldItems.TryGetValue(objectId, out FieldItem? placed)
            && (placed.Owner is not FieldPlayer owner || owner.Value.Character.Id != looter.Value.Character.Id)) {
            item = null;
            return false;
        }
        if (!fieldItems.TryRemove(objectId, out FieldItem? fieldItem)) {
            item = null;
            return false;
        }

        item = fieldItem.Value;
        try {
            deliver?.Invoke(item);
        } catch {
            fieldItems.TryAdd(objectId, fieldItem);
            throw;
        }
        fieldItem.Pickup(looter);
        Broadcast(FieldPacket.RemoveItem(objectId));
        return true;
    }

    public bool RemoveItem(int objectId) {
        if (!fieldItems.TryRemove(objectId, out _)) {
            return false;
        }

        Broadcast(FieldPacket.RemoveItem(objectId));
        return true;
    }

    public bool RemoveLiftable(string entityId) {
        return fieldLiftables.TryGetValue(entityId, out FieldLiftable? fieldLiftable) && RemoveLiftable(fieldLiftable);
    }

    // This liftable, not another one put down on its cell since (the id is the cell's).
    internal bool RemoveLiftable(FieldLiftable fieldLiftable) {
        lock (LiftLock) {
            if (!fieldLiftables.TryRemove(new KeyValuePair<string, FieldLiftable>(fieldLiftable.EntityId, fieldLiftable))) {
                return false;
            }

            Plot plot = Plots[0];
            bool removed;
            lock (plot.EditLock) {
                removed = plot.Cubes.Remove(fieldLiftable.Position);
                if (removed) {
                    plot.MarkCubesChanged();
                }
            }
            if (removed) {
                Broadcast(CubePacket.RemoveCube(fieldLiftable.ObjectId, fieldLiftable.Position));
            }

            Broadcast(LiftablePacket.Remove(fieldLiftable.EntityId));
            return true;
        }
    }

    // The id of a liftable put down on a cell, as the client makes it from the cube it loads ("%d_%d", 4 and the cell:
    // CubeMapInformationService::FUN_1410cf5c0, cubemapinformationservice_3.cpp:5689).
    private static string PutDownLiftId(in Vector3B position) => $"4_{position.ConvertToInt()}";

    // Whether a liftable that a player put down stands on a cell.
    internal bool HasPutDownLift(in Vector3B position) => fieldLiftables.ContainsKey(PutDownLiftId(position));

    // The cubes of the field's plots for a player's map load, and the put-down liftables among them. The client ties a
    // liftable to its cube only while it makes that cube, so the liftables go out before the cubes. A liftable's cube
    // whose liftable is gone is left out. What is put down or taken from here on reaches the player in EnterLifts.
    internal List<PlotCube> CubesToLoad(FieldPlayer player, out List<FieldLiftable> lifts) {
        List<PlotCube> cubes = [];
        lifts = [];
        lock (LiftLock) {
            foreach (Plot plot in Plots.Values) {
                foreach (PlotCube cube in plot.Cubes.Values) {
                    if (cube.Type == PlotCube.CubeType.Liftable) {
                        if (!fieldLiftables.TryGetValue(PutDownLiftId(cube.Position), out FieldLiftable? lift)) {
                            continue;
                        }
                        lifts.Add(lift);
                    }
                    cube.PlotId = plot.Number;
                    cubes.Add(cube);
                }
            }
            player.LoadedLifts = lifts;
        }
        return cubes;
    }

    // Puts the player among the field's players, who get every put-down liftable from now on, and sends what changed
    // since its map load: the liftables taken meanwhile go, the new ones come as when they were put down.
    private void EnterLifts(FieldPlayer added) {
        lock (LiftLock) {
            Players[added.ObjectId] = added;
            HashSet<FieldLiftable> loaded = added.LoadedLifts?.ToHashSet() ?? [];
            added.LoadedLifts = null;
            FieldLiftable[] standing = fieldLiftables.Values.Where(liftable => liftable.FinishTick > 0).ToArray();
            foreach (FieldLiftable gone in loaded.Except(standing)) {
                added.Session.Send(CubePacket.RemoveCube(gone.ObjectId, gone.Position));
                added.Session.Send(LiftablePacket.Remove(gone.EntityId));
            }
            foreach (FieldLiftable liftable in standing.Where(liftable => !loaded.Contains(liftable))) {
                added.Session.Send(LiftablePacket.Add(liftable));
                var cube = new LiftableCube(liftable.Value);
                if (Plots[0].Cubes.TryGetValue(liftable.Position, out PlotCube? placed)) {
                    cube.Id = placed.Id;
                }
                // No player's place (0): the client gives the cube no placer's sound and guide.
                added.Session.Send(CubePacket.PlaceLiftable(0, cube, liftable.Position, liftable.Rotation.Z));
                added.Session.Send(LiftablePacket.Update(liftable));
            }
        }
    }

    public bool RemoveInteract(IInteractObject interactObject, TimeSpan removeDelay = default) {
        if (!fieldAdBalloons.ContainsKey(interactObject.EntityId) && !fieldInteracts.ContainsKey(interactObject.EntityId)) {
            return false;
        }

        Scheduler.Schedule(() => {
            switch (interactObject) {
                case InteractBillBoardObject billboard:
                    fieldAdBalloons.TryRemove(billboard.EntityId, out _);
                    break;
                default:
                    fieldInteracts.TryRemove(interactObject.EntityId, out _);
                    fieldAdBalloons.TryRemove(interactObject.EntityId, out _);
                    break;
            }

            Broadcast(InteractObjectPacket.Remove(interactObject.EntityId));
        }, removeDelay);
        return true;
    }

    public bool RemoveNpc(int objectId, TimeSpan removeDelay = default) {
        if (!Mobs.TryGetValue(objectId, out _) && !Npcs.TryGetValue(objectId, out _)) {
            return false;
        }

        Scheduler.Schedule(() => RemoveNpcNow(objectId), removeDelay);
        return true;
    }

    // On the field thread.
    internal void RemoveNpcNow(int objectId) {
        if (!Mobs.TryRemove(objectId, out FieldNpc? npc) && !Npcs.TryRemove(objectId, out npc)) {
            // Already removed
            return;
        }
        ForceZones.End(objectId, Environment.TickCount64);
        NpcEffects.TryRemove(objectId, out _);
        ShadowGaugeRemoved(objectId);
        RemovePassageGate(npc);
        npc.RemoveSummons();
        // Its regions end with it (FieldSkill.CasterLeft).
        foreach (FieldSkill region in fieldSkills.Values) {
            if (region.Caster.ObjectId == objectId) {
                region.CasterLeft();
            }
        }
        // A grabber taken away alive (a trigger's DestroyMonster, a RemoveMe node, a lifetime): the release goes out before
        // the removal, as at its death (GrabReleaseRules); a dead one sent it at its death.
        if (!npc.IsDead) {
            GrabReleaseRules.OnGrabberDeath(this, objectId);
        }
        Broadcast(FieldPacket.RemoveNpc(objectId));
        Broadcast(ProxyObjectPacket.RemoveNpc(objectId));
        npc.Dispose();
    }

    public bool RemovePet(int objectId, TimeSpan removeDelay = default) {
        if (!Pets.TryRemove(objectId, out FieldPet? pet)) {
            return false;
        }

        // A pet that leaves with its owner goes at once: the scheduler does not run while the field is empty, so
        // the removal waited for the next arrival, who was then told of a pet it never saw.
        if (removeDelay <= TimeSpan.Zero) {
            Broadcast(FieldPacket.RemovePet(objectId));
            Broadcast(ProxyObjectPacket.RemovePet(objectId));
            pet.Dispose();
            return true;
        }

        Scheduler.Schedule(() => {
            Broadcast(FieldPacket.RemovePet(objectId));
            Broadcast(ProxyObjectPacket.RemovePet(objectId));
            pet.Dispose();
        }, removeDelay);
        return true;
    }

    public bool RemovePortal(int objectId) {
        if (!fieldPortals.TryRemove(objectId, out FieldPortal? portal)) {
            return false;
        }

        if (portal is FieldQuestPortal questPortal) {
            questPortal.Owner.Session.Send(PortalPacket.Remove(questPortal.Value.Id));
        } else {
            Broadcast(PortalPacket.Remove(portal.Value.Id));
        }
        return true;
    }

    // broadcast: false for an improvisation, whose end (PlayInstrument 2) the handler has told already.
    public bool RemoveInstrument(int objectId, bool broadcast = true) {
        if (!fieldInstruments.TryRemove(objectId, out FieldInstrument? instrument)) {
            return false;
        }

        if (broadcast) {
            Broadcast(InstrumentPacket.StopScore(instrument));
        }
        return true;
    }
    #endregion

    #region Events
    public void OnAddPlayer(FieldPlayer added) {
        added.Session.Ride.EnterField(this);
        // A guild vs game player takes its team's tag before the field sends it (FieldPacket.AddPlayer).
        if (FieldInstance.Type == InstanceType.GuildVsGame) {
            StartGuildVsGame().Arrive(added);
        }
        EnterLifts(added);
        // After the add: Players and arriving are never both without the player in between (TryRetire).
        arriving.TryRemove(added.ObjectId, out _);
        // A dungeon room's run and timer start with its first player; later players get the running one.
        if (this is DungeonFieldManager dungeonField) {
            dungeonField.StartRun();
            if (RoomTimer == null) {
                dungeonField.StartRoomTimer();
            }
        }
        RoomTimer?.Load(added);
        StartFieldWarCountdown();
        // LOAD:
        added.Session.Send(LiftablePacket.Update(fieldLiftables.Values.Where(liftable => liftable.FinishTick == 0).ToList()));
        added.Session.Send(BreakablePacket.Update(fieldBreakables.Values));
        List<(Vector3B, int)> away = LiftupRules.Away(liftedCubes, Environment.TickCount64);
        if (away.Count > 0) {
            added.Session.Send(CubePacket.LiftedCubes(away));
        }
        // The client shows every vibrate object; the hidden groups are hidden for the newcomer.
        foreach (string vibrateId in Vibrate.Hidden) {
            added.Session.Send(VibratePacket.Hide(vibrateId));
        }
        added.Session.Send(InteractObjectPacket.Load(fieldInteracts.Values));
        foreach (FieldInteract fieldInteract in fieldAdBalloons.Values) {
            added.Session.Send(InteractObjectPacket.Add(fieldInteract.Object));
        }
        foreach (FieldInteract fieldInteract in fieldChests.Values) {
            added.Session.Send(InteractObjectPacket.Add(fieldInteract.Object));
            // The Add packet says reactable; an opened map treasure chest gets its state after it.
            if (MapChestRules.NeedsStateAfterAdd(fieldInteract.Chest, fieldInteract.State)) {
                added.Session.Send(InteractObjectPacket.Update(fieldInteract));
            }
        }
        foreach (FieldInstrument fieldInstrument in fieldInstruments.Values) {
            if (fieldInstrument.Score != null) {
                added.Session.Send(InstrumentPacket.StartScore(fieldInstrument, fieldInstrument.Score));
            }
        }

        added.Session.Send(FunctionCubePacket.SendCubes(fieldFunctionInteracts.Values));
        foreach (FieldFittingDoll doll in fittingDolls.Values) {
            lock (doll.Lock) {
                added.Session.Send(FittingDollPacket.Load(doll, doll.Items.Values));
            }
        }
        // Before the npcs: a maid npc's FieldAddNpc names its maid.
        foreach (MaidSlot slot in maids.Values) {
            if (slot.NpcObjectId != 0) { // a maid not spawned yet is broadcast when it is
                added.Session.Send(FieldMaidPacket.Add(slot.Maid));
            }
        }

        foreach (Plot plot in Plots.Values) {
            foreach (PlotCube plotCube in plot.Cubes.Values) {
                if (plotCube.Interact?.NoticeSettings is not null) {
                    added.Session.Send(HomeActionPacket.SendCubeNoticeSettings(plotCube));
                }
            }
        }

        foreach (FieldPlayer fieldPlayer in Players.Values) {
            added.Session.Send(FieldPacket.AddPlayer(fieldPlayer.Session));
            if (fieldPlayer.Session.GuideObject is { Value: BallGuideObject } ball) {
                // the client creates balls through HomeAction, its GuideObject create has no ball type
                added.Session.Send(HomeActionPacket.AddBall(ball));
            } else if (fieldPlayer.Session.GuideObject != null) {
                added.Session.Send(GuideObjectPacket.Create(fieldPlayer.Session.GuideObject));
                // A player already fishing: the newcomer was not in the field when the state was broadcast.
                if (StateFishingPacket.IsFishing(fieldPlayer.Session.GuideObject.Value.Type) && fieldPlayer != added) {
                    added.Session.Send(StateFishingPacket.State(fieldPlayer.ObjectId, StateFishingPacket.STATE_FISHING));
                }
            }
            // A magic guide made before the newcomer came, released or not: its magics follow it on that client too.
            if (fieldPlayer.Session.MagicGuide is { } magicGuide && fieldPlayer != added) {
                added.Session.Send(GuideObjectPacket.Create(magicGuide));
                if (magicGuide.Value is SkillMagicControlGuide { Released: true }) {
                    added.Session.Send(GuideObjectPacket.Release(magicGuide));
                }
            }
            switch (fieldPlayer.Session.HeldCube) {
                case PlotCube plotCube:
                    added.Session.Send(SetCraftModePacket.Plot(fieldPlayer.ObjectId, plotCube));
                    break;
                case LiftableCube liftableCube:
                    added.Session.Send(SetCraftModePacket.Liftable(fieldPlayer.ObjectId, liftableCube));
                    break;
            }
        }
        Broadcast(FieldPacket.AddPlayer(added.Session), added.Session);
        added.Flag = PlayerObjectFlag.All;

        Broadcast(ProxyObjectPacket.AddPlayer(added), added.Session);
        foreach (FieldItem fieldItem in fieldItems.Values) {
            added.Session.Send(FieldPacket.DropItem(fieldItem));
        }
        foreach (FieldNpc fieldNpc in Npcs.Values.Concat(Mobs.Values)) {
            added.Session.Send(FieldPacket.AddNpc(fieldNpc));
            if (fieldNpc.IsCorpse) {
                added.Session.Send(NpcControlPacket.Dead(fieldNpc));
            }
        }
        foreach (FieldPet fieldPet in Pets.Values) {
            added.Session.Send(FieldPacket.AddPet(fieldPet));
            fieldPet.SendTaming(added);
        }
        foreach (FieldReactor reactor in fieldReactors.Values) {
            added.Session.Send(ReactorPacket.Add(reactor.ObjectId, reactor.Name, reactor.Metadata.Id, reactor.Position, reactor.Rotation,
                reactor.StateIndex, reactor.StateTime, reactor.Connected));
        }
        // The reverse raid hall sets its raid portals from the running events before they are sent.
        (Widgets.GetValueOrDefault("ReverseRaidPortal") as Model.Widget.ReverseRaidPortalWidget)?.Refresh(
            added.Session.FindEvent(GameEventType.ReverseRaidDungeonOpen).Select(gameEvent => gameEvent.Metadata.Data), added.Session);
        foreach (FieldPortal fieldPortal in fieldPortals.Values) {
            switch (fieldPortal) {
                case FieldQuestPortal questPortal:
                    if (questPortal.Owner.ObjectId == added.ObjectId) {
                        added.Session.Send(PortalPacket.Add(questPortal));
                    }
                    continue;
                default:
                    added.Session.Send(PortalPacket.Add(fieldPortal));
                    continue;
            }
        }
        // ProxyGameObj
        foreach (FieldPlayer fieldPlayer in Players.Values) {
            added.Session.Send(ProxyObjectPacket.AddPlayer(fieldPlayer));
        }
        foreach (FieldNpc fieldNpc in Npcs.Values.Concat(Mobs.Values)) {
            added.Session.Send(ProxyObjectPacket.AddNpc(fieldNpc));
        }
        foreach (FieldPet fieldPet in Pets.Values) {
            added.Session.Send(ProxyObjectPacket.AddPet(fieldPet));
        }
        foreach (FieldSkill skillSource in fieldSkills.Values) {
            added.Session.Send(RegionSkillPacket.Add(skillSource));
        }

        // The original server resets the time scale at every field entry (off, 1.0 to 1.0 over 3 s), before the triggers load.
        added.Session.Send(FieldPropertyPacket.TimeScale(false, 1f, 1f, 3f, 0));
        added.Session.Send(TriggerPacket.Load(TriggerObjects));
        var effects = LiveNpcEffects(NpcEffects, objectId => Npcs.ContainsKey(objectId) || Mobs.ContainsKey(objectId));
        if (effects.Count > 0) {
            added.Session.Send(TriggerPacket.LoadEffects(effects));
        }
        if (ScoreBoard.EnterPacket(ScoreBoardOpen) is { } scoreBoard) {
            added.Session.Send(scoreBoard);
        }
        if (Widgets.GetValueOrDefault(ScoreBoardWidget.Type) is ScoreBoardWidget scoreWidget) {
            foreach (ByteWriter packet in scoreWidget.EnterPackets()) {
                added.Session.Send(packet);
            }
        }

        if (background != null) {
            added.Session.Send(FieldPropertyPacket.Background(background));
        }
        added.Session.Send(FieldPropertyPacket.Load(fieldProperties.Values));

        foreach (TickTimer timer in Timers.Values.Where(timer => timer.Display)) {
            added.Session.Send(TriggerPacket.TimerDialog(timer));
        }

        RankDuel?.Enter(added);
        Arena?.Enter(added);
        PvpZone?.Enter(added);
        HideAndSeek?.Arrive(added);
        // The OX quiz stadium: the newcomer sees the event's stage (the welcome dialog, or the running round).
        if (UgcOx is { Open: true } ox) {
            added.Session.Send(Model.Widget.OxQuizUgcWidget.Stage(ox, ox.Phase == UgcOxPhase.Welcome
                ? HomeActionPacket.UgcOxStageStep.Welcome
                : HomeActionPacket.UgcOxStageStep.Round));
            // An entrant's fee came into the pot at its entry: the players there get the new prizes. This runs on the
            // arriving session's thread, so the send is queued on the field's thread, in order with the script's stage
            // packets and the other arrivals, and the phase is read there: a game started meanwhile sends nothing.
            if (ox.IsEntrant(added.Value.Character.Id)) {
                int arrived = added.ObjectId;
                Scheduler.Schedule(() => {
                    if (ox.Phase == UgcOxPhase.Welcome && !ox.Canceled) {
                        Model.Widget.OxQuizUgcWidget.RefreshPrizes(ox, Players.Values.Where(player => player.ObjectId != arrived));
                    }
                });
            }
        }
    }
    #endregion Events

    // Drops the RPS and couple dance invites and games past their MicrogameLimits; both players get the failed mode
    // with the other as actor, which closes their boxes and ends the game state on the client (as for a leaver).
    private void ExpireMicrogames() {
        foreach (RpsMatchTable.Expired expired in Rps.Expire(FieldTick)) {
            if (TryGetPlayerById(expired.Inviter, out FieldPlayer? inviter)) {
                inviter.Session.Send(MicrogamePacket.Failed(expired.Invitee, RpsRules.ReasonFailed));
            }
            if (TryGetPlayerById(expired.Invitee, out FieldPlayer? invitee)) {
                invitee.Session.Send(MicrogamePacket.Failed(expired.Inviter, RpsRules.ReasonFailed));
            }
        }
        foreach (CoupleDanceMatchTable.Expired expired in CoupleDance.Expire(FieldTick)) {
            if (TryGetPlayerById(expired.Inviter, out FieldPlayer? inviter)) {
                inviter.Session.Send(MicrogamePacket.CoupleDanceFailed(expired.EventId, expired.Invitee, CoupleDanceRules.ReasonFailed));
            }
            if (TryGetPlayerById(expired.Invitee, out FieldPlayer? invitee)) {
                invitee.Session.Send(MicrogamePacket.CoupleDanceFailed(expired.EventId, expired.Inviter, CoupleDanceRules.ReasonFailed));
            }
        }
    }
}
