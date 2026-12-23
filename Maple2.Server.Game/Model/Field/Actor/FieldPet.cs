using System.Numerics;
using DotRecast.Detour.Crowd;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Model.Enum;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Game.Model;

public sealed class FieldPet : FieldNpc {
    private readonly FieldPlayer? owner;
    public readonly Item Pet;
    public readonly PetMetadata Metadata;

    public int OwnerId => owner?.ObjectId ?? 0;
    // The player who summoned the pet; null for a wild pet.
    public FieldPlayer? OwnerPlayer => owner;
    // A summoned battle pet (pet data type 1: the pets that level, train and fuse; all 71 KR rows have
    // battleTraceDistance 5000) fights the monsters near its owner with the pet battle AI (ConstantsTable
    // PetBattleAiPath), while the owner's pet attack flag is on. A wild pet, or a summoned pet of type 0 (the item bag
    // pets), does not.
    public bool IsBattlePet => owner != null && Metadata.Type == 1;
    public bool Battles => IsBattlePet && !owner!.Session.PetAttackOff;

    // A summoned battle pet runs the pet battle AI (KR Pet/AI_DefaultPetBattle.xml: skill 1 in its range, else trace);
    // a wild pet and a summoned bag pet the taming AI.
    public static string AiPath(bool summoned, int petType, string battleAiPath) =>
        summoned && petType == 1 && !string.IsNullOrEmpty(battleAiPath) ? battleAiPath : Constant.PetFieldAiPath;

    // Within the pet's battleTraceDistance of its owner (in the owner's field); a row without one has no limit.
    public bool InBattleRange(Vector3 position) {
        if (owner == null || owner.Field != Field) {
            return false;
        }
        float range = Metadata.Distance.BattleTrace;
        return range <= 0 || Vector2.DistanceSquared(new Vector2(position.X, position.Y), new Vector2(owner.Position.X, owner.Position.Y)) <= range * range;
    }

    // Whether the pet can get to a spot on the navmesh: a walk over poly links joins the spot's floor to the pet's own
    // floor or to its owner's (the pet follows its owner there). A drop off a ledge is no way there: neither the client
    // nor the data gives a height a pet may drop. A spot on a floor no link reaches (a ledge a block up or down with no
    // way around, another storey) is out of reach. Null when the pet or the spot stands off the navmesh.
    public bool? Reaches(Vector3 spot) {
        if (Field.Navigation == null || !Field.FindNearestPoly(spot, out long spotRef, out _) || spotRef == 0) {
            return null;
        }
        int ownIsland = IslandUnder(Position, ref ownFloor);
        if (ownIsland == 0) {
            return null;
        }
        int island = Field.Navigation.Island(spotRef);
        return ownIsland == island
            || owner != null && owner.Field == Field && IslandUnder(owner.Position, ref ownerFloor) == island;
    }

    // Whether no walk joins the pet's floor to the spot's while one joins its owner's floor to it.
    private bool CutOffFromTarget(Vector3 spot) {
        if (Field.Navigation == null || !Field.FindNearestPoly(spot, out long spotRef, out _) || spotRef == 0) {
            return false;
        }
        int island = Field.Navigation.Island(spotRef);
        int ownIsland = IslandUnder(Position, ref ownFloor);
        return ownIsland != 0 && ownIsland != island && IslandUnder(owner!.Position, ref ownerFloor) == island;
    }

    // The island of the floor under a position, kept while the position stays (one search asks it for every monster).
    private (Vector3 At, int Island) ownFloor;
    private (Vector3 At, int Island) ownerFloor;

    // A new navmesh (a design lab Start) has new islands: the kept ones are of the old mesh.
    internal void ClearFloorCache() {
        ownFloor = default;
        ownerFloor = default;
    }

    private int IslandUnder(Vector3 position, ref (Vector3 At, int Island) cached) {
        if (cached.Island != 0 && cached.At == position) {
            return cached.Island;
        }
        int island = Field.FindNearestPoly(position, out long polyRef, out _) && polyRef != 0 ? Field.Navigation!.Island(polyRef) : 0;
        cached = (position, island);
        return island;
    }

