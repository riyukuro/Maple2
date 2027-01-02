using System.Collections.Concurrent;
using DotRecast.Detour.Crowd;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Packets;
using Maple2.Server.Core.Rates;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Model.Enum;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Model.State;
using Maple2.Server.Game.Model.Widget;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using Maple2.Tools.Collision;
using Maple2.Tools.DotRecast;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;
using MovementState = Maple2.Server.Game.Model.ActorStateComponent.MovementState;

namespace Maple2.Server.Game.Model;

public class FieldNpc : Actor<Npc> {
    #region Control
    public bool SendControl;
    private long lastUpdate;

    private Vector3 velocity;
    private NpcState state;
    private short sequenceId;
    public override Vector3 Position { get => Transform.Position; set => Transform.Position = value; }
    public override Vector3 Rotation {
        get => Transform.RotationAnglesDegrees;
        set {
            Transform.RotationAnglesDegrees = value;
            SendControl = true;
        }
    }
    public Vector3 Velocity {
        get => velocity;
        set {
            if (value == velocity) return;
            velocity = value;
            SendControl = true;
        }
    }
    public NpcState State {
        get => state;
        [MemberNotNull(nameof(state))]
        set {
            // The first state, set while the npc is made, ends nothing.
            ActorState? before = state?.State;
            state = value;
            SendControl = true;
            if (before != null && before != value.State) {
                Buffs.ClearOnState(value.State);
            }
        }
    }
    public short SequenceId {
        get => sequenceId;
        set {
            if (value == sequenceId) return;
            sequenceId = value;
            SendControl = true;
        }
    }
    public short SequenceCounter { get; set; }
    #endregion

    public required Vector3 Origin { get; set; }

    public FieldMobSpawn? Owner { get; init; }

    // The owner effect the npc's AI set last (targetEffect, NpcNotice mode 1): a player who enters later reads it in a
    // boss's FieldAddNpc.
    public string? TargetEffect { get; set; }

    // The uid of the maid this npc is (FieldMaidPacket), 0 for other npcs.
    public long MaidUid { get; init; }
    // The home cube the npc stands on (HomeTraps: a turret, a training dummy, the mushroom), 0 for any other npc.
    public long CubeUid { get; init; }
    // The cube of an npc that walks inside the home's plot: a maid's, or that of a cube's npc that can walk.
    public long HomeWalkUid => MaidUid != 0 ? MaidUid : Value.Metadata.Action.WalkSpeed > 0 ? CubeUid : 0;
    // A cube's npc that cannot walk stays on its cube and faces as the cube does. KMS2 sends every turret's casts at
    // the cube's rotation, though their AI asks for faceTarget 1; their npc data has rotationDisabled.
    public bool FixedOnCube => CubeUid != 0 && HomeWalkUid == 0;
    // Spawned by a player's item (ItemUseHandler), not by the field: a boss gauge never counts it.
    public bool PlayerSummon { get; init; }

    // The shop a SpawnNpc game event gives this npc instead of its own, 0 for none (EventNpcRules.ShopId).
    public int EventShopId { get; set; }

    // Whether a player at this place may talk to the npc: within its talk reach, or anywhere for an npc with the
    // ignore_talk_distance property tag (the client's IsInTalkRange; KR: the colosseum MCs).
    public bool InTalkRange(Vector3 player, int talkableDistance, float margin = 0f) {
        return InTalkRangeOf(Position, player, talkableDistance, margin);
    }

    // The same for the npc standing at another place, with a margin on top of the reach.
    public bool InTalkRangeOf(Vector3 place, Vector3 player, int talkableDistance, float margin) {
        if (Value.Metadata.Basic.HasPropertyTag(IgnoreTalkDistanceTag)) {
            return true;
        }
        float radius = Value.Metadata.Property?.Capsule?.Radius ?? 0f;
        return InteractRules.InReach(player, place, InteractRules.TalkReach(talkableDistance, radius) + margin);
    }

    public const string IgnoreTalkDistanceTag = "ignore_talk_distance";

    // Npcs this npc summoned with an AI summon node, by the node's group.
    private readonly List<(int Group, FieldNpc Npc, bool LeavesWithSummoner)> summons = [];

    // The npc that summoned this one as its slave (a summon node without master="None"); null otherwise.
    public FieldNpc? Master { get; private set; }

    // The health this npc was summoned with when it took over its summoner's (AiSummon.InheritedHealth, summon option
    // masterHP); null otherwise. A leash heal brings it back to this, not to its full health.
    public long? SummonedHealth { get; private set; }

    // The npcs this one shares its health with (summon option linkHP); null when it shares with none.
    public HealthLink? HealthLink { get; private set; }

    // A member that ends itself (an AI Suicide node) leaves its link, and no longer points at it.
    public void LeaveHealthLink() {
        HealthLink?.Leave(this);
        HealthLink = null;
    }

    // Set by an AI ride node: the npc ids of the slave this npc rides (its car); null when not riding.
    public int[]? RideNpcIds { get; set; }
    // The car position last taken and where that put this npc (a navmesh snap may leave it off the car's point):
    // the npc is placed again only when either changes, so a parked car sends no control each tick.
    private Vector3 rodeFrom = new(float.NaN);
    private Vector3 rodeTo = new(float.NaN);

    // The live slaves of this npc, in summon order.
    public List<FieldNpc> Slaves() {
        lock (summons) {
            PruneSummons();
            return summons.Where(summon => summon.LeavesWithSummoner).Select(summon => summon.Npc).ToList();
        }
    }

    // A riding npc stays on its car (see AiRide): each tick it takes the position of its first live slave with a
    // ride id. Not while jumping (the boss jumps onto the car before it rides it again).
    private void FollowVehicle() {
        int[]? rideIds = RideNpcIds;
        if (rideIds == null || IsDead || MovementState.IsJumping) {
            return;
        }
        FieldNpc? vehicle = RideVehicle(rideIds);
        if (vehicle == null) {
            return;
        }
        if (rodeFrom != vehicle.Position || rodeTo != Position) {
            rodeFrom = vehicle.Position;
            // On the mesh the npc takes the car's place as the mesh gives it; off it, it stands as a spawn under the car would (PlaceAt).
            if (Navigation == null || !Navigation.UpdatePosition(vehicle.Position)) {
                PlaceAt(vehicle.Position, snapAgent: false);
            }
            rodeTo = Position;
            SendControl = true; // the Position setter does not mark the control dirty
        }
        Velocity = vehicle.Velocity;
    }

    // Puts the npc at a place a script, a teleport or a fallback names: the height is the standing height there
    // (FieldManager.NpcStand, or FieldManager.NpcFloor when dropToFloor is set so an AI teleport or off-mesh jump
    // authored above the floor lands one unit under it), the agent moves to the place too (the next path starts from
    // the new place, not from the old one), and a control block goes out the same tick unless the caller sends its own.
    // sendControl: false is for a caller whose own packet already carries the place (a jump).
    // snapAgent: false is for a caller whose snap of the agent to the place has just failed (the place is off the mesh).
    public void PlaceAt(Vector3 position, bool sendControl = true, bool snapAgent = true, bool dropToFloor = false) {
        Vector3 stand = dropToFloor ? Field.NpcFloor(position) : Field.NpcStand(position);
        // The agent snaps to the mesh; the npc itself stands at the standing height there (off the mesh the agent stays).
        if (snapAgent) {
            Navigation?.UpdatePosition(stand);
        }
        MovementState.EndSlide();
        Position = stand;
        if (sendControl) {
            SendControl = true; // the Position setter does not mark the control dirty
        }
    }

    // The first live slave in summon order whose npc id is a ride id (AiRide.Vehicle), found without a list per tick.
    private FieldNpc? RideVehicle(int[] rideIds) {
        lock (summons) {
            foreach ((int _, FieldNpc npc, bool leavesWithSummoner) in summons) {
                if (leavesWithSummoner && !npc.IsDead && (Field.Mobs.ContainsKey(npc.ObjectId) || Field.Npcs.ContainsKey(npc.ObjectId))
                    && AiRide.Rides(npc.Value.Id, rideIds)) {
                    return npc;
                }
            }
        }
        return null;
    }

    public int SummonCount(int group) {
        lock (summons) {
            PruneSummons();
            return summons.Count(summon => summon.Group == group);
        }
    }

    // The live slaves (summons that leave with this npc), of one group or of all (group null).
    public int SlaveCount(int? group) {
        lock (summons) {
            PruneSummons();
            return summons.Count(summon => AiSummon.IsCountedSlave(summon.Group, summon.LeavesWithSummoner, group));
        }
    }

    private void PruneSummons() {
        summons.RemoveAll(summon => summon.Npc.IsDead || !Field.Mobs.ContainsKey(summon.Npc.ObjectId) && !Field.Npcs.ContainsKey(summon.Npc.ObjectId));
    }

    // atDeath: a summon of the battleEnd tree run at the death (AiState.RunDeathBattleEnd), which the death must not stop:
    // IsDead is set before OnDeath runs that tree, so before, none of the 44 battleEnd trees with a summon summoned. Such
    // a summon does not leave with its dead summoner (its corpse's removal, RemoveSummons) nor takes its health. Any
    // other summon is dropped once the summoner is dead or gone from the field (a delayed one after a removal).
    public void Summon(NpcMetadata npc, AiMetadata.SummonNode node, bool atDeath = false) {
        if (Field.Disposed) {
            return;
        }
        if (!atDeath && (IsDead || !Field.Mobs.ContainsKey(ObjectId) && !Field.Npcs.ContainsKey(ObjectId))) {
            return;
        }

        int count = AiSummon.Count(node.NpcCount, node.NpcCountMax, SummonCount(node.Group));
        for (int i = 0; i < count; i++) {
            Vector3 position = AiSummon.Position(Position, node.SummonPos, node.SummonPosOffset, node.SummonRadius, Random.Shared);
            if (Field.FindNearestPoly(position, out long nearestRef, out DotRecast.Core.Numerics.RcVec3f point) && nearestRef != 0) {
                position = Field.Navigation.NpcPosition(point);
            }

            FieldNpc? summon = Field.SpawnNpc(npc, position, AiSummon.Rotation(Rotation, node.SummonPos, node.SummonRot));
            if (summon == null) {
                continue;
            }

            long? health = atDeath ? null : AiSummon.InheritedHealth(node.Option, Stats.Values[BasicAttribute.Health].Current, summon.Stats.Values[BasicAttribute.Health].Total);
            if (health is not null) {
                summon.Stats.Values[BasicAttribute.Health].Current = health.Value;
                summon.SummonedHealth = health.Value;
            }
            if (!atDeath && AiSummon.HandsOnDamage(node.Option)) {
                summon.TakeOverDamage(this);
            }
            if (!atDeath && AiSummon.LinksHealth(node.Option)) {
                HealthLink ??= new HealthLink(this);
                HealthLink.Add(summon);
                summon.HealthLink = HealthLink;
            }

            bool slave = !atDeath && AiSummon.LeavesWithSummoner(node.Master);
            if (slave) {
                summon.Master = this;
            }
            lock (summons) {
                summons.Add((node.Group, summon, slave));
            }
            Field.Broadcast(FieldPacket.AddNpc(summon));
            Field.Broadcast(ProxyObjectPacket.AddNpc(summon));
            summon.Update(Environment.TickCount64);

            TimeSpan lifeTime = AiSummon.LifeTime(node.LifeTime);
            if (lifeTime > TimeSpan.Zero) {
                Field.RemoveNpc(summon.ObjectId, lifeTime);
            }
        }
    }

    // The damage each caster dealt the summoner so far, a pet's owner with it, counts for this npc too
    // (AiSummon.HandsOnDamage).
    private void TakeOverDamage(FieldNpc summoner) {
        foreach ((int dealerId, long damage) in summoner.DamageByDealer) {
            CreditDealer(dealerId, damage);
        }
        foreach ((int petId, int ownerId) in summoner.petOwnerIds) {
            petOwnerIds[petId] = ownerId;
        }
    }

    // The summons that leave with this npc (its slaves) are removed when it dies or leaves the field, and by the AI
    // RemoveSlaves node.
    public void RemoveSummons() {
        List<FieldNpc> leaving;
        lock (summons) {
            leaving = summons.Where(summon => summon.LeavesWithSummoner).Select(summon => summon.Npc).ToList();
            summons.RemoveAll(summon => summon.LeavesWithSummoner);
        }
        foreach (FieldNpc summon in leaving) {
            Field.RemoveNpc(summon.ObjectId);
        }
    }
    public override IPrism Shape => CapsuleAt(Position);

    private IPrism CapsuleAt(Vector3 position) => new Prism(
        new Circle(new Vector2(position.X, position.Y), Value.Metadata.Property.Capsule.Radius),
        position.Z,
        Value.Metadata.Property.Capsule.Height
    );

