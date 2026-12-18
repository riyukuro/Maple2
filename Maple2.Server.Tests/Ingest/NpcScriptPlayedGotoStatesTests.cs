using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Ingest;

// The states the played client's choices go to (ScriptMapper.AddPlayedGotoStates). The ingest gives an npc's pages the
// played client's choices (PlayedClientScripts.Apply) but kept the data pack's states, so a choice could go to a state
// only the played client has. NpcScriptManager.Choices leaves such a choice out, the client does not, and the index
// the client sends then names another choice or none: KR 11000327 in Tria (state 40: 41, 42 and 43, gotoFail 45)
// closed the talk on choice 2 or 3, and 11000016's state 40 choice to 42 was left out.
[NonParallelizable]
public class NpcScriptPlayedGotoStatesTests {
    private static CinematicContent Page(params CinematicDistractor[] choices) => new("", NpcTalkButton.None, 0, choices, []);
    private static ScriptState State(int id, params CinematicContent[] pages) => new(id, ScriptStateType.Script, false, null, pages);

    [Test]
    public void AddsTheStatesAChoiceGoesTo_ThenTheirs_AndKeepsThePacks() {
        ScriptState pack40 = State(40, Page(new CinematicDistractor([41], [45]), new CinematicDistractor([42], [45])));
        ScriptState pack41 = State(41, Page());
        var states = new Dictionary<int, ScriptState> { [40] = pack40, [41] = pack41 };
        var played = new Dictionary<int, ScriptState> {
            [40] = State(40, Page()), [41] = State(41, Page(new CinematicDistractor([50], []))),
            [42] = State(42, Page(new CinematicDistractor([46], []))), [45] = State(45, Page()), [46] = State(46, Page()),
            [47] = State(47, Page()), // no choice goes to it: not added
        };

        int added = ScriptMapper.AddPlayedGotoStates(states, played);

        Assert.Multiple(() => {
            Assert.That(added, Is.EqualTo(3));
            Assert.That(states.Keys.Order(), Is.EqualTo(new[] { 40, 41, 42, 45, 46 }));
            Assert.That(states[40], Is.SameAs(pack40), "a pack state stays");
            Assert.That(states[41], Is.SameAs(pack41), "a pack state stays, so its played choices are not followed");
            Assert.That(states[42], Is.SameAs(played[42]));
        });
    }

    [Test]
    public void WithNothingMissing_AddsNothing() {
        var states = new Dictionary<int, ScriptState> { [40] = State(40, Page(new CinematicDistractor([41], [99]))), [41] = State(41, Page()) };
        Assert.That(ScriptMapper.AddPlayedGotoStates(states, new Dictionary<int, ScriptState> { [41] = State(41, Page()) }), Is.Zero);
        Assert.That(states.Keys.Order(), Is.EqualTo(new[] { 40, 41 }));
    }

    private sealed record Data(string Locale, Dictionary<int, ScriptMetadata> Scripts, Dictionary<int, HashSet<int>> PlayedKept);
    private static Data? data;

