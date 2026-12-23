using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;
using Serilog;
using static Maple2.Model.Metadata.AiMetadata;

namespace Maple2.Server.Game.Model.ActorStateComponent;

public class BattleState {
    private readonly FieldNpc actor;

    public NodeTargetType TargetType {
        get {
            if (targetNode is null) {
                return NodeTargetType.Near;
            }

            return targetNode.Type;
        }
    }
    public TargetNode? TargetNode {
        get => targetNode;
        set {
            targetNode = value;
            changedTargetType = false;
            keptPastNode = null;
        }
    }
    public bool KeepBattle = false;
    public bool CanBattle = true;
    public bool InBattle { get => TargetId != 0 || KeepBattle || ((spawnBattle || battleKept) && CanBattle); }

    // An npc with the battle_on_spawn property tag is in battle from its spawn, with no target (the client only parses
    // the tag, npcdata.cpp Unk_ParsePropertyTag, so the rule is the server's, read from its name): it runs its battle
    // tree and the clients show it in its battle stance. Chosen here: that first battle ends as any battle does, when
    // the npc lets go of a target it took (unless it has keep_battle), or at its death.
    public const string BattleOnSpawnTag = "battle_on_spawn";
    private bool spawnBattle;

    // An npc with the keep_battle property tag stays in battle from its spawn (with battle_on_spawn) or its first
    // target until its death, with or without a target. The client only parses the tag (npcdata.cpp
    // Unk_ParsePropertyTag, bit 10; nothing reads it), so the rule is the server's; an AI file says what it is for:
    // "battle_on_spawn,keep_battle" in the npc's propertyTags "ensure that the battle never unravels" (a Turka support
    // monster's comment beside its MarbleTurkaSupportMany signal). The target still comes and goes by the npc's sight
    // and last sight, and the battle tree goes on running. KR and NA 21001030/21001031
    // (AI_KritiasSlime_MiniPuzzle_TypeA/B: sight 300, last sight 450, a battle tree whose near node, 10 to 600,
    // targets the friendly player and faces it while it waits for the player's bow) used to end the battle when the
    // player stepped past 450, then saw only its sight on the way back, and lost the player who came back to 400.
    // Chosen here: with no target, the kept battle searches the last-sight window (SearchTarget).
    public const string KeepBattleTag = "keep_battle";
    private readonly bool keepsBattle;
    private bool battleKept;
    // The navmesh poly the npc stands on, found once per search for the agent cut-off (Navigation.AgentsCutOff).
    private long? searchPoly;

    // Why the last target was dropped, for the battle end log line (AiState): "dropped" when the path that dropped it
    // names no reason (SetTarget(null), a ranked pick of nobody), else the reason that path sets after the drop.
    public string LostReason { get; private set; } = "";
    private static readonly ILogger Logger = Log.ForContext<BattleState>();
    public int TargetId => Target?.ObjectId ?? 0;
    public IActor? Target {
        get => target;
        private set {
            if (value != target) {
                keptPastNode = null;
                if (value == null) {
                    spawnBattle = false;
                } else if (keepsBattle) {
                    battleKept = true;
                }
                LostReason = value == null ? "dropped" : "";
                if (value != null) {
                    Volatile.Write(ref engagedTick, actor.Field.FieldTick);
                    unreachableSince = 0;
                    nextReachCheckTick = 0;
                    Abandoned = false;
                }
                if (actor is FieldNpc npc) {
                    Logger.Verbose("Npc {NpcId} object {ObjectId} target -> {TargetId}", npc.Value.Id, npc.ObjectId, value?.ObjectId ?? 0);
                }
            }
            target = value;
        }
    }
    private IActor? target;
    public IActor? GrabbedUser { get; set; }
    private long nextTargetSearchTick = 0;
    private bool changedTargetType = false;
    private TargetNode? targetNode = null;
    // The target a target node kept because no actor was in its window; the node's window does not let go of it. Any
    // change of target ends it.
    private IActor? keptPastNode = null;

