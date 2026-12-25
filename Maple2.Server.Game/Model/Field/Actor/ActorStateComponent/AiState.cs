using System.Collections.Concurrent;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using Serilog;
using static Maple2.Model.Metadata.AiMetadata;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Game.Model.ActorStateComponent;

public class AiState {
    protected readonly ILogger Logger = Log.ForContext<AiState>();
    private readonly FieldNpc actor;
    public AiMetadata? AiMetadata { get; private set; }
    // Whether the npc has an AI: none for an empty AiPath or a spawn with its AI disabled.
    public bool HasAi => AiMetadata is not null;
    // Whether the AI ever walks the npc (WalksNpc): its own dash steps down only to a floor it can walk back up from.
    public bool Walks { get; }
    private Node? battle;
    private Node? battleEnd;

    private List<StackEntry> aiStack = new List<StackEntry>();
    private NpcTask? currentTask = null;
    private long currentLimitTick = 0;

    private AiMetadata? lastEvaluated;
    private DecisionTreeType currentTree;
    // The field tick the battle time counts from (combatTime; setData aiBattleTime moves it).
    private long battleStartTick;

    // Each node of the tree has its own cooltime, also one that is written the same as another (64 KR AI files repeat a
    // step word for word, as a boss's third and fifth): the entries are records, so they are told apart by reference.
    private readonly Dictionary<Entry, long> coolTimes = new(ReferenceEqualityComparer.Instance);
    // The coolTimes nodes written while the battle tree ran, cleared at the walk home (ResetBattleCooltimes).
    private readonly HashSet<Entry> battleCoolNodes = new(ReferenceEqualityComparer.Instance);
    // The field tick from which the battle tree may cast again without a pace of its own (HasNoPace).
    private long noPaceCastTick;
    // The health phases (<reserved>) that are still to come: each runs once.
    private List<Node> reservedNodes = new List<Node>();
    // The phases whose health was passed and that have not started yet, and the one that was started last.
    private readonly List<Node> passedPhases = [];
    private Node? startedPhase;

    private enum DecisionTreeType {
        None,
        Battle,
        BattleEnd,
    }

    public AiState(FieldNpc actor, string aiPath) {
        this.actor = actor;
        if (string.IsNullOrEmpty(aiPath)) {
            return;
        }

        if (aiPath == "AI_DefaultNew.xml") {
            aiPath = Constant.DefaultAiPath;
        }

        string? resolved = AiPathRules.Resolve(aiPath, name => actor.Field.AiMetadata.TryGet(name, out _));
        if (resolved != null && resolved != aiPath && resolved == AiPathRules.NormalFolder(aiPath)) {
            Logger.Warning("{AiPath} could not be found for {ValueId}. using {Resolved}", aiPath, actor.Value.Id, resolved);
        }
        aiPath = resolved ?? aiPath;
        if (!actor.Field.AiMetadata.TryGet(aiPath, out AiMetadata? metadata)) {
            Logger.Error("{AiPath} could not be found for {ValueId}. setting as default AI", aiPath, actor.Value.Id);
            if (!actor.Field.AiMetadata.TryGet(Constant.DefaultAiPath, out metadata)) {
                throw new KeyNotFoundException($"Could not find default AI {Constant.DefaultAiPath} for {actor.Value.Id}");
            }
        }

        AiMetadata = metadata;
        Walks = WalksNpc(metadata);

        if (AiMetadata.Battle.Length != 0) {
            battle = new Node("battle", AiMetadata.Battle);
        }

        if (AiMetadata.BattleEnd.Length != 0) {
            battleEnd = new Node("battle", AiMetadata.BattleEnd);
        }

        if (AiMetadata.Reserved.Length != 0) {
            reservedNodes = AiMetadata.Reserved.Cast<Node>().ToList();
        }
    }

    // Whether a node of the AI walks the npc: a trace, move or runaway node in any of its trees, conditions or presets.
    // An AI with none never walks it in battle (Devorak's AI_DevilHugeBlue moves only by its dash and its teleports).
    // A teleport or jump node is no way back: its pos is a fixed point of the AI (Devorak's go to its phase spots on
    // the altar), not the floor the dash left.
    public static bool WalksNpc(AiMetadata metadata) {
        return metadata.Reserved.Any(Walks) || metadata.Battle.Any(Walks) || metadata.BattleEnd.Any(Walks)
            || metadata.AiPresets.Any(Walks);

        static bool Walks(Entry entry) => entry switch {
            TraceNode or MoveNode or RunawayNode => true,
            ConditionsNode node => node.Entries.Any(Walks) || node.Conditions.Any(Walks),
            Node node => node.Entries.Any(Walks),
            _ => false,
        };
    }

    public bool IsProcessingNodes() {
        return aiStack.Count > 0;
    }

    // A task started from outside the tree (the GM mob-attack cast) holds the AI until it ends. Otherwise the next
    // Update runs a node whose own cast, at the same BattleAction priority, overrides and cancels it.
    public void Hold(NpcTask task) {
        if (currentTask != task) {
            currentTask?.Cancel();
            StartCooltimeAtEnd();
        }
        currentTask = task;
        currentLimitTick = 0;
    }

    public bool IsWaitingOnTask(long tickCount) {
        if (currentTask is null) {
            return false;
        }

        if (currentLimitTick != 0 && tickCount >= currentLimitTick) {
            return false;
        }

        return !currentTask.IsDone;
    }

