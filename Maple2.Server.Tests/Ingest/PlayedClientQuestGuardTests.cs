using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// MS2_PLAYED_CLIENT_XML: the quests the ingest leaves out because the played client lacks the maps they need.
public class PlayedClientQuestGuardTests {
    private const int Lacking = 900001;
    private const int Loadable = 900002;

    private static bool Lacks(int mapId) => mapId == Lacking;

    private static PlayedClientQuestGuard.Quest Quest(int id, int start = 0, int complete = 0, int[]? require = null, int[]? selectable = null, int[]? moves = null) {
        return new PlayedClientQuestGuard.Quest(id, start, complete, require ?? [], selectable ?? [], moves ?? []);
    }

    private static readonly Dictionary<int, HashSet<int>> NpcMaps = new() {
        { 11000001, [Lacking] },
        { 11000002, [Loadable] },
        { 11000003, [Lacking, Loadable] },
    };

    [Test]
    public void Npc_OnlyOnLackingMaps_IsLeftOut() {
        Dictionary<int, string> dropped = PlayedClientQuestGuard.LeftOut([
            Quest(1, start: 11000002, complete: 11000001),
            Quest(2, start: 11000001, complete: 11000002),
            Quest(3, start: 11000002, complete: 11000002),
            // One placement on a loadable map is enough.
            Quest(4, start: 11000003, complete: 11000003),
            // An npc with no known placement does not count against the quest.
            Quest(5, start: 11009999, complete: 11009999),
        ], NpcMaps, Lacks);

        Assert.That(dropped.Keys.Order(), Is.EqualTo(new[] { 1, 2 }));
        Assert.That(dropped[1], Does.Contain("complete npc 11000001"));
        Assert.That(dropped[2], Does.Contain("start npc 11000001"));
    }

    [Test]
    public void ScriptMove_ToLackingMap_IsLeftOut() {
        Dictionary<int, string> dropped = PlayedClientQuestGuard.LeftOut([
            Quest(1, moves: [Loadable, Lacking]),
            Quest(2, moves: [Loadable]),
        ], NpcMaps, Lacks);

        Assert.That(dropped.Keys, Is.EqualTo(new[] { 1 }));
        Assert.That(dropped[1], Does.Contain(Lacking.ToString()));
    }

    // A chain stops at the last quest the client can play: every quest after a left-out one is left out too, in any
    // order of the input.
    [Test]
    public void RequiredQuest_LeftOut_LeavesTheChainOut() {
        Dictionary<int, string> dropped = PlayedClientQuestGuard.LeftOut([
            Quest(5, require: [4]),
            Quest(4, require: [3]),
            Quest(3, require: [2], moves: [Lacking]),
            Quest(2, require: [1]),
            Quest(1),
            Quest(6, require: [2]),
        ], NpcMaps, Lacks);

        Assert.That(dropped.Keys.Order(), Is.EqualTo(new[] { 3, 4, 5 }));
        Assert.That(dropped[5], Does.Contain("requires quest 4"));
    }

    [Test]
    public void SelectableQuests_LeftOutOnlyWhenEveryOneIs() {
        Dictionary<int, string> dropped = PlayedClientQuestGuard.LeftOut([
            Quest(1, moves: [Lacking]),
            Quest(2, moves: [Lacking]),
            Quest(3),
            Quest(4, selectable: [1, 2]),
            Quest(5, selectable: [1, 3]),
        ], NpcMaps, Lacks);

        Assert.That(dropped.Keys.Order(), Is.EqualTo(new[] { 1, 2, 4 }));
    }

    [Test]
    public void NothingLacking_NothingLeftOut() {
        Dictionary<int, string> dropped = PlayedClientQuestGuard.LeftOut([
            Quest(1, start: 11000001, complete: 11000001, moves: [Lacking]),
            Quest(2, require: [1]),
        ], NpcMaps, _ => false);

        Assert.That(dropped, Is.Empty);
    }

    // The guard maps each npc to the maps whose xblock places it (several maps can share one xblock) and each quest to
    // the maps its own script functions move to; npc script functions do not count.
    [Test]
    public void Guard_CollectsNpcMapsAndQuestMoves() {
        MapEntity Spawn(string xblock, params int[] npcIds) => new(xblock, Guid.NewGuid(), "spawn") {
            Block = new SpawnPointNPC("e", 1, Vector3.Zero, Vector3.Zero, true, true, 0f,
                npcIds.Select(id => new SpawnPointNPCListEntry(id, 1)).ToList(), 0, null),
        };
        ServerTableMetadata functions = new() {
            Name = "scriptfunction",
            Table = new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>> {
                { 50000001, new() { { 100, new() { { 1, Function(50000001, ScriptType.Quest, Lacking) }, { 2, Function(50000001, ScriptType.Quest, 0) } } } } },
                { 11000001, new() { { 100, new() { { 1, Function(11000001, ScriptType.Npc, Loadable) } } } } },
            }),
        };