    // The combat abandon of a field monster (FieldNpc.Leashes; NpcTargetRules.AbandonMs, Abandons): the tick it took its
    // target or last traded damage with it, the tick its target was first seen out of its walk reach (0 = in reach),
    // and the next reach check (a navmesh path query, every ReachCheckMs while it has a target).
    // The hit and the damage exchange that restart the time run on the hitter's thread (Hit, Exchanged): engagedTick,
    // Abandoned and outOfReachFrom are shared with the field's update.
    private long engagedTick;
    public long EngagedTick => Volatile.Read(ref engagedTick);
    private long unreachableSince;
    private long nextReachCheckTick;
    private const int ReachCheckMs = 500;
    // A monster that gave up on its target looks for no new one until its walk home ends (EndAbandon) or it is hit;
    // else the player it gave up on, still in its sight, was taken again at the next search.
    private volatile bool abandoned;
    public bool Abandoned { get => abandoned; private set => abandoned = value; }
    // The player last dropped as out of walk reach: the target search passes over it while it stays out of reach (else
    // the monster, back home with the player still in its sight, took it again and stood under it for another 6 s).
    private volatile IActor? outOfReachFrom;

    public BattleState(FieldNpc actor) {
        this.actor = actor;
        spawnBattle = actor is not FieldPet && actor.Value.Metadata.Basic.HasPropertyTag(BattleOnSpawnTag);
        keepsBattle = actor is not FieldPet && actor.Value.Metadata.Basic.HasPropertyTag(KeepBattleTag);
        battleKept = spawnBattle && keepsBattle;
    }

    // A GM's mob-attack command aims the npc at its player (debug only); the npc's own update may drop it again.
    public void ForceTarget(IActor target) {
        Target = target;
        actor.AppendDebugMessage($"Forced target '{GetTargetName()}'\n");
    }

    // A target node picks the target when it runs, by its own rule (KR AI_Alex_AnchorLizard.xml: a standby every 10 s
    // whose target node, rand 10 to 1500, is commented as the periodic target switch). With no actor in the node's
    // window the npc keeps the target it has, until it is out of the npc's sight (ShouldKeepTarget). A rankAssociate
    // node takes the player at its rank by damage dealt (RankedTarget). A hasAdditional node with
    // noChangeWhenNoTarget takes no target when the npc has none, as in Update.
    public void Retarget() {
        if (!CanBattle || actor.IsDead || actor is FieldPet { OwnerId: 0, TamingPoint: <= 0 }) {
            return;
        }
        if (TargetId == 0 && TargetNode is not null && TargetType == NodeTargetType.HasAdditional && TargetNode.NoChangeWhenNoTarget) {
            return;
        }

        // The search does not set the target until it is known: a search that found nobody used to drop the target and
        // take it back, so a friendly npc whose node window reaches past its sight (AI_KritiasSlime_MiniPuzzle: near 10
        // to 600, sight 300) logged its target as 0 and back at every run of the node.
        IActor? previous = Target;
        IActor? found = SearchTarget();
        if (found is null && previous is not null) {
            keptPastNode = previous;
        } else {
            Target = found;
        }
        if (Target != previous) {
            actor.AppendDebugMessage($"New target '{GetTargetName()}' (target node)\n");
        }
        TakeGateInWay();
    }

    private string GetTargetName() {
        if (Target is null) {
            return "null";
        }

        if (Target is FieldPlayer player) {
            return player.Value.Character.Name;
        }

        if (Target is FieldNpc npc) {
            return npc.Value.Metadata.Name ?? "npc";
        }

        return "unknown";
    }

    public void Update(long tickCount) {
        if (actor.IsDead) {
            Target = null;
            spawnBattle = false;
            battleKept = false;
            LostReason = "dead";

            return;
        }

        if (TargetId == 0 && TargetNode is not null && TargetType == NodeTargetType.HasAdditional && TargetNode.NoChangeWhenNoTarget) {
            return;
        }

        // A wild pet that has grown hungry again (FieldPet.UpdateTaming) lets go of the player who fed it.
        if (TargetId != 0 && actor is FieldPet { OwnerId: 0, TamingPoint: <= 0 }) {
            Target = null;
            LostReason = "hungry again";
        }

        bool gone = TargetId != 0 && TargetGone();
        bool outOfRange = TargetId != 0 && !ShouldKeepTarget();
        if (TargetId != 0 && NpcTargetRules.LosesTarget(gone, outOfRange || !CanBattle, KeepBattle)) {
            actor.AppendDebugMessage($"Lost target '{GetTargetName()}'\n");
            Target = null;
            LostReason = gone ? "target gone" : CanBattle ? "target out of range" : "cannot battle";
            if (actor is FieldPet { OwnerId: 0 } pet) {
                pet.EndTaming();
            }
        }
        // A battle pet whose owner turned its attack off leaves the fight.
        if (TargetId != 0 && actor is FieldPet { IsBattlePet: true, Battles: false }) {
            Target = null;
            LostReason = "attack turned off";
        }

        // Not in the middle of a skill cast or a jump: the cast's attacks go to the target, and a jump lands first.
        if (TargetId != 0 && actor.Leashes && !KeepBattle && !keepsBattle && actor.MovementState.CastTask is null
                && !actor.MovementState.IsJumping) {
            CheckAbandon(tickCount);
        }

        if (CanBattle && TargetId == 0 && !Abandoned && nextTargetSearchTick <= tickCount) {
            if (actor is FieldPet { OwnerId: 0, TamingPoint: <= 0 }) {
                return;
            }
            FindNewTarget();

            nextTargetSearchTick = tickCount + 500;

            if (TargetId != 0) {
                actor.AppendDebugMessage($"New target '{GetTargetName()}'\n");
            }
        }

        TakeGateInWay();
    }