    public void Update(long tickCount) {
        if (actor.MovementState.IsStepJumping || actor.MovementState.HoldsJump) {
            return;
        }

        // A chase ends with its target: the npc does not walk on to an actor it no longer fights (a dead player).
        bool chaseOver = currentTask is MovementState.NpcMoveTargetDistanceTask chase
            && NpcTargetRules.ChaseEnds(chase.Target.ObjectId, actor.BattleState.TargetId);
        // A battle node's task ends with the battle (a skill's cast plays out): the battle's endAni and the battleEnd
        // tree start at once. Before, a standby of the battle tree ran on past the battle's end, the walk home
        // (FieldNpc.DoIdleBehavior) queued under it, and the endAni queued later at battle priority cancelled the
        // waiting walk: a monster pushed away from its spawn stood where the battle left it for good (KMS 29000067,
        // AI_RuneBladeMob.xml, whose battle tree stands by between its traces). Chosen here.
        bool battleOver = currentTree == DecisionTreeType.Battle && !actor.BattleState.InBattle
            && currentTask is not MovementState.NpcSkillCastTask;
        if (!chaseOver && !battleOver && IsWaitingOnTask(tickCount)) {
            return;
        }

        // A chase cut at its trace's limit: AI_Default.xml, the default AI of field mobs, traces 4 s, stands by 10 or
        // 100 ms and traces again. KMS2 02000117: the block at a trace's end keeps the run velocity (8 of 130 run
        // stretches last 4 to 6.1 s without a stop). Before, the client got a stop block and then the next run.
        if (!chaseOver && !battleOver && currentTask is MovementState.NpcMoveTargetDistanceTask { IsDone: false }) {
            actor.MovementState.HoldStop();
        }

        currentTask?.Cancel();

        currentTask = null;
        currentLimitTick = 0;
        StartCooltimeAtEnd();

        if (actor.IsDead) {
            return;
        }

        // A node with isKeepBattle that has run out (its task done, its children popped) lets go of the battle.
        EndHeldBattle();

        if (AiMetadata is null) {
            if (actor.Value.Metadata.AiPath != "") {
                actor.AppendDebugMessage("Missing AI\n");
                actor.AppendDebugMessage(actor.Value.Metadata.AiPath + "\n");
            }

            ClearStack();
            currentTree = DecisionTreeType.None;

            return;
        }

        bool isInBattle = actor.BattleState.InBattle;

        if (!isInBattle) {
            // A battle that ends with the npc alive runs the battleEnd tree, unless it is onlyDead (then it runs
            // at the death, RunDeathBattleEnd). The tree was set here and then never pushed.
            if (currentTree == DecisionTreeType.Battle) {
                ClearStack();
                KeepPassedPhases();
                LogBattle("end", actor.BattleState.LostReason, AiMetadata.BattleEndAni);
                // The battle tree's target node has no say once the battle is over: the npc looks for its next target
                // in its own sight, as before its first battle. It used to keep the node's window, so a monster that
                // lost its target looked only that far for a new one (KR AI_Default.xml, every AI_DefaultNew monster:
                // nearAssociated 10 to 1200, sight up to 6000), and a wave monster of 52000120 (01_henesysdefense) whose
                // allied archers stood 3400 away stood idle by the gate and held the wave's monster_dead for good.
                // The client has no AI code; chosen here.
                actor.BattleState.TargetNode = null;

                if (battleEnd is not null && !AiMetadata.BattleEndOnlyDead) {
                    currentTree = DecisionTreeType.BattleEnd;
                    Push(battleEnd);
                } else {
                    currentTree = DecisionTreeType.None;
                }
                // The battle's endAni plays first; the battleEnd tree runs after it.
                if (PlayBattleAnimation(AiMetadata.BattleEndAni)) {
                    return;
                }
            } else if (currentTree == DecisionTreeType.BattleEnd && aiStack.Count == 0) {
                currentTree = DecisionTreeType.None;
            }

            if (currentTree == DecisionTreeType.BattleEnd) {
                RunStack(tickCount);
            }
            return;
        } else if (currentTree == DecisionTreeType.BattleEnd) {
            ClearStack();

            currentTree = DecisionTreeType.None;
        }

        if (isInBattle && battle is not null) {
            bool starts = currentTree != DecisionTreeType.Battle;
            if (starts) {
                battleStartTick = actor.Field.FieldTick;
                LogBattle("start", $"target {actor.BattleState.TargetId}", AiMetadata.BattleStartAni);
            }
            currentTree = DecisionTreeType.Battle;
            // The battle's startAni plays before its tree runs.
            if (starts && PlayBattleAnimation(AiMetadata.BattleStartAni)) {
                return;
            }
        }

        if (lastEvaluated != AiMetadata) {
            ClearStack();
        }

        lastEvaluated = AiMetadata;

        // A passed phase takes the battle tree's place at once, but waits for a phase that still runs. Retail runs:
        // Varrekant (29000203) passes 75% and 38% within 4 s and 6.9 s in two fights, and both phases run to their end one
        // after the other; Landevian (23501111) passes 30% 5.5 s after 40%, before that phase's first cast, and Mason
        // (24120001) 40%, 39% and 34% within 1.2 s, the same. Before, the later phase cut the running one off, and of
        // phases passed in one update only the last ran: Varrekant's first phase also sets the trigger value that says
        // it ended. Phases passed in one update run in the file's order (chosen here, no recorded fight tells).
        foreach (Node node in reservedNodes.ToList()) {
            if (ProcessCondition((dynamic) node)) {
                reservedNodes.Remove(node);
                passedPhases.Add(node);
            }
        }
        if (passedPhases.Count > 0 && !PhaseRuns) {
            Node phase = passedPhases[0];
            passedPhases.RemoveAt(0);
            ClearStack();
            if (KeepsBattle(phase)) {
                HoldBattle();
            }
            Push(phase);
            startedPhase = phase;
        }

        if (aiStack.Count == 0) {
            if (currentTree == DecisionTreeType.Battle) {
                Push(battle!);
            } else if (currentTree == DecisionTreeType.BattleEnd) {
                Push(battleEnd!);
            }
        }

        RunStack(tickCount);
    }

    // Whether the phase started last still has nodes to run: it is the bottom of the stack until then.
    private bool PhaseRuns => startedPhase is not null && aiStack.Count > 0 && ReferenceEquals(aiStack[0].Node, startedPhase);

    // The battle ended with the npc alive: a phase that was passed but had not started is still to come, at its health.
    private void KeepPassedPhases() {
        if (passedPhases.Count == 0) {
            return;
        }
        Node[] all = AiMetadata!.Reserved;
        reservedNodes = reservedNodes.Concat(passedPhases).OrderBy(node => Array.IndexOf(all, node)).ToList();
        passedPhases.Clear();
    }

    // Both battleEnd kinds run at the death: onlyDead="true" only then, a plain one also when a battle ends
    // (the AI file's comment says onlyDead makes battleEnd run only at death). The npc stops, so the tree
    // runs through at once: a node that starts a task (a move, a skill) does not wait, and the task is cancelled.
    // Whether RunDeathBattleEnd is running: its summons are made by a dead npc (FieldNpc.Summon atDeath).
    private bool runningDeathBattleEnd;

