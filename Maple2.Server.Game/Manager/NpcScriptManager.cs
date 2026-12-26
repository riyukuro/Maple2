using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Database.Extensions;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.Extensions;
using Serilog;

namespace Maple2.Server.Game.Manager;

public sealed class NpcScriptManager {
    private readonly GameSession session;

    public readonly FieldNpc? Npc;
    // Where the player opened this talk; null for a talk the server started (a trigger's), which has no reach.
    public NpcPlace? Place;
    private readonly ScriptMetadata? metadata;
    private readonly Dictionary<int, ScriptConditionMetadata>? scriptConditions;
    public SortedDictionary<int, QuestMetadata> Quests = new();
    public JobConditionMetadata? JobCondition;

    public NpcTalkType TalkType;
    public NpcTalkButton Button;

    // The enchant dialog's lines (the npc script's enchant master state). A talk with a field npc (NpcTalk 4) reads them
    // from that npc's script on its first enchant event.
    private CinematicEventScript[] eventScripts = [];

    // The salary the entered page's function asks for was not paid (MaidFunction): the page is not shown.
    private bool maidPayRefused;

    public ScriptState? State { get; set; }
    public int Index { get; private set; } = 0;
    private readonly ILogger logger = Log.Logger.ForContext<NpcScriptManager>();

    public NpcScriptManager(GameSession session, FieldNpc? npc, ScriptMetadata? metadata, ScriptState? state, NpcTalkType talkType,
                            SortedDictionary<int, QuestMetadata>? talkableQuests = null) {
        this.session = session;
        // A new talk offers no roulette until it opens one (BonusGameHandler.HandleLoad).
        session.BonusGameOffered = 0;
        session.TreasureMapFree = false;
        session.BeautyNpcOffered = 0;
        Npc = npc;
        this.metadata = metadata;
        TalkType = talkType;
        State = state;

        if (Npc != null) {
            // The script's own conditions: a quest script's are under its quest id (questScriptCondition), an npc
            // script's under the npc id (npcScriptCondition); the ingest puts both in one table.
            if (session.ServerTableMetadata.ScriptConditionTable.Entries.TryGetValue(metadata?.Id ?? Npc.Value.Id, out Dictionary<int, ScriptConditionMetadata>? scriptConditionMetadata)) {
                scriptConditions = scriptConditionMetadata;
            }
            if (talkType.HasFlag(NpcTalkType.Quest)) {
                Quests = talkableQuests ?? NpcTalkUtil.TalkableQuests(session, Npc.Value.Id);
            }

            if (state?.Type == ScriptStateType.Job) {
                JobCondition = session.ServerTableMetadata.JobConditionTable.Entries.GetValueOrDefault(Npc.Value.Id);
            }
        }
    }

    /// <summary>
    /// Used for Event Scripts
    /// </summary>
    public NpcScriptManager(GameSession session, CinematicEventScript[] eventScripts) {
        this.session = session;
        session.BonusGameOffered = 0;
        session.TreasureMapFree = false;
        session.BeautyNpcOffered = 0;
        this.eventScripts = eventScripts;
    }

    public bool BeginNpcTalk() {
        if (State == null || Npc == null) {
            session.Send(NpcTalkPacket.Close());
            Npc?.StopTalk();
            return false;
        }
        var dialogue = new NpcDialogue(State.Id, 0, GetButton());

        if (TalkType.HasFlag(NpcTalkType.Quest)) {
            session.Send(QuestPacket.Talk(Npc, Quests.Values));
        }

        session.Send(NpcTalkPacket.Respond(Npc, TalkType, dialogue));
        Npc.Talk();
        TalkReached();
        ProcessScriptFunction();

        return true;
    }

    public bool BeginQuest() {
        TalkType = NpcTalkType.Quest;
        return QuestRespond();
    }

    // The start talk of an alliance mission accepted in the alliance window (NpcTalk 8, mode 0): the quest script's
    // first start state (100 to 199) whatever the quest's held state, as the window offers only quests that can start.
    // The reply is NpcTalk 8, which the client reads like Continue but shows in the talk scene (ReloadScript); the
    // talk's accept button sends Quest 2, which starts the quest.
    public bool BeginAllianceQuest() {
        TalkType = NpcTalkType.Quest;
        int stateId = metadata?.States.Keys.Where(id => id is >= 100 and < 200).DefaultIfEmpty().Min() ?? 0;
        if (stateId == 0 || !metadata!.States.TryGetValue(stateId, out ScriptState? state)) {
            return false;
        }
        State = state;
        Index = 0;
        Button = GetButton();

        var dialogue = new NpcDialogue(State.Id, Index, Button);
        session.Send(NpcTalkPacket.AllianceQuestTalk(TalkType, dialogue, metadata.Id));
        // The first page's enter function, as a talk's first page (BeginNpcTalk) and every later page (Continue).
        ProcessScriptFunction();
        return true;
    }

    private bool QuestRespond() {
        State = GetQuestScriptState(metadata);
        if (State == null || State.Id == 0) {
            session.Send(NpcTalkPacket.Close());
            Npc?.StopTalk();
            return false;
        }
        Button = GetButton();

        var dialogue = new NpcDialogue(State.Id, Index, Button);
        session.Send(NpcTalkPacket.Continue(TalkType, dialogue, metadata!.Id));
        ProcessScriptFunction();
        return true;
    }