    // A monster whose target stands beyond a living gate (PassageGateRules: no npc walks through it) hits the gate. In
    // the retail Cusp of Life the monsters stop at a gate and its health falls by their hits until it breaks; they walk
    // on after. A battle npc behind the gate does not fight it: its walk is held at the wall.
    private void TakeGateInWay() {
        if (target is not { } current || actor is FieldPet || actor.Field.PassageGates.IsEmpty) {
            return;
        }
        if (actor.Field.GateInWay(actor.Position, current.Position) is { } gate && gate != current && FightsNpc(gate)) {
            Target = gate;
            actor.AppendDebugMessage($"New target '{GetTargetName()}' (gate in the way)\n");
        }
    }

    public bool IsInRange(float distanceSquared, float verticalOffset, float radiusSquared, float heightUp, float heightDown) {
        return distanceSquared < radiusSquared && verticalOffset <= heightUp && verticalOffset >= heightDown - 10;
    }

    public bool ShouldTargetActor(IActor target, float radiusSquared, float heightUp, float heightDown) {
        float dummyMatch = -1;

        return ShouldTargetActor(target, radiusSquared, heightUp, heightDown, ref dummyMatch, null);
    }

    // An npc keeps another npc in its last-sight box (npcBox): x and y each within the last-sight radius, the height in
    // the last-sight window, whatever its sight. A search (acquiring) takes one there only when the npc joins the fight
    // (wide, SearchTarget: it is in battle, or an ally in its sight is) and has a sight at all; else an npc foe is
    // taken in the sight, as a player is. Retail Tria Battlefield (52000068): the demons, sight 1000, took guards up to
    // 1801 away on x or y (2163 straight) once the demons beside them were in battle, 29000143 its nearest at 1265 by
    // 1515 straight. With no target node the nearest npc is taken (chosen here, as 29000143 did). A search passes
    // over an npc that an agent that is on cuts off (Navigation.AgentsCutOff): retail had no npc there enter battle
    // while tria_seige kept its agents on, all did within 1.3 s after they went off.
    public bool ShouldTargetActor(IActor target, float radiusSquared, float heightUp, float heightDown, ref float currentBestMatch, List<(float, IActor)>? targetCandidates,
            bool npcBox = false, bool acquiring = false, bool wide = false) {
        Vector3 position = actor.Position;
        // The height window is taken from the npc's floor: it stands NpcGround.Depth under the block top a player on
        // the same floor stands on (GitHub issue #26), so a sightHeightUp of 0 still sees that player.
        float eye = position.Z + NpcGround.Depth;

        if (TargetNode is not null && TargetType == NodeTargetType.Near) {
            if (TargetNode.From == 0 && TargetNode.To == 0) {
                position = TargetNode.Center;
                eye = position.Z;
            }
        }

        float distanceSquared = (target.Position - position).LengthSquared();
        float verticalOffset = target.Position.Z - eye;
        bool npcFoe = npcBox && target is FieldNpc && actor is not FieldPet;
        bool boxed = npcFoe && (!acquiring || wide);

        // A battle pet takes a target in its sight radius that it can get to, whatever the height step (FieldPet.Reaches,
        // chosen here): its height window (sightHeightDown 0 on every KR pet) hid the monsters by its owner below it on a
        // slope or a block down, and showed it one on a ledge it cannot climb.
        if (actor is FieldPet { Battles: true } reachingPet && distanceSquared < radiusSquared && reachingPet.Reaches(target.Position) is { } reaches) {
            if (!reaches) {
                return false;
            }
        } else if (!IsInRange(distanceSquared, verticalOffset, radiusSquared, heightUp, -heightDown)
            && !(boxed && InLastSightBox(target.Position - position, verticalOffset))
            // Off the navmesh, a battle pet above its owner also sees what stands in its height window from its owner's
            // height (below, on another floor, the owner's window would show it monsters it cannot reach).
            && !(actor is FieldPet { Battles: true, OwnerPlayer: { } petOwner } && position.Z > petOwner.Position.Z
                 && IsInRange(distanceSquared, target.Position.Z - petOwner.Position.Z, radiusSquared, heightUp, -heightDown))) {
            return false;
        }
        // A battle pet fights only what stands within its battleTraceDistance of its owner.
        if (actor is FieldPet { Battles: true } battlePet && !battlePet.InBattleRange(target.Position)) {
            return false;
        }
        // A fed wild pet is with the player who fed it (the original server sent one tamer until the points were gone),
        // not with another who stands nearer.
        if (actor is FieldPet { OwnerId: 0, TamerId: not 0 } fedPet && target.ObjectId != fedPet.TamerId) {
            return false;
        }
        if (npcFoe && acquiring && actor.Field.Navigation is { AgentsOn: true } navigation
            && navigation.AgentsCutOff(searchPoly ??= navigation.StandingPoly(actor.Position), target.Position)) {
            return false;
        }

        if (TargetNode is null) {
            // A battle pet's AI (Pet/AI_DefaultPetBattle.xml) has no target node, so nothing in it orders the monsters
            // in its sight. Chosen here: a new search takes the nearest (a match test outside a search passes -1 and
            // is not ranked); the pet keeps it after that, as the AI has nothing that changes the target.
            if ((actor is FieldPet { Battles: true } || npcFoe) && currentBestMatch != -1) {
                if (distanceSquared >= currentBestMatch) {
                    return false;
                }
                currentBestMatch = distanceSquared;
            }
            return true;
        }
        if (scanDealers is not null && !scanDealers.Contains(target.ObjectId)) {
            return false;
        }

        bool canMatch;
        float from = TargetNode.From * TargetNode.From;
        float to = TargetNode.To * TargetNode.To;

        switch (TargetType) {
            case NodeTargetType.Rand:
            case NodeTargetType.RandAssociated:
                // KR: 17 rand, 15 randAssociated and 9 random nodes have no window, so pick among everyone in sight.
                canMatch = InWindow(distanceSquared, from, to);
                if (canMatch && targetCandidates is not null) {
                    targetCandidates.Add((distanceSquared, target));
                }
                return canMatch;

            case NodeTargetType.Near:
            case NodeTargetType.NearAssociated:
                if (currentBestMatch != -1 && distanceSquared >= currentBestMatch) {
                    return false;
                }
                canMatch = InWindow(distanceSquared, from, to);
                if (canMatch && currentBestMatch != -1) {
                    currentBestMatch = distanceSquared;
                }
                return canMatch;

            // The farthest in the window. FindNewTarget starts a far search below any distance (FarthestUnset).
            case NodeTargetType.Far:
                if (currentBestMatch != -1 && distanceSquared <= currentBestMatch) {
                    return false;
                }
                canMatch = InWindow(distanceSquared, from, to);
                if (canMatch && currentBestMatch != -1) {
                    currentBestMatch = distanceSquared;
                }
                return canMatch;

            case NodeTargetType.Mid:
                canMatch = InWindow(distanceSquared, from, to);
                if (canMatch && targetCandidates is not null) {
                    targetCandidates.Add((distanceSquared, target));
                }
                return canMatch;

            // The nearest actor of the node's side (GetTargetType, which FindNewTarget scans) that has the node's
            // additional effect (KR: 55 nodes; their comments: target the player the boss's effect marked, and with
            // none so marked go on to the next target node). An actor without it is no match.
            case NodeTargetType.HasAdditional:
                if (currentBestMatch != -1 && distanceSquared >= currentBestMatch) {
                    return false;
                }
                canMatch = InWindow(distanceSquared, from, to)
                    && target.Buffs.HasBuff(TargetNode.AdditionalId, TargetNode.AdditionalLevel, 0);
                if (canMatch && currentBestMatch != -1) {
                    currentBestMatch = distanceSquared;
                }
                return canMatch;

            case NodeTargetType.GrabbedUser:
                return target == GrabbedUser && distanceSquared >= from && distanceSquared <= to;

            default:
                break;
        }

        return true;
    }