    public void RunDeathBattleEnd() {
        if (currentTree == DecisionTreeType.Battle) {
            LogBattle("end", "dead", "");
        }
        currentTask?.Cancel();
        currentTask = null;
        currentLimitTick = 0;
        ClearStack();
        passedPhases.Clear();
        if (battleEnd is null) {
            currentTree = DecisionTreeType.None;
            return;
        }

        currentTree = DecisionTreeType.BattleEnd;
        Push(battleEnd);
        runningDeathBattleEnd = true;
        try {
            // A locked or looping tree must not hold the field thread.
            for (int steps = 0; aiStack.Count > 0 && steps < MaxDeathSteps; steps++) {
                if (!Step()) {
                    continue;
                }
                currentTask?.Cancel();
                currentTask = null;
                currentLimitTick = 0;
            }
        } finally {
            runningDeathBattleEnd = false;
        }

        ClearStack();
        currentTree = DecisionTreeType.None;
    }

    private const int MaxDeathSteps = 1000;

    // <battle startAni endAni>: the npc plays the sequence once as the battle starts or ends; the AI waits for it. A
    // rig without the sequence plays nothing (the emote cancels itself) and the AI goes on at once.
    // One verbose line per battle start and end, so a live check can time when a mob engages and gives up (the
    // NpcControl packets are not logged).
    // ani: the battle's startAni or endAni the npc plays ("-" for none; at a death none plays).
    private void LogBattle(string what, string reason, string ani) {
        Logger.Verbose("Npc {NpcId} object {ObjectId} battle {What} ani {Ani}: {Reason}", actor.Value.Id, actor.ObjectId, what,
            string.IsNullOrEmpty(ani) ? "-" : ani, reason);
    }

    private bool PlayBattleAnimation(string sequence) {
        if (string.IsNullOrEmpty(sequence)) {
            return false;
        }
        SetNodeTask(actor.MovementState.TryEmote(sequence, false));
        return true;
    }

    private void RunStack(long tickCount) {
        while (aiStack.Count > 0) {
            // Stepping on at the level of a node with isKeepBattle (or above it) means that node has run out. With
            // no target the battle is over: the next update runs battleEnd, not the node's next sibling.
            if (EndHeldBattle() && currentTree == DecisionTreeType.Battle && !actor.BattleState.InBattle) {
                break;
            }
            if (Step() && (actor.MovementState.HoldsJump || IsWaitingOnTask(tickCount))) {
                break;
            }
        }
    }

    // Runs the next entry of the top of the stack; false when that node was done and popped.
    private bool Step() {
        StackEntry entry = aiStack.Last();

        int index = entry.Index;
        int last = aiStack.Count - 1;

        if (index >= entry.Node.Entries.Length) {
            aiStack.RemoveAt(last);

            return false;
        }

        int nextIndex = entry.LockIndex ? entry.Node.Entries.Length : index + 1;

        aiStack[last] = new StackEntry() {
            Node = entry.Node,
            Index = nextIndex,
            LockIndex = entry.LockIndex,
        };

        Process(entry.Node.Entries[index], entry.Node);
        return true;
    }

    private void SetNodeTask(NpcTask? task, long limit = 0) {
        currentTask = task;
        currentLimitTick = limit == 0 ? 0 : actor.Field.FieldTick + limit;
    }

    private struct StackEntry {
        public Node Node;
        public int Index;
        public bool LockIndex;
    }

    // isKeepBattle holds the battle while its node runs: the node's own task (a skill, a standby, a jump) and its
    // children, or a passing condition's branch. KR AI_Witch2CerberosTrainer_PaterB.xml: a teleport with isKeepBattle
    // whose children retarget, trace, cast and stand by, so the boss fights the pattern out even when it loses its
    // target on the way. Once the AI steps on past the node (to the node's next sibling, or up out of its parent) the
    // hold ends, and an npc with no target leaves the battle (battleEnd runs). A reserved node holds until its branch
    // has run. The scripts give the hold no other end; it is never permanent (it was, so an npc that ran one such
    // node stayed in battle until it died).
    private int? keepDepth;

    private void HoldBattle() {
        // The stack depth the node was run from: its children run above it.
        int depth = aiStack.Count;
        keepDepth = keepDepth is null ? depth : Math.Min(keepDepth.Value, depth);
        actor.BattleState.KeepBattle = true;
    }

    // True when a hold ended here.
    private bool EndHeldBattle() {
        if (keepDepth is null || aiStack.Count > keepDepth.Value) {
            return false;
        }
        keepDepth = null;
        actor.BattleState.KeepBattle = false;
        return true;
    }

    // A cleared stack ends a hold its nodes had (a new tree, the death).
    private void ClearStack() {
        aiStack.Clear();
        coolingNode = null;
        if (keepDepth is not null) {
            keepDepth = null;
            actor.BattleState.KeepBattle = false;
        }
    }

    private void Push(Node node) {
        aiStack.Add(new StackEntry() {
            Node = node,
        });
    }

    private void Push(AiPreset aiPreset) {
        actor.AppendDebugMessage($"> Preset: '{aiPreset.Name}'\n");

        AiPresetDefinition? definition = AiMetadata?.AiPresets.First(value => value.Name == aiPreset.Name);

        if (definition is null) {
            return;
        }

        Push(definition);
    }

    // An AI script that names a skill index the npc lacks hits it on every tick; the warning is logged once per npc,
    // script and index.
    private static readonly ConcurrentDictionary<(int NpcId, string Script, int Idx), byte> MissingSkillsLogged = new();

    public static bool FirstMissingSkill(int npcId, string script, int idx) => MissingSkillsLogged.TryAdd((npcId, script, idx), 0);

    private void WarnMissingSkill(int idx) {
        string script = AiMetadata?.Name ?? "";
        if (!FirstMissingSkill(actor.Value.Id, script, idx)) {
            return;
        }

        Logger.Warning("Missing skillIdx {Idx} in {NpcName}[{NpcId}] script '{Script}' (logged once per npc, script and index). Xml.m2d/m2h might be out of date. Check the MS2 Hub resources!",
            idx, actor.Value.Metadata.Name, actor.Value.Id, script);
    }