    public int SkinId { get; private set; }

    // FieldAddPet's scale: the pet npc's model scale, for a wild pet and a summoned one alike (the KMS2 and GMS2 packets
    // send the hungry slime at 0.64 either way); 1 when the npc row has no scale.
    public readonly float Scale = 1f;

    public short TamingRank; // (0-70=green, 70-95=yellow, 95-100=red)
    public int TamingPoint;
    // Who fed the wild pet (0: nobody, the pet is hungry). The client draws a pet with a tamer at twice its size and
    // with the taming effects, until a SyncPetTamingPoint with tamer 0 (petactor.cpp:346 and :479).
    public int TamerId => tamer?.ObjectId ?? 0;
    private volatile IActor? tamer;
    private long nextTamingFallTick;
    // The feed runs on the feeder's thread, the fall on the field's.
    private readonly object tamingLock = new();

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    private ConstantsTable Constants => Field.ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    public FieldPet(FieldManager field, int objectId, DtCrowdAgent agent, Npc npc, Item pet, PetMetadata petMetadata, string aiPath, FieldPlayer? owner = null) : base(field, objectId, agent, npc, aiPath) {
        this.owner = owner;
        Pet = pet;

        Metadata = petMetadata;

        // Wild pets need a TamingRank.
        if (owner == null) {
            TamingRank = (short) (Random.Shared.Next(100) + 1);
        }
        if (npc.Metadata.Model.Scale > 0) {
            Scale = npc.Metadata.Model.Scale;
        }

        // Use Badge for SkinId if equipped.
        if (owner != null && owner.Session.Item.Equips.Badge.TryGetValue(BadgeType.PetSkin, out Item? value)) {
            SkinId = value.Badge?.PetSkinId ?? Value.Id;
        } else {
            SkinId = Value.Id;
        }
    }

    private long reviveHits; // pet revives taken since the pet entered its revive state
    private long reviveEnterTick; // 0 while the pet is out of its revive state

    // Called each update after the revive state is set: the tick the pet entered SummonRevive, kept while it stays.
    public void NoteReviveState(long tickCount) {
        if (MovementState.State != ActorState.SummonRevive) {
            reviveEnterTick = 0;
            reviveHits = 0;
        } else if (reviveEnterTick == 0) {
            reviveEnterTick = tickCount;
            reviveHits = 0;
        }
    }

    // The owner lies dead in this field with a tombstone: the pet stands in its revive state (FieldNpc.Update).
    public bool OwnerDown => owner != null && owner.Field == Field && TombstoneRules.PetHolds(owner.IsDead, owner.Tombstone != null);

    // Revival 3 from the owner's client: the pet revives its owner at once, whatever hits the tombstone has left, as a
    // break does (GMS2: the Revival packet of the owner, then the Tombstone packet with no hits left, no hitter and the
    // pet flag, about 3 s after the pet entered its revive state).
    public bool TryRevive(long tickCount, out string refusal) {
        refusal = string.Empty;
        if (owner?.Tombstone is not { } tombstone || owner.Field != Field) {
            refusal = "owner not down here";
            return false;
        }
        if (!TombstoneRules.PetHelps(owner.IsDead, true, owner.DeathState, BuffManager.BlocksRevival(owner.Buffs.EnumerateBuffs()))) {
            refusal = "revival blocked";
            return false;
        }
        // The client sends only from StateSummonRevive (statesummon.cpp:787): not from a dead, stunned or hit pet.
        if (IsDead || MovementState.State != ActorState.SummonRevive || reviveEnterTick == 0) {
            refusal = "pet not in its revive state";
            return false;
        }
        reviveHits = TombstoneRules.PetHitsCounted(tickCount, reviveEnterTick, reviveHits);
        if (!TombstoneRules.PetHitDue(tickCount, reviveEnterTick, reviveHits)) {
            refusal = "too soon";
            return false;
        }
        if (!TombstoneRules.CanHit(tombstone.HitsRemaining)) {
            refusal = "tombstone broken";
            return false;
        }

        reviveHits++;
        tombstone.EmptyForPet();
        FieldPlayer revived = owner;
        if (!revived.Revive(instant: RevivalRules.TombBreakRevivesInPlace(Field.Metadata.Property.NoRevivalHere))) {
            refusal = "revive failed";
            return false;
        }
        // Not after a revive that took the owner to the revival return field.
        if (revived.Field == Field && Field.Players.ContainsKey(revived.ObjectId)) {
            tombstone.SendRevivedByPet();
        }
        return true;
    }