    // What a skill's area hits the npc on (SkillUtils.HitShape): SkillHitRules.NpcBox of its data's <collision>.
    // The capsule (Shape) is how it stands and walks: bosses have one of 1 or 10 there. A corpse, and an npc without a
    // box (the client hits none), keep the capsule (chosen here). A large boss whose data names the server's own box
    // (<nodeServerCollisions>) is found on that one; a hit a client names counts on the whole box too (DrawnShapes).
    public IPrism HitShape => HitShapeAt(Position, Rotation.Z);

    private IPrism HitShapeAt(Vector3 position, float yaw) =>
        !IsCorpse && Value.Metadata.Property.Collision?.ServerBox is { } box
            ? SkillHitRules.NpcServerBox(position, yaw, box, ModelScale * TamedScale)
            : BodyShapeAt(position, yaw);

    private IPrism BodyShapeAt(Vector3 position, float yaw) =>
        !IsCorpse && Value.Metadata.Property.Collision is { Dimensions: { X: > 0, Y: > 0, Z: > 0 } } collision
            ? SkillHitRules.NpcBox(position, yaw, collision, ModelScale * TamedScale)
            : CapsuleAt(position);

    private float ModelScale => Value.Metadata.Model.Scale > 0 ? Value.Metadata.Model.Scale : 1;

    // How much larger a wild pet is for being tamed (FieldPet): now, and as a client may still draw it.
    protected virtual float TamedScale => 1;
    protected virtual float DrawnTamedScale(long tick) => 1;

    // Written by the field's update and read by the packet handlers of its players, so each is one object, never changed.
    private sealed record Place(Vector3 Position, float Yaw, long Tick);
    private volatile Place? place; // at the last update it had moved or turned by
    private volatile Place? left; // before the last jump, with the jump's tick

    // Notes a jump: a move of more than SkillHitRules.TargetMargin since the last update.
    internal void TrackPlace(long tick) {
        Vector3 position = Position;
        float yaw = Rotation.Z;
        Place? last = place;
        if (last != null && last.Position == position && last.Yaw == yaw) {
            return;
        }
        if (last != null && Vector3.Distance(last.Position, position) > SkillHitRules.TargetMargin) {
            left = last with { Tick = tick };
        }
        place = new Place(position, yaw, tick);
    }

    // What the npc is hit on (HitShape) where it stood before it jumped, and that place, for SkillHitRules.JumpKeepMs
    // after it; null when it did not.
    public IPrism? LeftShape(long tick, out Vector3 position) {
        Place? old = LeftPlace(tick);
        position = old?.Position ?? default;
        return old == null ? null : HitShapeAt(old.Position, old.Yaw);
    }

    private Place? LeftPlace(long tick) {
        Place? old = place;
        if (old != null && Vector3.Distance(old.Position, Position) > SkillHitRules.TargetMargin) { // jumped since the last update
            return old;
        }
        old = left;
        return old == null || tick - old.Tick > SkillHitRules.JumpKeepMs ? null : old;
    }

    private float[]? lifts; // of its model, read on the first hit that needs them

    // The other places and shapes the client may draw the npc with and so name a hit on, none of them known here for sure.
    // Only for the hits a client names (SkillHitRules.HitPlaces); the server's own searches take HitShape alone.
    // - where it stood before it jumped (LeftShape);
    // - its whole box, when the server's own searches take another (<nodeServerCollisions>): it stands for the boxes on
    //   the model's nodes, which the client hits such an npc on;
    // - as large as its buffs draw it (BuffManager.GrownScale), twice that for a wild pet that is being tamed or was a
    //   moment ago (CPet::vfunc_52, unit_140b0f4c0_petactor.cpp:346);
    // - at each height an animation of its model lifts it to (SkillHitRules.Lifts): the client's animation runs apart from
    //   the server's, so any of them counts;
    // - on its capsule when the data sinks the box under the ground (21421527: 1,000 down). The original named hits on
    //   such an npc in the first moment it stood there, before the client had moved the box.
    public IEnumerable<(Vector3 Position, IPrism Shape)> DrawnShapes(long tick) {
        Vector3 position = Position;
        Place? old = LeftPlace(tick);
        if (old != null) {
            yield return (old.Position, HitShapeAt(old.Position, old.Yaw));
        }
        if (IsCorpse || Value.Metadata.Property.Collision is not { Dimensions: { X: > 0, Y: > 0, Z: > 0 } } collision) {
            yield break;
        }

        float model = ModelScale;
        float grown = Buffs.GrownScale(tick) * DrawnTamedScale(tick);
        float yaw = Rotation.Z;
        if (collision.ServerBox != null) {
            yield return (position, BodyShapeAt(position, yaw));
            if (old != null) {
                yield return (old.Position, BodyShapeAt(old.Position, old.Yaw));
            }
        }
        if (grown > 1) {
            yield return (position, SkillHitRules.NpcBox(position, yaw, collision, model * grown));
            if (old != null) {
                yield return (old.Position, SkillHitRules.NpcBox(old.Position, old.Yaw, collision, model * grown));
            }
        }
        foreach (float lift in lifts ??= SkillHitRules.Lifts(Animation.RigMetadata)) {
            var up = new Vector3(0, 0, lift);
            yield return (position + up, SkillHitRules.NpcBox(position + up, yaw, collision, model * grown));
            if (old != null) {
                yield return (old.Position + up, SkillHitRules.NpcBox(old.Position + up, old.Yaw, collision, model * grown));
            }
        }
        if (collision.Offset.Z + collision.Dimensions.Z * model < -SkillHitRules.TargetMargin) {
            yield return (position, CapsuleAt(position));
        }
    }

    public readonly AgentNavigation? Navigation;
    public readonly AnimationSequenceMetadata IdleSequenceMetadata;
    public readonly AnimationSequenceMetadata? JumpSequence;
    public readonly AnimationSequenceMetadata? WalkSequence;
    public readonly AnimationSequenceMetadata? FlySequence;
    public readonly string? SpawnAnimation;
    private readonly WeightedSet<string?> defaultRoutines;
    public AiState AiState { get; private set; }
    // The AI file the GM NPC control window asked for (SetDebugMode 4, AI file). The field thread takes it
    // at the NPC's next update, so the AI is never replaced while it runs.
    private string? pendingAiFile;
    public string? PendingAiFile => Volatile.Read(ref pendingAiFile);
    public void RequestAiFile(string name) => Volatile.Write(ref pendingAiFile, name);

    public readonly MovementState MovementState;
    public readonly BattleState BattleState;
    public readonly TaskState TaskState;
    public readonly SkillMetadata?[] Skills;

    public int SpawnPointId = 0;
    // The sequence the client's spawn state plays for a trigger's npc at an event spawn point
    // (NpcControlRules.SpawnSequence); null for any other npc, which goes through the regen state instead.
    public string? SpawnPointSequence;
    // The score of the spawn_npc_range that spawned it, added to the open score board when it dies.
    public int TriggerScore;

    // Set by the field when it spawns this npc: the npc's own additionalEffect list is added on its first update,
    // after the spawn was announced.
    public bool SpawnBuffsPending;
    // InteractNpc: the field tick from which the npc is talkable again, and whether the field still has to hear it.
    public long InteractReadyTick { get; private set; }
    private bool interactCoolingDown;
    public bool Talkable => NpcInteractRules.Talkable(Value.Metadata.Interact, InteractReadyTick, Field.FieldTick);

    // A player's interact cast completed: the npc casts its interact skill and is not talkable for its cool time.
    public void Interact(NpcMetadataInteract interact) {
        if (interact.CoolTime > 0) {
            InteractReadyTick = Field.FieldTick + interact.CoolTime;
            interactCoolingDown = true;
            Field.Broadcast(FieldPacket.InteractNpc(ObjectId, false));
        }
        CastAiSkill(interact.SkillId, interact.SkillLevel, faceTarget: 0, facePos: default);
    }

    public bool IsCorpse { get; private set; }
    // A story ally that damage does not kill (npc propertyTags no_die, NpcTargetRules.HealthChange). A pet never is.
    // A marker a script waits on, which no monster fights (NpcTargetRules.IsScriptMarker).
    public bool IsScriptMarker => NpcTargetRules.IsScriptMarker(Value.Metadata.Model.Name,
        Value.Metadata.Basic.HasPropertyTag("big_hp_bar") || Value.Metadata.Basic.HasPropertyTag("always_display_hp_bar"));
    // KeepAlive: an npc whose health another server keeps (the world champion, WorldChampionSync) is not killed here.
    // Nor does one of a home's cubes, which goes with its cube only (the turrets have 11 health and no death data).
    public bool NoDie => this is not FieldPet && (KeepAlive || CubeUid != 0 || Value.Metadata.Basic.HasPropertyTag("no_die"));
    // An npc with the always_full_hp property tag (training dummies, the Archeon cannons and the airship Balrog's Magic Burster, all no_die too) loses no health to hits or
    // dot ticks; the damage still counts as its dealers'. The client only parses the tag (npcdata.cpp
    // Unk_ParsePropertyTag), so the rule is the server's, read from its name.
    public bool AlwaysFullHp => this is not FieldPet && Value.Metadata.Basic.HasPropertyTag("always_full_hp");
    // An npc with the immune_debuff property tag (the airship Balrog's crimson parts) takes no debuff (BuffManager.AddBuff).
    public bool ImmuneDebuff => this is not FieldPet && Value.Metadata.Basic.HasPropertyTag("immune_debuff");
    // The no_regen_hp property tag (81 KR rows: gates, doors, eggs, portals, some bosses): out of battle the npc stays
    // at the health it was left with. The client only parses the tag; the rule is the server's, read from its name.
    public bool NoRegenHp => this is not FieldPet && Value.Metadata.Basic.HasPropertyTag("no_regen_hp");
    public bool KeepAlive { get; set; }
    // The health an AI MinimumHp node holds the npc at against damage (NpcTargetRules.FloorChange); 0 for none.
    // The AI MinimumHp node's percent (0 for none). The floor follows the npc's current full health, so a later
    // change of its total moves the floor with it.
    public float MinimumHpPercent { get; set; }
    public long MinimumHealth => NpcTargetRules.MinimumHealth(MinimumHpPercent, Stats.Values[BasicAttribute.Health].Total);
    // Called with the player and the damage of each hit a player deals.
    public Action<FieldPlayer, long>? PlayerDamageCallback { get; set; }
    private long lastDeadBroadcastTick;
    // The corpse box rolls, once a second a player (CorpseLootRolls).
    private readonly CorpseLootRolls corpseRolls = new();
    private byte lastControlFlags;
    // The state of the last NpcControl entry sent (NpcControlRules.KeepsSerial).
    private ActorState? lastWireState;
    // The AI jump's own block went out (AiState): the blocks of its flight repeat its state and serial.
    public void JumpSent() => lastWireState = ActorState.Jump;
    // The flags byte of this npc's NpcControl entries (a summoned pet adds its pick, FieldPet).
    public virtual byte ControlFlags => NpcControlRules.Flags(BattleState.InBattle, MovementState.State == ActorState.Stun);
    // The state of this npc's NpcControl entries (a summoned pet sends its pick state, FieldPet).
    public virtual ActorState ControlState => MovementState.ShowsJump ? ActorState.Jump :
        NpcControlRules.WireState(MovementState.State, MovementState.HitEntry != null, BattleState.InBattle, MovementState.SpawnEnding);
    public Action<FieldNpc>? WorldBossDeathCallback { get; set; }
    public long LastDamageTick { get; private set; }
    private int lastAttackerObjectId;
    // The owner of each summoned pet that hit this npc, taken at the hit: the pet may be put away or summoned again
    // (a new object id) before the npc dies, and its hits still count for the owner (CreditedPlayer).
    private readonly ConcurrentDictionary<int, int> petOwnerIds = new();

    public MS2PatrolData? Patrol { get; private set; }
    private bool scriptPatrol;
    // A trigger's MoveNpc set a new path since the last idle update: what the npc was doing for the old path stops there
    // (DoIdleBehavior).
    private bool scriptPathChanged;
    // The patrol leg on its way (patrolLegTask): its path and the index of the waypoint it goes to. NextWaypoint moves on
    // to the next waypoint (or ends a one-way path) when a leg starts, so a fight that cuts the leg short takes the
    // npc back to this waypoint (KeepCutScriptLeg).
    private MS2PatrolData? legPatrol;
    private int legWaypointIndex;
    // The waypoint a cut-off leg walked toward first (NextWaypoint) and that walk's task: the next leg to that waypoint
    // flies the rest of the way from where the walk ended. Null when no such walk is on its way or just ended.
    private MS2WayPoint? edgeWalkWaypoint;
    private NpcTask? edgeWalkTask;
    // When a monster cut off from home is put back at its spawn (ResetsHome); 0 when none is due.
    private long homeResetTick;
    private int currentWaypointIndex;
    // The last waypoint of a one-way patrol, whose ArriveAnimation still plays once the npc is there.
    private MS2WayPoint? arriveAtEnd;