    private SkillMetadata? TryGetSkill(int idx, short levelOverride = 0) {
        // idx starts at 1
        if (idx < 1 || idx > actor.Skills.Length) {
            actor.AppendDebugMessage($"{actor.Value.Metadata.Name}[{actor.Value.Id}]\n");
            actor.AppendDebugMessage($"{AiMetadata!.Name}\n");
            actor.AppendDebugMessage($"Invalid Skill Idx {idx}\n");

            WarnMissingSkill(idx);

            return null;
        }

        SkillMetadata? skill = actor.Skills[idx - 1];

        // A node's level (skill node level, skillRange skillLev) names the level to use; a level the skill data
        // lacks leaves the npc's own.
        if (skill is not null && levelOverride != 0 && levelOverride != skill.Level
            && actor.Field.SkillMetadata.TryGet(skill.Id, levelOverride, out SkillMetadata? leveled)) {
            skill = leveled;
        }

        if (skill is null) {
            actor.AppendDebugMessage($"{actor.Value.Metadata.Name}[{actor.Value.Id}]\n");
            actor.AppendDebugMessage($"{AiMetadata!.Name}\n");
            actor.AppendDebugMessage($"Missing Skill Idx {idx}\n");

            WarnMissingSkill(idx);
        }

        return skill;
    }

    private bool HasSkill(int idx) => idx >= 1 && idx <= actor.Skills.Length && actor.Skills[idx - 1] is not null;

    // Whether the npc can cast nothing because the tree asks for the reach of skills it lacks (AiMissingSkills). Then such
    // a skillRange lets it through to the casts it has, and a trace to such a skill walks into the reach of its own.
    private bool? everyCastClosedOff;
    private bool EveryCastClosedOff => everyCastClosedOff ??= AiMetadata is not null && AiMissingSkills.CloseEveryCast(AiMetadata, HasSkill);

    private void Push(Entry entry) {
        Push((dynamic) entry);
    }

    private void SetCoolTime(Entry entry, long tick) {
        coolTimes[entry] = tick;
        if (currentTree == DecisionTreeType.Battle) {
            battleCoolNodes.Add(entry);
        }
    }

    // The node whose own step (a cast, a stand, a walk, a jump) runs now, when it has a cooltime.
    private Entry? coolingNode;

    // A node's cooltime runs from the end of its own step, not from its start; the nodes under it are not part of it.
    // The client has no AI code; in retail runs 1,107 of 1,112 gaps between two casts of a skill node with a cooltime
    // (67 npc skills) are at least the cooltime and the cast long. The shortest come just after that (29000315: cooltime
    // 6 s, cast 2.27 s, 8.25 s apart), also with a stand under the node (21502218: 4.5 s, cast 2 s, stand 0.5 s, 6.6 s
    // apart). A standby node does the same (29000301: cooltime 5 s, stand 1.5 s, 6.5 s apart).
    private void StartCooltimeAtEnd() {
        // A time that is gone was cleared by the walk home (ResetBattleCooltimes): the node is new again.
        if (coolingNode is { } node && coolTimes.ContainsKey(node)) {
            SetCoolTime(node, actor.Field.FieldTick);
        }
        coolingNode = null;
    }

    private static long CooltimeOf(Entry entry) => entry switch {
        SkillNode node => node.Cooltime,
        StandbyNode node => node.Cooltime,
        TraceNode node => node.Cooltime,
        MoveNode node => node.Cooltime,
        RunawayNode node => node.Cooltime,
        JumpNode node => node.Cooltime,
        _ => 0,
    };

    // A battle that ended without a death (a wipe, everyone gone) starts over at the walk home: the battle tree's nodes
    // are new again (a boss's run-once openers run on the next pull), the battleEnd tree's keep their times. Nothing in
    // the data or the packets tells whether the original server did so; chosen here.
    public void ResetBattleCooltimes() {
        foreach (Entry entry in battleCoolNodes) {
            coolTimes.Remove(entry);
        }
        battleCoolNodes.Clear();
    }

    private bool CanEvaluateNode(Entry entry) {
        if (entry is not Node node) {
            return true;
        }

        bool hasTicked = coolTimes.TryGetValue(entry, out long lastTick);

        Type parent = entry.GetType();
        long? initialCooltime = parent.GetProperty("InitialCooltime")?.GetValue(entry, null) as long?;
        long? cooltime = parent.GetProperty("Cooltime")?.GetValue(entry, null) as long?;
        if (initialCooltime.HasValue && !hasTicked) {
            if (initialCooltime.Value > 0) {
                // The node is first ready InitialCooltime after it is first seen; the checks below add Cooltime to the
                // stored tick, so it is stored that much earlier. Before, the first use came InitialCooltime + Cooltime
                // after: a run-once opener (InitialCooltime 1, Cooltime 999999, as in 19 KR AI scripts, KMS 29000067's
                // only attack) never ran. Chosen here.
                SetCoolTime(entry, actor.Field.FieldTick + initialCooltime.Value - (cooltime ?? 0));
                return false;
            }
        }

        if (!hasTicked) {
            SetCoolTime(entry, 0);
            return true;
        }

        if (cooltime.HasValue) {
            return lastTick + cooltime.Value < actor.Field.FieldTick;
        }

        return lastTick < actor.Field.FieldTick;
    }

    private bool PerformOperation(AiConditionOp op, int value, int currentValue) {
        switch (op) {
            case AiConditionOp.Equal:
                return value == currentValue;
            case AiConditionOp.Greater:
                return value < currentValue;
            case AiConditionOp.Less:
                return value > currentValue;
            case AiConditionOp.GreaterEqual:
                return value <= currentValue;
            case AiConditionOp.LessEqual:
                return value >= currentValue;
            default:
                throw new ArgumentOutOfRangeException(nameof(op), op, null);
        }
    }