    private bool InLastSightBox(Vector3 offset, float verticalOffset) {
        NpcMetadataDistance distance = actor.Value.Metadata.Distance;
        return Math.Abs(offset.X) < distance.LastSightRadius && Math.Abs(offset.Y) < distance.LastSightRadius
            && IsInRange(0, verticalOffset, 1, distance.LastSightHeightUp, -distance.LastSightHeightDown);
    }

    // A target node with neither from nor to has no window: every actor in sight is a candidate (KR: 687 near nodes
    // name only a center, 4 far nodes and 41 rand nodes nothing). The parser leaves both 0, which as a window held no one.
    private bool InWindow(float distanceSquared, float fromSquared, float toSquared) {
        if (TargetNode is { From: 0, To: 0 }) {
            return true;
        }
        return distanceSquared >= fromSquared && distanceSquared <= toSquared;
    }

    // A far search's best distance before any match: below every distance, and not the -1 that means no search.
    private const float FarthestUnset = float.MinValue;

    // A player the npc does not see: one a GM made invisible to npcs, or one hidden by a buff (Motion hide, the
    // assassin's Dark Sight 10800051; FieldManager.IsHidden) unless the npc's <combat> canShowHideTarget is set
    // (39 npc files; 31 KR rows, 33 NA, mostly bosses). Such a player is neither taken nor kept as a target.
    // An npc with the ignore_pc property tag sees no player at all (the client parses the tag, npcdata.cpp:1341, and
    // leaves it to the server): it takes and keeps only the npcs it fights, and a player's damage does not rank it.
    private bool HiddenFrom(FieldPlayer player) =>
        player.InvisibleFromNpc || actor.Value.Metadata.Basic.HasPropertyTag(IgnorePcTag)
        || (actor.Value.Metadata.Combat?.CanShowHideTarget != true && FieldManager.IsHidden(player));