    public bool EnterDialog() {
        // Basic shops are treated slightly different
        if (Npc?.Value.Metadata.Basic.Kind is 1 or > 10 and < 20) {
            TalkType = NpcTalkType.Talk;
            State = null;
            Button = GetButton();
            return false;
        }
        // The alliance npcs (kinds 100 to 108) open their own window (CNpc::GetTalkUiId 0x4f50): a Dialog answer with
        // no script finds no job talk on the client (UITalkManager::FindTalkScript, flag 1) and opens the window
        // (ShowCurrentPage, client/ms2/uitalkcinematic.cpp:1657). Their pick script is the select list's Talk entry.
        if (Npc?.Value.Metadata.Basic.Kind is >= 100 and <= 108) {
            TalkType = NpcTalkType.Dialog;
            State = null;
            Button = GetButton();
            return false;
        }

        return EnterTalk();
    }

    public bool EnterTalk() {
        if (Npc == null) {
            return false;
        }
        ScriptState? scriptState = NpcTalkUtil.GetInitialScriptType(session, ScriptStateType.Script, metadata, Npc.Value.Id, Npc.MaidUid);
        if (scriptState == null) {
            return false;
        }
        if (scriptState.Type == ScriptStateType.Job) {
            JobCondition = session.ServerTableMetadata.JobConditionTable.Entries.GetValueOrDefault(Npc.Value.Id);
        } else {
            JobCondition = null;
        }

        TalkType = scriptState.Type == ScriptStateType.Script ? NpcTalkType.Talk : NpcTalkType.Dialog;

        State = scriptState;
        Index = 0;
        Button = GetButton();
        TalkReached();
        return true;
    }

    // talk_in with a target: the target is the npc script the talk reaches (every KR row's target is a <script> id of
    // the npc in its code; 22200019 "Deliver item 30000181 to npc 11000327" is target 41, the script whose function
    // collects the item). Counted when the talk enters one of the npc's own script states; the talk's start counts
    // with target 0 (NpcTalkHandler.BeginTalk) for the rows without a target.
    private void TalkReached() {
        if (Npc == null || State == null || State.Type != ScriptStateType.Script || metadata?.Type != ScriptType.Npc) {
            return;
        }
        session.ConditionUpdate(ConditionType.talk_in, targetLong: State.Id, codeLong: Npc.Value.Id);
        // dialogue with a target names the script the same way (40001290: target 10 of npc 11001008).
        session.ConditionUpdate(ConditionType.dialogue, targetLong: State.Id, codeLong: Npc.Value.Id);
    }

    public bool Continue(int pick) => ShowPage(pick, NextState(pick));

    // The page's function runs before the page is sent. A maid's thanking page is for a salary that was paid: when it was
    // not, the pick is made again without the pages that take one. The pay choice lists the answers itself: 8901 "you
    // already paid me for this month" for a salary that is no longer due (paid in another channel), else the gotoFail
    // pages (8900, 8910). The client shows the page the packet names.
    private bool ShowPage(int pick, ScriptState? nextState) {
        (ScriptState? from, int fromIndex) = (State, Index);
        if (nextState == null) {
            session.Send(NpcTalkPacket.Close());
            if (State?.Type == ScriptStateType.Job) {
                PerformJobScript();
            }
            Npc?.StopTalk();
            return false;
        }

        int questId = 0;
        if (metadata!.Type == ScriptType.Quest) {
            questId = metadata.Id;
        }
        if (nextState != State && !metadata.States.ContainsKey(nextState.Id)) {
            session.Send(NpcTalkPacket.Close());
            Npc?.StopTalk();
            return false;
        }

        if (nextState == State) {
            Index++;
        } else {
            Index = 0;
        }

        State = nextState;
        Button = GetButton();

        var dialogue = new NpcDialogue(State.Id, Index, Button);
        bool paysMaid = PaysMaid(State);
        if (Index == 0 && !paysMaid) {
            TalkReached();
        }
        maidPayRefused = false;
        ProcessScriptFunction();
        if (maidPayRefused) {
            (State, Index) = (from, fromIndex);
            return ShowPage(pick, NextState(pick, paying: false));
        }
        if (Index == 0 && paysMaid) {
            TalkReached();
        }
        session.Send(NpcTalkPacket.Continue(TalkType, dialogue, questId));
        return true;
    }

    /// <summary>
    /// Whether the talk's page has the pick: an index into its choices on a choice page, anything on another page
    /// (Next and Close send 0). False without a page.
    /// </summary>
    public bool HasPick(int pick) {
        CinematicContent? content = State?.Contents.ElementAtOrDefault(Index);
        if (content == null) {
            return false;
        }

        int count = Choices(content).Length;
        return count == 0 || (uint) pick < (uint) count;
    }

    /// <summary>
    /// The page's choices as the client shows them. It drops a choice whose goto names no script of the npc (or of the
    /// quest) when it loads the script (CCinematicContent::vfunc_3 and vfunc_4, scriptcontent.cpp:301-365), and the
    /// pick the client sends is an index into what is left. A choice without a goto stays; so does one with a goto
    /// that names any script (gotoFail is not read). Of an npc's states only its &lt;script&gt; elements count, and only
    /// their pages are filtered: the client runs the filter over the npc's talk list (FUN_1408559b0,
    /// talkscript.cpp:788-803), which holds no &lt;select&gt; or &lt;job&gt; (those go to s_pick, :735-760), so a job page keeps
    /// its choice (the beauty npcs' job page goes back to the select state 0).
    /// </summary>
    private CinematicDistractor[] Choices(CinematicContent content) {
        if (content.Distractors.Length == 0 || metadata == null
            || (metadata.Type == ScriptType.Npc && State?.Type != ScriptStateType.Script)) {
            return content.Distractors;
        }

        return content.Distractors.Where(distractor => distractor.Goto.Length == 0 || distractor.Goto.Any(id =>
            metadata.States.TryGetValue(id, out ScriptState? state) && (metadata.Type != ScriptType.Npc || state.Type == ScriptStateType.Script))).ToArray();
    }

