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

    private int IslandUnder(Vector3 position, ref (Vector3 At, int Island) cached) {
        if (cached.Island != 0 && cached.At == position) {
            return cached.Island;
        }
        int island = Field.FindNearestPoly(position, out long polyRef, out _) && polyRef != 0 ? Field.Navigation!.Island(polyRef) : 0;
        cached = (position, island);
        return island;
    }

    public int SkinId { get; private set; }

    public readonly float Scale = 1f;

    public short TamingRank; // (0-70=green, 70-95=yellow, 95-100=red)
    public int TamingPoint;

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

        // Use Badge for SkinId if equipped.
        if (owner != null && owner.Session.Item.Equips.Badge.TryGetValue(BadgeType.PetSkin, out Item? value)) {
            SkinId = value.Badge?.PetSkinId ?? Value.Id;
        } else {
            SkinId = Value.Id;
        }
    }

    private long reviveHits; // pet hits taken since the pet entered its revive state
    private long reviveEnterTick; // 0 while the pet is out of its revive state
    private long reviveResendTick; // when the revive state is sent again after a pet hit; 0 for none due

    // Called each update after the revive state is set: the tick the pet entered SummonRevive, kept while it stays.
    // After a pet hit the revive state goes out again once the pet's hit motion is over, while the pet can still help.
    public void NoteReviveState(long tickCount) {
        if (MovementState.State != ActorState.SummonRevive) {
            reviveEnterTick = 0;
            reviveHits = 0;
            reviveResendTick = 0;
        } else if (reviveEnterTick == 0) {
            reviveEnterTick = tickCount;
            reviveHits = 0;
            reviveResendTick = 0;
        } else if (reviveResendTick != 0 && tickCount >= reviveResendTick) {
            reviveResendTick = 0;
            if (owner?.Tombstone is { } tombstone && TombstoneRules.PetRepeats(owner.IsDead, tombstone.HitsRemaining > 0, owner.DeathState,
                    BuffManager.BlocksRevival(owner.Buffs.EnumerateBuffs()))) {
                SendControl = true;
            }
        }
    }

    // The length of the pet model's Revive_A, which the client plays on the pet-hit Tombstone packet.
    private long ReviveMotionMs() {
        AnimationSequenceMetadata? sequence = null;
        Animation.RigMetadata?.Sequences.TryGetValue(TombstoneRules.PET_REVIVE_SEQUENCE, out sequence);
        return TombstoneRules.PetResendDelayMs(sequence?.Time);
    }

    // The owner lies dead in this field with a tombstone: the pet stands in its revive state (FieldNpc.Update).
    public bool OwnerDown => owner != null && owner.Field == Field && TombstoneRules.PetHolds(owner.IsDead, owner.Tombstone != null);

    // Revival 3 from the owner's client: one hit on the owner's tombstone, at most one per the client's interval.
    public bool TryReviveHit(long tickCount, out string refusal) {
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
        tombstone.Hit(byPet: true);
        // The client's pet leaves its revive state on the pet-hit Tombstone packet (OnTombstone, scenestategame.cpp:9655),
        // plays its Revive_A, and sends the next hit only on entering the state again. The packet above is already out;
        // once that motion is over the control block (a new serial) puts the pet back in the state, while its owner
        // still lies down (NoteReviveState).
        if (TombstoneRules.PetRepeats(owner.IsDead, tombstone.HitsRemaining > 0, owner.DeathState, BuffManager.BlocksRevival(owner.Buffs.EnumerateBuffs()))) {
            reviveResendTick = tickCount + Math.Max(1, ReviveMotionMs());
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
        // A drop picked up or gone, or a fight, ends the pick at once: the flags and the state go back on the next entry.
        if (pickDropId != 0 && (BattleState.InBattle || IsDead || OwnerDown || !Field.TryGetItem(pickDropId, out _))) {
            EndPick(tried: false);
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

        if (BattleState.TargetId != 0 && BattleState.TargetId != caster.ObjectId && caster is FieldPlayer player) {
            player.Session.Send(NoticePacket.Notice(NoticePacket.Flags.Message | NoticePacket.Flags.Alert, new InterfaceText("s_err_taming_attack_other_user"))); // No string code for this?
            return;
        }

        var targetRecord = new DamageRecordTarget(this) { HealthTaken = false };
        int pointBefore = TamingPoint;
        int damageAmount = TamingPoint - Math.Min(TamingPoint + attack.Pet.TamingPoint, Constants.TamingPetMaxPoint);
        TamingPoint -= damageAmount;
        targetRecord.AddDamage(damageAmount == 0 ? DamageType.Miss : DamageType.Normal, damageAmount);
        if (damageAmount != 0) {
            // The bar shows only what SyncPetTamingPoint sends (CSceneStateGame::OnSyncPetTamingPoint sets the tamer and
            // the points); neither the client nor a table gives the points a rate to fall at, so they stay as fed.
            Field.Broadcast(PetPacket.SyncTaming(caster.ObjectId, this));
        }
        if (caster is FieldPlayer feeder && PetRules.Pacified(pointBefore, TamingPoint, Constants.TamingPetMaxPoint)) {
            // 90000792 names the pet's item id ("Pacify a hungry $item:61000002$").
            feeder.Session.ConditionUpdate(ConditionType.pet_taming, codeLong: Pet.Id);
        }

        if (attack.Pet.TrapLevel > 0) {
            if (attack.Pet.ForcedTaming) {
                IsDead = true;
                OnDeath();
                DropItem(caster);
            } else if (TamingPoint >= Constants.TamingPetMaxPoint) { // trap has chance to fail
                IsDead = true;
                OnDeath();
                DropItem(caster);
            }
        }

        damage.Targets.TryAdd(ObjectId, targetRecord);
    }

    private NpcTask? followWalk;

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
        pickDropId = best.ObjectId;
        SendControl = true;
        if (bestSquared <= DropReach * DropReach) {
            pickHoldUntil = now + PetPickRules.HoldMs;
            return MovementState.TryStandby(null, true);
        }
        pickWalk = MovementState.TryMoveTo(best.Position, false);
        return pickWalk;
    }

    // How near the drop the pet stands for the client's pick: the drop's range (DropItemMaxLength) from the server's
    // drop position, where the client's drop is thrown from, so the throw always covers it.
    private float DropReach => Constants.DropItemMaxLength > 0 ? Constants.DropItemMaxLength : PickupRules.DefaultMaxLength;

    private float FlatDistance(Vector3 position) => Vector2.Distance(new Vector2(position.X, position.Y), new Vector2(Position.X, Position.Y));

    /// <summary>
    /// The next idle task of a summoned pet: pick a drop its loot flags take (PetPickRules), stay, run to the owner, or
    /// (far away, e.g. after a GM coordinate move) appear next to the owner. See <see cref="PetFollow"/>.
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
                WarpTo(target);
                return MovementState.TryStandby(null, true);
            case PetFollow.Action.Walk:
                if (followWalk is { Status: NpcTaskStatus.Cancelled }) {
                    // The last walk found no path (another floor, off the navmesh): put the pet with its owner.
                    followWalk = null;
                    WarpTo(owner.Position);
                    return MovementState.TryStandby(null, true);
                }
                followWalk = MovementState.TryMoveTo(target, false);
                return followWalk;
            default:
                followWalk = null;
                return MovementState.TryStandby(null, true);
        }
    }

    private void WarpTo(Vector3 position) {
        if (Navigation == null || !Navigation.UpdatePosition(position)) {
            Position = Field.NpcStand(position);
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