    public const string IgnorePcTag = "ignore_pc";

    private void CheckAbandon(long tickCount) {
        if (tickCount >= nextReachCheckTick) {
            nextReachCheckTick = tickCount + ReachCheckMs;
            bool outOfReach = Target is { } current && actor.Navigation?.OutOfWalkReach(current.Position) == true;
            unreachableSince = !outOfReach ? 0 : unreachableSince != 0 ? unreachableSince : tickCount;
        }

        ConstantsTable constants = actor.Field.ServerTableMetadata.ConstantsTable;
        int abandonMs = NpcTargetRules.AbandonMs(actor.Value.Metadata.Combat?.AbandonTick ?? 0, actor.Value.IsBoss,
            constants.NpcCombatAbandon, constants.BossCombatAbandon);
        long engaged = Volatile.Read(ref engagedTick);
        if (!NpcTargetRules.Abandons(tickCount, engaged, abandonMs, unreachableSince)) {
            return;
        }

        bool outOfReachDrop = unreachableSince != 0 && !NpcTargetRules.Abandons(tickCount, engaged, abandonMs, 0);
        actor.AppendDebugMessage($"Gave up on target '{GetTargetName()}'\n");
        outOfReachFrom = outOfReachDrop ? Target : null;
        Target = null;
        LostReason = outOfReachDrop ? "target out of reach" : "abandoned";
        Abandoned = true;
    }

    // Damage between the npc and its target (dealt either way) keeps the fight on: the abandon time counts again.
    public void Exchanged(IActor other) {
        if (other.ObjectId == TargetId) {
            Volatile.Write(ref engagedTick, actor.Field.FieldTick);
        }
    }

    // A hit taken from anyone keeps the fight on, and a monster that gave up on its target looks for one again.
    public void Hit() {
        Volatile.Write(ref engagedTick, actor.Field.FieldTick);
        Abandoned = false;
        outOfReachFrom = null;
    }

    // The player dropped as out of reach is still out of it (a path query, at most once per target search).
    private bool StillOutOfReach(FieldPlayer player) {
        if (player != outOfReachFrom) {
            return false;
        }
        if (actor.Navigation?.OutOfWalkReach(player.Position) == true) {
            return true;
        }
        outOfReachFrom = null;
        return false;
    }

    // The walk home after an abandon ended: the monster looks for targets again, from the next search time on (else one
    // that gave up next to its home took its old target back 100 ms later, from a search time 8 s old).
    public void EndAbandon() {
        Abandoned = false;
        nextTargetSearchTick = Math.Max(nextTargetSearchTick, actor.Field.FieldTick + 500);
    }

    // The target died or left the field.
    private bool TargetGone() {
        if (actor.Field.Players.TryGetValue(TargetId, out FieldPlayer? targetPlayer)) {
            return !NpcTargetRules.CanTarget(targetPlayer.IsDead, invisibleFromNpc: false);
        }
        if (actor.Field.Npcs.TryGetValue(TargetId, out FieldNpc? targetNpc) || actor.Field.Mobs.TryGetValue(TargetId, out targetNpc)) {
            return !NpcTargetRules.CanTarget(targetNpc.IsDead, invisibleFromNpc: false);
        }
        return true;
    }