    private bool hasBeenBattling;
    private NpcTask? idleTask;
    // The walk home after a battle (DoIdleBehavior); a monster that gave up on its target looks for none until it ends.
    private NpcTask? returnTask;
    // Out-of-battle regen (RegenAfterBattle): whether the npc was in battle at its last update, whether a regen is due
    // since its last battle ended or it took a hit, the tick that battle ended, the last regen step and the last hit taken
    // (field ticks). A hit comes from the hitter's thread (CreditDamage): regenPending and lastHitTick are shared.
    private bool wasInBattle;
    private volatile bool regenPending;
    private long battleEndTick;
    private long lastRegenTick;
    private long lastHitTick;
    private long idleTaskLimitTick;
    // The sequence an idle standby of the routines plays ("" = Idle_A): one loop of it is how long the npc stands.
    private string idleStandSequence = "";

    // An idle routine lasts one loop of its sequence and the next routine is rolled 200 ms after it ends. KMS2 02000117,
    // stands after a walk (the stop block to the next walk block, still blocks every 0.4 s): the minipig 21000014
    // (Idle_A 1.0 s) stands 1.2, 2.4, 3.6 or 4.8 s (799, 424, 189, 100 of 1,763: one loop, then Idle_A or Walk_A at
    // 50/50 each), the wolf 21000062 (Idle_A 1.47 s) and the bear 21000237 (Idle_A 1.33 s) 1.6 or 2.0, 3.2 or 3.6, 4.8
    // or 5.2 s. Before, every standby lasted 1 s whatever its sequence.
    private const long RoutineRollDelayMs = 200;
    private const long StandFallbackMs = 1000;

    // How long an idle routine standing with the given sequence lasts: one loop of the model's sequence, plus the roll.
    // The sequence plays at the model's AniSpeed (MovementState plays every state sequence at it), so a loop lasts
    // Time / AniSpeed; an AniSpeed of 0 or less counts as 1.
    internal static long StandMs(IReadOnlyDictionary<string, AnimationSequenceMetadata> animations, string sequence, float aniSpeed = 1) {
        if (!animations.TryGetValue(sequence == "" ? "Idle_A" : sequence, out AnimationSequenceMetadata? metadata) || !(metadata.Time > 0)) {
            return StandFallbackMs;
        }
        float rate = aniSpeed > 0 ? aniSpeed : 1;
        return (long) (metadata.Time / rate * 1000) + RoutineRollDelayMs;
    }

    // An idle standby of the routines, standing for one loop of the sequence from the update it is rolled on.
    protected NpcTask Stand(long tickCount, string sequence = "") {
        idleStandSequence = sequence;
        idleTaskLimitTick = tickCount + StandLimitMs(sequence);
        return MovementState.TryStandby(null, true, sequence);
    }

    protected string? RollRoutine() => defaultRoutines.Count == 0 ? null : defaultRoutines.Get();

    protected void InterruptIdleTask() {
        idleTask?.Cancel();
        idleTask = null;
        idleTaskLimitTick = 0;
    }

    protected void StandIdle(long tickCount) {
        InterruptIdleTask();
        idleTask = Stand(tickCount);
    }

    private long StandLimitMs(string sequence) {
        return StandMs(Value.Animations, sequence, Value.Metadata.Model.AniSpeed);
    }

    // Written on the field thread (AI nodes, triggers) and read from a session thread by the GM NPC control
    // window, so it is a store that is safe to read while it changes.
    public readonly ConcurrentDictionary<string, int> AiExtraData = new();
    // Set by the GM NPC control window (SetDebugMode 4, AI off): the NPC stops choosing what to do next.
    // What it already does (a move, a cast) runs to its end.
    public volatile bool AiOff;
    // The field tick until which the npc makes no choices of its own (no target search, AI or idle routine), set by a
    // trigger spawn's delay (TriggerContext.SpawnMonster). The original server sends the npc at once and it stays put for
    // the delay: 52000150's 21000 npcs fight 22-23 s after their add, and 52010026's 5000/6000 monsters go into battle
    // 6-9 s after theirs where the npcs of 0 take 3 s. Orders it is given (a trigger's move, a cast) still run:
    // 52000069's npc (4000) walks at 3.1 s on its script's move. Chosen here: a hit ends the hold, so a monster is never
    // beaten while it stands still. Written by the hitter's thread.
    private long aiHoldUntilTick;
    public long AiHoldUntilTick { get => Volatile.Read(ref aiHoldUntilTick); set => Volatile.Write(ref aiHoldUntilTick, value); }

    public FieldNpc(FieldManager field, int objectId, DtCrowdAgent? agent, Npc npc, string aiPath, string spawnAnimation = "", string? patrolDataUUID = null) : base(field, objectId, npc, field.NpcMetadata) {
        IdleSequenceMetadata = npc.Animations.GetValueOrDefault("Idle_A") ?? new AnimationSequenceMetadata(string.Empty, -1, 1f, []);
        JumpSequence = npc.Animations.GetValueOrDefault("Jump_A") ?? npc.Animations.GetValueOrDefault("Jump_B");
        WalkSequence = npc.Animations.GetValueOrDefault("Walk_A");
        FlySequence = npc.Animations.GetValueOrDefault("Fly_A");
        SpawnAnimation = spawnAnimation;
        defaultRoutines = Routines(Value.Metadata.Action.Actions, npc.Animations);

        if (agent is not null) {
            Navigation = Field.Navigation.ForAgent(this, agent);

            if (patrolDataUUID is not null) {
                Patrol = field.Entities.Patrols.FirstOrDefault(x => x.Uuid == patrolDataUUID);
            }
        }
        MovementState = new MovementState(this);
        BattleState = new BattleState(this);
        TaskState = new TaskState(this);
        State = new NpcState();
        SequenceId = -1;
        SequenceCounter = 1;
        AiState = new AiState(this, aiPath);

        Skills = new SkillMetadata[Value.Metadata.Skill.Entries.Length];

        for (int i = 0; i < Skills.Length; ++i) {
            var entry = Value.Metadata.Skill.Entries[i];
            Field.SkillMetadata.TryGet(entry.Id, entry.Level, out Skills[i]);
        }
    }

    protected override void Dispose(bool disposing) { }

    protected virtual void Remove(TimeSpan delay) => Field.RemoveNpc(ObjectId, delay);

    private List<string> debugMessages = [];
    // A held stun buff did not break the npc's abnormalImmune: logged once until that changes.
    private bool stunRefused;

    // A stun buff is held and its abnormalImmuneBreak is above the npc's abnormalImmune (NpcControlRules.StunTakes).
    internal bool TakesStun() {
        if (!Buffs.Stunned) {
            stunRefused = false;
            return false;
        }
        int immune = Value.Metadata.Basic.AbnormalImmune;
        int stunBreak = Buffs.StunBreak;
        if (NpcControlRules.StunTakes(stunBreak, immune)) {
            stunRefused = false;
            return true;
        }
        if (!stunRefused) {
            stunRefused = true;
            Logger.Debug("Npc {NpcId} refuses the stun: abnormalImmune {Immune}, abnormalImmuneBreak {Break}", Value.Metadata.Id, immune, stunBreak);
        }
        return false;
    }

    private bool playersListeningToDebug = false; // controls whether messages should log
    private long nextDebugPacket = 0;

    // The npc data's additionalEffect codes and levels: each is added to the npc, cast by itself. A code the
    // effect data does not have is left out.
    private void AddSpawnBuffs(long tickCount) {
        foreach (NpcMetadataBuff buff in Value.Metadata.Property.Buffs) {
            if (!Field.SkillMetadata.TryGetEffect(buff.Id, (short) buff.Level, out _)) {
                continue;
            }
            Buffs.AddBuff(this, this, buff.Id, (short) buff.Level, tickCount);
        }
    }

    public override void Update(long tickCount) {
        if (IsDead) {
            // Original KMS2 sends a dead heartbeat (st0, seq=-1, flags=0) every ~200 ms until FieldRemoveNpc.
            if (tickCount - lastDeadBroadcastTick >= NpcControlCadence.DeadIntervalMs) {
                lastDeadBroadcastTick = tickCount;
                if (!Field.Players.IsEmpty) {
                    SequenceCounter++;
                    Field.Broadcast(NpcControlPacket.Dead(this));
                }
            }
            return;
        }

        if (SpawnBuffsPending) {
            SpawnBuffsPending = false;
            AddSpawnBuffs(tickCount);
        }

        HealthLink?.Share();
        base.Update(tickCount);
        TrackPlace(tickCount);
        if (IsDead) {
            lastDeadBroadcastTick = tickCount;
        }

        if (interactCoolingDown && tickCount >= InteractReadyTick) {
            interactCoolingDown = false;
            Field.Broadcast(FieldPacket.InteractNpc(ObjectId, true));
        }

        // controls whether currently logged messages should print
        bool playersListeningToDebugNow = false;

        foreach ((int objectId, FieldPlayer player) in Field.Players) {
            if (player.DebugAi) {
                playersListeningToDebugNow = true;

                break;
            }
        }

        MovementState.ApplyHits();
        bool isSpawning = MovementState.State is ActorState.Spawn or ActorState.Regen;
        bool isStunned = false;

        if (!isSpawning) {
            string? aiFile = Interlocked.Exchange(ref pendingAiFile, null);
            if (aiFile != null) {
                AiState = new AiState(this, aiFile);
                // The floor and the target node belong to the AI that set them: a new AI file starts without either.
                MinimumHpPercent = 0;
                BattleState.TargetNode = null;
            }
            bool held = tickCount < AiHoldUntilTick;
            if (!held) {
                BattleState.Update(tickCount);
            }
            MovementState.SetStunned(TakesStun());
            if (this is FieldPet { OwnerId: not 0 } pet) {
                MovementState.SetSummonRevive(pet.OwnerDown);
                pet.NoteReviveState(tickCount);
            }
            isStunned = MovementState.State is ActorState.Stun or ActorState.Hit or ActorState.SummonRevive; // held: no AI, no tasks
            if (!AiOff && !isStunned && !MovementState.IsStepJumping) {
                if (!held) {
                    AiState.Update(tickCount);
                    DoIdleBehavior(tickCount);
                } else if (OnScriptPath || arriveAtEnd is not null) {
                    // A trigger's move order (move_npc) is walked by the idle routine's waypoints: it runs in the hold,
                    // up to its end's arrive animation.
                    DoIdleBehavior(tickCount);
                }
            }
        }

        if (!isSpawning) {
            RegenAfterBattle(tickCount);
        }

        MovementState.Update(tickCount);
        FollowVehicle();
        HoldPatrolCorner();

        if (!isSpawning && !isStunned) {
            TaskState.Update(tickCount);
        }

        bool sentDebugPacket = false;

        if (tickCount >= nextDebugPacket && playersListeningToDebugNow && debugMessages.Count > 0) {
            sentDebugPacket = true;

            Field.BroadcastAiMessage(CinematicPacket.BalloonTalk(CinematicPacket.BalloonText.Trigger, ObjectId, string.Join("", debugMessages.ToArray()), 2500, 0));
        }

        if (sentDebugPacket || tickCount >= nextDebugPacket) {
            debugMessages.Clear();
        }

        playersListeningToDebug = playersListeningToDebugNow;

        // The battle flag goes out when it changes.
        byte controlFlags = ControlFlags;
        SendControl |= controlFlags != lastControlFlags;
        // The client's jump state ends with the block after the landing, also for an npc that then just stands.
        SendControl |= lastWireState == ActorState.Jump && ControlState != ActorState.Jump;
        lastControlFlags = controlFlags;

        if (SendControl && !IsDead && !MovementState.HoldsStop(tickCount)) {
            ActorState wireState = ControlState;
            if (!NpcControlRules.KeepsSerial(wireState, lastWireState, MovementState.SpawnEnding)) {
                SequenceCounter++;
            }
            lastWireState = wireState;
            Field.BroadcastNpcControl(this);
            MovementState.HitSent();
            MovementState.ControlSent();
            SendControl = false;
        }
        lastUpdate = tickCount;
    }