        QuestMapper.PlayedClientGuard guard = QuestMapper.PlayedClientGuard.From(
            [(Lacking, "900001_qd", true), (Loadable, "900002_qd", false), (900003, "900002_qd", false)],
            [Spawn("900001_QD", 11000001), Spawn("900002_qd", 11000002, 11000001), Spawn("unknown_qd", 11000004)],
            [functions]);

        Assert.That(guard.NpcMaps[11000001].Order(), Is.EqualTo(new[] { Lacking, Loadable, 900003 }));
        Assert.That(guard.NpcMaps[11000002].Order(), Is.EqualTo(new[] { Loadable, 900003 }));
        Assert.That(guard.NpcMaps.ContainsKey(11000004), Is.False);
        Assert.That(guard.MoveMaps.Keys, Is.EqualTo(new[] { 50000001 }));
        Assert.That(guard.MoveMaps[50000001], Is.EqualTo(new[] { Lacking }));
    }

    // A map the ingest built none of is lacking as well as a marked one: the server has nothing to send the player to.
    [Test]
    public void Guard_MarkedOrUnbuiltMap_Lacks() {
        QuestMapper.PlayedClientGuard guard = QuestMapper.PlayedClientGuard.From(
            [(Lacking, "900001_qd", true), (Loadable, "900002_qd", false)], [], []);

        Assert.That(guard.Lacks(Lacking), Is.True);
        Assert.That(guard.Lacks(Loadable), Is.False);
        Assert.That(guard.Lacks(900009), Is.True);
    }

    // The guard judges a quest by the npcs and requires it is given (the played client's quest table where it has the
    // quest): a quest whose file names a lacking npc but whose table row names a loadable one stays.
    [Test]
    public void Guard_LeftOut_UsesTheGivenNpcsAndRequires() {
        QuestMapper.PlayedClientGuard guard = new(NpcMaps.ToDictionary(pair => pair.Key, pair => pair.Value),
            new Dictionary<int, HashSet<int>> { { 1, [Lacking] } }, Lacks);

        Dictionary<int, string> leftOut = guard.LeftOut([
            (1, 0, 0, [], []),
            (2, 11000002, 11000002, [1], []),
            (3, 11000002, 11000002, [], []),
            (4, 11000001, 11000002, [], []),
        ]);

        Assert.That(leftOut.Keys.Order(), Is.EqualTo(new[] { 1, 2, 4 }));
        Assert.That(leftOut[1], Does.Contain(Lacking.ToString()));
    }

    private static ScriptFunctionMetadata Function(int id, ScriptType type, int moveMapId) {
        return new ScriptFunctionMetadata(id, 100, type, 1, false, 0, "", "", "", moveMapId, 0, "", "",
            new List<ItemComponent>(), new List<ItemComponent>(), 0, "", "", "", 0, 0, 0, 0, false);
    }
    // The KR chapters 4085 to 4087 on the older client's pack: 50001750 moves the player to 52020033, a row that pack
    // leaves empty, so the chapter is left out up to 50001797 and 60200000 after it; chapter 4088 (50100000, level 60
    // only, its npc on a map the client has) is still offered.
    [Test]
    public void Guard_ChapterAfterAMissingMap_IsLeftOut_NextChapterStays() {
        const int emptyRow = 52020033;
        const int open = 2000100;
        QuestMapper.PlayedClientGuard guard = QuestMapper.PlayedClientGuard.From(
            [(open, "02000100_xb", false), (emptyRow, "52020033_xb", true)],
            [],
            [new ServerTableMetadata {
                Name = "scriptfunction",
                Table = new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>> {
                    { 50001750, new() { { 100, new() { { 1, Function(50001750, ScriptType.Quest, emptyRow) } } } } },
                }),
            }]);

        Dictionary<int, string> leftOut = guard.LeftOut([
            (50001750, 0, 0, [], []),
            (50001751, 0, 0, [50001750], []),
            (50001797, 0, 0, [50001751], []),
            (60200000, 0, 0, [50001797], []),
            (50100000, 11004097, 11004097, [], []),
        ]);

        Assert.That(leftOut.Keys.Order(), Is.EqualTo(new[] { 50001750, 50001751, 50001797, 60200000 }));
        Assert.That(leftOut[60200000], Does.Contain("50001797"));
        Assert.That(leftOut.ContainsKey(50100000), Is.False);
    }
}