    private bool ShouldKeepTarget() {
        if (changedTargetType || TargetId == 0) {
            return true;
        }

        IActor? target = null;

        if (actor.Field.Players.TryGetValue(TargetId, out FieldPlayer? targetPlayer)) {
            if (!NpcTargetRules.CanTarget(targetPlayer.IsDead, HiddenFrom(targetPlayer))) {
                return false;
            }
            target = targetPlayer;
        } else if (actor.Field.Npcs.TryGetValue(TargetId, out FieldNpc? targetNpc) || actor.Field.Mobs.TryGetValue(TargetId, out targetNpc)) {
            if (!NpcTargetRules.CanTarget(targetNpc.IsDead, invisibleFromNpc: false)) {
                return false;
            }
            target = targetNpc;
        }


        if (target is null) {
            return false;
        }

        // The range counts on the ground: a jump (AiJump) flies far above the sight window's height. The recorded npcs stay
        // in battle with their target in all 9,906 entries of their high jumps (median top 1,700 above the ground). A
        // target that died, hid or left during the jump is lost as on the ground (above).
        if (actor.MovementState.IsJumping) {
            return true;
        }

        if (target == keptPastNode) {
            Vector3 offset = target.Position - actor.Position;
            return IsInRange(offset.LengthSquared(), offset.Z - NpcGround.Depth, actor.Value.Metadata.Distance.LastSightRadius * actor.Value.Metadata.Distance.LastSightRadius,
                actor.Value.Metadata.Distance.LastSightHeightUp, -actor.Value.Metadata.Distance.LastSightHeightDown)
                || (target is FieldNpc && actor is not FieldPet && InLastSightBox(offset, offset.Z - NpcGround.Depth));
        }

        // A target taken is kept inside the last-sight window: its radius and its own heights up and down
        // (distance@customLastSightHeightUp/Down, else the constants), not the sight heights it was found with; an npc
        // inside the last-sight box (ShouldTargetActor).
        float noMatch = -1;
        return ShouldTargetActor(target, actor.Value.Metadata.Distance.LastSightRadius * actor.Value.Metadata.Distance.LastSightRadius, actor.Value.Metadata.Distance.LastSightHeightUp,
            actor.Value.Metadata.Distance.LastSightHeightDown, ref noMatch, null, npcBox: true);
    }

    private int GetTargetType() {
        // A summoned battle pet is on its owner's side: it fights the monsters, never a player.
        if (actor is FieldPet { Battles: true }) {
            return 1;
        }
        int friendlyType = actor.Value.Metadata.Basic.Friendly;

        // A target node's side holds on every node type (KR and NA: AI_KritiasSlime_MiniPuzzle_TypeA/B, a friendly npc's
        // near node with target="friendly", which faces the player who comes to bow to it; the client has no AI code).
        if (friendlyType != 2 && TargetNode is not null) {
            friendlyType = TargetNode.Target switch {
                NodeAiTarget.Hostile => friendlyType == 0 ? 0 : 1, // enemies target players (0), friendlies target enemies (1)
                NodeAiTarget.Friendly => friendlyType == 1 ? 0 : 1, // enemies target enemies (1), friendlies target players (0)
                _ => friendlyType,
            };
        }

        return friendlyType;
    }