    // A pet summoned on a field entry comes at the arrival spot (a spawn point or a portal), which stands above the ground
    // the client lands its owner on: at Ellin Grove's taxi spot (2875) the client's owner falls 24 to the ground, while
    // the navmesh there lies 146 lower still, under that ground. The pet goes to the spot of its owner's first state sync
    // on the ground below the arrival spot, as a pet summoned by hand starts on the ground beside its owner. A sync at
    // the arrival spot's height (an owner who arrived on the ground) is not a landing; the wait ends after
    // LandingWaitMs. Set by the owner's session, taken on the field's thread.
    public const long LandingWaitMs = 5000;
    private readonly object landingLock = new();
    private float arrivalHeight;
    private long landingDeadline;
    private Vector3? landing;

    public void AwaitOwnerLanding(Vector3 arrival, long nowMs) {
        lock (landingLock) {
            arrivalHeight = arrival.Z;
            landingDeadline = nowMs + LandingWaitMs;
            landing = null;
        }
    }

    public void OwnerLanded(Vector3 ground, long nowMs) {
        if (!float.IsFinite(ground.X) || !float.IsFinite(ground.Y) || !float.IsFinite(ground.Z)) {
            return;
        }
        lock (landingLock) {
            if (nowMs < landingDeadline && ground.Z < arrivalHeight - 1) {
                landingDeadline = 0;
                landing = ground;
            }
        }
    }

    public override void Update(long tickCount) {
        Vector3? ground;
        lock (landingLock) {
            ground = landing;
            landing = null;
        }
        if (ground is { } spot && owner?.Field == Field) {
            // As SpawnPet puts a pet: the agent on the navmesh near the spot, the pet where an npc spawned at the spot
            // stands (FieldManager.NpcStand).
            Vector3 stand = Field.NpcStand(spot);
            Navigation?.UpdatePosition(stand);
            Position = stand;
            Origin = stand;
            SendControl = true;
        }
        // A battle pet whose target it reaches only through its owner's floor (Reaches) walks to the edge of its own
        // floor and stops there, and the follow warp runs only while it idles: put it with its owner, from where it
        // walks to the target.
        if (owner != null && owner.Field == Field && BattleState.Target is { } target && Battles && CutOffFromTarget(target.Position)) {
            WarpTo(owner.Position);
        }
        UpdateTaming(tickCount);
        // A drop picked up or gone, or a fight, ends the pick at once: the flags and the state go back on the next entry.
        if (pickDropId != 0 && (BattleState.InBattle || IsDead || OwnerDown || !Field.TryGetItem(pickDropId, out _))) {
            EndPick(tried: false);
        }
        // Keep summoned pet follow responsive: warp immediately if the owner teleports/drops past warpDistance,
        // interrupt idle/stroll as soon as the owner moves past traceDistance, and keep run speed synced with mounts/buffs.
        if (owner != null && owner.Field == Field && !BattleState.InBattle && !IsDead && !OwnerDown && !AiOff
            && MovementState.State is not (ActorState.Spawn or ActorState.Regen or ActorState.Stun or ActorState.Hit or ActorState.SummonRevive)) {
            PetFollow.Action action = PetFollow.Decide(Position, owner.Position, Metadata.Distance, out Vector3 warpTarget);
            if (action == PetFollow.Action.Warp) {
                if (pickDropId != 0) {
                    EndPick(tried: false);
                }
                if (followWalk is { IsDone: false }) {
                    followWalk.Cancel();
                }
                followWalk = null;
                if (strollWalk is { IsDone: false }) {
                    strollWalk.Cancel();
                }
                strollWalk = null;
                WarpTo(warpTarget);
                StandIdle(tickCount);
            } else if (action == PetFollow.Action.Walk) {
                bool coolingDown = tickCount < warpCooldownUntil
                    && Vector2.DistanceSquared(new Vector2(owner.Position.X, owner.Position.Y), new Vector2(lastWarpOwnerPos.X, lastWarpOwnerPos.Y)) < 50f * 50f;
                if (pickDropId == 0 && followWalk is null && !coolingDown) {
                    if (strollWalk is { IsDone: false }) {
                        MovementState.HoldStop();
                        strollWalk.Cancel();
                    }
                    strollWalk = null;
                    InterruptIdleTask();
                } else if (followWalk is { IsDone: false }) {
                    MovementState.UpdateWalkBaseSpeed(FollowRunSpeed());
                }
            }
        } else if (owner != null && (BattleState.InBattle || IsDead || OwnerDown
            || MovementState.State is ActorState.Stun or ActorState.Hit or ActorState.SummonRevive)) {
            // Battle/stun/hit/revive cancels idle tasks externally; clear followWalk so it is not mistaken for an unreachable path.
            followWalk = null;
            strollWalk = null;
        }
        base.Update(tickCount);
    }