    // Whether the talker can pay what a script's maidPay function takes; true for a script without one. The pay choice
    // of the maid talks lists the thanking scripts (8000, 8001, 8010, 8011) and, as gotoFail, the ones for an owner short
    // of money (8900, 8910). The thanking scripts' npcScriptCondition rows ask nothing about money and one of them always
    // passes while a salary is due, so the price is checked here (worked out from the data; no client code shows it).
    private bool CanPayMaidOf(ScriptState script) {
        if (!PaysMaid(script)) {
            return true;
        }
        return session.Field?.GetMaid(Npc!.MaidUid) is not { } maid
               || !session.TableMetadata.MaidTable.Entries.TryGetValue(maid.MaidId, out MaidTable.Entry? salary)
               || HasSalary(salary);
    }

    // A script of a maid's talk with a maidPay function.
    private bool PaysMaid(ScriptState script) {
        return Npc is { MaidUid: not 0 }
               && session.ServerTableMetadata.ScriptFunctionTable.Entries.TryGetValue(metadata!.Id, out Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>? scripts)
               && scripts.TryGetValue(script.Id, out Dictionary<int, ScriptFunctionMetadata>? functions)
               && script.Contents.Any(content => functions.TryGetValue(content.FunctionId, out ScriptFunctionMetadata? function) && function.MaidPay);
    }

    // paying: false leaves out the scripts that take a maid's salary (one was just refused).
    private ScriptState? NextState(int pick, bool paying = true) {
        if (State == null) {
            return null;
        }

        CinematicContent? content = State.Contents.ElementAtOrDefault(Index);
        if (content == null) {
            return null;
        }

        CinematicDistractor[] choices = Choices(content);
        if (choices.Length > 0) {
            CinematicDistractor? distractor = choices.ElementAtOrDefault(pick);
            if (distractor == null) {
                return null;
            }

            IList<ScriptState> goToScripts = new List<ScriptState>();
            foreach (int goToScriptId in distractor.Goto) {
                if (!metadata!.States.TryGetValue(goToScriptId, out ScriptState? goToScript) || !(paying ? CanPayMaidOf(goToScript) : !PaysMaid(goToScript))) {
                    continue;
                }

                if (scriptConditions == null || !scriptConditions.TryGetValue(goToScript.Id, out ScriptConditionMetadata? scriptConditionMetadata)) {
                    goToScripts.Add(goToScript);
                    continue;
                }

                if (scriptConditionMetadata.ConditionCheck(session, Npc?.MaidUid ?? 0)) {
                    goToScripts.Add(goToScript);
                }
            }

            if (goToScripts.Count > 0) {
                return goToScripts[Random.Shared.Next(goToScripts.Count)];
            }

            IList<ScriptState> goToFailScripts = new List<ScriptState>();
            foreach (int goToFailScriptId in distractor.GotoFail) {
                if (!metadata!.States.TryGetValue(goToFailScriptId, out ScriptState? goToFailScript)) {
                    continue;
                }

                if (scriptConditions == null || !scriptConditions.TryGetValue(goToFailScript.Id, out ScriptConditionMetadata? scriptConditionMetadata)) {
                    goToFailScripts.Add(goToFailScript);
                    continue;
                }

                if (scriptConditionMetadata.ConditionCheck(session, Npc?.MaidUid ?? 0)) {
                    goToFailScripts.Add(goToFailScript);
                }
            }

            if (goToFailScripts.Count > 0) {
                return goToFailScripts[Random.Shared.Next(goToFailScripts.Count)];
            }
        }

        if (Index >= State.Contents.Length - 1) {
            return choices.Length == 0 ? GotoConditionState(paying) : null;
        }

        return paying || !PaysMaid(State) ? State : null;
    }

    // A <script> with gotoConditionTalkID has no last page in the client (CTalkScript::GetTalkButtonSet,
    // talkscript.cpp:877: isLast needs an empty id list), so its final page shows Next and the client sends
    // Command.Continue with pick 0. The talk then goes to the first listed script whose npcScriptCondition row passes;
    // the lists are written in priority order (maid 11000512 script 11: 40 mood talk, 50 affinity talk, 60 neither,
    // and 40 and 50 can both pass). No passing script closes the talk; the script's own id is skipped.
    private ScriptState? GotoConditionState(bool paying) {
        if (State?.GotoConditionTalkIds is not { Length: > 0 } ids) {
            return null;
        }

        foreach (int scriptId in ids) {
            // A script listing itself would restart on its last page; no KR script does, so it is skipped.
            if (scriptId == State.Id || !metadata!.States.TryGetValue(scriptId, out ScriptState? script) || (!paying && PaysMaid(script))) {
                continue;
            }
            if (scriptConditions == null || !scriptConditions.TryGetValue(script.Id, out ScriptConditionMetadata? condition)
                || condition.ConditionCheck(session, Npc?.MaidUid ?? 0)) {
                return script;
            }
        }
        return null;
    }

    private void PerformJobScript() {
        if (State?.Type != ScriptStateType.Job) {
            return;
        }

        if (JobCondition == null) {
            return;
        }

        JobConditionMetadata job = JobCondition;
        if (job.MoveMapId <= 0) {
            if (job.Mesos <= 0) {
                return;
            }
            if (!session.Currency.TryTakeMeso(job.Mesos, notify: false)) {
                session.Send(ChatPacket.Alert(StringCode.s_err_lack_meso));
                return;
            }
            session.Currency.NotifyMeso();
            return;
        }
        // Nothing is taken while the map is made.
        session.WhenMapReadyAlive(job.MoveMapId, 0, 0, () => SellRide(job));
    }