    // isKeepBattle holds the battle, on every node and condition that has it (KR: on 186 move, 153 SetValue, 82 buff,
    // 65 teleport, 51 say, 43 target, 34 trace, 10 TriggerSetUserValue, 9 summon and 1 conditions nodes, and on 5
    // extraData and 4 skillRange conditions). The skill, standby, jump, SetSlaveValue, SetMasterValue,
    // SetValueRangeTarget, HideVibrateAll and RemoveSlaves handlers set it themselves.
    private static bool KeepsBattle(Entry entry) => entry switch {
        MoveNode node => node.IsKeepBattle,
        SetValueNode node => node.IsKeepBattle,
        BuffNode node => node.IsKeepBattle,
        TeleportNode node => node.IsKeepBattle,
        SayNode node => node.IsKeepBattle,
        TargetNode node => node.IsKeepBattle,
        TraceNode node => node.IsKeepBattle,
        TriggerSetUserValueNode node => node.IsKeepBattle,
        SummonNode node => node.IsKeepBattle,
        ConditionsNode node => node.IsKeepBattle,
        ExtraDataCondition condition => condition.IsKeepBattle,
        SkillRangeCondition condition => condition.IsKeepBattle,
        _ => false,
    };

    // parent: the node the entry stands under (a select's pick, or the next step of a node, a condition or the tree).
    private void Process(Entry entry, Node parent) {
        if (entry is Node node) {
            actor.AppendDebugMessage($"> Node: {entry.Name}\n");

            if (!AiNodeProb.Runs(AiNodeProb.Of(entry, parent), Random.Shared)) {
                return;
            }

            if (KeepsBattle(entry)) {
                HoldBattle();
            }

            // Before the node runs: a select runs the child it picks in here, and the step is that child's.
            coolingNode = CooltimeOf(entry) > 0 ? entry : null;
            ProcessNode((dynamic) entry);

            // The nodes under a node run one after the other, also when one of them cools: a cooltime only tells a select
            // which of its nodes it may pick. Retail runs: Mason (24120001) casts the skill 9 that opens each of his
            // phases (initialCooltime 30 s) 3.2 s after he appears, with the whole phase after it, and four or five such
            // nodes within one phase of 10 s. Two Steamspheres (24002105, 24002111) cast the only skill of a
            // condition (cooltime 7 s, cast 2.75 s, stand 4.5 s) every 7.4 s, 4.6 s after the cast's end; under a select
            // 1 of 1,019 such gaps is shorter than the cooltime. Before, a first node that was still cooling took all
            // the nodes after it along.
            if (node.Entries.Length > 0 && node is not SelectNode && aiStack.Last().Node != node) {
                Push(node);
            }

            SetCoolTime(entry, actor.Field.FieldTick);
            return;
        }

        if (entry is AiPreset) {
            actor.AppendDebugMessage($"> AiPreset: {entry.Name}\n");
            Push(entry);
        }
    }

    private void ProcessNode(TraceNode node) {
        if (!actor.Field.TryGetActor(actor.BattleState.TargetId, out IActor? _)) {
            return;
        }

        // Walk until the target is within till (KR: "trace up to distance 430"), else within the skill's reach.
        float distance = node.Till > 0 ? node.Till : 0;

        if (node.Till <= 0 && node.SkillIdx != 0) {
            SkillMetadata? skill = TryGetSkill(node.SkillIdx);

            if (skill is null && EveryCastClosedOff) {
                skill = actor.Skills.OfType<SkillMetadata>().MinBy(own => AiSkillReach.Radius(own.Data));
            }

            if (skill is null) {
                return;
            }

            // Walk until the target is in the skill's reach, as the client reads it (AiSkillReach).
            distance = AiSkillReach.Radius(skill.Data);
        }

        // A trace only closes in: a target already within the distance (and the mover's 10 of slack) is left where it
        // is; walking away from a near target is runaway's (KR AI_Balrog_Chaos: trace up to distance 430).
        float reach = distance + 10;
        if ((actor.Position - actor.BattleState.Target!.Position).LengthSquared() <= reach * reach) {
            return;
        }

        float speed = 1;

        if (node.Speed != 0) {
            speed = node.Speed;
        }

        NpcTask task = actor.MovementState.TryMoveTargetDistance(actor.BattleState.Target!, distance, true, node.Animation, speed);

        SetNodeTask(task, node.Limit);
    }

    // The node's level, when it has one, is the level cast (KR: 485 skill nodes in 29 files name one, e.g. a boss's
    // idx 11 at level 2 in one phase), else the npc's own level of the skill. The npc's skill coolDown (npc xml <skill
    // coolDown>, the server pack's only) does not hold the cast back: in retail runs the next cast comes when the tree
    // reaches it, sooner than the coolDown in 92% of the casts that can tell. The tree's own stands and cooltimes are the
    // pace; only a cast that takes no time, with no stand after it (HasNoPace), keeps the coolDown.
    private void ProcessNode(SkillNode node) {
        SkillMetadata? skill = TryGetSkill(node.Idx, node.Level);

        if (skill is null) {
            return;
        }

        if (currentTree == DecisionTreeType.Battle && HasNoPace(node, skill)) {
            if (actor.Field.FieldTick < noPaceCastTick) {
                return;
            }
            noPaceCastTick = actor.Field.FieldTick + actor.Value.Metadata.Skill.Cooldown;
        }

        NpcTask task = actor.CastAiSkill(skill.Id, skill.Level, node.FaceTarget, node.FacePos, faceTargetTick: node.FaceTargetTick);

        if (node.IsKeepBattle) {
            HoldBattle();
        }

        // The node's Limit does not cut the cast: 32002701's skill 2 (Limit 2500, a cast of 3.13 s) plays to its end in both
        // recorded casts, and the stand under the node comes after it. What the value is for is not known.
        SetNodeTask(task);
    }

    // A cast that is over in the update it starts in (its skill names no motion, or one the npc's model lacks) from a node
    // with nothing under it: it would go out on every update (the five slimes 34000142 to 34000146 on
    // AI_Default_SkillOnly.xml). The node's own cooltime is no pace either: a node directly under battle runs without a
    // look at it. No recorded npc has such a cast, so the npc's coolDown stays its pace. Chosen here.
    private bool HasNoPace(SkillNode node, SkillMetadata skill) {
        if (actor.Value.Metadata.Skill.Cooldown <= 0 || node.Entries.Length > 0) {
            return false;
        }

        SkillMetadataMotion[] motions = skill.Data.Motions;
        return SkillCastRules.CastsWithoutSequence(motions)
            || actor.Animation.RigMetadata is { } rig && !rig.Sequences.ContainsKey(motions[0].MotionProperty.SequenceName);
    }