    // A summoned pet holds its pet effects (the pet's <effect> rows: KR 18 pets, one each, e.g. 61100010) while it is
    // out. They are event effects: each fires on the pet's own landed hits (OnOwnerAttackHit) and gives the hit target
    // a debuff or the owner a buff (PetOwner). The client applies none of them itself (no reader of the pet's effect
    // list), so the server holds them and sends their buffs. A wild pet gets none.
    public void AddPetEffects() {
        if (owner == null) {
            return;
        }
        foreach (PetMetadataEffect effect in Metadata.Effect) {
            Buffs.AddBuff(this, this, effect.Id, effect.Level, Field.FieldTick);
        }
    }

    public override void ApplyDamage(IActor caster, DamageRecord damage, SkillMetadataAttack attack) {
        if (attack.Pet == null) {
            return;
        }

        // A snare that catches at once fills no gauge: it adds a point and its hit counts none (PetRules.Snared).
        bool snared = attack.Pet is { TrapLevel: > 0, ForcedTaming: true };
        int pointBefore;
        int pointAfter;
        bool caught;
        lock (tamingLock) {
            if (IsDead) { // caught by a hit before this one
                return;
            }
            int tamedBy = TamerId != 0 ? TamerId : BattleState.TargetId;
            if (tamedBy != 0 && tamedBy != caster.ObjectId && caster is FieldPlayer player) {
                player.Session.Send(NoticePacket.Notice(NoticePacket.Flags.Message | NoticePacket.Flags.Alert, new InterfaceText("s_err_taming_attack_other_user"))); // No string code for this?
                return;
            }

            pointBefore = TamingPoint;
            pointAfter = snared
                ? PetRules.Snared(pointBefore, Constants.TamingPetMaxPoint)
                : PetRules.Fed(pointBefore, attack.Pet.TamingPoint, Constants.TamingPetMaxPoint);
            if (pointAfter != pointBefore) {
                // The bar, the size and the taming effects follow only SyncPetTamingPoint
                // (CSceneStateGame::OnSyncPetTamingPoint sets the tamer and the points).
                TamingPoint = pointAfter;
                tamer = caster;
                if (pointBefore <= 0) {
                    nextTamingFallTick = 0;
                }
                Field.Broadcast(PetPacket.SyncTaming(caster.ObjectId, this));
            }
            // Any other trap needs a full gauge.
            caught = snared || attack.Pet.TrapLevel > 0 && pointAfter >= Constants.TamingPetMaxPoint;
            if (caught) {
                IsDead = true;
            }
        }

        var targetRecord = new DamageRecordTarget(this) { HealthTaken = false };
        // The hit counts the points of its skill, also on the first feed, which gives more.
        int damageAmount = snared ? 0 : pointBefore - Math.Min(pointBefore + attack.Pet.TamingPoint, Constants.TamingPetMaxPoint);
        targetRecord.AddDamage(damageAmount == 0 && !snared ? DamageType.Miss : DamageType.Normal, damageAmount);
        if (caster is FieldPlayer feeder && !snared && PetRules.Pacified(pointBefore, pointAfter, Constants.TamingPetMaxPoint)) {
            // 90000792 names the pet's item id ("Pacify a hungry $item:61000002$").
            feeder.Session.ConditionUpdate(ConditionType.pet_taming, codeLong: Pet.Id);
        }

        if (caught) {
            OnDeath();
            DropItem(caster);
        }

        damage.Targets.TryAdd(ObjectId, targetRecord);
    }

