using Maple2.Database.Storage;
using Maple2.Model.Metadata;
using Serilog;

namespace Maple2.Server.Game.Util;

/// <summary>
/// Reads the rows of the npcs a field may spawn before it spawns them: the npc, its model's animations (up to 467 KB a
/// row), its AI file, its skills and the buffs and skills these lead to, and the same of the npcs it summons. A trigger,
/// a boss time or an AI node spawns on the field's own thread, and the first spawn of an npc there read all this while
/// every player of the map waited (0.55 s seen for one animation row). A row not read yet when it is needed is read then,
/// as before. One thread reads for all fields, and only while there is something to read.
/// </summary>
public sealed class NpcReadAhead(NpcMetadataStorage npcs, AiMetadataStorage ais, SkillMetadataStorage skills) {
    private readonly ILogger logger = Log.Logger.ForContext<NpcReadAhead>();

    private readonly object mutex = new();
    private readonly Queue<int> waiting = new();
    // The npcs that were read or wait for it: a map that opens again asks for nothing.
    private readonly HashSet<int> seen = [];
    private bool reading;

    // The skills and effects looked at, by the reading thread only.
    private readonly HashSet<(int Id, short Level)> seenSkills = [];
    private readonly HashSet<(int Id, short Level)> seenEffects = [];

    // The reads that run now or ran last.
    internal Task Reads { get; private set; } = Task.CompletedTask;

    public void Add(IEnumerable<int> npcIds) {
        int[] ids = npcIds.ToArray();
        lock (mutex) {
            foreach (int id in ids) {
                if (id > 0 && seen.Add(id)) {
                    waiting.Enqueue(id);
                }
            }
            if (reading || waiting.Count == 0) {
                return;
            }
            reading = true;
            Reads = Task.Factory.StartNew(ReadAll, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    private void ReadAll() {
        while (true) {
            int id;
            lock (mutex) {
                if (!waiting.TryDequeue(out id)) {
                    reading = false;
                    return;
                }
            }

            try {
                ReadNpc(id);
            } catch (Exception ex) {
                Forget(id);
                logger.Warning(ex, "Could not read npc {NpcId} and those after it ahead, they are read when they spawn", id);
            }
        }
    }

    // The database does not answer: what waits is not tried one by one, and the next field that wants it asks again.
    private void Forget(int id) {
        seenSkills.Clear();
        seenEffects.Clear();
        lock (mutex) {
            seen.Remove(id);
            while (waiting.TryDequeue(out int next)) {
                seen.Remove(next);
            }
        }
    }

    private void ReadNpc(int id) {
        if (!npcs.TryGet(id, out NpcMetadata? npc) || !PlayedClientNpcs.CanSpawn(npc)) {
            return;
        }

        npcs.GetAnimation(npc.Model.Name);
        foreach (NpcMetadataSkill.Entry skill in npc.Skill.Entries) {
            ReadSkill(skill.Id, skill.Level);
        }
        foreach (NpcMetadataBuff buff in npc.Property.Buffs) {
            ReadEffect(buff.Id, (short) buff.Level);
        }
        foreach (NpcMetadataBuff buff in npc.Property.RewardBuffs ?? []) {
            ReadEffect(buff.Id, (short) buff.Level);
        }

        List<int> follow = [];
        if (NpcRevivalRules.Count(npc.Dead) > 0) {
            follow.Add(npc.Dead.Revival);
        }
        if (ReadAi(npc.AiPath) is { } ai) {
            ReadNodes(npc, ai.Reserved, follow);
            ReadNodes(npc, ai.Battle, follow);
            ReadNodes(npc, ai.BattleEnd, follow);
            ReadNodes(npc, ai.AiPresets, follow);
        }
        if (follow.Count > 0) {
            Add(follow);
        }
    }

    // The AI the npc gets when it spawns (the constructor of AiState).
    private AiMetadata? ReadAi(string aiPath) {
        if (string.IsNullOrEmpty(aiPath)) {
            return null;
        }
        string file = AiPathRules.Resolve(AiPathRules.Renamed(aiPath), name => ais.TryGet(name, out _)) ?? Constant.DefaultAiPath;
        return ais.TryGet(file, out AiMetadata? ai) ? ai : null;
    }

    private void ReadNodes(NpcMetadata npc, IEnumerable<AiMetadata.Entry> entries, List<int> follow) {
        foreach (AiMetadata.Entry entry in entries) {
            switch (entry) {
                case AiMetadata.SummonNode summon when AiSummon.NpcId(npc.Basic.SummonNpcIds, summon.NpcId) is { } summoned:
                    follow.Add(summoned);
                    break;
                case AiMetadata.BuffNode buff:
                    ReadEffect(buff.Id, (short) buff.Level);
                    break;
            }
            if (entry is AiMetadata.Node node) {
                ReadNodes(npc, node.Entries, follow);
            }
        }
    }

    private void ReadSkill(int id, short level) => Read(true, id, level);

    private void ReadEffect(int id, short level) => Read(false, id, level);

    // The row and all it leads to. A list and no calls in calls: the chains are long, and some go round.
    private void Read(bool isSkill, int id, short level) {
        var next = new Stack<(bool IsSkill, int Id, short Level)>();
        next.Push((isSkill, id, level));
        while (next.TryPop(out (bool IsSkill, int Id, short Level) row)) {
            if (row.Id <= 0 || !(row.IsSkill ? seenSkills : seenEffects).Add((row.Id, row.Level))) {
                continue;
            }

            if (!row.IsSkill) {
                if (skills.TryGetEffect(row.Id, row.Level, out AdditionalEffectMetadata? effect)) {
                    Follow(effect.Skills);
                    Follow(effect.TickSkills);
                }
                continue;
            }

            if (!skills.TryGet(row.Id, row.Level, out SkillMetadata? skill)) {
                continue;
            }
            Follow(skill.Data.Skills);
            foreach (SkillMetadataMotion motion in skill.Data.Motions) {
                foreach (SkillMetadataAttack attack in motion.Attacks) {
                    Follow(attack.Skills);
                    Follow(attack.SkillsOnDamage);
                }
            }
        }
        return;

        // A splash places a skill on the ground, a condition gives a buff.
        void Follow(IEnumerable<SkillEffectMetadata> effects) {
            foreach (SkillEffectMetadata effect in effects) {
                foreach (SkillEffectMetadata.Skill skill in effect.Skills) {
                    if (effect.Splash != null) {
                        next.Push((true, skill.Id, skill.Level));
                    }
                    if (effect.Condition != null) {
                        next.Push((false, skill.Id, skill.Level));
                    }
                }
            }
        }
    }
}