    private void SellRide(JobConditionMetadata job) {
        long fare = job.Mesos;
        long sends = session.Currency.MesoSends;
        if (fare > 0 && !session.Currency.TryTakeMeso(fare, notify: false)) {
            session.Send(ChatPacket.Alert(StringCode.s_err_lack_meso));
            return;
        }

        // A ride the npc sells (KR 11000016 for 100 mesos, 11001056 for 5000): as a taxi's (TaxiHandler.RideForMeso), the
        // fare is held for the field change and kept only when the change went (GameSession.PaidFieldChange), here or
        // before a move to another server's save. Before, it was taken for good ahead of the change, so a refused change
        // (the field not made, the World refusing the move) kept it.
        bool kept = false, givenBack = false;
        void GiveBack() {
            if (givenBack || fare <= 0) return;
            givenBack = true;
            session.Currency.ReturnHeldMeso(fare, sends);
        }
        bool prepared = session.PaidFieldChange(job.MoveMapId, () => {
            kept = true;
            if (fare > 0) {
                session.Currency.NotifyMeso();
            }
        }, portalId: job.MovePortalId > 0 ? job.MovePortalId : -1, unpay: () => {
            kept = false;
            GiveBack();
        });
        if (!kept) {
            GiveBack();
        }
        session.SendFieldEnter(prepared);
    }

    private ScriptState? GetQuestScriptState(ScriptMetadata? scriptMetadata) {
        return NpcTalkUtil.GetQuestScriptState(session, scriptMetadata, Npc?.Value.Id ?? 0);
    }

    private NpcTalkButton GetButton() {
        if (State == null) {
            return NpcTalkButton.None;
        }

        CinematicContent? content = State.Contents.ElementAtOrDefault(Index);
        if (content == null) {
            return NpcTalkButton.None;
        }
        // The client's GetTalkButtonSet answers 5 for every page of a select talk before it reads the page's buttonSet,
        // its choices or whether it is the last page (talkscript.cpp:878-879): a select state of two pages (11000410)
        // shows the select list on its first page, not Next.
        if (TalkType.HasFlag(NpcTalkType.Select)) {
            return NpcTalkButton.SelectableTalk;
        }

        if (content.ButtonType != NpcTalkButton.None) {
            return content.ButtonType;
        }

        if (Choices(content).Length > 0) {
            return NpcTalkButton.SelectableDistractor;
        }

        if (Index < State.Contents.Length - 1 || State.GotoConditionTalkIds is { Length: > 0 }) {
            return NpcTalkButton.Next;
        }

        switch (State.Type) {
            case ScriptStateType.Job:
                switch (Npc?.Value.Metadata.Basic.Kind) {
                    case >= 30 and < 40: // Beauty
                        return NpcTalkButton.SelectableBeauty;
                    case 80:
                        return NpcTalkButton.ChangeJob;
                    case 81:
                        return NpcTalkButton.PenaltyResolve;
                    case 82:
                        return NpcTalkButton.TakeBoat;
                    case 84: // Sell UGC map
                        return NpcTalkButton.SellUgcMap;
                    case 87:
                        return NpcTalkButton.Stop;
                    case 501:
                        return NpcTalkButton.Roulette;
                }
                break;
            case ScriptStateType.Select:
                switch (Npc?.Value.Metadata.Basic.Kind) {
                    case 1 or > 10 and < 20: // Shop
                        return NpcTalkButton.None;
                    case 2: // Storage
                        return NpcTalkButton.None;
                }
                return NpcTalkButton.SelectableTalk;
            case ScriptStateType.Quest:
                switch (State.Id / 100) {
                    case 1:
                        return NpcTalkButton.QuestAccept;
                    case 2:
                        return NpcTalkButton.QuestProgress;
                    case 3:
                        return NpcTalkButton.QuestComplete;
                }
                break;
        }

        return NpcTalkButton.Close;
    }

    public void ProcessScriptFunction(bool enter = true) {
        if (State == null || session.Field is null) {
            return;
        }

        if (!session.ServerTableMetadata.ScriptFunctionTable.Entries.TryGetValue(metadata!.Id, out Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>? scriptFunctions) ||
            !scriptFunctions.TryGetValue(State.Id, out Dictionary<int, ScriptFunctionMetadata>? functions) ||
            State.Contents.ElementAtOrDefault(Index) is not { } content ||
            !functions.TryGetValue(content.FunctionId, out ScriptFunctionMetadata? scriptFunction)) {
            return;
        }

        if ((scriptFunction.EndFunction & enter) ||
            (!scriptFunction.EndFunction & !enter)) {
            return;
        }

        // A move to a map with no metadata is left out (KR: ten quest script lines, of npcs 50001760, 50001791, 60200010,
        // 60200015, 60200040 and 60200150, to maps 52020002-52020019 the data lacks). The client waits for no move after
        // a talk, and the error answer put "An unknown error has occurred while moving the server. Code=255" over the
        // talk's end. The rest of the function is run; a price paid for the move alone is not taken.
        if (scriptFunction.MoveMapId > 0 && !session.MapMetadata.TryGet(scriptFunction.MoveMapId, out _)) {
            logger.Warning("Script {ScriptId} function {FunctionId} of npc or quest {Id}: move of {CharacterId} to map {MapId} skipped, the map has no metadata",
                State.Id, scriptFunction.FunctionId, metadata.Id, session.CharacterId, scriptFunction.MoveMapId);
            if (OnlyAMove(scriptFunction)) {
                return;
            }
            scriptFunction = scriptFunction with { MoveMapId = 0, MoveMapMovie = string.Empty };
        }

        // A paid move is run as a whole once its map is open: nothing is taken while the map is made.
        if (scriptFunction.MoveMapId > 0 && (scriptFunction.CollectMeso > 0 || scriptFunction.CollectItems.Count > 0)) {
            session.WhenMapReadyAlive(scriptFunction.MoveMapId, 0, 0, () => RunScriptFunction(scriptFunction));
        } else {
            RunScriptFunction(scriptFunction);
        }
    }