    // A fed wild pet grows hungry again (PetRules.FallenTaming): one step at once after the first feed, then one a
    // second. It ends too when its tamer dies, leaves the field or goes past TamingPetValidDistance.
    private void UpdateTaming(long tickCount) {
        if (tamer == null) {
            return;
        }
        lock (tamingLock) {
            if (tamer is not { } fedBy || IsDead) {
                return;
            }
            if (TamerGone(fedBy)) {
                EndTaming();
                return;
            }
            if (tickCount < nextTamingFallTick) {
                return;
            }
            // On the last step's own second, so that the update's step does not add up; from now after a pause.
            nextTamingFallTick = tickCount - nextTamingFallTick < PetRules.TamingFallMs ? nextTamingFallTick + PetRules.TamingFallMs : tickCount + PetRules.TamingFallMs;
            int point = PetRules.FallenTaming(TamingPoint, Constants.TamingPetMaxPoint);
            if (point == TamingPoint) {
                return;
            }
            if (point <= 0) {
                EndTaming();
                return;
            }
            TamingPoint = point;
            Field.Broadcast(PetPacket.SyncTaming(fedBy.ObjectId, this));
        }
    }

    private bool TamerGone(IActor fedBy) {
        if (fedBy is not FieldPlayer player) {
            return false;
        }
        // A player who left and came back is another FieldPlayer with the same object id.
        if (player.IsDead || !Field.Players.TryGetValue(player.ObjectId, out FieldPlayer? present) || present != player) {
            return true;
        }
        float range = Constants.TamingPetValidDistance;
        return range > 0 && Vector2.DistanceSquared(new Vector2(player.Position.X, player.Position.Y), new Vector2(Position.X, Position.Y)) > range * range;
    }

    // A player left the field: the pet they fed is hungry again at once. A field without players updates no pet, so the
    // next one to enter would find it still fed.
    internal void TamerLeft(FieldPlayer player) {
        lock (tamingLock) {
            if (tamer == player && !IsDead) {
                EndTaming();
            }
        }
    }

    // The wild pet is hungry again: no points and no tamer, which takes its size and its taming effects back. The
    // original server sent both as 0, when the points ran out and when the pet lost its target.
    public void EndTaming() {
        lock (tamingLock) {
            if (tamer == null && TamingPoint <= 0) {
                return;
            }
            TamingPoint = 0;
            tamer = null;
            tamedUntil = Field.FieldTick + BuffManager.GrownKeepMs;
            Field.Broadcast(PetPacket.SyncTaming(0, this));
        }
    }

    // Twice the size while the pet has a tamer, as the client draws it and hits it (CPet::vfunc_52).
    protected override float TamedScale => tamer != null ? TamedSize : 1;
    // For the hits a client names: also in the moment after, while the client may still draw it so.
    protected override float DrawnTamedScale(long tick) => tamer != null || tick < tamedUntil ? TamedSize : 1;
    private const float TamedSize = 2;
    private long tamedUntil;

    // FieldAddPet has no tamer: a client that gets a pet someone has fed learns it from the sync.
    public void SendTaming(FieldPlayer player) {
        lock (tamingLock) {
            if (tamer is { } fedBy) {
                player.Session.Send(PetPacket.SyncTaming(fedBy.ObjectId, this));
            }
        }
    }

    private const long WarpRetryCooldownMs = 1000;
    private long warpCooldownUntil;
    private Vector3 lastWarpOwnerPos;
    private NpcTask? followWalk;
    private NpcTask? strollWalk;

