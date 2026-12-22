using System.Numerics;
using Maple2.File.IO;
using Maple2.Model.Metadata;
using static Maple2.Model.Metadata.AiMetadata;

namespace Maple2.File.Ingest.Helpers;

// The battle AI of the npcs, built by the fork instead of read from the server pack's AI files (MS2_REBUILT_TABLES
// npcAi and npcAiNamed). A tree comes from what the client's data says of the npc (its skills, their probs, reach and
// motions, whether it can run) and, for the npcs of recorded fights, from how they cast there (NpcBattlePatterns).
//
// The general tree picks a skill, runs at the target for up to 4 s until it is in the skill's reach, casts, and stands
// for a moment. A target it did not reach is not cast at: it stands and picks again. The constants below are the medians
// of recorded KMS mobs (capture) unless marked otherwise.
//
// Not in a rebuilt tree, because neither the client's data nor the packets say when they happen: summons, buffs, speech,
// trigger values, teleports, minimum health and what a wild pet does while it is being tamed.
public sealed class RebuiltNpcAi {
    public const string Folder = "Rebuilt/";
    public const string PetBattlePath = "Pet/AI_DefaultPetBattle.xml";
    private const string DefaultNewPath = "AI_DefaultNew.xml";
    // The ai table's key is a varchar(255).
    public const int MaxName = 255;

    // A recorded run ends after 4.1 to 4.25 s when the target was not reached; the next cast then comes in 8 of 100, against 40 of
    // 100 after a shorter run.
    public const int RunLimit = 4000;
    // The stand from the end of a cast to the start of the next, by the skill's place in the npc's list; past the third the
    // first's value (choice). The medians of 17,497 recorded casts (KMS and GMS2 retail runs) with nothing but the stand up
    // to the next one: 1.11, 0.51 and 1.08 s. No group of level, race or skill count has a pace of its own.
    private static readonly int[] RestByIndex = [1100, 500, 1100];
    // The stand of an npc that has nothing to cast, or did not reach its target (choice).
    public const int IdleRest = 1000;
    // The share of an npc's two skills when its row has no probs. With three or more they are even.
    private static readonly int[] TwoSkills = [70, 30];

    private readonly bool unnamed;
    private readonly bool named;
    private readonly IReadOnlyDictionary<int, NpcBattlePatterns.Pattern> patterns;
    private readonly IReadOnlyDictionary<(int Id, short Level), NpcSkillShape> skills;
    private readonly SortedDictionary<string, AiMetadata> trees = new(StringComparer.Ordinal);
    private bool applied;

    public record Counts {
        public int General;
        public int Recorded;
        public int Twins;
        public int NoSkill;
    }

    public Counts Count { get; } = new();

    // Unnamed: the npcs that name no AI file of their own (they run the pack's default); named: the ones that do.
    public RebuiltNpcAi(bool unnamed, bool named, IReadOnlyDictionary<int, NpcBattlePatterns.Pattern> patterns,
                        IReadOnlyDictionary<(int Id, short Level), NpcSkillShape> skills) {
        this.unnamed = unnamed;
        this.named = named;
        this.patterns = patterns;
        this.skills = skills;
        if (named) {
            Add(DefaultTree(Constant.PetFieldAiPath));
            Add(DefaultTree(PetBattlePath));
        }
        if (unnamed && named) {
            Add(DefaultTree(Constant.DefaultAiPath));
        }
    }

    // The rebuilt AI of the tables that are on, null with neither.
    public static RebuiltNpcAi? Create(RebuiltTables tables, M2dReader xmlReader, string language, M2dReader? playedReader) {
        bool unnamed = tables.Has(RebuiltTables.NpcAi), named = tables.Has(RebuiltTables.NpcAiNamed);
        return unnamed || named
            ? new RebuiltNpcAi(unnamed, named, NpcBattlePatterns.Read(), NpcSkillShape.Read(xmlReader, language, playedReader))
            : null;
    }

    public bool Named => named;
    // Nothing is left to read from the pack.
    public bool Complete => unnamed && named;

    // The trees the npcs name, once the npcs went through Apply (the npc ingest runs before the AI ingest).
    public IReadOnlyDictionary<string, AiMetadata> Trees =>
        applied ? trees : throw new InvalidOperationException("the npcs have to be mapped before their AI");

    // The npcs with their rebuilt AI. An npc without an AI stays without one.
    public IReadOnlyList<NpcMetadata> Apply(IReadOnlyList<NpcMetadata> npcs) {
        applied = true;
        // The recorded npcs by skill list and AI file: another npc with both the same is the same monster at another level
        // or place, and fights as the one with the most recorded casts (derived).
        Dictionary<string, NpcMetadata> recorded = npcs.Where(npc => named && patterns.ContainsKey(npc.Id) && IsNamed(npc))
            .GroupBy(Kin).ToDictionary(group => group.Key, group => group.OrderByDescending(npc => patterns[npc.Id].Casts).ThenBy(npc => npc.Id).First());
        return npcs.Select(npc => Rebuild(npc, recorded)).ToList();
    }