    private void RunScriptFunction(ScriptFunctionMetadata scriptFunction) {
        if (session.Field is null) {
            return;
        }

        // The price first: a talker who cannot pay gets none of the function (no divorce step, window, warp, trigger
        // value, presents or exp). The client runs no function step itself, so the server is the only check.
        long sendsBefore = session.Currency.MesoSends;
        var taken = new List<Item>();
        // The presents are stored with the price. With a divorce step they are given after it, as its refusal gives the
        // price back (KR: no row has both).
        List<Item> presents = RollPresents(scriptFunction);
        IReadOnlyList<Item> paidFor = string.IsNullOrEmpty(scriptFunction.Divorce) ? presents : [];
        if (!PayScriptFunction(scriptFunction, paidFor, out long meso, taken, out StoredGift? gift)) {
            return;
        }

        // A divorce step (attribute divorce). When it is refused the client is sent the reason, the price is given
        // back and the rest of the function is not run. (A filing's fee is checked against the mesos left after the
        // price.) KR: no row has both a price and a divorce step.
        if (!string.IsNullOrEmpty(scriptFunction.Divorce) && !session.Marriage.DivorceFunction(scriptFunction.Divorce)) {
            GiveBackPrice(scriptFunction, meso, sendsBefore, taken);
            return;
        }
        if (meso > 0) {
            session.Currency.NotifyMeso();
        }
        // The items handed in count for item_collect_script_function (code: the item, count: its amount): KR's
        // trophy 22200019 counts the Blue Fragments of Darkness (30000181) npc 11000327 takes by its scripts 41-43
        // (1, 10 and 100 of them).
        foreach ((ConditionType type, long counter, long code) in HandInConditions(scriptFunction.CollectItems)) {
            session.ConditionUpdate(type, counter: counter, codeLong: code);
        }

        // NpcTalk packets have to be sent first before any movement, items, etc
        if (scriptFunction.PortalId > 0) {
            session.Send(NpcTalkPacket.MovePlayer(scriptFunction.PortalId));
        }

        if (!string.IsNullOrEmpty(scriptFunction.UiName)) {
            session.Send(NpcTalkPacket.OpenDialog(scriptFunction.UiName, scriptFunction.UiArg));
            if (Maple2.Server.Game.PacketHandlers.BonusGameHandler.OfferedGame(scriptFunction.UiName, scriptFunction.UiArg) is int offered) {
                session.BonusGameOffered = offered;
            }
            if (TreasureMapRules.IsDialog(scriptFunction.UiName)) {
                session.TreasureMapFree = TreasureMapRules.IsFree(scriptFunction.UiArg);
            }
            if (Maple2.Server.Game.PacketHandlers.BeautyHandler.IsShopDialog(scriptFunction.UiName) && Npc != null) {
                session.BeautyNpcOffered = Npc.Value.Id;
            }
        }

        if (!string.IsNullOrEmpty(scriptFunction.MoveMapMovie)) {
            session.Send(NpcTalkPacket.Cutscene(scriptFunction.MoveMapMovie, scriptFunction.MoveMapId));
        }

        if (session.Field.TryGetPortal(scriptFunction.PortalId, out FieldPortal? dstPortal)) {
            session.Send(PortalPacket.MoveByPortal(session.Player, dstPortal));
        }

        if (!string.IsNullOrEmpty(scriptFunction.SetTriggerValueKey)) {
            if (int.TryParse(scriptFunction.SetTriggerValue, out int value)) {
                session.Field.UserValues.Set(scriptFunction.SetTriggerValueTriggerId, scriptFunction.SetTriggerValueKey, value);
            }
        }

        IList<Item> items = new List<Item>();
        if (gift != null && paidFor.Count > 0) {
            gift.Hand();
            items = presents;
            presents = [];
        }
        // A free function's presents, or those after a divorce step.
        foreach (Item newItem in presents) {
            int itemId = newItem.Id, amount = newItem.Amount;
            // What the bag (or furnishing storage) cannot take goes by mail.
            if (!session.Item.AddOrKeep(newItem, true)) {
                logger.Error("Script reward {ItemId} x{Amount} of {CharacterId} not given", itemId, amount, session.CharacterId);
                continue;
            }
            items.Add(newItem);
        }

        if (items.Count > 0) {
            session.Send(NpcTalkPacket.RewardItem(items));
        }

        if (Npc is { MaidUid: not 0 } && (scriptFunction.MaidMoodIncrease != 0 || scriptFunction.MaidClosenessIncrease != 0 || scriptFunction.MaidPay)) {
            MaidFunction(scriptFunction, Npc.MaidUid);
        }

        // skillID / skillLevel: an additional effect on the talker (no skill has the id). KR: the Altar of Rage
        // (11000674 script 11) puts on 70000030, whose cancelEffectCodes take off 70000029 (the Ereb protection).
        if (scriptFunction.EffectId > 0) {
            session.Player.Buffs.AddBuff(session.Player, session.Player, scriptFunction.EffectId, scriptFunction.EffectLevel, session.Field.FieldTick);
        }

        if (scriptFunction.PresentExp > 0) {
            // A script's present pays like its items, in a design lab too (the price was taken).
            session.Exp.AddStaticExp(scriptFunction.PresentExp, paysInLab: true);
            session.Send(NpcTalkPacket.RewardExp(scriptFunction.PresentExp));
        }

        if (scriptFunction.MoveMapId > 0) {
            int portalId = scriptFunction.MovePortalId > 0 ? scriptFunction.MovePortalId : -1;
            if ((meso > 0 || taken.Count > 0) && OnlyAMove(scriptFunction)) {
                // A ride sold for a price (KR 11000994 script 64: one 20000087 for the move to 2000183): the price is
                // given back when the field change does not go (the field not made, the World refusing a move to
                // another server), as a taxi's fare. Before, it stayed taken (stored at once) with no ride.
                bool went = false, givenBack = false;
                void GiveBack() {
                    if (givenBack) return;
                    givenBack = true;
                    GiveBackPrice(scriptFunction, meso, sendsBefore, taken);
                }
                bool prepared = session.PaidFieldChange(scriptFunction.MoveMapId, () => went = true, portalId: portalId, unpay: () => {
                    went = false;
                    GiveBack();
                });
                if (!went) {
                    GiveBack();
                }
                session.SendFieldEnter(prepared);
            } else {
                session.ChangeField(scriptFunction.MoveMapId, portalId);
            }
        }
    }