    private void DoIdleBehavior(long tickCount) {
        hasBeenBattling |= BattleState.InBattle;

        // A trigger moved the npc onto a new path (MoveNpc): the leg, stand or arrive animation of the old path stops
        // now and the new path's first leg starts on this update. Before, a leg the old path had started ran to its
        // end first: on 52000076 the trigger moves Lennon onto 2002_C 100-200 ms after the last monster of his fight
        // dies, and in between his loop 2002_AB had started a leg back up the stairs, which he walked before turning
        // around. GMS2 retail: he runs toward 2002_C at once. Held here, not in SetPatrolData: a block jump in flight
        // (no idle update) lands first.
        if (scriptPathChanged) {
            scriptPathChanged = false;
            idleTask?.Cancel();
            idleTask = null;
            idleTaskLimitTick = 0;
        }

        if (BattleState.InBattle) {
            KeepCutScriptLeg();
            idleTask?.Cancel();
            idleTask = null;
            homeResetTick = 0;

            return;
        }

        // Back on a script's path: walk on along it, not back to the spawn first.
        if (hasBeenBattling && NpcTargetRules.ResumesScriptPath(Value.Metadata.Basic.Friendly, OnScriptPath)) {
            hasBeenBattling = false;
        }

        // A summoned pet does not walk back to where it was summoned after a fight: it follows its owner (NextFollowTask).
        // Before, after a field entry it went back to the arrival spot, up a slope a screen away from its owner.
        if (hasBeenBattling && this is FieldPet { OwnerId: not 0 }) {
            hasBeenBattling = false;
        }

        // A turret or a dummy on its cube has nowhere to walk back to.
        if (hasBeenBattling && FixedOnCube) {
            hasBeenBattling = false;
            AiState.ResetBattleCooltimes();
        }

        // A monster that gave up on its target looks for targets again once its walk home ended or stopped (it was
        // put idle, or the walk could not start). A walk still queued behind the battle's endAni (Down_A) has not
        // stopped: before, the npc took its target back during the animation and never walked home.
        if (BattleState.Abandoned && !hasBeenBattling
            && (returnTask is null || returnTask.IsDone
                || (returnTask.Status == NpcTaskStatus.Running && MovementState.State != ActorState.Walk))) {
            BattleState.EndAbandon();
            returnTask = null;
        }

        // A monster whose battle ended where no path leads home (pushed, knocked back or pulled off a ledge onto a part
        // of the mesh with no link back) is put back at its spawn; the walk home would only take it to the edge nearest
        // home and leave it there for good. The walk home starts as before and the reset waits HOME_RESET_DELAY_MS, past
        // the next target search (BattleState searches every 500 ms): a target lost mid-fight with other players in
        // reach is replaced there, and the battle goes on where it is. Retail sends a far move in an ordinary sync block
        // and the client draws it as a snap (CNpc::ApplySyncBlock places the npc when it is not a run). HP and the
        // regen rule are unchanged, the target was already dropped with the battle. An npc in the air (an AI jump node)
        // is marked and judged where it lands: the walk home below clears hasBeenBattling on this tick.
        if (hasBeenBattling && idleTask is null && MovementState.CastTask is null && homeResetTick == 0
            && (MovementState.IsJumping ? MayResetHome : ResetsHome())) {
            homeResetTick = tickCount + HOME_RESET_DELAY_MS;
        }

        if (hasBeenBattling && idleTask is null && MovementState.CastTask is null) {
            Vector3 spawnPoint = Navigation?.GetRandomPatrolPoint() ?? Origin;

            // The walk home is a walk (Walk_A at the npc's walk speed), a run only for a model with no walk.
            idleTask = MovementState.TryMoveTo(spawnPoint, false, ReturnSequence);
            returnTask = idleTask;
            hasBeenBattling = false;
            AiState.ResetBattleCooltimes();
        }

        // Still out of battle and still cut off once the delay is over (a jump lands first, a cast ends first): the reset.
        if (homeResetTick != 0 && tickCount >= homeResetTick && !MovementState.IsJumping && MovementState.CastTask is null) {
            homeResetTick = 0;
            if (ResetsHome()) {
                idleTask?.Cancel();
                idleTask = null;
                returnTask = null;
                ResetToSpawn();
            }
        }

        // If an idle or emoting home maid is stranded outside a shrunk plot or inside a newly placed
        // cube (or over a removed raised floor), relocate her to a walkable cell on this tick instead
        // of waiting for the next walk roll. Lock-free cached snapshot, zero allocation.
        if (HomeWalkUid != 0 && Field is HomeFieldManager idleHomeField && MovementState.State != ActorState.Walk
            && idleHomeField.TryGetWalkSpace(out int idleArea, out int idleHeight, out var idleCubes)
            && !HomePlotWalkRules.IsWalkablePosition(Position, idleArea, idleHeight, idleCubes, HomeWalkUid)) {
            Position = HomePlotWalkRules.FindNearestWalkablePosition(Position, Origin, idleArea, idleHeight, idleCubes, HomeWalkUid);
            SendControl = true;
        }

        if (idleTask is MovementState.NpcStandbyTask && idleTaskLimitTick == 0) {
            idleTaskLimitTick = tickCount + StandLimitMs(idleStandSequence);
        } else if (idleTask is not MovementState.NpcStandbyTask && idleTaskLimitTick != 0) {
            idleTaskLimitTick = 0;
        }

        bool hitLimit = idleTaskLimitTick != 0 && tickCount >= idleTaskLimitTick;

        if (!hasBeenBattling && (idleTask is null || idleTask.IsDone || hitLimit)) {
            idleTaskLimitTick = 0;

            idleTask = NextRoutine(tickCount);
        }
    }

    // A fight cut the script path's leg short before its waypoint: the path goes back to that waypoint, so the walk
    // on after the fight (NpcTargetRules.ResumesScriptPath) goes there, not past it. Before, the waypoint after it came
    // next (on the loop 2002_AB, back where the npc came from), and a cut last leg of a one-way path had already ended
    // the path: the npc walked to a point near the end at its return walk and skipped the end's arrive animation.
    private void KeepCutScriptLeg() {
        if (legPatrol is null || idleTask is null || !ReferenceEquals(idleTask, patrolLegTask) || !scriptPatrol
            || !NpcTargetRules.ResumesScriptPath(Value.Metadata.Basic.Friendly, true)
            || AtWaypoint(legPatrol.WayPoints[legWaypointIndex])) {
            return;
        }
        Patrol = legPatrol;
        currentWaypointIndex = legWaypointIndex;
        arriveAtEnd = null;
        patrolLegTask = null;
        legPatrol = null;
        // From the fight's spot a cut-off leg walks to its edge again before it flies.
        edgeWalkWaypoint = null;
        edgeWalkTask = null;
    }

    // One target search (500 ms) and a tick with no new target.
    private const int HOME_RESET_DELAY_MS = 600;

    // A monster (not an escort or ally, not a maid) off its patrol. A patrolling monster keeps its route: its legs may
    // fly between parts (PatrolLeg).
    private bool MayResetHome => Value.Metadata.Basic.Friendly == 0 && MaidUid == 0 && CubeUid == 0 && Patrol is null;

    // Such a monster on the ground, on a part of the mesh with no path to its spawn (in the air its position is on the
    // arc, not on the mesh).
    private bool ResetsHome() => MayResetHome && !MovementState.IsJumping && Navigation?.HomeCutOff() == true;

    private void ResetToSpawn() {
        MovementState.EndSlide();
        if (Navigation == null || !Navigation.UpdatePosition(Origin)) {
            Position = Field.NpcStand(Origin);
        }
        MovementState.ReleaseStopHold();
        SendControl = true;
    }

    // Retail: Walk_A for the walk home; "" (Run_A at the run speed) for a model with no walk or no walk speed.
    private string ReturnSequence => WalkSequence is not null && Value.Metadata.Action.WalkSpeed > 0 ? WalkSequence.Name : "";

    /// <summary>
    /// An npc whose battle ended regains its health over time (NpcTargetRules regen constants: a step of 1.6666% of its
    /// full health every second, from 3 s after the battle ended or after the last hit it took), and each step goes to
    /// every client, so the bar climbs instead of snapping to full. A battle taken up again stops it; a later end of
    /// battle starts it over. At full health the fight is over: the earlier damage no longer counts for the kill's
    /// loot, exp and quest credit. Not a dead npc or a linked member (its health is the link's), nor a summoned pet.
    /// A summon that took over its summoner's health regains up to that health (ReturnHealth).
    /// An npc with the no_regen_hp tag (NoRegenHp) takes no step: it keeps its health, and its dealers until something
    /// else (its AI, a buff) has brought it back to full health.
    /// It runs under the health lock a hit takes (Actor.ApplyDamage, session thread): a hit lands before the step or
    /// after it, never in between, so a killing hit is not undone and a later hit is not overwritten.
    /// </summary>
    private void RegenAfterBattle(long tickCount) {
        if (BattleState.InBattle) {
            wasInBattle = true;
            return;
        }
        if (wasInBattle) {
            wasInBattle = false;
            regenPending = this is not FieldPet { OwnerId: not 0 };
            battleEndTick = tickCount;
            lastRegenTick = 0;
        }
        if (!regenPending) {
            return;
        }

        ConstantsTable constants = Field.ServerTableMetadata.ConstantsTable;
        bool boss = Value.IsBoss;
        long startMs = NpcTargetRules.RegenStartMs(boss ? constants.NpcBossHpRegenStartTime : constants.NpcHpRegenStartTime);
        long periodMs = NpcTargetRules.RegenPeriodMs(constants.NpcHpRegenPeriod);
        if (tickCount < NpcTargetRules.NextRegenTick(Math.Max(battleEndTick, Volatile.Read(ref lastHitTick)), lastRegenTick, startMs, periodMs)) {
            return;
        }

        lock (HealthLock) {
            Stat health = Stats.Values[BasicAttribute.Health];
            long full = NpcTargetRules.ReturnHealth(health.Total, SummonedHealth);
            if (!NpcTargetRules.Regenerates(IsDead, HealthLink is not null, health.Current, full)) {
                regenPending = false;
                if (!IsDead && HealthLink is null && health.Current >= full) {
                    DamageDealers.Clear();
                }
                return;
            }

            lastRegenTick = tickCount;
            if (NoRegenHp) {
                return;
            }

            health.Current = Math.Min(full, health.Current + NpcTargetRules.RegenStep(health.Total, boss ? constants.NpcBossHpRegenPercent : constants.NpcHpRegenPercent));
            Field.Broadcast(StatsPacket.Update(this, BasicAttribute.Health));
            if (health.Current >= full) {
                regenPending = false;
                DamageDealers.Clear();
            }
        }
    }

    public override void KeyframeEvent(string keyName) {
        MovementState.KeyframeEvent(keyName);
    }

    /// <summary>
    /// The npc's routines by weight. An action its model has no sequence for (KR: 198 npcs, 122 of them name a Bore_A
    /// their model lacks, as the Dummy model of 11003970 has only Idle_A and Idle_B) stays in the set as standby (null)
    /// with its own weight, so the npc stands as often as before instead of doing its other actions more often. With
    /// every weight 0 the first action is picked, as before; a missing one is standby.
    /// </summary>
    internal static WeightedSet<string?> Routines(IEnumerable<NpcAction> actions,
                                                  IReadOnlyDictionary<string, AnimationSequenceMetadata> animations, Random? random = null) {
        var routines = new WeightedSet<string?>(random);
        foreach (NpcAction action in actions) {
            routines.Add(animations.ContainsKey(action.Name) ? action.Name : null, action.Probability);
        }
        return routines;
    }

    private NpcTask? NextRoutine(long tickCount) {
        // A summoned pet keeps up with its owner instead of wandering around where it was summoned.
        if (this is FieldPet { OwnerId: not 0 } summoned) {
            return summoned.NextFollowTask();
        }

        if (Patrol?.WayPoints.Count > 0 && Navigation is not null) {
            return NextWaypoint(tickCount);
        }

        // A one-way patrol's end plays its arrive animation as every other waypoint does (584 KR one-way patrols
        // name one at their last waypoint: Idle_A on 368, Attack_Idle_A on 60, Bore_A on 34, Talk_A on 27); before, the
        // npc went straight to its routines.
        if (arriveAtEnd is not null) {
            MS2WayPoint end = arriveAtEnd;
            arriveAtEnd = null;
            bool legFailed = patrolLegTask is MovementState.NpcMoveToTask { PathFailed: true };
            patrolLegTask = null;
            if (!legFailed && ArriveTask(end) is { } arrive) {
                return arrive;
            }
        }

        // A walk (a Walk_ or Run_ routine, or the walk back after a battle) is followed by a stand before the next
        // routine is rolled. KMS2 02000117 (mobs): after a walk stops the mob stands 1.2 s or more (14 of 6,290 stops
        // are followed by a walk within 0.2 s). On the original server town friendly npcs follow the same Idle_A-loop
        // standby and post-walk stand rules (KMS2 p50 1.96 loops / 2.81 s, GMS2 p50 1.97 loops / 2.46 s); patrolling
        // npcs return earlier through NextWaypoint and keep their waypoint rules.
        if (idleTask is MovementState.NpcMoveToTask { IsDone: true }) {
            return Stand(tickCount);
        }

        // Expired home maids stand idle on their cube and do not wander (matching the original server).
        if (MaidUid != 0 && Field.GetMaid(MaidUid) is { } maid && MaidRules.IsExpired(maid, DateTimeOffset.UtcNow.ToUnixTimeSeconds())) {
            return Stand(tickCount, Value.Metadata.Action.MaidExpired);
        }

        string? routineName = defaultRoutines.Count == 0 ? null : defaultRoutines.Get();
        if (routineName is null || !Value.Animations.TryGetValue(routineName, out AnimationSequenceMetadata? sequence)) {
            return Stand(tickCount);
        }

        switch (routineName) {
            case not null when routineName.Contains("Idle_"):
                return Stand(tickCount, sequence.Name);
            case not null when routineName.Contains("Bore_"):
                return MovementState.TryEmote(sequence.Name, true);
            case not null when routineName.StartsWith("Walk_"):
            case not null when routineName.StartsWith("Run_"):
                if (HomeWalkUid != 0 && Field is HomeFieldManager homeField) {
                    return NextHomeMaidWalk(tickCount, homeField, sequence.Name);
                }
                return MovementState.TryMoveTo(Navigation?.GetRandomPatrolPoint() ?? Position, false, sequence.Name);
            case not null:
                if (!Value.Animations.TryGetValue(routineName, out AnimationSequenceMetadata? animationSequence)) {
                    break;
                }
                return MovementState.TryEmote(animationSequence.Name, SpawnAnimation is not null);
        }

        Logger.Warning("Unhandled routine: {Routine} for npc {NpcId}", routineName, Value.Metadata.Id);

        return Stand(tickCount);
    }