    private void ProcessNode(TeleportNode node) {
        // AI teleport points are authored above the floor (often +10, +50 or +100); drop onto the floor under them
        // (FieldManager.NpcFloor), move the agent there too and send the control block the same tick.
        actor.PlaceAt(node.Pos, dropToFloor: true);

        if (node.FacePos == new Vector3(0, 0, 0)) {
            return;
        }

        Vector3 offset = node.FacePos - actor.Position;
        float squareDistance = offset.LengthSquared();

        if (MathF.Abs(squareDistance) < 1e-5f) {
            return;
        }

        actor.Transform.LookTo((1 / MathF.Sqrt(squareDistance)) * offset);
    }

    private void ProcessNode(StandbyNode node) {
        IActor? faceTarget = AiStandbyFace.FacesTarget(node.FaceTarget) ? actor.BattleState.Target : null;
        if (node.FaceTarget == 3 && faceTarget != null) {
            Logger.Verbose("Npc {NpcId} object {ObjectId} faceTarget 3 turn (standby) to {TargetId}", actor.Value.Id, actor.ObjectId, faceTarget.ObjectId);
        }
        // animation: the sequence the npc stands in (KR: 1711 standby nodes, e.g. Attack_Idle_B, Parking_01).
        NpcTask task = actor.MovementState.TryStandby(faceTarget, false, node.Animation ?? string.Empty, node.FacePos);

        if (node.IsKeepBattle) {
            HoldBattle();
        }

        // A stand ends by its limit only. 76 stands of the server pack write limit="0": a stand of no length, over at the
        // next update, not one without an end. No standby node leaves the attribute out, as the other nodes do when they
        // have no limit, and 22 of the 76 hold every skill of their monster but its openers under them (24003330).
        SetNodeTask(task, Math.Max(node.Limit, 1));
    }

    private void ProcessNode(SetDataNode node) {
        actor.AiExtraData[node.Key] = node.Value;
        if (node.Key == AiCombatTime.BattleTimeKey) {
            battleStartTick = actor.Field.FieldTick - node.Value;
        }
    }

    private void ProcessNode(TargetNode node) {
        actor.BattleState.TargetNode = node;
        actor.BattleState.Retarget();
    }

    private void ProcessNode(SayNode node) {
        actor.Field.Broadcast(CinematicPacket.BalloonTalk(CinematicPacket.BalloonText.NpcAi, actor.ObjectId, node.Message, node.DurationTick, node.DelayTick));

        actor.AppendDebugMessage($"Say '{node.Message}'\n");
    }

    private void ProcessNode(SetValueNode node) {
        // Assumed that we increment the current by the value if isModify is true
        if (node.IsModify) {
            if (actor.AiExtraData.TryGetValue(node.Key, out int oldValue)) {
                actor.AiExtraData[node.Key] = oldValue + node.Value;
                return;
            }
        }
        actor.AiExtraData[node.Key] = node.Value;
    }

    private void ProcessNode(ConditionsNode node) {
        Condition? passed = null;

        foreach (Condition condition in node.Conditions) {
            if (ProcessCondition((dynamic) condition)) {
                passed = condition;

                break;
            }
        }

        if (passed is null) {
            actor.AppendDebugMessage("Failed conditions\n");

            return;
        }

        actor.AppendDebugMessage($"+ Condition: '{passed.Name}'\n");

        if (KeepsBattle(passed)) {
            HoldBattle();
        }

        Push(passed);
    }

    // The client flies the npc (see AiJump), and the server moves its own position along the same arc over the same
    // time (MovementState.StartJump).
    // What comes after the jump (the node's children, else its next sibling) runs at the landing: MovementState.HoldsJump.
    private void ProcessNode(JumpNode node) {
        if (node.IsKeepBattle) {
            HoldBattle();
        }
        Vector3 from = actor.Position;
        if (actor.Navigation == null || !actor.Navigation.UpdatePosition(node.Pos)) {
            // Off the mesh: drop onto the floor under the landing point (the jump packet below is the control block).
            actor.PlaceAt(node.Pos, sendControl: false, snapAgent: false, dropToFloor: true);
        }
        Vector3 to = actor.Position;
        float duration = AiJump.Duration(from, to, node.Speed);
        actor.MovementState.StartJump(from, to, duration, node.HeightMultiplier);
        actor.SequenceCounter++;
        actor.Field.Broadcast(NpcControlPacket.Jump(actor, AiJump.Sequence(node.Type), from, to, duration, node.HeightMultiplier));
        actor.JumpSent();
    }

    private void ProcessNode(SelectNode node) {
        var weightedEntries = new WeightedSet<(Entry, int)>();

        int[] npcProbs = actor.Value.Metadata.Skill.Entries.Select(skill => skill.Prob).ToArray();
        int[] weights = AiSelect.Weights(node.Prob, node.useNpcProb, npcProbs, node.Entries.Length);
        int count = node.useNpcProb ? weights.Length : Math.Min(node.Prob.Length, weights.Length);
        for (int i = 0; i < count; ++i) {
            // Under useNpcProb a weight of 0 is a branch for a skill the npc does not have (or does not use).
            if ((node.useNpcProb && weights[i] <= 0) || !CanEvaluateNode(node.Entries[i])) {
                continue;
            }

            weightedEntries.Add((node.Entries[i], i), weights[i]);
        }

        if (weightedEntries.Count == 0) {
            return;
        }

        (Entry entry, int index) selected = weightedEntries.Get();

        // The picked child runs once, with its children, and then the select's next sibling (KR
        // AI_GigantikaHead.xml: a select of one summon spot, then RemoveMe).
        Process(selected.entry, node);
    }

    private void ProcessNode(MoveNode node) {
        NpcTask task = actor.MovementState.TryMoveTo(node.Destination, true, node.Animation, node.Speed);

        SetNodeTask(task, node.Limit);
    }