    // An idle npc joins the fight of an ally (an npc of its own side that does not fight it) in battle that it sees or
    // that sees it. In retail traffic of 52000068, 52100031, 52000076 and 52000069, 645 npcs that entered battle before
    // any hit had a foe in their sight or an in-battle ally in it, 34 had neither. The ally's foe may stand past this
    // npc's sight: the Tria demons (52000068, sight 1000) took guards up to 2163 away once the demons by them were in
    // battle, and 29000140 (sight 150) joined 0.08 s after four in-battle demons 765 to 912 away had it in their sight.
    // An ally that cannot move does not call: on 52100031 the cannon (21421420, walk and run 0, sight 3000) was in
    // battle from 25 s while the npcs in its sight (21421421 to 21421426) stayed idle about 51 s; with it calling, the
    // idle time retail contradicts grew from 795 s to 5242 s, without it to 801 s (no other map changed). On 52000076
    // the south scorpions (24002995, sight 600) stayed idle 16 s with the north group in battle 765 away, past both
    // sights, and joined when the escort came in sight. An agent that is on cuts the ally off as it cuts off a foe.
    private bool JoinsFight(NpcMetadataDistance distance) {
        IEnumerable<FieldNpc> side = actor.Value.Metadata.Basic.Friendly == 0 ? actor.Field.Mobs.Values : actor.Field.Npcs.Values;
        Vector3 position = actor.Position;
        float eye = position.Z + NpcGround.Depth;
        float sightSquared = distance.Sight * distance.Sight;
        foreach (FieldNpc ally in side) {
            if (ally == actor || ally is FieldPet || ally.IsDead || ally.IsScriptMarker || FightsNpc(ally) || !ally.BattleState.InBattle) {
                continue;
            }
            float distanceSquared = (ally.Position - position).LengthSquared();
            bool seen = IsInRange(distanceSquared, ally.Position.Z - eye, sightSquared, distance.SightHeightUp, -distance.SightHeightDown);
            if (!seen) {
                NpcMetadataDistance allyDistance = ally.Value.Metadata.Distance;
                NpcMetadataAction allyAction = ally.Value.Metadata.Action;
                seen = allyDistance.Sight > 0 && (allyAction.WalkSpeed > 0 || allyAction.RunSpeed > 0)
                    && IsInRange(distanceSquared, position.Z - (ally.Position.Z + NpcGround.Depth), allyDistance.Sight * allyDistance.Sight,
                        allyDistance.SightHeightUp, -allyDistance.SightHeightDown);
            }
            if (seen && !(actor.Field.Navigation is { AgentsOn: true } navigation
                          && navigation.AgentsCutOff(searchPoly ??= navigation.StandingPoly(position), ally.Position))) {
                return true;
            }
        }
        return false;
    }

    private bool FightsNpc(FieldNpc target) {
        NpcMetadataBasic own = actor.Value.Metadata.Basic;
        NpcMetadataBasic other = target.Value.Metadata.Basic;
        return !target.IsScriptMarker && NpcTargetRules.FightsNpc(own.Friendly, own.AttackGroup, other.Friendly, other.DefenseGroup);
    }

    // The player at the rank node's place by the damage it dealt to this npc (NpcTargetRules.RankedDealer), among
    // the players in the field the npc can target (a summoned pet's damage is its owner's). Null when nobody holds the rank.
    private FieldPlayer? RankedTarget() {
        IEnumerable<(int ObjectId, long Damage)> dealers = actor.CreditedDamage().Where(dealer =>
            actor.Field.Players.TryGetValue(dealer.ObjectId, out FieldPlayer? player) && NpcTargetRules.CanTarget(player.IsDead, HiddenFrom(player)));
        int objectId = NpcTargetRules.RankedDealer(dealers, TargetNode?.Rank ?? 1);
        return actor.Field.Players.GetValueOrDefault(objectId);
    }

    // nearAssociated and randAssociated choose among the players who dealt the npc damage (KR: the comment on 15
    // randAssociated nodes: a random target among the players who attacked it; 116 nearAssociated nodes), the
    // dealers rankAssociate ranks. Chosen here, as for rankAssociate: with no such player in the node's reach the node
    // picks as its plain type (near, rand), so an npc nobody has hit still finds a target.
    private HashSet<int>? scanDealers;

    private void FindNewTarget() => Target = SearchTarget();