    private NpcTask NextHomeMaidWalk(long tickCount, HomeFieldManager homeField, string sequenceName) {
        if (!homeField.TryGetWalkSpace(out int area, out int height, out var cubes)) {
            return Stand(tickCount);
        }
        if (!HomePlotWalkRules.IsWalkablePosition(Position, area, height, cubes, HomeWalkUid)) {
            Position = HomePlotWalkRules.FindNearestWalkablePosition(Position, Origin, area, height, cubes, HomeWalkUid);
            SendControl = true;
            return Stand(tickCount);
        }
        if (HomePlotWalkRules.PlanWalk(Position, Origin, Value.Metadata.Action.MoveArea, area, height, cubes, HomeWalkUid, Random.Shared) is { Count: >= 2 } path) {
            return MovementState.TryMoveAlongPath(path, false, sequenceName);
        }
        return Stand(tickCount);
    }

    // One leg of the patrol: flown in a straight line (an air waypoint, or ground the navmesh does not reach) or walked
    // along the navmesh, at the patrol's speed (PatrolRules).
    // The sequence an npc moves a patrol leg with: the waypoint's ApproachAnimation, else Fly_A (air waypoints only),
    // Walk_A, Run_A, Idle_A, the first the model has. Chosen here: the client plays whatever sequence NpcControl
    // names while the npc moves, so a model without Walk_A (52000116_qd's Nelf 11003163: Idle_A, Talk_A) or without
    // Fly_A on an air waypoint (52020036_qd's WavePatrolData bat 29000371: Walk_A, Run_A) still follows its route.
    private string? PatrolSequence(string approach, bool air) {
        approach = PatrolRules.SequenceName(approach);
        if (Value.Animations.ContainsKey(approach)) {
            return approach;
        }
        string[] fallback = air ? ["Fly_A", "Walk_A", "Run_A", "Idle_A"] : ["Walk_A", "Run_A", "Idle_A"];
        return fallback.FirstOrDefault(Value.Animations.ContainsKey);
    }

    private NpcTask? patrolLegTask;

    private NpcTask PatrolLeg(Vector3 position, string sequence, bool fly, bool air) {
        int patrolSpeed = Patrol!.PatrolSpeed;
        NpcMetadataAction action = Value.Metadata.Action;
        float baseSpeed = PatrolRules.SpeedlessBase(patrolSpeed, sequence, action.WalkSpeed, action.RunSpeed, air);
        float speed = baseSpeed > 0 ? 1 : air ? PatrolRules.AirMultiplier(patrolSpeed, sequence, action.WalkSpeed, action.RunSpeed)
            : PatrolRules.GroundMultiplier(patrolSpeed, sequence, action.WalkSpeed, action.RunSpeed);
        // A flown leg faces the way it goes, on the ground too (a waypoint off the mesh or cut off from the npc's part of
        // it), as a walked leg does: GMS2 retail control rows on 52000076's script path 2002_AB give the heading of the
        // velocity (rotation 270 for velocity (-399,0,0)). Before, a ground leg kept the old heading, and on the way
        // back along a loop the npc walked backwards.
        patrolLegTask = fly ? MovementState.TryFlyTo(position, false, sequence, speed, lookAt: true, baseSpeed: baseSpeed)
            : MovementState.TryMoveTo(position, false, sequence, speed, baseSpeed: baseSpeed);
        return patrolLegTask;
    }

    // Whether a cut-off leg walks to the edge of the npc's part (edge, AgentNavigation.CutOffEnd) before it flies the
    // rest: when the flight from the edge is shorter than the one from here by more than WaypointReach, or when it
    // misses the map's collision the flight from here runs into (and the walk is longer than WaypointReach), but never
    // when only the flight from the edge runs into it (FieldCollision.Blocked, with the body the walks are checked with).
    private bool WalksToEdge(Vector3 edge, Vector3 goal) {
        bool shorter = Vector3.Distance(edge, goal) < Vector3.Distance(Position, goal) - WaypointReach;
        FieldCollision? collision = Field.Navigation.Collision;
        if (collision is null) {
            return shorter;
        }
        bool edgeHits = collision.Blocked(edge, goal, AgentNavigation.WALL_RADIUS, AgentNavigation.WALL_BODY, AgentNavigation.WALL_STEP, out _);
        bool hereHits = collision.Blocked(Position, goal, AgentNavigation.WALL_RADIUS, AgentNavigation.WALL_BODY, AgentNavigation.WALL_STEP, out _);
        if (edgeHits && !hereHits) {
            return false;
        }
        return shorter || hereHits && !edgeHits && Vector3.Distance(edge, Position) > WaypointReach;
    }

    // The waypoint the last patrol leg went to (the one before the current), null before the first leg of a path that
    // is not a loop.
    private MS2WayPoint? WaypointBefore() {
        if (Patrol is null) {
            return null;
        }
        if (Patrol.IsLoop) {
            return Patrol.WayPoints[(currentWaypointIndex - 1 + Patrol.WayPoints.Count) % Patrol.WayPoints.Count];
        }
        return currentWaypointIndex != 0 ? Patrol.WayPoints[currentWaypointIndex - 1] : null;
    }

    // A patrol leg that ended this tick at a waypoint with no arrive animation goes on to the next leg on the next
    // update: its stop is not sent (MovementState.HoldStop), so the client draws one walk around the corner. KMS2
    // 02000138, patrol npcs 11000226, 11000227 and 11000228: 1 halt in 6,058 moving blocks, standing only where a
    // waypoint plays an arrive animation. Before, a stop block went out at every waypoint, about 6 in 100 moving
    // blocks, and the client played a stand and a new start at each corner.
    private NpcTask? cornerHeld;

    private void HoldPatrolCorner() {
        if (Patrol?.WayPoints.Count > 0 && idleTask is MovementState.NpcMoveToTask or MovementState.NpcFlyToTask && idleTask.IsDone
            && !ReferenceEquals(idleTask, cornerHeld) && (EdgeWalkEnded() || WaypointBefore() is { } reached && !HasArrive(reached) && AtWaypoint(reached))) {
            cornerHeld = idleTask;
            MovementState.HoldStop();
        }
    }

    // The walk toward a cut-off waypoint ended at the edge of the npc's part: the next update flies on from there
    // (NextWaypoint), so it holds its stop as a corner does.
    private bool EdgeWalkEnded() => idleTask is not null && ReferenceEquals(idleTask, edgeWalkTask) && idleTask.IsDone
        && ReferenceEquals(edgeWalkWaypoint, Patrol?.WayPoints[currentWaypointIndex]);

    // False only while actively walking a patrol leg to a waypoint without an arrive animation (the npc walks straight around the corner),
    // or to the edge a cut-off leg flies on from: that walk ends at no waypoint, and the flight follows it at once.
    internal bool WillStopAtPatrolWaypoint =>
        !MovementState.IsActiveWalk(edgeWalkTask)
        && (Patrol is not { WayPoints.Count: > 0 } || !MovementState.IsActiveWalk(patrolLegTask)
            || WaypointBefore() is not { } target || HasArrive(target));

    // The leg ended at the waypoint: a walk whose path runs out at its goal ends as cancelled, not complete
    // (MovementState.Walk), so where the npc stands tells an arrival from a leg cut short.
    private bool AtWaypoint(MS2WayPoint waypoint) {
        return Vector2.DistanceSquared(new Vector2(Position.X, Position.Y), new Vector2(waypoint.Position.X, waypoint.Position.Y)) < WaypointReach * WaypointReach;
    }

    private const float WaypointReach = 30;

    private NpcTask? NextWaypoint(long tickCount) {
        MS2WayPoint currentWaypoint = Patrol!.WayPoints[currentWaypointIndex];
        MS2WayPoint? waypointBefore = WaypointBefore();

        // The last leg's path search found no path (it runs when the leg starts, after it was queued): stand, and the
        // next update tries the waypoint after it.
        if (patrolLegTask is MovementState.NpcMoveToTask { PathFailed: true }) {
            patrolLegTask = null;
            Logger.Warning("Failed to path to waypoint id({Id}) coord {Coord} for npc {NpcName} - {NpcId} in patrol {PatrolId}", waypointBefore?.Id, waypointBefore?.Position, Value.Metadata.Name, Value.Metadata.Id, Patrol.Uuid);
            return Stand(tickCount);
        }

        // The walk to the edge of a cut-off leg did not reach a waypoint: no arrive animation plays after it.
        if (waypointBefore is not null && idleTask is not (MovementState.NpcEmoteTask or null) && !ReferenceEquals(idleTask, edgeWalkTask)
            && ArriveTask(waypointBefore) is { } arrive) {
            return arrive;
        }

        NpcTask? approachTask = null;

        if (currentWaypoint.AirWayPoint) {
            if (PatrolSequence(currentWaypoint.ApproachAnimation, air: true) is { } sequence) {
                approachTask = PatrolLeg(currentWaypoint.Position, sequence, fly: true, air: true);
            } else {
                Logger.Warning("No walk sequence found for npc {NpcId} in patrol {PatrolId}", Value.Metadata.Id, Patrol.Uuid);
            }
        } else {
            bool cutOff = Navigation!.GoalCutOff(currentWaypoint.Position);
            bool offMesh = cutOff || Navigation.GoalOffMesh(currentWaypoint.Position);
            // A cut-off waypoint is walked toward first: the path ends at the point of the npc's own part of the mesh
            // nearest the waypoint (AgentNavigation.SmoothPath), and only the next leg flies the rest from there.
            // Before, the whole leg flew in a straight line from wherever the npc stood, through the blocks between
            // (GitHub issue #202: 52000076_qd's Lennon 21900093 after the first wave, from his fight spot to
            // MS2PatrolData2002_C). GMS2 retail control rows on that map show him walking round to the edge and
            // stepping down into the stem blocks there, where box 128 takes him; our walk ends in that box too.
            // The whole leg still flies when the flight from the edge would cross the map's collision and the one from
            // here would not: 02000388_bf's MS2PatrolData_2005 and 2007 end on a ledge 300 above the edge of the npc's
            // part, whose wall the short flight up runs through, while the long one passes over it.
            // The flight goes on from the edge only when the walk there is the task that just ended: a fight (or a walk
            // home) after it starts the leg from the npc's new spot again, with its own walk to the edge. The walk is
            // taken only when the flight from its end is shorter than the one from here by more than WaypointReach: the
            // partial path ends at the explored poly the search judged nearest, which is not always nearer than the npc
            // (52000170_qd's basara walked 120 away from its first waypoint; on 02000422_bf the edge lies 150 below a
            // waypoint up a step, so the flight up from it is the longer), and an npc already at its edge flies at once.
            // A walk that only shortens the flight by that much or less is still taken when it keeps the flight out of
            // the collision the flight from here crosses (02000230_bf's MS2PatrolData_511_11000689, 30 nearer).
            bool edgeWalked = ReferenceEquals(edgeWalkWaypoint, currentWaypoint) && idleTask is not null && ReferenceEquals(idleTask, edgeWalkTask);
            edgeWalkWaypoint = null;
            edgeWalkTask = null;
            if (cutOff && !edgeWalked && Navigation.CutOffEnd(currentWaypoint.Position) is { } edge
                && WalksToEdge(edge, currentWaypoint.Position)
                && PatrolSequence(currentWaypoint.ApproachAnimation, air: false) is { } edgeSequence) {
                NpcTask edgeWalk = PatrolLeg(currentWaypoint.Position, edgeSequence, fly: false, air: false);
                if (edgeWalk.Status != NpcTaskStatus.Cancelled) {
                    edgeWalkWaypoint = currentWaypoint;
                    edgeWalkTask = edgeWalk;
                    legPatrol = Patrol;
                    legWaypointIndex = currentWaypointIndex;
                    // The waypoint stays the current one: the next update flies on from where this walk ends.
                    return edgeWalk;
                }
            }
            if (!offMesh) {
                // The leg's walk makes the path itself when it starts; a failed search is seen on the next update (PathFailed).
                if (PatrolSequence(currentWaypoint.ApproachAnimation, air: false) is { } sequence) {
                    approachTask = PatrolLeg(currentWaypoint.Position, sequence, fly: false, air: false);
                } else {
                    Logger.Warning("No walk sequence found for npc {NpcId} in patrol {PatrolId}", Value.Metadata.Id, Patrol.Uuid);
                }
            } else {
                // The waypoint stands on ground the navmesh does not cover (e.g. a train track that is not path geometry),
                // or on a part of the mesh no path reaches (a ledge one block up): go there in a straight line at the
                // patrol's speed instead of skipping it or stopping at the edge, so boxes waiting for the npc see it.
                if (PatrolSequence(currentWaypoint.ApproachAnimation, air: false) is { } sequence) {
                    approachTask = PatrolLeg(currentWaypoint.Position, sequence, fly: true, air: false);
                } else {
                    Logger.Warning("No walk sequence found for npc {NpcId} in patrol {PatrolId}", Value.Metadata.Id, Patrol.Uuid);
                }
            }
        }

        if ((approachTask?.Status ?? NpcTaskStatus.Cancelled) != NpcTaskStatus.Cancelled) {
            legPatrol = Patrol;
            legWaypointIndex = currentWaypointIndex;
        }

        MS2WayPoint lastWaypoint = Patrol.WayPoints.Last();

        // if we're at the last waypoint and we're not looping, we're done
        if (currentWaypoint.Id == lastWaypoint.Id && !Patrol.IsLoop) {
            Patrol = null;
            arriveAtEnd = (approachTask?.Status ?? NpcTaskStatus.Cancelled) == NpcTaskStatus.Cancelled ? null : currentWaypoint;
            // A trigger's one-way path leaves the npc at its end: its idle walks (Walk_ routines within moveArea) and
            // its way back after a fight go around the last waypoint, not the spawn. Chosen here: a trigger moves an
            // npc to keep it there (02000086_bf 03_wave sends 21000086, moveArea 150, along MS2PatrolData_601).
            if (scriptPatrol) {
                Origin = currentWaypoint.Position;
            }

            return approachTask;
        }

        currentWaypointIndex = (currentWaypointIndex + 1) % Patrol.WayPoints.Count;

        // No leg started (no walk sequence, or the task was refused): the same stand as a failed path.
        if ((approachTask?.Status ?? NpcTaskStatus.Cancelled) == NpcTaskStatus.Cancelled) {
            Logger.Warning("Failed to path to waypoint id({Id}) coord {Coord} for npc {NpcName} - {NpcId} in patrol {PatrolId}", currentWaypoint.Id, currentWaypoint.Position, Value.Metadata.Name, Value.Metadata.Id, Patrol.Uuid);
            return Stand(tickCount);
        }

        return approachTask;
    }