    private static bool IsNamed(NpcMetadata npc) => npc.AiPath is not ("" or DefaultNewPath or Constant.DefaultAiPath);

    private static string Kin(NpcMetadata npc) => $"{npc.AiPath}|{string.Join(',', npc.Skill.Entries.Select(entry => entry.Id))}";

    private NpcMetadata Rebuild(NpcMetadata npc, Dictionary<string, NpcMetadata> recorded) {
        if (string.IsNullOrEmpty(npc.AiPath) || !(IsNamed(npc) ? named : unnamed)) {
            return npc;
        }
        AiMetadata? tree = null;
        if (IsNamed(npc)) {
            if (patterns.TryGetValue(npc.Id, out NpcBattlePatterns.Pattern? pattern)) {
                tree = PatternTree(npc, npc, pattern);
                Count.Recorded += tree != null ? 1 : 0;
            } else if (npc.Skill.Entries.Length > 0 && recorded.TryGetValue(Kin(npc), out NpcMetadata? twin)) {
                tree = PatternTree(npc, twin, patterns[twin.Id]);
                Count.Twins += tree != null ? 1 : 0;
            }
        }
        if (tree == null) {
            tree = GeneralTree(npc);
            Count.General++;
        }
        Add(tree);
        // The pace is the stands in the tree. The row's coolDown is the server pack's only, and retail does not wait it out:
        // of 2325 recorded casts it would have held back the next one, 2176 were followed by one sooner (capture).
        return npc with { AiPath = tree.Name, Skill = npc.Skill with { Cooldown = 0 } };
    }

    private void Add(AiMetadata tree) => trees[tree.Name] = tree;

    private NpcSkillShape? Shape(NpcMetadata npc, int index) {
        NpcMetadataSkill.Entry entry = npc.Skill.Entries[index];
        return skills.GetValueOrDefault((entry.Id, entry.Level));
    }

    private static bool CanRun(NpcMetadata npc) => npc.Action.RunSpeed > 0;

    // The skills the npc picks from and their weights, by index: the client's probs, else the general shares. A skill the
    // server has no data for is left out, and so is, without probs, one whose motion is an idle one when there is another
    // skill (15 of 23 recorded ones were never cast).
    private (int Index, int Weight)[] Shares(NpcMetadata npc) {
        int[] present = Enumerable.Range(0, npc.Skill.Entries.Length).Where(index => Shape(npc, index) != null).ToArray();
        (int, int)[] probs = present.Where(index => npc.Skill.Entries[index].Prob > 0).Select(index => (index, npc.Skill.Entries[index].Prob)).ToArray();
        if (probs.Length > 0) {
            return probs;
        }
        int[] active = present.Where(index => !Shape(npc, index)!.Sequence.Contains("Idle", StringComparison.OrdinalIgnoreCase)).ToArray();
        int[] picked = active.Length > 0 ? active : present;
        return picked.Select((index, i) => (index, picked.Length == 1 ? 100 : picked.Length == 2 ? TwoSkills[i] : 10)).ToArray();
    }

    // Npcs with the same shares, reaches and legs have the same tree; its name says them: Rebuilt/Skill1x70_2x30s.xml is
    // skill 1 at 70 and skill 2 at 30 without a reach. A name too long for the ai table's key is the npc's own instead.
    private AiMetadata GeneralTree(NpcMetadata npc) {
        (int Index, int Weight)[] shares = Shares(npc);
        if (shares.Length == 0) {
            Count.NoSkill++;
            return Tree($"{Folder}None.xml", new Names().Stand(IdleRest));
        }
        bool runs = CanRun(npc);
        string name = $"{Folder}Skill{string.Join('_', shares.Select(share => $"{share.Index + 1}x{share.Weight}{(Shape(npc, share.Index)!.HasReach ? "" : "s")}"))}{(runs ? "" : "_Stays")}.xml";
        if (name.Length > MaxName) {
            name = $"{Folder}Npc{npc.Id}.xml";
        }
        var names = new Names();
        return Tree(name, Select(names, shares.Select(share =>
            (names.Move([(share.Index + 1, Shape(npc, share.Index)!.HasReach)], runs, 0, Rest(share.Index)), share.Weight)).ToArray()));
    }

    private static int Rest(int index) => index < RestByIndex.Length ? RestByIndex[index] : RestByIndex[0];

