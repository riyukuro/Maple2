using M2dXmlGenerator;
using Maple2.File.IO;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Parser;
using Maple2.File.Parser.Xml.Script;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using CinematicContent = Maple2.Model.Metadata.CinematicContent;
using CinematicDistractor = Maple2.Model.Metadata.CinematicDistractor;
using CinematicEventScript = Maple2.Model.Metadata.CinematicEventScript;
using ScriptContent = Maple2.Model.Metadata.ScriptContent;

namespace Maple2.File.Ingest.Mapper;

public class ScriptMapper : TypeMapper<ScriptMetadata> {
    private readonly ScriptParser parser;
    private readonly M2dReader? playedReader;
    private readonly string language;

    public ScriptMapper(M2dReader xmlReader, string language, M2dReader? playedReader = null) {
        parser = new ScriptParser(xmlReader, language);
        this.language = language;
        this.playedReader = playedReader;
    }

    protected override IEnumerable<ScriptMetadata> Map() {
        // The played client's choices of each script content (PlayedClientScripts): a pick indexes those.
        Dictionary<PlayedClientScripts.Key, Model.Metadata.CinematicDistractor[]> played = playedReader == null ? []
            : PlayedClientScripts.Distractors(
                playedReader.Files.Where(file => PlayedClientScripts.IsNpcFile(file.Name)).Select(file => playedReader.GetXmlDocument(file)),
                playedReader.Files.Where(file => PlayedClientScripts.IsQuestFile(file.Name)).Select(file => playedReader.GetXmlDocument(file)),
                node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale")));
        int changed = 0, added = 0;
        foreach (ScriptMetadata metadata in MapAll()) {
            if (played.Count == 0) {
                yield return metadata;
                continue;
            }
            var states = new Dictionary<int, ScriptState>();
            foreach ((int stateId, ScriptState state) in metadata.States) {
                states.Add(stateId, state with {
                    Contents = PlayedClientScripts.Apply(played, metadata.Type, metadata.Id, stateId, state.Contents, ref changed),
                });
            }
            if (metadata.Type == ScriptType.Npc && playedNpcScripts.TryGetValue(metadata.Id, out ScriptMetadata? playedScript)) {
                added += AddPlayedGotoStates(states, playedScript.States);
            }
            yield return metadata with { States = states };
        }
        if (played.Count > 0) {
            Console.WriteLine($"scripts: {changed} contents take the played client's choices or pages ({played.Count} contents in its scripts)");
            Console.WriteLine($"scripts: {added} npc states only in the played client's script, added for the choices that go to them");
        }
    }

    // The played client's npc scripts as NpcScriptOf maps them (first row of an id), filled by NpcScripts.
    private readonly Dictionary<int, ScriptMetadata> playedNpcScripts = new();

    /// <summary>
    /// Adds to an npc's states the played client's states that a choice goes to (Goto or GotoFail) and the npc's
    /// states lack, then the ones those states' choices go to. The choices are the played client's
    /// (PlayedClientScripts.Apply), but the states stay the data pack's: KR 11000327 (02000001_tw_tria) state 40
    /// offers 41, 42 and 43 with gotoFail 45, and 11000016 state 40 goes to 42, while only the played client has
    /// 42, 43 and 45. NpcScriptManager.Choices leaves out a choice whose states are missing, so the server's list
    /// was shorter than the one the client shows and picking choice 2 or 3 ended the talk. A pack state stays as it is.
    /// </summary>
    /// <returns>The number of states added.</returns>
    public static int AddPlayedGotoStates(IDictionary<int, ScriptState> states, IReadOnlyDictionary<int, ScriptState> played) {
        int added = 0;
        var pending = new Queue<ScriptState>(states.Values);
        while (pending.Count > 0) {
            ScriptState state = pending.Dequeue();
            foreach (CinematicContent content in state.Contents) {
                foreach (CinematicDistractor distractor in content.Distractors) {
                    foreach (int id in distractor.Goto.Concat(distractor.GotoFail)) {
                        if (states.ContainsKey(id) || !played.TryGetValue(id, out ScriptState? playedState)) {
                            continue;
                        }
                        // Only a plain talk state: a job, select or randomPick state would change which state
                        // NpcTalkUtil.GetInitialScriptType opens the talk with.
                        if (!IsPlainTalkState(playedState)) {
                            continue;
                        }
                        states.Add(id, playedState);
                        pending.Enqueue(playedState);
                        added++;
                    }
                }
            }
        }
        return added;
    }

    /// <summary>A &lt;script&gt; state without randomPick: what <see cref="AddPlayedGotoStates"/> may add.</summary>
    public static bool IsPlainTalkState(ScriptState state) => state.Type == ScriptStateType.Script && !state.Pick;

    private IEnumerable<ScriptMetadata> MapAll() {
        foreach ((int _, ScriptMetadata metadata) in NpcScripts()) {
            yield return metadata;
        }

        foreach ((int id, QuestScript script) in QuestScripts()) {
            var states = new Dictionary<int, ScriptState>();
            foreach (QuestTalkScript talk in script.script) {
                states.Add(talk.id, new ScriptState(
                    Id: talk.id,
                    Type: ScriptStateType.Quest,
                    Pick: talk.randomPick,
                    JobCondition: (JobCode) talk.jobCondition,
                    Contents: ParseCinematicContents(talk.content)));
            }
            if (states.Count == 0) {
                continue;
            }

            yield return new ScriptMetadata(Id: id, Type: ScriptType.Quest, States: states);
        }
    }

    // An npc's script states as the client keeps them; null when it keeps none. played: a played client script, whose
    // <script> with randomPick 1 and no content the client does not keep (DroppedByClient).
    private static ScriptMetadata? NpcScriptOf(int id, NpcScript script, bool played) {
        var states = new Dictionary<int, ScriptState>();
        if (script.job != null) {
            states.Add(script.job.id, new ScriptState(
                Id: script.job.id,
                Type: ScriptStateType.Job,
                Pick: script.job.randomPick,
                JobCondition: null,
                Contents: ParseCinematicContents(script.job.content)));
        }
        foreach (TalkScript select in script.select) {
            states.Add(select.id, new ScriptState(
                Id: select.id,
                Type: ScriptStateType.Select,
                Pick: select.randomPick,
                JobCondition: null,
                Contents: ParseCinematicContents(select.content)));
        }
        foreach (ConditionTalkScript select in script.script) {
            if (played && DroppedByClient(select)) {
                continue;
            }
            states.Add(select.id, new ScriptState(
                Id: select.id,
                Type: ScriptStateType.Script,
                Pick: select.randomPick,
                JobCondition: null,
                Contents: ParseCinematicContents(select.content),
                GotoConditionTalkIds: select.gotoConditionTalkID ?? []));
        }
        return states.Count == 0 ? null : new ScriptMetadata(Id: id, Type: ScriptType.Npc, States: states);
    }

    // The data pack's npc scripts, then the played client's (script/npc/npcscript_final.xml) for the npcs the pack gives
    // no script states for: an npc only the played client scripts (KR 11004865, the talk of main quest 10003456) answers its
    // talk with Close without one. NpcScriptNew is an NpcScript, so its states map as the pack's do, through the same
    // feature and locale test. The client drops a <script> with randomPick 1 and no content (LoadNpcTalks,
    // commonfiles/talkscript.cpp:708; PlayedClientScripts): such a state is left out of a played script here.
    private IEnumerable<(int Id, ScriptMetadata Script)> NpcScripts() {
        M2dReader? played = playedReader;
        PackReads.NoteNames(played, "script");
        bool hasPlayed = played != null && played.Files.Any(file => PlayedClientScripts.IsNpcFile(file.Name)
                                                                    && file.Name.EndsWith(PlayedNpcScriptFile, StringComparison.OrdinalIgnoreCase));
        int added = 0;
        List<(int Id, ScriptMetadata? Script)>? playedScripts = hasPlayed
            ? new ScriptParser(played!, language).ParseNpcNew().Select(entry => (entry.Item1, NpcScriptOf(entry.Item1, entry.Item2, true))).ToList()
            : null;
        playedNpcScripts.Clear();
        foreach ((int Id, ScriptMetadata? Script) entry in playedScripts ?? []) {
            if (entry.Script != null) {
                playedNpcScripts.TryAdd(entry.Id, entry.Script);
            }
        }
        // An npc the pack lists with no state that passes the filter gets no row from the pack, so the played script fills it.
        foreach ((int Id, ScriptMetadata? Script) script in PackThenPlayedScripts(
                     parser.ParseNpc().Select(entry => (entry.Item1, NpcScriptOf(entry.Item1, entry.Item2, false))).Where(entry => entry.Item2 != null),
                     playedScripts?.Where(entry => entry.Item2 != null), () => added++)) {
            yield return (script.Id, script.Script!);
        }
        if (hasPlayed) {
            Console.WriteLine($"scripts: {added} npc scripts only in the played client's scripts, read from them");
        }
    }

    public const string PlayedNpcScriptFile = "npcscript_final.xml";

    // A <script> the client does not keep (randomPick 1 and no content).
    public static bool DroppedByClient(ConditionTalkScript talk) => talk.randomPick && (talk.content == null || talk.content.Count == 0);

    // The data pack's quest scripts, then the played client's (script/quest/questscript_final.xml) for the quests
    // the pack has no script for: the quests only the played client has (QuestMapper.PlayedQuests) talk through them.
    private IEnumerable<(int Id, QuestScript Script)> QuestScripts() {
        M2dReader? played = playedReader;
        PackReads.NoteNames(played, "script");
        bool hasPlayed = played != null && played.Files.Any(file => PlayedClientScripts.IsQuestFile(file.Name)
                                                                    && file.Name.EndsWith(PlayedQuestScriptFile, StringComparison.OrdinalIgnoreCase));
        int added = 0;
        foreach ((int Id, QuestScript Script) script in PackThenPlayedScripts(parser.ParseQuest(),
                     hasPlayed ? new ScriptParser(played!, language).ParseQuestNew() : null, () => added++)) {
            yield return script;
        }
        if (hasPlayed) {
            Console.WriteLine($"scripts: {added} quest scripts only in the played client's scripts, read from them");
        }
    }

    public const string PlayedQuestScriptFile = "questscript_final.xml";

    // The pack's scripts, then the played ones whose npc or quest the pack has none for (each id once).
    public static IEnumerable<(int Id, T Script)> PackThenPlayedScripts<T>(IEnumerable<(int Id, T Script)> pack,
            IEnumerable<(int Id, T Script)>? played, Action? playedOnly = null) {
        var ids = new HashSet<int>();
        foreach ((int Id, T Script) script in pack) {
            ids.Add(script.Id);
            yield return script;
        }
        if (played == null) {
            yield break;
        }
        foreach ((int Id, T Script) script in played) {
            if (ids.Add(script.Id)) {
                playedOnly?.Invoke();
                yield return script;
            }
        }
    }

    private static CinematicContent[] ParseCinematicContents(IList<Parser.Xml.Script.CinematicContent> contents) {
        var result = new List<CinematicContent>();
        foreach (Parser.Xml.Script.CinematicContent content in contents) {
            var distractors = new List<CinematicDistractor>();
            foreach (Parser.Xml.Script.CinematicDistractor distractor in content.distractor) {
                distractors.Add(new CinematicDistractor(Goto: distractor.@goto, GotoFail: distractor.gotoFail));
            }

            var events = new List<CinematicEventScript>();
            foreach (Parser.Xml.Script.CinematicEventScript @event in content.@event) {
                var eventContents = new List<ScriptContent>();
                foreach (Parser.Xml.Script.ScriptContent eventContent in @event.content) {
                    eventContents.Add(new ScriptContent(
                        Text: eventContent.text,
                        VoiceId: eventContent.voiceID,
                        Illustration: eventContent.illust));
                }
                events.Add(new CinematicEventScript(@event.id, eventContents.ToArray()));
            }

            result.Add(new CinematicContent(
                Text: content.text,
                ButtonType: (NpcTalkButton) content.buttonSet,
                FunctionId: content.functionID,
                Distractors: distractors.ToArray(),
                Events: events.ToArray()));
        }

        return result.ToArray();
    }
}