    // The waypoint's arrive animation, held for its ArriveAnimationTime (PatrolRules.ArriveDuration); null when it
    // names none or the model has no such sequence.
    private NpcTask? ArriveTask(MS2WayPoint waypoint) {
        if (!HasArrive(waypoint)) {
            return null;
        }
        AnimationSequenceMetadata arriveSequence = Value.Animations[PatrolRules.SequenceName(waypoint.ArriveAnimation)];
        return MovementState.TryEmote(arriveSequence.Name, false, PatrolRules.ArriveDuration(waypoint.ArriveAnimationTime));
    }

    private bool HasArrive(MS2WayPoint waypoint) {
        string name = PatrolRules.SequenceName(waypoint.ArriveAnimation);
        return name.Length > 0 && Value.Animations.ContainsKey(name);
    }

    // Damage taken since spawn, shown by the top hp bar of an npc with the damaged_hp_upper_hp_bar tag.
    public long AccumulatedDamage { get; private set; }

    protected override void OnDamageReceived(IActor caster, long amount) {
        CreditDamage(caster, amount);
        if (caster is FieldPlayer hitPlayer) {
            DropHitLoot(hitPlayer);
            DropHitRewardOrbs(hitPlayer);
        }
    }

    // A dot tick that takes health counts as damage the caster dealt (Buff.DealDotDamage): the death's dealers (exp
    // and loot), the last hitter, the rank target, the damage bar and the room's damage records. It is no hit, so it
    // drops no hit loot and no hit orbs.
    protected override void OnDotDamageReceived(IActor caster, long amount) => CreditDamage(caster, amount);

    private void CreditDamage(IActor caster, long amount) {
        LastDamageTick = Environment.TickCount64;
        AiHoldUntilTick = 0;
        Volatile.Write(ref lastHitTick, Field.FieldTick);
        // A hit taken out of battle (from a player out of the monster's sight or hidden from it) starts no battle: the
        // health it took comes back as after a battle, from the regen start time after the hit.
        if (this is not FieldPet { OwnerId: not 0 }) {
            regenPending = true;
        }
        BattleState.Hit();
        AccumulatedDamage += amount;
        if (Value.Metadata.Basic.HasPropertyTag("damaged_hp_upper_hp_bar")) {
            Field.Broadcast(FieldPacket.NpcAccumulatedDamage(this));
        }
        lastAttackerObjectId = caster.ObjectId;
        if (caster is FieldPet { OwnerPlayer: { } petOwner }) {
            petOwnerIds[caster.ObjectId] = petOwner.ObjectId;
        }
        // A summoned pet's damage counts as its owner's (CreditedPlayer).
        if (CreditedPlayer(caster.ObjectId) is { } hitPlayer) {
            PlayerDamageCallback?.Invoke(hitPlayer, amount);
            if (Field is DungeonFieldManager dungeonField) {
                dungeonField.CountMissions(hitPlayer, mission => mission.AddDamage(Value.Metadata.Id, amount));
                hitPlayer.Session.Dungeon.UserRecord?.AddDamage(amount);
                if (Value.IsBoss) {
                    dungeonField.DungeonRoomRecord.AddBossDamage(hitPlayer.Value.Character.Id, amount);
                }
            }
        }
    }

    // The corpse always goes: OnDeath runs once, so a step of the death that throws would leave the npc in the field.
    protected override void OnDeath() {
        try {
            HandleDeath();
        } catch (Exception ex) {
            Logger.Error(ex, "Error in the death of npc {NpcId}", Value.Metadata.Id);
        }

        RemoveCorpse(TimeSpan.FromSeconds(Value.Metadata.Dead.Time));
    }

    private void HandleDeath() {
        WorldBossDeathCallback?.Invoke(this);
        // A design lab script's npc: its npc_dead handler (the room rewards nothing, NoRewards).
        Field.DesignLab?.NpcDied(this);
        Owner?.Despawn(ObjectId, Value.Metadata.Dead.Time);
        RemoveSummons();
        SendControl = false;

        // Before the death: a held client whose grabber is dead falls out of the grab (GrabReleaseRules).
        GrabReleaseRules.OnGrabberDeath(Field, ObjectId);
        SequenceCounter++;
        lastDeadBroadcastTick = Field.FieldTick;
        Field.Broadcast(NpcControlPacket.Dead(this));
        // After RemoveSummons: 44 battleEnd trees summon at the death.
        AiState.RunDeathBattleEnd();

        if (Value.Metadata.Corpse?.HitAble == true) {
            IsCorpse = true;
        }

        HandleDamageDealers();
        DarkStreamSpawnCleared();
        SpringFarmSpawnCleared();
        Field.StringIdDeaths.Died(Value.Metadata.Basic.StringId);
        Field.AddScoreBoardScore(TriggerScore);
        // dead extendRoomTime (115 KR npcs, most of them dungeon bosses and mid bosses; 40000, 60000 or
        // 90000 ms): the death adds that time to the room's running timer. The client only reads the attribute.
        Field.RoomTimer?.Extend(Value.Metadata.Dead.ExtendRoomTime);
        Field.ShadowGaugeKilled(ObjectId);
        // RainbowMonster (02100002): a group's slime or a bad slime the furnace npc kills moves the score.
        if (Field.Widgets.GetValueOrDefault("RainbowMonster") is RainbowMonsterWidget rainbow
            && (Field.Npcs.GetValueOrDefault(lastAttackerObjectId) ?? Field.Mobs.GetValueOrDefault(lastAttackerObjectId)) is { } killerNpc) {
            rainbow.NpcDied(Value.Id, killerNpc.Value.Id);
        }
        if (GetLastAttacker() is FieldPlayer lastHitter) {
            // The killing blow counts for npc_lasthit, with the NPC id as the code (field boss achievements).
            lastHitter.Session.ConditionUpdate(ConditionType.npc_lasthit, codeLong: Value.Id, targetLong: Field.MapId);
            lastHitter.Session.ConditionUpdate(ConditionType.npc_lasthit_buff, codeLong: Value.Id);
            lastHitter.Session.ConditionUpdate(ConditionType.npc_lasthit_time, codeLong: Value.Id,
                targetString: NpcKillRules.LastHitTime(DateTime.Now));
            lastHitter.RestoreOnKill();
            if (Field is DungeonFieldManager dungeonField) {
                dungeonField.CountMissions(lastHitter, mission => mission.AddLastHit(Value.Metadata.Id));
                if (Value.IsBoss) {
                    lastHitter.Session.Dungeon.UserRecord?.AddBossFinalBlow();
                }
                if (NpcKillRules.TimeAttackSeconds(dungeonField.DungeonRoomRecord.StartTick, Field.FieldTick) is long seconds) {
                    lastHitter.Session.ConditionUpdate(ConditionType.npc_timeattack, codeLong: Value.Id, targetLong: seconds);
                }
            }
        }
    }

    // The corpse stays Dead.Time. An npc with Dead.Revival leaves its revival npcs as it goes, unless a trigger
    // (DestroyMonster, ChangeMonster) removed it before then.
    internal void RemoveCorpse(TimeSpan delay) {
        if (NpcRevivalRules.Count(Value.Metadata.Dead) == 0) {
            Remove(delay);
            return;
        }

        Field.Scheduler.Schedule(() => {
            if (!Field.Mobs.ContainsKey(ObjectId) && !Field.Npcs.ContainsKey(ObjectId)) {
                return;
            }
            SpawnRevival();
            Remove(TimeSpan.Zero);
        }, delay);
    }

    // Dead.Revival: as the dead npc is removed, its revival npcs stand where it died (NpcRevivalRules).
    internal void SpawnRevival() {
        NpcMetadataDead dead = Value.Metadata.Dead;
        int count = NpcRevivalRules.Count(dead);
        if (count == 0 || !Field.NpcMetadata.TryGet(dead.Revival, out NpcMetadata? npc)) {
            return;
        }

        TimeSpan lifeTime = NpcRevivalRules.LifeTime(dead);
        for (int i = 0; i < count; i++) {
            Vector3 position = Position;
            if (count > 1 && Field.RandomPointNear(Position, NpcRevivalRules.ScatterRadius, out Vector3 point)) {
                position = point;
            }

            FieldNpc? revival = Field.SpawnNpc(npc, position, Rotation);
            if (revival == null) {
                continue;
            }
            Field.Broadcast(FieldPacket.AddNpc(revival));
            Field.Broadcast(ProxyObjectPacket.AddNpc(revival));
            revival.Update(Environment.TickCount64);
            if (lifeTime > TimeSpan.Zero) {
                Field.RemoveNpc(revival.ObjectId, lifeTime);
            }
        }
    }

    // Dark Stream: the last monster of a scored spawn point died, so the run gets the spawn's score.
    private void DarkStreamSpawnCleared() {
        if (Field.DarkStream is not { } game || SpawnPointId == 0) {
            return;
        }
        if (Field.Mobs.Values.Any(mob => mob != this && mob.SpawnPointId == SpawnPointId && !mob.IsDead)) {
            return;
        }
        if (game.SpawnCleared(SpawnPointId)) {
            Field.Broadcast(DarkStreamPacket.Score(game.Score));
        }
    }

    // Spring Farm: the last monster of a scored spawn point died, so the game gets the spawn's score.
    private void SpringFarmSpawnCleared() {
        if (Field.SpringFarm is not { } game || SpawnPointId == 0) {
            return;
        }
        if (Field.Mobs.Values.Any(mob => mob != this && mob.SpawnPointId == SpawnPointId && !mob.IsDead)) {
            return;
        }
        if (game.SpawnCleared(SpawnPointId)) {
            Field.SpringFarmScoreChanged();
        }
    }

    public virtual void Animate(string sequenceName, float duration = -1f) {
        if (!Value.Animations.TryGetValue(sequenceName, out AnimationSequenceMetadata? sequence)) {
            // A script that names a sequence the npc's rig lacks (52000119_qd plays "Talk" on Ralph 11003187, whose rig
            // has Talk_A) is a data slip: nothing is played, as for any unknown name, and it is no server error.
            Logger.Debug("Invalid sequence: {Sequence} for npc {NpcId}", sequenceName, Value.Metadata.Id);
            return;
        }

        idleTask = MovementState.TryEmote(sequence.Name, IsIdleSequence(sequenceName), duration);
    }