    // The drop the pet picks (PetPickRules): its object id (0 for none), the walk to it, and until when the pet stands
    // on it (0 while it walks). Drops it could not get to, or the client did not pick, are not tried again.
    private int pickDropId;
    private NpcTask? pickWalk;
    private long pickHoldUntil;
    private readonly HashSet<int> pickTried = [];

    public override byte ControlFlags => owner == null ? base.ControlFlags
        : (byte) (base.ControlFlags | PetPickRules.Flags(false, pickDropId != 0 && pickHoldUntil != 0));
    public override ActorState ControlState => owner == null ? base.ControlState
        : PetPickRules.WireState(base.ControlState, pickDropId != 0);

    private void EndPick(bool tried) {
        if (tried) {
            if (pickTried.Count >= PetPickRules.TriedCap) {
                pickTried.Clear();
            }
            pickTried.Add(pickDropId);
        }
        if (pickWalk is { IsDone: false }) {
            pickWalk.Cancel();
        }
        pickDropId = 0;
        pickWalk = null;
        pickHoldUntil = 0;
        SendControl = true;
    }

    // The pick's next task: walk on to the drop, stand on it, or (none due) null.
    private NpcTask? NextPickTask() {
        long now = Field.FieldTick;
        if (pickDropId != 0) {
            if (!Field.TryGetItem(pickDropId, out FieldItem? drop)) {
                EndPick(tried: false);
            } else if (pickHoldUntil != 0) {
                if (now < pickHoldUntil) {
                    return MovementState.TryStandby(null, true);
                }
                EndPick(tried: true);
            } else if (pickWalk is { IsDone: false }) {
                return pickWalk;
            } else if (pickWalk is { Status: NpcTaskStatus.Complete } && FlatDistance(drop.Position) <= DropReach) {
                pickWalk = null;
                pickHoldUntil = now + PetPickRules.HoldMs;
                SendControl = true;
                return MovementState.TryStandby(null, true);
            } else {
                EndPick(tried: true);
            }
        }

        if (owner?.Session.Pet is not { } petManager || petManager.ObjectId != ObjectId || owner.IsDead) {
            return null;
        }
        PetLootConfig loot = petManager.LootConfig;
        float searchSquared = Constants.PetPickDistance > 0 ? Constants.PetPickDistance : PetPickRules.DefaultPickDistance;
        searchSquared *= searchSquared;
        FieldItem? best = null;
        float bestSquared = float.MaxValue;
        foreach (FieldItem item in Field.EnumerateItems()) {
            if (pickTried.Contains(item.ObjectId)) {
                continue;
            }
            float distanceSquared = Vector2.DistanceSquared(new Vector2(item.Position.X, item.Position.Y), new Vector2(Position.X, Position.Y));
            if (distanceSquared > searchSquared || distanceSquared >= bestSquared) {
                continue;
            }
            if (!PetPickRules.Eligible(item.ReceiverId, owner.Session.CharacterId, item.DropKind, item.Owner == owner, loot.Dropped)
                || !PetPickRules.Takes(loot, item.Value.Id, item.Value.Metadata.Property.Type, item.Value.Rarity)
                || Reaches(item.Position) == false) {
                continue;
            }
            best = item;
            bestSquared = distanceSquared;
        }
        if (best == null) {
            return null;
        }

        followWalk = null;
        strollWalk = null;
        pickDropId = best.ObjectId;
        SendControl = true;
        if (bestSquared <= DropReach * DropReach) {
            pickHoldUntil = now + PetPickRules.HoldMs;
            return MovementState.TryStandby(null, true);
        }
        pickWalk = MovementState.TryMoveTo(best.Position, false, FollowRunSequence(), speed: 1f, baseSpeed: FollowPickSpeed());
        return pickWalk;
    }

    // How near the drop the pet stands for the client's pick: the drop's range (DropItemMaxLength) from the server's
    // drop position, where the client's drop is thrown from, so the throw always covers it.
    private float DropReach => Constants.DropItemMaxLength > 0 ? Constants.DropItemMaxLength : PickupRules.DefaultMaxLength;

    private float FlatDistance(Vector3 position) => Vector2.Distance(new Vector2(position.X, position.Y), new Vector2(Position.X, Position.Y));