    private void ProcessNode(SummonNode node) {
        int? npcId = AiSummon.NpcId(actor.Value.Metadata.Basic.SummonNpcIds, node.NpcId);
        if (npcId == null) {
            Logger.Warning("Summon npcId {Index} of npc {NpcId} is not in its summonNpcIDs", node.NpcId, actor.Value.Id);
            return;
        }
        if (!actor.Field.NpcMetadata.TryGet(npcId.Value, out NpcMetadata? npc)) {
            Logger.Warning("Summon of npc {NpcId}: no npc {SummonId}", actor.Value.Id, npcId.Value);
            return;
        }

        bool atDeath = runningDeathBattleEnd;
        TimeSpan delay = AiSummon.Delay(node.DelayTick);
        if (delay == TimeSpan.Zero) {
            actor.Summon(npc, node, atDeath);
        } else {
            actor.Field.Scheduler.Schedule(() => actor.Summon(npc, node, atDeath), delay);
        }
    }

    private void ProcessNode(TriggerSetUserValueNode node) {
        actor.Field.UserValues.Set(node.TriggerID, node.Key, node.Value);
    }

    private void ProcessNode(RideNode node) {
        actor.RideNpcIds = AiRide.Riding(node.IsRideOff, node.RideNpcIDs);
    }

    private void ProcessNode(SetSlaveValueNode node) {
        if (node.IsKeepBattle) {
            HoldBattle();
        }
        foreach (FieldNpc slave in AiSummon.ValueTargets(actor.Slaves(), node.IsRandom, Random.Shared)) {
            bool hasOld = slave.AiExtraData.TryGetValue(node.Key, out int oldValue);
            slave.AiExtraData[node.Key] = AiSummon.ModifiedValue(hasOld, oldValue, node.Value, node.IsModify);
        }
    }

    // A slave sets the key on the npc that summoned it (in the summon scans no master="None" summon's AI has this
    // node); an npc that is no one's slave sets nothing.
    private void ProcessNode(SetMasterValueNode node) {
        if (node.IsKeepBattle) {
            HoldBattle();
        }
        if (actor.Master is not { IsDead: false } master) {
            return;
        }
        bool hasOld = master.AiExtraData.TryGetValue(node.Key, out int oldValue);
        master.AiExtraData[node.Key] = AiSummon.ModifiedValue(hasOld, oldValue, node.Value, node.IsModify);
    }

    private void ProcessNode(RunawayNode node) {
        if (!actor.Field.TryGetActor(actor.BattleState.TargetId, out IActor? target)) {
            return;
        }

        // A facePos is the point the npc runs to, for the node's limit (KR and NA: the four runaway nodes of
        // AI_MushMom, which after three hops to one side of the room run toward the other side). The client has no AI
        // code and no retail packets of these nodes are known; chosen here: the run goes to the point instead of away from the target.
        if (node.FacePos != Vector3.Zero) {
            SetNodeTask(actor.MovementState.TryMoveTo(node.FacePos, true, node.Animation, 1), node.Limit);
            return;
        }

        float? skillDistance = null;

        if (node.SkillIdx != 0) {
            SkillMetadata? skill = TryGetSkill(node.SkillIdx);

            if (skill is null) {
                return;
            }

            skillDistance = AiSkillReach.Radius(skill.Data);
        }

        // till="1200" is the distance to keep; unbounded (float.MaxValue) made PathAwayFrom aim ~2^31 away.
        float distance = AiRunaway.Distance(node.Till, skillDistance);
        NpcTask task = actor.MovementState.TryMoveTargetDistance(actor.BattleState.Target!, distance, true, node.Animation, 1);

        SetNodeTask(task, node.Limit);
    }

    // MinimumHp sets the floor damage cannot take the npc under (NpcTargetRules.FloorChange): hpPercent of its
    // full health, and none for a bare node (hpPercent 0). KR: 77 nodes with a percent, 49 bare, in the phase bosses
    // (AI_Archeon, AI_GigantikaTail, AI_Madria_Colosseum). The node heals nothing.
    private void ProcessNode(MinimumHpNode node) {
        actor.MinimumHpPercent = node.HpPercent;
    }

    private void ProcessNode(BuffNode node) {
        IActor target = actor;

        if (node.IsTarget) {
            IActor? newTarget = null;

            if (!actor.Field.TryGetActor(actor.BattleState.TargetId, out newTarget)) {
                return;
            }

            target = newTarget;
        }

        if (node.Type == NodeBuffType.Remove) {
            target.Buffs.Remove(node.Id, actor.ObjectId);

            return;
        }

        target.Buffs.AddBuff(actor, target, node.Id, BuffNodeLevel(node.Level), actor.Field.FieldTick);
    }

    // Most AI buff nodes (859 of 1620) carry no level attribute and parse as level 0, which no additional effect has;
    // a missing level is the effect's first level.
    public static short BuffNodeLevel(short level) => level > 0 ? level : (short) 1;

    // NpcNotice mode 1 sets the owner effect of the npc with the id (the client reads FindNpcById, CNpc::SetOwnerEffect,
    // scenestategame.cpp OnNpcNotice), so the id is this npc's, not the id of the player it targets.
    private void ProcessNode(TargetEffectNode node) {
        actor.TargetEffect = node.EffectName;
        actor.Field.Broadcast(NpcNoticePacket.TargetEffect(actor.ObjectId, node.EffectName));
    }

    // The group's hidden vibrate objects fade in and drop onto their place (AiVibrate).
    private void ProcessNode(ShowVibrateNode node) {
        foreach (string vibrateId in actor.Field.Vibrate.Show(node.GroupId)) {
            actor.Field.Broadcast(VibratePacket.Show(vibrateId));
        }
    }

    private void ProcessNode(SidePopupNode node) {
        actor.Field.Broadcast(NpcNoticePacket.SidePopup(node.Type, node.Duration, node.Illust, node.Voice, node.Script, node.Sound));
    }

    private void ProcessNode(SetValueRangeTargetNode node) {
        if (node.IsKeepBattle) {
            HoldBattle();
        }

        int range = node.Radius;
        int height = node.Height;

        if (range == 0) {
            range = 10;
        }

        if (height == 0) {
            height = 10;
        }

        foreach (FieldNpc npc in actor.Field.EnumerateNpcs()) {
            if (Vector2.Distance(new Vector2(npc.Position.X, npc.Position.Y), new Vector2(actor.Position.X, actor.Position.Y)) > range) {
                continue;
            }

            if (npc.Position.Z < actor.Position.Z - height) {
                continue;
            }

            if (npc.Position.Z > actor.Position.Z + height) {
                continue;
            }

            // The key goes on each npc in range, not on the npc that runs the node.
            bool hasOld = npc.AiExtraData.TryGetValue(node.Key, out int oldValue);
            npc.AiExtraData[node.Key] = AiSummon.ModifiedValue(hasOld, oldValue, node.Value, node.IsModify);
        }
    }