    // The recorded moves of source for npc, whose skill list has the same ids in the same places; null when the npc has
    // none of their skills.
    private AiMetadata? PatternTree(NpcMetadata npc, NpcMetadata source, NpcBattlePatterns.Pattern pattern) {
        var names = new Names();
        bool runs = CanRun(npc) && !pattern.Stays;
        var moves = new List<(NpcBattlePatterns.Move Move, int[] Indexes)>();
        foreach (NpcBattlePatterns.Move move in pattern.Moves) {
            int[] indexes = move.Skills.Select(skill => IndexOf(source, skill.Id, skill.Level)).ToArray();
            if (indexes.All(index => index >= 0 && Shape(npc, index) != null)) {
                moves.Add((move, indexes));
            }
        }
        if (moves.Count == 0) {
            return null;
        }

        // The health phases: between two neighbouring bounds of any window the same moves are open.
        int[] bounds = moves.SelectMany(move => new[] { move.Move.MaxHp, move.Move.MinHp }).Append(0).Append(100).Distinct().Order().ToArray();
        var phases = new List<(int Top, (NpcBattlePatterns.Move Move, int[] Indexes)[] Moves)>();
        for (int i = 1; i < bounds.Length; i++) {
            phases.Add((bounds[i], moves.Where(move => move.Move.MaxHp >= bounds[i] && move.Move.MinHp <= bounds[i - 1]).ToArray()));
        }
        // A phase with no recorded cast goes on as the one above it, the top one as the one below (choice).
        for (int i = phases.Count - 2; i >= 0; i--) {
            if (phases[i].Moves.Length == 0) phases[i] = (phases[i].Top, phases[i + 1].Moves);
        }
        for (int i = 1; i < phases.Count; i++) {
            if (phases[i].Moves.Length == 0) phases[i] = (phases[i].Top, phases[i - 1].Moves);
        }

        Entry[] selects = phases.Select(phase => (Entry) Select(names, phase.Moves.Select(move => (names.Move(
            move.Indexes.Select(index => (index + 1, Shape(npc, index)!.HasReach)).ToArray(), runs, move.Move.Link,
            move.Move.Rest ?? Rest(move.Indexes[^1])), move.Move.Weight)).ToArray())).ToArray();
        string name = $"{Folder}Npc{npc.Id}.xml";
        if (selects.Length == 1) {
            return Tree(name, selects[0]);
        }
        Condition[] conditions = phases.Select((phase, i) => i < phases.Count - 1
            ? (Condition) new HpLessCondition(names.Next("hpLess"), [selects[i]], phase.Top)
            : new TrueCondition(names.Next("true"), [selects[i]])).ToArray();
        return Tree(name, new ConditionsNode(names.Next("phases"), [], conditions, 0, 0, false));
    }

    // The place of a recorded skill in the npc's list: at that level, else at another (a row of another client version).
    private static int IndexOf(NpcMetadata npc, int id, short level) {
        int exact = Array.FindIndex(npc.Skill.Entries, entry => entry.Id == id && entry.Level == level);
        return exact >= 0 ? exact : Array.FindIndex(npc.Skill.Entries, entry => entry.Id == id);
    }

    // For an npc no tree was made for: the npc's probs over its first three skills, else the first skill. A skill past
    // the npc's list has no prob, so it is never picked.
    private static AiMetadata DefaultTree(string name) {
        var names = new Names();
        Entry[] moves = Enumerable.Range(0, RestByIndex.Length).Select(index => names.Move([(index + 1, true)], true, 0, Rest(index))).ToArray();
        return Tree(name, new SelectNode(names.Next("select"), moves, [100, 0, 0], true));
    }

    private static AiMetadata Tree(string name, Entry battle) => new(name, [], [battle], [], []);

    private static Entry Select(Names names, (Entry Move, int Weight)[] moves) => moves.Length == 1
        ? moves[0].Move
        : new SelectNode(names.Next("select"), moves.Select(move => move.Move).ToArray(), moves.Select(move => move.Weight).ToArray(), false);

    // The nodes of one tree. Each has its own number in its name: the Game server keeps a node's cooltime by its name.
    private sealed class Names {
        private int count;

        public string Next(string kind) => $"{kind}{++count}";

        public StandbyNode Stand(int time) => new(Next("standby"), [], time, 0, "", Vector3.Zero, 1, 0, 0, false);

        // Run into the first skill's reach, then the casts with the stands between and after them. Skills: the place in
        // the npc's list from 1, and whether it has a reach.
        public Entry Move((int Index, bool HasReach)[] skills, bool runs, int link, int rest) {
            var after = new List<Entry>();
            for (int i = 1; i < skills.Length; i++) {
                if (link > 0) {
                    after.Add(Stand(link));
                }
                after.Add(Cast(skills[i].Index, []));
            }
            if (rest > 0) {
                after.Add(Stand(rest));
            }
            Entry cast = Cast(skills[0].Index, after.ToArray());
            if (!skills[0].HasReach) {
                return cast;
            }
            var inReach = new ConditionsNode(Next("reach"), [], [
                new SkillRangeCondition(Next("skillRange"), [cast], skills[0].Index, 0, false),
                new TrueCondition(Next("true"), [Stand(IdleRest)]),
            ], 0, 0, false);
            return runs ? new TraceNode(Next("trace"), [inReach], RunLimit, skills[0].Index, "", 0, 0, 0, 0, false) : inReach;
        }

        private SkillNode Cast(int index, Entry[] after) =>
            new(Next("skill"), after, index, 0, 100, false, Vector3.Zero, 1, 0, 0, 0, 0, false);
    }
}