    private string FollowRunSequence() =>
        Value.Animations.ContainsKey("Run_A") ? "Run_A" : WalkSequence?.Name ?? "Run_A";

    private float FollowRunSpeed() {
        float ownerMsp = owner?.Stats?.Values[BasicAttribute.MovementSpeed].Current ?? 100f;
        float petMsp = Stats.Values[BasicAttribute.MovementSpeed].Current;
        Ride? ride = owner?.Session?.Ride?.Ride;
        float rideSpeed = ride == null || owner?.Stats == null ? 0f : PetFollow.OwnerRideSpeed(
            ride.Metadata.Speed,
            ownerMsp,
            owner.Stats.Values[SpecialAttribute.RidingSpeed].Multiplier(),
            owner.Stats.Values[SpecialAttribute.RidingRunSpeed].Multiplier());
        return PetFollow.CatchUpSpeed(ownerMsp, rideSpeed, petMsp);
    }

    private float FollowPickSpeed() => FollowRunSpeed() * PetFollow.PickSpeedMultiplier;

    private bool TryPickStrollTarget(out Vector3 target) {
        target = Position;
        if (owner == null || Navigation == null || Field.Navigation == null) {
            return false;
        }
        float radius = PetFollow.StrollRadius(Value.Metadata.Action.MoveArea, Metadata.Distance);
        if (radius < PetFollow.MinStrollDistance) {
            return false;
        }
        float radiusSq = radius * radius;
        float minSq = PetFollow.MinStrollDistance * PetFollow.MinStrollDistance;
        for (int attempt = 0; attempt < 8; attempt++) {
            Vector3 candidate = PetFollow.StrollPoint(owner.Position, radius, Random.Shared);
            if (!Field.FindNearestPoly(candidate, out long polyRef, out DotRecast.Core.Numerics.RcVec3f snapped) || polyRef == 0) {
                continue;
            }
            Vector3 point = Field.Navigation.NpcPosition(snapped);
            if (Vector2.DistanceSquared(new Vector2(point.X, point.Y), new Vector2(owner.Position.X, owner.Position.Y)) > radiusSq) {
                continue;
            }
            if (Vector2.DistanceSquared(new Vector2(point.X, point.Y), new Vector2(Position.X, Position.Y)) < minSq) {
                continue;
            }
            if (Reaches(point) == false) {
                continue;
            }
            target = point;
            return true;
        }
        return false;
    }

    private NpcTask NextNearOwnerTask() {
        string? routine = RollRoutine();
        if (routine is null || !Value.Animations.TryGetValue(routine, out AnimationSequenceMetadata? sequence)) {
            return Stand(Field.FieldTick);
        }
        if (routine.Contains("Idle_")) {
            return Stand(Field.FieldTick, sequence.Name);
        }
        if (routine.Contains("Bore_")) {
            return MovementState.TryEmote(sequence.Name, true);
        }
        if (routine.StartsWith("Walk_") && WalkSequence != null && TryPickStrollTarget(out Vector3 strollTarget)) {
            strollWalk = MovementState.TryMoveTo(strollTarget, false, WalkSequence.Name);
            return strollWalk;
        }
        return Stand(Field.FieldTick);
    }