    private IActor? SearchTarget(bool dealersFirst = true) {
        // Chosen here: with nobody at the rank (no player has dealt damage yet), an npc with no target looks for
        // one in its sight as with no node, and Retarget keeps the one it has.
        if (TargetType == NodeTargetType.RankAssociated && RankedTarget() is { } ranked) {
            return ranked;
        }

        scanDealers = null;
        searchPoly = null;
        if (dealersFirst && TargetType is NodeTargetType.NearAssociated or NodeTargetType.RandAssociated) {
            scanDealers = actor.CreditedDamage().Select(dealer => dealer.ObjectId).ToHashSet();
            if (scanDealers.Count == 0) {
                scanDealers = null;
            }
        }

        int friendlyType = GetTargetType();
        // A kept battle with no target (keep_battle) searches the last-sight window, the one the npc keeps a target in:
        // its sight alone lost the player who stepped out of the last sight and came back between the two, while the
        // battle tree's node (21001030's near 10 to 600) still waited on that player.
        NpcMetadataDistance distance = actor.Value.Metadata.Distance;
        bool keptSearch = battleKept && TargetId == 0 && distance.LastSightRadius > distance.Sight;
        float sightSquared = keptSearch ? distance.LastSightRadius : distance.Sight;
        float sightHeightUp = keptSearch ? distance.LastSightHeightUp : distance.SightHeightUp;
        float sightHeightDown = keptSearch ? distance.LastSightHeightDown : distance.SightHeightDown;

        sightSquared *= sightSquared;

        IActor? nextTarget = null;
        float nextTargetDistance = TargetType == NodeTargetType.Far ? FarthestUnset : float.MaxValue;
        List<(float, IActor)>? candidates = null;

        if (TargetType == NodeTargetType.Rand || TargetType == NodeTargetType.RandAssociated || TargetType == NodeTargetType.Mid) {
            candidates = new List<(float, IActor)>();
        }

        // A summoned pet runs the taming AI too; its npc is hostile, so it would pick its own owner (or another
        // player) as the target to trace and run from. A summoned pet follows its owner instead (FieldPet).
        if (friendlyType == 0 && actor is not FieldPet { OwnerId: not 0 }) {
            foreach (FieldPlayer player in actor.Field.Players.Values) {
                if (!NpcTargetRules.CanTarget(player.IsDead, HiddenFrom(player))) {
                    continue;
                }
                if (outOfReachFrom != null && StillOutOfReach(player)) {
                    continue;
                }
                if (ShouldTargetActor(player, sightSquared, sightHeightUp, sightHeightDown, ref nextTargetDistance, candidates)) {
                    nextTarget = player;
                }
            }
        }

        // With no target node an npc foe is ranked by its distance (ShouldTargetActor); a player taken here is not, so it
        // is ranked by its own, and only a nearer npc takes its place (else a foe in the last-sight box overwrote a
        // player in the sight).
        if (TargetNode is null && nextTarget is FieldPlayer chosenPlayer) {
            nextTargetDistance = (chosenPlayer.Position - actor.Position).LengthSquared();
        }

        // A monster's side also holds the friendly npcs it fights (NpcTargetRules.FightsNpc): a barrier or an
        // escorted npc a script waits on to be killed.
        int ownFriendly = actor.Value.Metadata.Basic.Friendly;
        bool searchesNpcs = actor is not FieldPet && (friendlyType == 1 || (friendlyType == 0 && ownFriendly == 0));
        // An npc foe past the sight is taken in the last-sight box only when this npc joins the fight: it is in battle,
        // or an ally in its sight is (JoinsFight). A row with no sight takes none (KR and NA: 29000322 of 52010038,
        // which retail never had enter battle).
        bool wide = searchesNpcs && distance.Sight > 0 && (InBattle || JoinsFight(distance));
        if (friendlyType == 0 && ownFriendly == 0 && actor is not FieldPet) {
            foreach (FieldNpc npc in actor.Field.Npcs.Values) {
                if (!FightsNpc(npc) || !NpcTargetRules.CanTarget(npc.IsDead, invisibleFromNpc: false)) {
                    continue;
                }
                if (ShouldTargetActor(npc, sightSquared, sightHeightUp, sightHeightDown, ref nextTargetDistance, candidates, npcBox: true, acquiring: true, wide: wide)) {
                    nextTarget = npc;
                }
            }
        }

        // The monsters' side: a friendly npc's enemies, a monster's allies. The field keeps the monsters in Mobs
        // (Npcs holds the friendly npcs only).
        // A friendly npc on a script's path fights them too, and walks on along the path after the fight
        // (NpcTargetRules.ResumesScriptPath).
        if (friendlyType == 1) {
            foreach (FieldNpc npc in actor.Field.Mobs.Values) {
                if (npc == actor || (ownFriendly != 0 && !FightsNpc(npc)) || !NpcTargetRules.CanTarget(npc.IsDead, invisibleFromNpc: false)) {
                    continue;
                }

                if (ShouldTargetActor(npc, sightSquared, sightHeightUp, sightHeightDown, ref nextTargetDistance, candidates, npcBox: true, acquiring: true, wide: wide)) {
                    nextTarget = npc;
                }
            }
        }

        if (TargetType == NodeTargetType.Rand || TargetType == NodeTargetType.RandAssociated) {
            if (candidates!.Count == 0) {
                nextTarget = null;
            } else {
                nextTarget = candidates[Random.Shared.Next(0, candidates.Count)].Item2;
            }
        }

        if (TargetType == NodeTargetType.Mid) {
            if (candidates!.Count == 0) {
                nextTarget = null;
            } else {
                candidates.Sort((entry1, entry2) => entry1.Item1.CompareTo(entry2.Item1));

                nextTarget = candidates[candidates.Count / 2].Item2;
            }
        }

        if (nextTarget is null && scanDealers is not null) {
            return SearchTarget(dealersFirst: false);
        }
        scanDealers = null;
        return nextTarget;
    }
}