    // Needs MS2_DATA_FOLDER (with Xml.m2d) and MS2_PLAYED_CLIENT_XML: Assert.Ignore without them, so CI runs none of it.
    private static Data Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        if (string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath)) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to the played client's Xml.m2d");
        }
        if (data != null) {
            return data;
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using var played = new M2dReader(playedPath!);
            // The filter the ingest sets (Program.cs): the pack's feature table, then the played client's.
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (FeatureLevels.PlayedEnabled(played, locale, env, out int _) is { } enabled) {
                FeatureLocaleFilter.Features = enabled;
            }
            IReadOnlyList<ScriptMetadata> scripts = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), playedPath,
                language => new ScriptMapper(reader, language, played));
            // The state ids the played client keeps per npc (first <npc> row of an id): a <select>, <job> or <script>
            // that passes the filter, less a <script> with randomPick 1 and no content (talkscript.cpp:708).
            var kept = new Dictionary<int, HashSet<int>>();
            foreach (var file in played.Files.Where(file => PlayedClientScripts.IsNpcFile(file.Name)
                         && file.Name.EndsWith(ScriptMapper.PlayedNpcScriptFile, StringComparison.OrdinalIgnoreCase))) {
                foreach (XmlElement npc in played.GetXmlDocument(file).DocumentElement!.ChildNodes.OfType<XmlElement>().Where(node => node.Name == "npc")) {
                    HashSet<int> ids = npc.ChildNodes.OfType<XmlElement>()
                        .Where(node => node.Name is "select" or "job" or "script"
                                       && FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"))
                                       && !(node.Name == "script" && node.GetAttribute("randomPick") == "1" && !node.ChildNodes.OfType<XmlElement>().Any(child => child.Name == "content")))
                        .Select(node => int.Parse(node.GetAttribute("id"))).ToHashSet();
                    if (ids.Count > 0) {
                        kept.TryAdd(int.Parse(npc.GetAttribute("id")), ids);
                    }
                }
            }
            data = new Data(locale, scripts.Where(script => script.Type == ScriptType.Npc).ToDictionary(script => script.Id), kept);
            return data;
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    // Whole list: no choice of any npc script row goes (goto or gotoFail) to a state the played client keeps for that
    // npc while the row lacks it.
    [Test]
    public void EveryChoice_GoesToAStateTheRowHas_WhenThePlayedClientKeepsIt() {
        Data loaded = Load();
        var missing = new List<string>();
        int choices = 0;
        foreach ((int id, ScriptMetadata script) in loaded.Scripts.OrderBy(entry => entry.Key)) {
            HashSet<int> keptIds = loaded.PlayedKept.GetValueOrDefault(id) ?? [];
            foreach ((int stateId, ScriptState state) in script.States.OrderBy(entry => entry.Key)) {
                foreach (CinematicDistractor distractor in state.Contents.SelectMany(content => content.Distractors)) {
                    choices++;
                    foreach (int target in distractor.Goto.Concat(distractor.GotoFail).Where(target => keptIds.Contains(target) && !script.States.ContainsKey(target))) {
                        missing.Add($"npc {id} state {stateId} -> {target}");
                    }
                }
            }
        }
        TestContext.Out.WriteLine($"{loaded.Locale}: {loaded.Scripts.Count} npc scripts, {choices} choices, {missing.Count} going to a played client state the row lacks");
        Assert.That(choices, Is.Not.Zero);
        Assert.That(missing, Is.Empty, string.Join("\n", missing.Take(50)));
    }

    [Test]
    public void TheTriaNpcs_HaveTheStatesTheirChoicesGoTo() {
        Data loaded = Load();
        if (loaded.Locale != "KR") {
            Assert.Ignore("11000327 and 11000016 are checked on the KR data");
        }
        Assert.Multiple(() => {
            Assert.That(loaded.Scripts[11000327].States.Keys, Is.SupersetOf(new[] { 40, 41, 42, 43, 45 }));
            Assert.That(loaded.Scripts[11000016].States.Keys, Is.SupersetOf(new[] { 40, 42 }));
        });
    }

    // The talk on 11000327 state 40: choice 2 goes to 42 (the client shows the three choices and sends index 1).
    [Test]
    public void ChoiceTwoOf11000327_GoesToState42() {
        Data loaded = Load();
        if (loaded.Locale != "KR") {
            Assert.Ignore("11000327 is checked on the KR data");
        }
        ScriptMetadata script = loaded.Scripts[11000327];
        var test = new TestGameSession();
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>>()));
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        test.SetServerTable(new JobConditionTable(new Dictionary<int, JobConditionMetadata>()));
        GameSession session = test.Start();
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var basic = new NpcMetadataBasic(0, 0, 0, 0, 0, 0, 0, 1, 0, false, 0, 0, 0, 0, [], [], 0);
        var metadata = new NpcMetadata(11000327, "npc", "", null!, null!, basic, null!, null!, null!, null!, null!, null!, null, null!);
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", any)!.SetValue(npc, new Npc(metadata, null));
        var talk = new NpcScriptManager(session, npc, script, script.States[40], NpcTalkType.Talk);
        session.NpcScript = talk;

        Assert.That(talk.HasPick(1), Is.True, "choice 2 of state 40");
        Assert.That(talk.Continue(1), Is.True);
        Assert.That(talk.State?.Id, Is.EqualTo(42));
    }
}