    /// <summary>Plays a set_npc_emotion_sequence list (see <see cref="TriggerSequenceList"/>): each name once, in order.</summary>
    public void AnimateSequence(string sequenceNames) {
        var missing = new List<string>();
        string[] names = TriggerSequenceList.Playable(TriggerSequenceList.Split(sequenceNames),
            name => Value.Animations.TryGetValue(name, out AnimationSequenceMetadata? sequence) ? sequence.Name : null, missing);
        if (missing.Count > 0) {
            Logger.Debug("Invalid sequence: {Sequence} for npc {NpcId}", string.Join(",", missing), Value.Metadata.Id);
        }
        if (names.Length == 0) {
            return;
        }

        idleTask = MovementState.TryEmote(names, IsIdleSequence(names[0]));
    }

    private static bool IsIdleSequence(string sequenceName) =>
        sequenceName.Contains("idle", StringComparison.OrdinalIgnoreCase) || sequenceName.Contains("sit", StringComparison.OrdinalIgnoreCase);

    public void Talk() {
        if (!string.IsNullOrEmpty(SpawnAnimation)) {
            return;
        }
        idleTask = MovementState.TryTalk();
    }

    public void StopTalk() {
        if (idleTask is MovementState.NpcTalkTask) {
            idleTask.Cancel();
        }
    }

    public override void ApplyDamage(IActor caster, DamageRecord damage, SkillMetadataAttack attack) {
        if (IsCorpse) {
            // Anyone who hits the corpse rolls its box, once a second (CorpseLootRolls).
            if (caster is FieldPlayer player && corpseRolls.TryRoll(player.Value.Character.Id, Environment.TickCount64)) {
                DropCorpseLoot(player);
            }
            SequenceCounter++;
            Field.Broadcast(NpcControlPacket.CorpseHit(this));
            return;
        }
        base.ApplyDamage(caster, damage, attack);
        if (!IsDead && !FixedOnCube && damage.Targets.TryGetValue(ObjectId, out DamageRecordTarget? hit) && hit.Damage.Any(entry => entry.Amount != 0)) {
            // Only a hit that took health moves the npc (PCBase::vfunc_107, 0x141674020, returns on a total damage of 0):
            // not a miss, a block, an attack without damage or a constDamageByTargetHP target already there. Applied by
            // the field thread in Update.
            MovementState.QueueHit(HitSourceOf(caster, damage, hit, attack), attack);
        }
    }

    // A dot tick that took health, of an effect with that hitImmuneBreak: a hit without a push, from where the npc stands.
    public void QueueDotHit(int hitImmuneBreak) {
        if (FixedOnCube) {
            return;
        }
        MovementState.QueueHit(new NpcControlRules.HitSource(Position, null, Transform.FrontAxis), NpcControlRules.DotHit(hitImmuneBreak));
    }

    // Where the hit came from, from what the damage packet sends (NpcControlRules.Source).
    internal static NpcControlRules.HitSource HitSourceOf(IActor caster, DamageRecord damage, DamageRecordTarget hit, SkillMetadataAttack attack) {
        return NpcControlRules.Source(damage.OwnerId, damage.CasterId, damage.Position, damage.Direction,
            hit.Position, hit.Direction, caster.Position, caster.Transform.FrontAxis, attack.AttackMethodType);
    }

    // Drop box semantics (confirmed via KMS2 video analysis):
    // - GlobalDropBoxIds       : drops spawned on death, rolled once per damage dealer and locked to it.
    // - GlobalHitDropBoxIds    : drops spawned each time the NPC is hit while alive (triggered in OnDamageReceived),
    //                            locked to the player who hit.
    // - DeadGlobalDropBoxIds   : drops spawned when a player hits the NPC corpse (IsCorpse == true), once a second
    //                            a player (CorpseLootRolls).
    // - IndividualDropBoxIds   : per-player drops on death (each damage dealer gets their own).
    // - IndividualHitDropBoxIds: per-player drops each time the NPC is hit while alive.
    //
    // NOTE on globalDropItemBox vs globalDropItemSet naming:
    // NPC XML uses globalDropBoxId which references a DROP BOX (defined by dropBoxID in globalDropItemBox).
    // Each drop box then references item GROUPs (defined by dropGroupID in globalDropItemSet).
    // These are separate namespaces — e.g. drop BOX 4 (Doondun's death box) contains only mesos and
    // CN-locale items, while item GROUP 4 ("boss equipment drop") is a completely different entity
    // only reachable via drop BOX 10, which no NPC uses. Equipment drops for bosses come from
    // IndividualDropBoxIds instead (keyed to the NPC id, e.g. individualDropBoxId="23000013" for Doondun).
    private void DropGlobalLoot(FieldPlayer receiver) {
        NpcMetadataDropInfo dropInfo = Value.Metadata.DropInfo;
        var globalDrops = new List<Item>();
        float dropRate = KillDropRate(receiver);
        RateSet rates = receiver.Session.Rates;
        foreach (int globalDropId in dropInfo.GlobalDropBoxIds) {
            globalDrops.AddRange(RateSet.Roll(rates.Drop, Random.Shared,
                () => Field.ItemDrop.GetGlobalDropItems(globalDropId, Value.Metadata.Basic.Level, receiver.Session, dropRate), item => item.IsMeso()));
        }

        foreach (Item item in globalDrops) {
            ApplyMesoRate(receiver, item, rates);
            float x = Random.Shared.Next((int) Position.X - dropInfo.DropDistanceRandom, (int) Position.X + dropInfo.DropDistanceRandom);
            float y = Random.Shared.Next((int) Position.Y - dropInfo.DropDistanceRandom, (int) Position.Y + dropInfo.DropDistanceRandom);
            Field.DropItem(new Vector3(x, y, Position.Z), Rotation, item, owner: this, characterId: receiver.Value.Character.Id, dropKind: ItemDropKind.NpcDeath);
        }
    }

    private void DropHitLoot(FieldPlayer player) {
        NpcMetadataDropInfo dropInfo = Value.Metadata.DropInfo;
        var globalDrops = new List<Item>();
        foreach (int globalHitDropId in dropInfo.GlobalHitDropBoxIds) {
            globalDrops.AddRange(Field.ItemDrop.GetGlobalDropItems(globalHitDropId, Value.Metadata.Basic.Level, player.Session));
        }

        foreach (Item item in globalDrops) {
            float x = Random.Shared.Next((int) Position.X - dropInfo.DropDistanceRandom, (int) Position.X + dropInfo.DropDistanceRandom);
            float y = Random.Shared.Next((int) Position.Y - dropInfo.DropDistanceRandom, (int) Position.Y + dropInfo.DropDistanceRandom);
            Field.DropItem(new Vector3(x, y, Position.Z), Rotation, item, owner: this, characterId: player.Value.Character.Id, dropKind: ItemDropKind.NpcHit);
        }

        foreach (int individualHitDropId in dropInfo.IndividualHitDropBoxIds) {
            foreach (Item item in Field.ItemDrop.GetIndividualDropItems(player.Session, player.Value.Character.Level, individualHitDropId)) {
                float x = Random.Shared.Next((int) Position.X - dropInfo.DropDistanceRandom, (int) Position.X + dropInfo.DropDistanceRandom);
                float y = Random.Shared.Next((int) Position.Y - dropInfo.DropDistanceRandom, (int) Position.Y + dropInfo.DropDistanceRandom);
                Field.DropItem(new Vector3(x, y, Position.Z), Rotation, item, owner: this, characterId: player.Value.Character.Id, dropKind: ItemDropKind.NpcHit);
            }
        }
    }

    // The spirit and stamina orbs of the hitter's NpcHitRewardSpBall and NpcHitRewardEpBall rates (NpcHitRewardRules),
    // dropped as the hit drops are, for the hitter alone.
    private void DropHitRewardOrbs(FieldPlayer player) {
        long now = Environment.TickCount64;
        foreach ((SpecialAttribute attribute, int itemId) in NpcHitRewardRules.Orbs) {
            double rate = player.Stats.Values[attribute].Multiplier();
            if (rate <= 0) {
                continue;
            }
            ref long lastDropTick = ref itemId == NpcHitRewardRules.SpiritOrbItemId ? ref player.SpiritOrbTick : ref player.StaminaOrbTick;
            if (!NpcHitRewardRules.Drops(Interlocked.Read(ref lastDropTick), now, rate, Random.Shared.NextDouble())) {
                continue;
            }
            Item? orb = Field.ItemDrop.CreateItem(itemId, amount: NpcHitRewardRules.OrbAmount);
            if (orb == null) {
                continue;
            }
            Interlocked.Exchange(ref lastDropTick, now);
            NpcMetadataDropInfo dropInfo = Value.Metadata.DropInfo;
            float x = Random.Shared.Next((int) Position.X - dropInfo.DropDistanceRandom, (int) Position.X + dropInfo.DropDistanceRandom);
            float y = Random.Shared.Next((int) Position.Y - dropInfo.DropDistanceRandom, (int) Position.Y + dropInfo.DropDistanceRandom);
            Field.DropItem(new Vector3(x, y, Position.Z), Rotation, orb, owner: this, characterId: player.Value.Character.Id, dropKind: ItemDropKind.NpcHit);
        }
    }

    private void DropIndividualLoot(FieldPlayer player) {
        DropIndividualLoot(player, Value.Metadata.DropInfo.IndividualDropBoxIds);
    }

    private void DropIndividualLoot(FieldPlayer player, IEnumerable<int> boxIds) {
        NpcMetadataDropInfo dropInfo = Value.Metadata.DropInfo;
        var individualDrops = new List<Item>();
        RateSet rates = player.Session.Rates;
        foreach (int individualDropId in boxIds) {
            individualDrops.AddRange(RateSet.Roll(rates.Drop, Random.Shared,
                () => Field.ItemDrop.GetIndividualDropItems(player.Session, player.Value.Character.Level, individualDropId), item => item.IsMeso()));
        }

        foreach (Item item in individualDrops) {
            ApplyMesoRate(player, item, rates);
            float x = Random.Shared.Next((int) Position.X - dropInfo.DropDistanceRandom, (int) Position.X + dropInfo.DropDistanceRandom);
            float y = Random.Shared.Next((int) Position.Y - dropInfo.DropDistanceRandom, (int) Position.Y + dropInfo.DropDistanceRandom);
            Field.DropItem(new Vector3(x, y, Position.Z), Rotation, item, owner: this, characterId: player.Value.Character.Id, dropKind: ItemDropKind.NpcDeath);
        }
    }

    // A world boss kill's extra drops for a dealer (SpecialEffectRules.WorldBossExtraDrops): its type 3 effects roll,
    // and send their activateMsg, on a world boss kill only.
    internal static int WorldBossExtraDrops(FieldPlayer player, bool worldBoss) {
        return worldBoss ? SpecialEffectRules.WorldBossExtraDrops(player.Buffs.TakeSpecialEffects(SpecialEffectRules.WorldBossReward)) : 0;
    }

    // The npc kill drop rate (SpecialAttribute.DropRate, KR gear options npckilldropitemincrate) as the drop rate of the
    // kill's global boxes (ItemDropContext m_dropRate, 1 when none; the client never sets it).
    internal static float KillDropRate(FieldPlayer player) {
        return (float) Math.Max(0d, 1d + player.Stats.Values[SpecialAttribute.DropRate].Multiplier());
    }

    // The meso rate (SpecialAttribute.Meso: the party buff, gear options) raises the mesos a kill drops for the player,
    // and the server's rate the amount that makes.
    private static void ApplyMesoRate(FieldPlayer player, Item item, in RateSet rates) {
        if (item.IsMeso()) {
            item.Amount = RateSet.Apply(KillRate.Apply(item.Amount, player.Stats.Values[SpecialAttribute.Meso].Multiplier()), rates.Meso);
        }
    }

    public void DropCorpseLoot(FieldPlayer player) {
        NpcMetadataDropInfo dropInfo = Value.Metadata.DropInfo;
        var globalDrops = new List<Item>();
        foreach (int deadGlobalDropId in dropInfo.DeadGlobalDropBoxIds) {
            globalDrops.AddRange(Field.ItemDrop.GetGlobalDropItems(deadGlobalDropId, Value.Metadata.Basic.Level, player.Session));
        }

        foreach (Item item in globalDrops) {
            float x = Random.Shared.Next((int) Position.X - dropInfo.DropDistanceRandom, (int) Position.X + dropInfo.DropDistanceRandom);
            float y = Random.Shared.Next((int) Position.Y - dropInfo.DropDistanceRandom, (int) Position.Y + dropInfo.DropDistanceRandom);
            Field.DropItem(new Vector3(x, y, Position.Z), Rotation, item, owner: this, characterId: player.Value.Character.Id, dropKind: ItemDropKind.NpcHit);
        }
    }

    public override SkillRecord? CastSkill(int id, short level, long uid, int castTick, in Vector3 position = default, in Vector3 direction = default, in Vector3 rotation = default, float rotateZ = 0f, byte motionPoint = 0) {
        if (!Field.SkillMetadata.TryGet(id, level, out SkillMetadata? metadata) || metadata.Data.Motions.Length <= motionPoint) {
            Logger.Error("Invalid skill use: {SkillId},{Level},{motionPoint}", id, level, motionPoint);
            return null;
        }

        if (uid == 0) {
            // The client derives the player's skill cast skillSn/uid using this formula so I'm using it here for mob casts for parity.
            uid = (long) NextLocalId() << 32 | (uint) Environment.TickCount;
        }

        Field.Broadcast(NpcControlPacket.Control(this));

        return base.CastSkill(id, level, uid, castTick, position, direction, rotation, rotateZ, motionPoint);
    }