    /// <summary>
    /// The next idle task of a summoned pet: pick a drop its loot flags take (PetPickRules), stroll/idle near a still
    /// owner, run continuously after a moving owner, or (far away, e.g. after a GM coordinate move) appear next to the
    /// owner. See <see cref="PetFollow"/>.
    /// </summary>
    public NpcTask? NextFollowTask() {
        if (owner == null || owner.Field != Field) {
            return MovementState.TryStandby(null, true);
        }

        PetFollow.Action follow = PetFollow.Decide(Position, owner.Position, Metadata.Distance, out Vector3 target);
        if (follow == PetFollow.Action.Warp) {
            if (pickDropId != 0) {
                EndPick(tried: false);
            }
        } else if (NextPickTask() is { } pick) {
            return pick;
        }
        switch (follow) {
            case PetFollow.Action.Warp:
                followWalk = null;
                strollWalk = null;
                WarpTo(target);
                return Stand(Field.FieldTick);
            case PetFollow.Action.Walk:
                strollWalk = null;
                if (followWalk is { Status: NpcTaskStatus.Cancelled }) {
                    // The last walk found no path (another floor, off the navmesh): put the pet with its owner.
                    followWalk = null;
                    WarpTo(owner.Position);
                    return Stand(Field.FieldTick);
                }
                float stopDistance = PetFollow.StopDistanceFor(Metadata.Distance);
                followWalk = MovementState.TryMoveTargetDistance(owner, stopDistance, isBattle: false,
                    sequence: FollowRunSequence(), speed: 1f, baseSpeed: FollowRunSpeed());
                return followWalk;
            default:
                bool finishedMove = followWalk is { IsDone: true } || strollWalk is { IsDone: true };
                followWalk = null;
                strollWalk = null;
                if (finishedMove) {
                    return Stand(Field.FieldTick);
                }
                return NextNearOwnerTask();
        }
    }

    private void WarpTo(Vector3 position) {
        if (Navigation == null || !Navigation.UpdatePosition(position)) {
            Position = Field.NpcStand(position);
        }
        MovementState.ReleaseStopHold();
        warpCooldownUntil = Field.FieldTick + WarpRetryCooldownMs;
        if (owner != null) {
            lastWarpOwnerPos = owner.Position;
        }
        SendControl = true;
        // KMS2 sends the owner ResponsePet 2 with the warp; the client plays the pet summon sound.
        owner?.Session.Send(PetPacket.WarpSound(OwnerId));
    }

    protected override void Remove(TimeSpan delay) => Field.RemovePet(ObjectId, delay);

    public void UpdateSkin(int skinId) {
        SkinId = skinId > 0 ? skinId : Value.Id;
    }

    private void DropItem(IActor capturer) {
        // No captured pet in a room without rewards.
        if (Field.NoRewards) {
            return;
        }
        int rarity = PetRules.CaptureRarity(TamingRank);

        using GameStorage.Request db = Field.GameStorage.Context();
        Item? pet = Pet.Mutate(Pet.Metadata, rarity);
        pet.Stats = Field.ItemStatsCalc.GetStats(pet);

        pet = db.CreateItem(0, pet);
        if (pet == null) {
            return;
        }

        // The drop is the capturer's: only their client is told of it, and no one else may pick it up.
        long receiverId = capturer is FieldPlayer { Session.CharacterId: var id } ? id : 0;
        FieldItem fieldItem = Field.SpawnItem(this, pet, ItemDropKind.Pet, FieldItem.DefaultDurationMs, receiverId);
        if (capturer is FieldPlayer player) {
            // The capture counts for the pet catch conditions: the pet's item id (94000006 "Capture $item:61000153$").
            player.Session.ConditionUpdate(ConditionType.pet_catch_id, codeLong: pet.Id);
            // The pet's rarity (70600024 "Capture a normal pet" 1, 70600034 "Capture a rare pet" 2).
            player.Session.ConditionUpdate(ConditionType.pet_catch_grade, codeLong: pet.Rarity);
            // The pet's collection group (70600035 "Capture $petCollectGroup:2$ pets").
            player.Session.ConditionUpdate(ConditionType.pet_catch_category, codeLong: Metadata.CollectGroup);
            player.Session.Send(FieldPacket.DropItem(fieldItem));
            // The capture's exp: the common exp table's petTaming curve, named with the pet taming reason (3200).
            player.Session.Exp.AddExp(ExpType.petTaming);
            // The capture's pet taming mastery by the pet's rarity, with a running PetMastery event's capture rate,
            // named as a capture (3200) so the client shows the capture event's text.
            int captureRate = EventSaleRules.PetMasteryRates(player.Session.FindEvent(GameEventType.PetMastery)).Capture;
            player.Session.Mastery.Add(MasteryType.PetTaming,
                EventSaleRules.PetMasteryWithEvent(PetRules.CaptureMastery(pet.Rarity), captureRate), (int) ExpMessageCode.petTaming);
        } else {
            Field.Broadcast(FieldPacket.DropItem(fieldItem));
        }
    }
}