    private void ProcessNode(AnnounceNode node) {
        actor.Field.Broadcast(NpcNoticePacket.Announce(node.Message, node.DurationTick));
    }

    // timeTick (13 nodes: 80000, 300000, -30000, -90000) adds to or takes from the room's timer; isShowEffect (11)
    // shows the client's notice of the added or removed seconds. A field without a room timer has nothing to change,
    // nor has one that has not started, was stopped or ran out (as a dead npc's extendRoomTime).
    private void ProcessNode(ModifyRoomTimeNode node) {
        if (actor.Field.RoomTimer is { Counting: true } timer) {
            timer.Modify(node.TimeTick, node.IsShowEffect);
        }
    }

    // Every shown vibrate object of a hidden group fades out again (AiVibrate).
    private void ProcessNode(HideVibrateAllNode node) {
        if (node.IsKeepBattle) {
            HoldBattle();
        }
        foreach (string vibrateId in actor.Field.Vibrate.HideAll()) {
            actor.Field.Broadcast(VibratePacket.Hide(vibrateId));
        }
    }

    private void ProcessNode(TriggerModifyUserValueNode node) {
        actor.Field.UserValues.Add(node.TriggerID, node.Key, node.Value);
    }

    // The one isKeepBattle node (a boss clearing its slaves just before a skill break) keeps the boss in battle.
    private void ProcessNode(RemoveSlavesNode node) {
        if (node.IsKeepBattle) {
            HoldBattle();
        }
        actor.RemoveSummons();
    }

    private void ProcessNode(CreateRandomRoomNode node) {
        actor.Field.SpawnRandomRoomPortal(node.RandomRoomId, node.PortalDuration, actor.Position, actor.Rotation);
    }

    private void ProcessNode(CreateInteractObjectNode node) {
        actor.Field.AddAiInteractObject(node, actor.Position, actor.Rotation);
    }

    private void ProcessNode(RemoveMeNode node) {
        actor.Field.RemoveNpc(actor.ObjectId);
    }

    private void ProcessNode(SuicideNode node) {
        // A linkHP member leaves its link first, so the link's damage floor does not undo the node (HealthLink.Leave).
        actor.LeaveHealthLink();
        actor.Stats.Values[BasicAttribute.Health].Current = 0;
    }


    private bool ProcessCondition(DistanceOverCondition node) {
        if (actor.BattleState.Target is null) {
            return false;
        }

        // Both used to test the other way round.
        return AiDistance.Over(actor.Position, actor.BattleState.Target.Position, node.Value);
    }

    private bool ProcessCondition(CombatTimeCondition node) {
        return AiCombatTime.Passes(actor.Field.FieldTick - battleStartTick, node.BattleTimeBegin, node.BattleTimeLoop, node.BattleTimeEnd);
    }

    private bool ProcessCondition(DistanceLessCondition node) {
        if (actor.BattleState.Target is null) {
            return false;
        }

        // Both used to test the other way round.
        return AiDistance.Less(actor.Position, actor.BattleState.Target.Position, node.Value);
    }

    private bool ProcessCondition(SkillRangeCondition node) {
        SkillMetadata? skill = TryGetSkill(node.SkillIdx, node.SkillLev);

        if (actor.BattleState.Target is null) {
            return false;
        }

        if (skill is null) {
            if (!EveryCastClosedOff || AiMissingSkills.FirstCastBehind(AiMetadata!, node, HasSkill) is not { } cast) {
                return false;
            }
            if (cast.WalksUp) {
                return true;
            }
            skill = actor.Skills[cast.Idx - 1]!;
        }

        // The skill's reach as the client reads it (AiSkillReach), not its detectProperty distance (0 in most npc skills).
        return AiSkillReach.InReach(actor.Position, actor.BattleState.Target.Position, AiSkillReach.Radius(skill.Data),
            AiSkillReach.Height(skill.Data));
    }

    private bool ProcessCondition(ExtraDataCondition node) {
        int value = 0;
        if (actor is FieldPet pet) {
            switch (node.Key) {
                case "tamingPoint":
                    value = pet.TamingPoint;
                    break;
                default: // aiPresets
                    return pet.Metadata.AiPresets.Contains(node.Key);
            }
        }

        return PerformOperation(node.Op, node.Value, actor.AiExtraData.GetValueOrDefault(node.Key, value));
    }

    private bool ProcessCondition(SlaveCountCondition node) {
        return AiSummon.SlaveCountPasses(node.Count, actor.SlaveCount(node.UseSummonGroup ? node.SummonGroup : null));
    }

    private bool ProcessCondition(SlaveCountOpCondition node) {
        return AiSummon.SlaveCountOpPasses(node.SlaveCountOp, node.SlaveCount, actor.SlaveCount(null));
    }

    private bool ProcessCondition(HpOverCondition node) {
        Stat health = actor.Stats.Values[BasicAttribute.Health];

        return node.Value <= ((float) health.Current / (float) health.Total) * 100f;
    }

    private bool ProcessCondition(StateCondition node) {
        if (actor.BattleState.Target is not FieldPlayer player) {
            return false;
        }
        return AiTargetState.Passes(node.TargetState, player.State, player.StateActorId, actor.ObjectId);
    }

    private bool ProcessCondition(AdditionalCondition node) {
        if (actor.BattleState.Target is null && node.IsTarget) {
            return false;
        }
        if (node.IsTarget) {
            return actor.BattleState.Target!.Buffs.HasBuff(node.Id, node.Level, node.OverlapCount);
        }

        return actor.Buffs.HasBuff(node.Id, node.Level, node.OverlapCount);
    }

    private bool ProcessCondition(HpLessCondition node) {
        Stat health = actor.Stats.Values[BasicAttribute.Health];

        return node.Value >= ((float) health.Current / (float) health.Total) * 100f;
    }

    private bool ProcessCondition(TrueCondition node) {
        return true;
    }
}