    public NpcTask CastAiSkill(int id, short level, int faceTarget, Vector3 facePos, long uid = 0, int faceTargetTick = 0) {
        return MovementState.TryCastSkill(id, level, faceTarget, facePos, uid, faceTargetTick);
    }

    // mob drops, exp, etc.
    private void HandleDamageDealers() {
        // Death drops, boss or mob: each damage dealer gets its own, locked to it. KMS2 sends them as type 0 with the
        // dealer's character id; in a party only the members who dealt damage get one.
        SendKillNotices();
        // The running NpcEventDrop rows this npc matches: their drop boxes once for each dealer, not again for a world
        // boss kill's extra drops.
        NpcMetadataBasic basic = Value.Metadata.Basic;
        int[] eventDropIds = EventDropIds();
        foreach (FieldPlayer player in CreditedPlayers()) {
            // One dealer's rewards that throw do not take the other dealers' away.
            try {
                RewardDealer(player);
            } catch (Exception ex) {
                Logger.Error(ex, "Error in the rewards of character {CharacterId} for npc {NpcId}", player.Value.Character.Id, Value.Metadata.Id);
            }
        }

        void RewardDealer(FieldPlayer player) {
            GiveRewardBuffs(player);
            DropGlobalLoot(player);
            DropIndividualLoot(player);
            DropIndividualLoot(player, eventDropIds);
            for (int extra = WorldBossExtraDrops(player, WorldBossDeathCallback != null); extra > 0; extra--) {
                DropGlobalLoot(player);
                DropIndividualLoot(player);
            }
            // The kill counts for the streak before its exp, which the streak's bonus raises.
            player.Session.Exp.OnKill(Value.Metadata.Basic.Level, Environment.TickCount64);
            // KMS2: a dealer who is dead when the npc dies still gets its drop box, but no kill exp.
            if (BossKillRules.DealerGetsExp(player.IsDead)) {
                GiveExp(player);
            }

            player.Session.ConditionUpdate(ConditionType.npc, codeLong: Value.Id, targetLong: Field.MapId);
            // An elite (class 3) or a field boss (class 4) kill also counts for its own type, with the npc's level as the code.
            if (BossKillRules.Elite(basic.Class)) {
                player.Session.ConditionUpdate(ConditionType.npc_field_elite, codeLong: basic.Level);
            } else if (BossKillRules.FieldBoss(basic.Class)) {
                player.Session.ConditionUpdate(ConditionType.npc_field_boss, codeLong: basic.Level);
            }
            Field.Survival?.NpcKill(player);
            foreach (string race in NpcKillRules.RaceCodes(Value.Metadata.Basic)) {
                player.Session.ConditionUpdate(ConditionType.npc_race, codeString: race);
            }
            UpdateSpawner(player);
        }
    }

    // The drop boxes of the running events this npc matches; none for one with the no_event_drop tag.
    internal int[] EventDropIds() {
        NpcMetadataBasic basic = Value.Metadata.Basic;
        return basic.HasPropertyTag(NpcEventDropRules.NoEventDropTag) ? []
            : NpcEventDropRules.DropIds(Field.ServerTableMetadata.GameEventTable.Entries.Values, Value.Metadata.Id,
                basic.Level, basic.Class, Field.MapId, DateTime.Now);
    }

    // The npc data's additionalEffect rewardCodes: every living dealer gets each once, in the order of the list, cast by
    // itself (the npc is gone). The client only loads the list. Chosen here: the dealers, as for the kill's exp and drops.
    // Not everybody near: in the one room that has the list (02100001_bf) the second code takes the other kinds' stacks
    // away, so a kill would undo the work of a bystander who gathers another kind. That second code lasts a second and
    // keeps its end when it is given again (resetCondition 1), so it takes them once more by itself for each kill: kills
    // of the kinds A, B and A within the second left stacks of both.
    private void GiveRewardBuffs(FieldPlayer player) {
        if (player.IsDead || Value.Metadata.Property?.RewardBuffs is not { Length: > 0 } buffs) {
            return;
        }
        foreach (NpcMetadataBuff buff in buffs) {
            if (!Field.SkillMetadata.TryGetEffect(buff.Id, (short) buff.Level, out _)) {
                continue;
            }
            bool held = player.Buffs.HasBuff(buff.Id);
            player.Buffs.AddBuff(player, player, buff.Id, (short) buff.Level, Field.FieldTick);
            if (held) {
                player.Buffs.CancelAgain(buff.Id);
            }
        }
    }

    // KMS2 sends, ahead of the kill exp: AppendMessageAssistBonus to the field boss's dealers, then AppendMessageKillBoss
    // with the last hitter's name for an elite or boss kill. The notice goes to the field (chosen here: the captures show
    // other players' kills but not whether they were all in the party).
    // The dealer told of the assist bonus counts for npc_assist_bonus with the boss as the code.
    internal static void ReportAssistBonus(GameSession session, int npcId) {
        session.ConditionUpdate(ConditionType.npc_assist_bonus, codeLong: npcId);
    }

    private void SendKillNotices() {
        int npcClass = Value.Metadata.Basic.Class;
        if (BossKillRules.FieldBoss(npcClass)) {
            foreach (FieldPlayer dealer in CreditedPlayers()) {
                if (BossKillRules.DealerGetsExp(dealer.IsDead)) {
                    dealer.Session.Send(AppendMessagePacket.AssistBonus(Value.Id));
                    ReportAssistBonus(dealer.Session, Value.Id);
                }
            }
        }
        if (BossKillRules.KillNotice(npcClass) && GetLastAttacker() is FieldPlayer killer) {
            Field.Broadcast(AppendMessagePacket.KillBoss(killer.Value.Character.Name, Value.Id));
        }
    }

    // A kill of a mob of the field's region spawns (MS2RegionSpawn) counts for the spawner condition: its code is the
    // region spawn id, its target the map. NPCs a trigger spawned have no region spawn.
    private void UpdateSpawner(FieldPlayer player) {
        if (Owner == null) {
            return;
        }
        player.Session.ConditionUpdate(ConditionType.spawner, codeLong: Owner.Value.Id, targetLong: Field.MapId);
    }

    private void GiveExp(FieldPlayer player) {
        // 0 means no exp
        if (Value.Metadata.Basic.CustomExp == 0) {
            return;
        }

        // The exp rate (SpecialAttribute.Experience: the party buff, gear options) and the kill streak's bonus raise the
        // exp of a kill.
        double expRate = player.Session.Exp.KillExpRate(player.Stats.Values[SpecialAttribute.Experience].Multiplier());
        player.Session.Pet?.AddKillExp(Value.Metadata.Basic.Level, Value.Metadata.Basic.Class);

        // The server's rate (RatePlan) takes the amount all of that makes; at 1x it is that amount.
        int serverRate = player.Session.Rates.KillExp;

        // KMS2 gives every dealer the full kill exp, nothing is split; the ExpUp carries the npc's object id.
        long killExp = Value.Metadata.Basic.CustomExp;
        if (killExp == -1) {
            killExp = player.Session.Exp.MobExp(Value.Metadata.Basic.Level, Value.Metadata.Basic.Class);
            player.Session.Exp.AddMobExp(Value.Metadata.Basic.Level, Value.Metadata.Basic.Class, modifier: RateSet.Apply(Math.Max(0d, 1d + expRate), serverRate), npcObjectId: ObjectId);
        } else {
            player.Session.Exp.AddCustomKillExp(RateSet.Apply(KillRate.Apply(killExp, expRate), serverRate), ObjectId, Value.Metadata.Basic.Class);
        }

        if (BossKillRules.FieldBoss(Value.Metadata.Basic.Class)) {
            player.Session.Exp.AddFieldBossBonusExp(RateSet.Apply(killExp, serverRate), ObjectId);
        }
    }

    public void SendDebugAiInfo(GameSession requester) {
        string message = $"{ObjectId}";
        message += "\n" + (AiState.AiMetadata?.Name ?? "[No AI]");
        if (this is FieldPet pet) {
            if (Field.TryGetPlayer(pet.OwnerId, out FieldPlayer? player)) {
                message += "\nOwner: " + player.Value.Character.Name;
            }
        }
        requester.Send(CinematicPacket.BalloonTalk(CinematicPacket.BalloonText.Trigger, ObjectId, message, 2500, 0));
    }

    public void AppendDebugMessage(string message, bool sanitize = false) {
        if (!playersListeningToDebug) {
            return;
        }

        if (sanitize) {
            message = message.Replace("<", "&lt;").Replace(">", "&gt;");
        }

        if (debugMessages.Count > 0 && debugMessages.Last().Last() != '\n') {
            debugMessages.Add("\n");
        }

        debugMessages.Add(message);

        if (debugMessages.Last().Last() != '\n') {
            Field.BroadcastAiMessage(NoticePacket.Message($"{ObjectId}: {message}"));
        } else {
            string trimmedMessage = message.Substring(0, Math.Max(0, message.Length - 1));

            Field.BroadcastAiMessage(NoticePacket.Message($"{ObjectId}: {trimmedMessage}"));
        }
    }

    // byScript: a trigger's MoveNpc set the path (NpcTargetRules.ResumesScriptPath).
    public void SetPatrolData(MS2PatrolData newPatrolData, bool byScript = false) {
        Patrol = newPatrolData;
        currentWaypointIndex = 0;
        arriveAtEnd = null;
        patrolLegTask = null;
        legPatrol = null;
        edgeWalkWaypoint = null;
        edgeWalkTask = null;
        scriptPatrol = byScript;
        if (byScript) {
            scriptPathChanged = true;
            Logger.Debug("Npc {NpcId} ({ObjectId}) on map {MapId} takes patrol {Patrol} from a trigger at {Position}",
                Value.Metadata.Id, ObjectId, Field.MapId, newPatrolData.Name, Position);
        }
    }

    // On a path a script set that has not ended (a path that is not a loop ends at its last waypoint).
    public bool OnScriptPath => scriptPatrol && Patrol != null;

    // A monster of a field's spawn regions gives up on a target it trades no damage with or cannot walk to
    // (BattleState's combat abandon). Not a pet, a friendly npc, an npc a script spawned or walks along a path, or a
    // dungeon's monster: those keep their target by their sight alone.
    public bool Leashes => this is not FieldPet && Owner != null && Value.Metadata.Basic.Friendly == 0 && !OnScriptPath
        && Field is not DungeonFieldManager;

    public void ClearPatrolData() {
        if (Patrol is null) {
            return;
        }

        MS2WayPoint currentWaypoint = Patrol.WayPoints[currentWaypointIndex];

        // make sure we're at the last checkpoint in the list
        if (currentWaypoint.Id != Patrol.WayPoints.Last().Id) {
            return;
        }

        // Clear patrol data
        Patrol = null;
        currentWaypointIndex = 0;
        legPatrol = null;
        edgeWalkWaypoint = null;
        edgeWalkTask = null;
    }

    public FieldPlayer? GetLastAttacker() => lastAttackerObjectId == 0 ? null : CreditedPlayer(lastAttackerObjectId);

    // The player a damage dealer's kill counts for: the dealer, or the owner of a summoned pet that hit this npc, while
    // the owner is in this field (the client credits a pet's hits to its owner too: CDPSMeterSystem::OnDamage,
    // dpsmetersystem.cpp:1087-1090; the battle record, battlerecordmanager.cpp:328).
    internal FieldPlayer? CreditedPlayer(int objectId) {
        if (Field.TryGetPlayer(objectId, out FieldPlayer? player)) {
            return player;
        }
        return petOwnerIds.TryGetValue(objectId, out int ownerId) && Field.TryGetPlayer(ownerId, out FieldPlayer? owner) ? owner : null;
    }

    // The damage dealt to this npc by player, a pet's counted as its owner's.
    internal IEnumerable<(int ObjectId, long Damage)> CreditedDamage() =>
        DamageByDealer.Select(dealer => (Player: CreditedPlayer(dealer.ObjectId), dealer.Damage))
            .Where(dealer => dealer.Player != null)
            .GroupBy(dealer => dealer.Player!.ObjectId)
            .Select(group => (group.Key, group.Sum(dealer => dealer.Damage)));

    // The players the kill counts for, once each (a player and its pet both dealing count once).
    internal IEnumerable<FieldPlayer> CreditedPlayers() {
        var seen = new HashSet<int>();
        foreach (int dealerId in DamageDealers.Keys) {
            if (CreditedPlayer(dealerId) is { } player && seen.Add(player.ObjectId)) {
                yield return player;
            }
        }
    }

    public override string ToString() {
        return $"FieldNpc(Id: {Value.Metadata.Id}, Name: {Value.Metadata.Name}, State: {State}, SequenceId: {SequenceId}, SequenceCounter: {SequenceCounter})";
    }
}