    // The presents: the listed items, then what the drop boxes roll for the talker (presentGlobalDropBoxID at
    // presentGlobalDropLevel, presentIndivisualDropBoxID at the talker's level). KR: Lileaf (11001210, scripts 41
    // and 52) takes one 30000419 and rolls global box 10000001 at level 50, which is always one 30000420. The rows'
    // presentGlobalDropRank (903) is not read: the box has no rank condition and no client code names the field.
    private List<Item> RollPresents(ScriptFunctionMetadata scriptFunction) {
        var presents = new List<Item>();
        if (session.Field == null) {
            return presents;
        }
        foreach (ItemComponent item in scriptFunction.PresentItems) {
            Item? newItem = session.Field.ItemDrop.CreateItem(item.ItemId, item.Rarity, item.Amount);
            if (newItem != null) {
                presents.Add(newItem);
            }
        }
        if (scriptFunction.GlobalDropBoxId > 0) {
            presents.AddRange(session.Field.ItemDrop.GetGlobalDropItems(scriptFunction.GlobalDropBoxId, scriptFunction.GlobalDropLevel, session));
        }
        if (scriptFunction.IndividualDropBoxId > 0) {
            presents.AddRange(session.Field.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, scriptFunction.IndividualDropBoxId));
        }
        return presents;
    }

    // The function gives nothing but its field change: no present, exp, effect, window, trigger value, portal move,
    // divorce or maid step. Its price is then the move's alone.
    private static bool OnlyAMove(ScriptFunctionMetadata function) {
        return function.PresentItems.Count == 0 && function.GlobalDropBoxId == 0 && function.IndividualDropBoxId == 0
            && function.PresentExp == 0 && function.EffectId == 0 && string.IsNullOrEmpty(function.UiName)
            && string.IsNullOrEmpty(function.SetTriggerValueKey) && string.IsNullOrEmpty(function.Divorce) && function.PortalId == 0
            && function.MaidMoodIncrease == 0 && function.MaidClosenessIncrease == 0 && !function.MaidPay;
    }

    // The items a script function's price hands in: its collected items but the meso items (90000001-90000003, mesos).
    public static IEnumerable<(int ItemId, int Amount)> HandedInItems(IEnumerable<ItemComponent> collect) {
        return collect.Where(item => item.ItemId is not (>= 90000001 and <= 90000003) && item.Amount > 0).Select(item => (item.ItemId, item.Amount));
    }

    // The condition updates a hand-in raises: item_collect_script_function per item handed in, its amount the count
    // (22200019's goals 1 to 1000 count every fragment: script 43 takes 100 at once).
    public static IEnumerable<(ConditionType Type, long Counter, long Code)> HandInConditions(IEnumerable<ItemComponent> collect) {
        return HandedInItems(collect).Select(item => (ConditionType.item_collect_script_function, (long) item.Amount, (long) item.ItemId));
    }

    // Takes a script function's price, all of it or nothing: collectMeso plus the collected meso items
    // (90000001-90000003, whose amount is mesos: npc 11000600 asks 10000 of 90000001, which is never a bag item), and
    // the other collected items. The price and the presents it pays for are stored in one transaction (gift, which the
    // caller hands over; null for a free function); before, the presents were written after the price was stored, so a
    // failed write or a crash in between lost them. The mesos are held: the caller sends the balance with NotifyMeso
    // or gives them back. taken gets copies of the items taken.
    private bool PayScriptFunction(ScriptFunctionMetadata scriptFunction, IReadOnlyList<Item> presents, out long meso, List<Item> taken, out StoredGift? gift) {
        meso = 0;
        gift = null;
        long price = scriptFunction.CollectMeso;
        var items = new List<ItemComponent>();
        foreach (ItemComponent item in scriptFunction.CollectItems) {
            if (item.ItemId is >= 90000001 and <= 90000003) {
                price += item.Amount;
            } else {
                items.Add(item);
            }
        }
        if (items.Count == 0 && price <= 0) {
            return true;
        }

        IReadOnlyList<(long Uid, int Amount)>? plan = items.Count > 0 ? session.Item.Inventory.PlanItemComponents(items) : [];
        if (plan == null) {
            logger.Information("Missing items for script function {FunctionId} on npc {NpcId}", scriptFunction.FunctionId, Npc?.Value.Id);
            return false;
        }
        // Copies of the parts, made before the take (a whole stack leaves the bag), for a price given back.
        var parts = new List<Item>();
        foreach ((long uid, int amount) in plan) {
            if (session.Item.Inventory.Get(uid)?.Clone(newRow: true) is { } part) {
                part.Amount = amount;
                parts.Add(part);
            }
        }
        long sendsBefore = session.Currency.MesoSends;
        if (price > 0 && !session.Currency.TryTakeMeso(price, notify: false)) {
            logger.Information("Not enough mesos for script function {FunctionId} on npc {NpcId}", scriptFunction.FunctionId, Npc?.Value.Id);
            return false;
        }
        gift = StoredGift.Store(session, presents, plan, undo: () => {
            if (price > 0) {
                session.Currency.ReturnHeldMeso(price, sendsBefore);
            }
        });
        if (gift == null) {
            logger.Error("Script function {FunctionId} price of {CharacterId} not stored, nothing taken", scriptFunction.FunctionId, session.CharacterId);
            return false;
        }
        meso = price;
        taken.AddRange(parts);
        return true;
    }

    // A price whose function was refused afterwards (its divorce step): the mesos go back and each item taken comes
    // back as a copy of the taken part (to the bag, or by mail when it is full).
    private void GiveBackPrice(ScriptFunctionMetadata scriptFunction, long meso, long sendsBefore, List<Item> taken) {
        if (meso > 0) {
            session.Currency.ReturnHeldMeso(meso, sendsBefore);
            // Stored taken with the price, so stored given back too (the items below get their rows at once).
            if (!session.TrySavePurchase(_ => true)) {
                logger.Error("Script function {FunctionId} price mesos of {CharacterId} given back in memory only", scriptFunction.FunctionId, session.CharacterId);
            }
        }
        foreach (Item item in taken) {
            if (!session.Item.AddOrKeep(item, true)) {
                logger.Error("Script function {FunctionId} price {ItemId} x{Amount} of {CharacterId} not given back", scriptFunction.FunctionId, item.Id, item.Amount, session.CharacterId);
            }
        }
    }

    // The maid functions of a maid npc's script (maidMoodUp, maidAffinityUp, maidPay), for its owner only: the talk
    // menus that run them are behind maid_auth. maidPay takes the salary of table/maidsalary.xml (mesos for salary
    // type 0, else merets) and extends the contract by PeriodOfMaidEmployment days from its end, or from now when it
    // has ended. The talk's packets are handled on the field thread, which owns the maid, so all of it is done here and
    // now: put off to the end of the update, a second pick of the same update still found the salary due (or the
    // talk's wait over) and paid again. The mood and closeness of a pay talk are for the salary: none when it is not
    // paid. A change that is not stored is taken back.
    private void MaidFunction(ScriptFunctionMetadata scriptFunction, long maidUid) {
        FieldManager? field = session.Field;
        Maid? maid = field?.GetMaid(maidUid);
        if (field == null || maid == null || maid.OwnerId != session.AccountId) {
            maidPayRefused = scriptFunction.MaidPay;
            return;
        }
        MaidTable table = session.TableMetadata.MaidTable;
        ConstantsTable constants = session.ServerTableMetadata.ConstantsTable;
        MaidTable.Entry? salary = null;
        if (scriptFunction.MaidPay && !table.Entries.TryGetValue(maid.MaidId, out salary)) {
            logger.Warning("No salary for maid {MaidId}", maid.MaidId);
        }

        int mood = scriptFunction.MaidMoodIncrease;
        int exp = scriptFunction.MaidClosenessIncrease;
        IReadOnlyDictionary<int, int> exps = table.Exps ?? new Dictionary<int, int>();
        long now = DateTime.UtcNow.ToEpochSeconds();
        (int oldMood, long moodTime) = (maid.Mood, maid.MoodTime);
        (int oldLevel, int oldExp, long affinityTime) = (maid.Level, maid.Exp, maid.AffinityTime);
        bool affinity = exp != 0 && !MaidRules.IsAffinityLevelAtMax(maid, constants.MaidAffinityMax, exps.Count);
        // The talk of each kind starts its maid_mood_time / maid_affinity_time wait, also when the value is at its end.
        if (mood != 0) {
            MaidRules.AddMood(maid, mood);
            maid.MoodTime = now;
        }
        if (exp != 0) {
            MaidRules.AddExp(maid, exp, exps, constants.MaidAffinityMax);
            maid.AffinityTime = now;
        }
        void TakeBack() {
            (maid.Mood, maid.MoodTime) = (oldMood, moodTime);
            (maid.Level, maid.Exp, maid.AffinityTime) = (oldLevel, oldExp, affinityTime);
        }

        if (salary != null) {
            if (!PaySalary(field, maid, salary, now, constants.PeriodOfMaidEmployment, TakeBack)) {
                maidPayRefused = true;
                return;
            }
        } else if ((mood != 0 || exp != 0) && !field.SaveMaid(maid)) {
            TakeBack();
            return;
        }

        // The mood and closeness lines of the reward box, for the page that is sent right after its function: what the
        // maid gained, nothing at the end of a scale. The client reads the rank of a rank up from the field's maid,
        // which it has by now (ShowMaid).
        if (maid.Mood != oldMood) {
            session.Send(NpcTalkPacket.MaidMood(maid.Mood - oldMood));
        }
        if (affinity) {
            session.Send(NpcTalkPacket.MaidAffinity(exp, maid.Level != oldLevel));
        }
        if (maid.Level > oldLevel) {
            session.ConditionUpdate(ConditionType.maid_affinity, counter: maid.Level); // 23500014, the level reached
        }
    }

    // Takes the salary and extends the contract, stored in one transaction with the maid's other changes. False when
    // nothing was paid: the maid keeps its contract end, and takeBack undoes the other changes. The stored end is
    // tested, because another channel with the same home open has a maid of its own: one paid for there is not paid
    // for again from the end this field still shows.
    private bool PaySalary(FieldManager field, Maid maid, MaidTable.Entry salary, long now, int periodDays, Action takeBack) {
        long until = maid.ExpiryTime;
        long sends = session.Currency.MesoSends;
        if (!MaidRules.Pay(maid, () => TakeSalary(salary), now, periodDays)) {
            takeBack();
            return false;
        }
        bool mesos = salary.SalaryType == 0;
        bool paidElsewhere = false;
        if (!session.TrySavePurchase(db => {
                paidElsewhere = !db.SetMaidExpiry(maid.Uid, until, maid.ExpiryTime);
                return !paidElsewhere && db.SaveMaid(maid);
            }, refused: () => paidElsewhere, undo: () => {
                maid.ExpiryTime = until;
                takeBack();
                if (mesos) {
                    session.Currency.ReturnHeldMeso(salary.Salary, sends);
                } else {
                    session.Currency.ReturnMeret(salary.Salary);
                }
            }, out _)) {
            logger.Warning("Salary of maid {MaidUid} not stored, nothing paid", maid.Uid);
            if (paidElsewhere) {
                field.ReloadMaidExpiry(maid);
                field.ShowMaid(maid);
            }
            return false;
        }
        if (mesos) {
            session.Currency.NotifyMeso();
        } else {
            session.Currency.NotifyMeretTaken(salary.Salary);
        }
        field.ShowMaid(maid);
        return true;
    }

    // Whether the talker has the salary of a maid row now, in the money TakeSalary takes.
    private bool HasSalary(MaidTable.Entry salary) {
        return (salary.SalaryType == 0 ? session.Currency.Meso : session.Currency.Meret) >= salary.Salary;
    }

    // The salary of a maid row: mesos for salary type 0, else merets; false when the talker cannot pay it. Taken in
    // memory, nothing sent (PaySalary).
    private bool TakeSalary(MaidTable.Entry salary) {
        if (session.State is SessionState.Disconnected) {
            return false;
        }
        if (salary.SalaryType == 0) {
            return session.Currency.TryTakeMeso(salary.Salary, notify: false);
        }
        return session.Currency.TryTakeMeret(salary.Salary, notify: false);
    }

    #region EnchantTalk
    // Returns whether the npc had a line for the event.
    public bool EnchantResultScript(ScriptEventType eventType, EnchantResult result = EnchantResult.None, ItemEnchantError error = ItemEnchantError.s_itemenchant_unknown_err, int enchantLevel = 0, short rarity = 0, int failCount = 0) {
        int eventId = 0;
        if (eventScripts.Length == 0 && Npc != null) {
            eventScripts = EnchantEvents(session, Npc.Value.Id);
        }

        if (!session.ServerTableMetadata.ScriptEventConditionTable.Entries.TryGetValue(eventType, out Dictionary<int, ScriptEventConditionMetadata>? scriptDict)) {
            return false;
        }

        // A row with a level or grade is the line for that case, a row without is the default line of its result
        // (scriptEventCondition 2100 "success default", 2300 "fail at +1-2" before 2203 "fail default"). Chosen here:
        // the rows that name a level or a grade are tried first, each group in id order.
        foreach (ScriptEventConditionMetadata value in scriptDict.Values
                     .OrderBy(row => row.EnchantLevel.Length == 0 && row.Rarity == 0)
                     .ThenBy(row => row.Id)) {
            if (EventConditionCheck(value, enchantLevel, rarity, failCount, result, error)) {
                eventId = value.Id;
                break;
            }
        }

        return RunEventScript(eventId);
    }

    private bool EventConditionCheck(ScriptEventConditionMetadata scriptMetadata, int enchantLevel, short rarity, int failCount, EnchantResult result, ItemEnchantError error) {
        if (error != ItemEnchantError.s_itemenchant_unknown_err && scriptMetadata.ErrorCode != error) {
            return false;
        }

        if (scriptMetadata.Rarity > 0 && scriptMetadata.Rarity != rarity) {
            return false;
        }

        // No enchantLevel in the row (the ingest leaves the list empty): any level.
        if (scriptMetadata.EnchantLevel.Length > 0 && !scriptMetadata.EnchantLevel.Contains(enchantLevel)) {
            return false;
        }

        if (scriptMetadata.FailCount > 0 || scriptMetadata.DamageType != EnchantDamageType.None) {
            // Returning false here because we don't have the fail count or damage type
            return false;
        }

        if (scriptMetadata.ResultType != EnchantResult.None && scriptMetadata.ResultType != result) {
            return false;
        }

        return true;
    }

    // The lines of an npc's enchant master state (ConstantsTable.EnchantMasterScriptID, 31): the dialog opened from a
    // talk with a field npc sends its events in NpcTalk 4 (UIItemModifyDialogBase::vfunc_85), and the client shows the
    // reply (NpcTalk 4 Update) in the open talk (UITalkManager::OnTalkPacket mode 4) as for NpcTalk 6.
    public static CinematicEventScript[] EnchantEvents(GameSession session, int npcId) {
        if (!session.ScriptMetadata.TryGet(npcId, out ScriptMetadata? script) ||
            !script.States.TryGetValue(session.ServerTableMetadata.ConstantsTable.EnchantMasterScriptID, out ScriptState? state)) {
            return [];
        }
        return state.Contents.FirstOrDefault()?.Events ?? [];
    }

    private bool RunEventScript(int eventId) {
        if (eventId == 0) {
            return false;
        }
        CinematicEventScript? script = eventScripts.FirstOrDefault(eventScript => eventScript.Id == eventId);
        if (script == null) {
            return false;
        }
        ScriptContent content = script.Contents[Random.Shared.Next(script.Contents.Length)];
        session.Send(NpcTalkPacket.Update(content));
        return true;
    }
    #endregion
}
