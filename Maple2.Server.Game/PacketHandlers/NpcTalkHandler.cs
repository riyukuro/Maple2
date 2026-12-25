using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

public class NpcTalkHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.NpcTalk;

    private enum Command : byte {
        Close = 0,
        Talk = 1,
        Continue = 2,
        EnchantWithNpc = 4,
        Enchant = 6,
        Quest = 7,
        AcceptAllianceQuest = 8,
        TalkAlliance = 9,
        Custom = 11,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required NpcMetadataStorage NpcMetadata { private get; init; }
    public required ScriptMetadataStorage ScriptMetadata { private get; init; }
    public required ServerTableMetadataStorage ServerTableMetadata { private get; init; }
    private ConstantsTable Constants => ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Close:
                HandleClose(session);
                return;
            case Command.Talk:
                HandleTalk(session, packet);
                return;
            case Command.Continue:
                HandleContinue(session, packet);
                return;
            case Command.EnchantWithNpc:
                HandleEnchantWithNpc(session, packet);
                return;
            case Command.Enchant:
                HandleEnchant(session, packet);
                return;
            case Command.Quest:
                HandleQuest(session, packet);
                return;
            case Command.AcceptAllianceQuest:
                HandleAcceptAllianceQuest(session, packet);
                return;
            case Command.TalkAlliance:
                HandleTalkAlliance(session);
                return;
            case Command.Custom:
                HandleCustom(session, packet);
                return;
        }
    }

    /// <summary>
    /// The choice picked on a page of a talk script the server sent (button set 19,
    /// CCustomSelectableDistractorCinematicComponent::vfunc_1, client/ms2/cinematiccomponent.cpp:754): the talk's npc
    /// id and the choice index. The client shows that button set only for a script from s2c NpcTalk mode 10
    /// (GetTalkButtonSet, commonfiles/talkscript.cpp:866), which this server does not send, and it waits for no
    /// answer (no pending flag, unlike mode 2). So the pick is read and logged, nothing else.
    /// </summary>
    private void HandleCustom(GameSession session, IByteReader packet) {
        (int npcId, int pick) = ReadCustom(packet);
        Logger.Debug("Custom talk pick {Pick} for npc {NpcId} ignored: no server-sent talk script (talking to {TalkNpc})",
            pick, npcId, session.NpcScript?.Npc?.Value.Id);
    }

    public static (int NpcId, int Pick) ReadCustom(IByteReader packet) {
        int npcId = packet.ReadInt();
        int pick = packet.ReadInt();
        return (npcId, pick);
    }

    private void HandleClose(GameSession session) {
        session.NpcScript?.Npc?.StopTalk();
        session.NpcScript = null;
        session.Shop.ClearActiveShop();
    }

    private void HandleTalk(GameSession session, IByteReader packet) {
        // Each early return logs at Debug, so a run shows whether a talk arrived and which check dropped it.
        if (session.Field is null) {
            Logger.Debug("Talk dropped: no field");
            return;
        }
        // The client opens a talk only from player states 1, 2, 0xb, 0xf and 0x21 (UITalkManager::FUN_141b1fcf0,
        // client/ms2/uitalkcinematic.cpp:1413), none of them dead, so a dead player gets no answer.
        if (session.Player.IsDead) {
            Logger.Debug("Talk dropped: the player is dead");
            return;
        }
        int objectId = packet.ReadInt();
        if (!session.Field.Npcs.TryGetValue(objectId, out FieldNpc? npc)) {
            Logger.Debug("Talk to object {ObjectId} dropped: no such npc in map {MapId}", objectId, session.Field.MapId);
            return;
        }
        // The client hides an npc whose quest mask fails (QuestMaskRules.Visible) and sends no talk to it, and it has no
        // notice for a talk it never sent, so the server answers nothing: the drop is logged at Info with the mask's
        // ranges and the player's state of each quest, to tell a hidden npc from a talk that was never made.
        if (!session.Quest.MaskShows(session.Field.MapId, npc.Value.Id)) {
            Logger.Information("Talk to npc {ObjectId} ({NpcId}) dropped in map {MapId}: quest mask hides it ({Mask})",
                objectId, npc.Value.Id, session.Field.MapId, DescribeMask(session, session.Field.MapId, npc.Value.Id));
            return;
        }
        // Nor does it talk to an npc out of its talk reach (InteractRules.TalkReach, FieldNpc.InTalkRange).
        if (!npc.InTalkRange(session.Player.Position, Constants.TalkableDistance)) {
            Logger.Debug("Talk to npc {ObjectId} ({NpcId}) dropped: out of reach, player {Player}, npc {Npc}",
                objectId, npc.Value.Id, session.Player.Position, npc.Position);
            return;
        }

        var place = new NpcPlace(session.Player, npc, Constants.TalkableDistance);
        BeginTalk(session, npc);
        if (session.NpcScript?.Npc == npc) {
            session.NpcScript.Place = place;
        }
        // The bank npc's window is held to the same reach (StorageInventoryHandler).
        if (npc.Value.Metadata.Basic.Kind == 2) {
            session.BankPlace = place;
        }
    }

    // The next page of a talk whose player walked away from its npc: the talk ends (Close) as the client ends its own.
    private static bool WalkedAway(GameSession session) {
        if (session.NpcScript is not { Place: { } place } script || !place.Left(session.Player)
            || !session.Progress.Refuses(session, ProgressCheck.TalkReach, $"talk from out of reach, {place.Describe(session.Player)}")) {
            return false;
        }
        session.Send(NpcTalkPacket.Close());
        script.Npc?.StopTalk();
        session.NpcScript = null;
        return true;
    }

    // The npc's mask in the log: enableInMask, then each range as start quest (the player's state of it) mode, end quest
    // (its state) mode. The state is none, started or completed.
    private static string DescribeMask(GameSession session, int mapId, int npcId) {
        if (!session.TableMetadata.QuestMaskNpcTable.Fields.TryGetValue(mapId, out IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>? masks)
            || !masks.TryGetValue(npcId, out QuestMaskNpcTable.Mask? mask)) {
            return "no mask";
        }
        string State(int questId) => session.Quest.MaskState(questId).State?.ToString().ToLowerInvariant() ?? "none";
        IEnumerable<string> ranges = mask.Ranges.Select(range =>
            $"start {range.StartQuestId} ({State(range.StartQuestId)}) mode {range.StartState}, end {range.EndQuestId} ({State(range.EndQuestId)}) mode {range.EndState}");
        return $"enable {(mask.Enable ? 1 : 0)}: {string.Join("; ", ranges)}";
    }

    /// <summary>
    /// Starts the talk with an npc: the player's click, or a trigger's talk_npc (the client opens the talk window
    /// for a Respond it did not ask for, UITalkManager::OnTalkPacket).
    /// </summary>
    public static void BeginTalk(GameSession session, FieldNpc npc) {
        // Counted first: a quest whose last condition is this talk shows its complete talk at once.
        session.ConditionUpdate(ConditionType.dialogue, codeLong: npc.Value.Id);
        session.ConditionUpdate(ConditionType.talk_in, codeLong: npc.Value.Id);

        int options = 0;
        var talkType = NpcTalkType.None;
        int shopId = EventNpcRules.ShopId(npc.EventShopId, npc.Value.Metadata.Basic.ShopId);
        if (shopId > 0) {
            // A beauty NPC's ShopId names its beauty shop; the client opens that one itself from the
            // NPC's script with Beauty 0 (UITalkManager::OpenTalkDialog), so there is no normal shop to load.
            if (!session.ServerTableMetadata.BeautyShopTable.Entries.ContainsKey(shopId)) {
                session.Shop.Load(shopId, npc.Value.Id, npc);
            }
            talkType |= NpcTalkType.Dialog;
            options++;
        }

        session.ScriptMetadata.TryGet(npc.Value.Id, out ScriptMetadata? metadata);
        // The birthday card npc (kind 88, KR 11003587) has no Job state: its job condition (birthday) offers the card,
        // which the client opens only for a talk with no script (UITalkManager, OpenTalkUi); otherwise it talks its pick
        // script (11003587's script 10, whose npcScriptCondition birthday="!1" the parser does not read). A quest it
        // offers is still talked first.
        if (npc.Value.Metadata.Basic.Kind == 88 && options == 0 && session.Quest.GetAvailableQuests(npc.Value.Id).Count == 0
            && NpcTalkUtil.MeetsWindowJobCondition(session, npc.Value.Id)) {
            session.Send(NpcTalkPacket.Respond(npc, NpcTalkType.Dialog, default));
            return;
        }
        ScriptState? scriptState = NpcTalkUtil.GetInitialScriptType(session, ScriptStateType.Script, metadata, npc.Value.Id, npc.MaidUid);
        ScriptState? selectState = NpcTalkUtil.GetInitialScriptType(session, ScriptStateType.Select, metadata, npc.Value.Id, npc.MaidUid);

        // Each quest the talk lists is an option of the pick menu (QuestPacket.Talk sends them all).
        SortedDictionary<int, QuestMetadata> talkableQuests = NpcTalkUtil.TalkableQuests(session, npc.Value.Id);
        ScriptState? questState = NpcTalkUtil.FirstQuestScriptState(session, talkableQuests, npc.Value.Id);
        if (questState != null) {
            talkType |= NpcTalkType.Quest;
            options += talkableQuests.Count;
        }

        if (scriptState?.Type == ScriptStateType.Job) {
            // Job script only counts as an additional option if quests are present.
            if (talkType.HasFlag(NpcTalkType.Quest)) {
                options++;
            }
            talkType |= NpcTalkType.Dialog;
        } else if (scriptState != null) {
            talkType |= NpcTalkType.Talk;
            options++;
        }

        if (options > 1 && selectState != null) {
            talkType |= NpcTalkType.Select;
        }

        // A bank npc's window asks for the storage (CNpc::OpenTalkUi, npc kind 2).
        if (npc.Value.Metadata.Basic.Kind == 2) {
            session.BankOpened = true;
        }
        switch (npc.Value.Metadata.Basic.Kind) {
            case >= 30 and < 40: // Beauty
            case 2: // Storage
            // With no pick script the client opens these itself (CNpc::GetTalkUiId): 86 the black market,
            // 88 the birthday card (BirthdayCardHandler).
            case 86: // BlackMarket
            case 88: // Birthday
            case 501:
                talkType |= NpcTalkType.Dialog;
                break;
            case >= 100 and <= 104: // Sky Fortress
            case >= 105 and <= 107: // Kritias
            case 108: // Humanitas
                // These npcs open their own window (CNpc::GetTalkUiId) only when the talk has no script; a quest the npc
                // offers is still played for any npc kind (UITalkManager::OnTalkPacket mode 1 plays the server's script,
                // client/ms2/uitalkcinematic.cpp:973, :1456), so the quest keeps its place and the window answers the rest.
                if (questState == null) {
                    talkType = NpcTalkType.Dialog;
                }
                break;
        }

        // An npc whose only page for this player is its select state (no shop, quest, window or talk script it meets:
        // none in its script, or all of them failing their conditions) is answered with that page. For a talk of flags 0
        // the client sets its talking state first (UITalkManager, uitalkcinematic.cpp:1456), then finds no page
        // (FindTalkScript, :1945) and has no window for the npc (GetTalkUiId 0): the click opened nothing and no npc
        // could be talked to until a close. Flag 8 shows the select page (GetNpcPickTalk(npc, 0)) with its close button
        // and no picks (CSelectableTalkCinematicComponent). No talk of the original server is known for such an npc, so
        // flag 8 is taken from the client's handling; the original server never answers a talk with flags 0.
        if (talkType == NpcTalkType.None && selectState != null) {
            talkType = NpcTalkType.Select;
        }

        // Determine which script to use.
        ScriptState? selectedState;
        if ((npc.Value.Metadata.Basic.Kind is >= 100 and <= 108 && questState == null) || talkType.HasFlag(NpcTalkType.Select)) {
            selectedState = selectState;
        } else if (talkType.HasFlag(NpcTalkType.Quest)) {
            if (questState == null) {
                session.Send(NpcTalkPacket.Close());
                npc.StopTalk();
                return;
            }
            selectedState = questState;
            talkType = NpcTalkType.Quest;
            // now that quest is selected, change the metadata to the quest's metadata
            if (!session.ScriptMetadata.TryGet(talkableQuests.Keys.Min(), out metadata)) {
                session.Send(NpcTalkPacket.Close());
                npc.StopTalk();
                return;
            }
        } else if (scriptState == null && selectState == null) {
            if (talkType.HasFlag(NpcTalkType.Dialog)) {
                session.Send(NpcTalkPacket.Respond(npc, talkType, default));
                return;
            }
            session.Send(NpcTalkPacket.Close());
            npc.StopTalk();
            return;
        } else {
            selectedState = scriptState ?? selectState;
        }

        session.NpcScript = new NpcScriptManager(session, npc, metadata, selectedState, talkType, talkableQuests);
        if (!session.NpcScript.BeginNpcTalk()) {
            session.NpcScript = null;
        }
    }

    private void HandleContinue(GameSession session, IByteReader packet) {
        // Not talking to an Npc.
        NpcScriptManager? script = session.NpcScript;
        if (script == null || WalkedAway(session)) {
            return;
        }
        int pick = packet.ReadInt();
        // The page's end function runs only for a pick the page has: the client passes the index it is given on
        // unchecked (client/ms2/cinematiccomponent.cpp:721 and :781 call SendNpcTalkMode2(nSelect)), and a pick past
        // the page's choices closes the talk, so it must not run the page's function first. A negative pick on the
        // select list closes the same way.
        if (script.TalkType.HasFlag(NpcTalkType.Select) ? pick < 0 : !script.HasPick(pick)) {
            session.Send(NpcTalkPacket.Close());
            script.Npc?.StopTalk();
            session.NpcScript = null;
            return;
        }
        script.ProcessScriptFunction(false);
        // The page's function can end the talk (a warp or a trigger that moves the player clears it): nothing is left
        // to continue then.
        if (session.NpcScript != script) {
            return;
        }

        /* The ordering is
        / Quests
        / Dialog
        / Talk */
        int addedOptions = 0;
        if (script.TalkType.HasFlag(NpcTalkType.Select)) {
            // The client sends 0 or an index into its list (UITalkManager::SendNpcTalkMode2); a negative pick
            // passed the checks below and threw in the quest lookup. It ended the talk above, as an unknown pick
            // does on a plain talk, so a resend cannot run the script's function again.
            if (script.TalkType.HasFlag(NpcTalkType.Quest)) {
                addedOptions += script.Quests.Count;
                // Picked quest
                if (pick < addedOptions) {
                    FieldNpc? npc = script.Npc;
                    if (npc == null) {
                        session.NpcScript = null;
                        session.Send(NpcTalkPacket.Close());
                        return;
                    }
                    if (!session.ScriptMetadata.TryGet(script.Quests.ElementAt(pick).Value.Id, out ScriptMetadata? metadata)) {
                        // A quest with no script row (10 in the KR data, 80000220 to 80000225 among them): the talk
                        // ends. The client set its pending flag on this mode 2 (UITalkManager::SendNpcTalkMode2,
                        // uitalkcinematic.cpp:1674) and clears it only on a mode 2 answer; a Respond (s2c mode 1)
                        // left the talk's buttons dead. Close (s2c mode 0) ends the talk (OnTalkPacket, :1030), as
                        // KMS answers a mode 2 it has no page for, and as QuestRespond does for a quest with no state.
                        session.Send(NpcTalkPacket.Close());
                        npc.StopTalk();
                        session.NpcScript = null;
                        return;
                    }
                    ScriptState? state = NpcTalkUtil.GetQuestScriptState(session, metadata, npc.Value.Id);
                    var questScript = new NpcScriptManager(session, npc, metadata, state, NpcTalkType.Quest) { Place = script.Place };
                    session.NpcScript = questScript;
                    if (!questScript.BeginQuest()) {
                        session.NpcScript = null;
                    }
                    return;
                }
            }

            NpcDialogue dialogue;
            if (script.TalkType.HasFlag(NpcTalkType.Dialog)) {
                addedOptions++;
                if (pick < addedOptions) {
                    bool entered = script.EnterDialog();
                    dialogue = new NpcDialogue(script.State?.Id ?? 0, script.Index, script.Button);
                    session.Send(NpcTalkPacket.Continue(script.TalkType, dialogue));
                    if (entered) {
                        script.ProcessScriptFunction();
                    }
                    return;
                }
            }

            bool enteredTalk = script.EnterTalk();
            dialogue = new NpcDialogue(script.State?.Id ?? 0, script.Index, script.Button);
            session.Send(NpcTalkPacket.Continue(script.TalkType, dialogue));
            if (enteredTalk) {
                script.ProcessScriptFunction();
            }
            return;
        }


        // Attempt to Continue, if |false|, the dialogue has terminated.
        if (!script.Continue(pick)) {
            session.NpcScript = null;
        }
    }

    private void HandleEnchant(GameSession session, IByteReader packet) {
        int npcId = packet.ReadInt();
        int scriptId = packet.ReadInt();
        var eventType = packet.Read<ScriptEventType>();

        switch (eventType) {
            case ScriptEventType.EnchantSelect:
            case ScriptEventType.PeachySelect:
                if (!session.ScriptMetadata.TryGet(npcId, out ScriptMetadata? script) ||
                    !script.States.TryGetValue(Constants.EnchantMasterScriptID, out ScriptState? state)) {
                    return;
                }

                CinematicEventScript[] eventScripts = state.Contents.First().Events;
                session.NpcScript = new NpcScriptManager(session, eventScripts);
                if (eventType == ScriptEventType.EnchantSelect) {
                    session.ItemEnchant.AnswerPick(packet.ReadLong());
                }
                return;
            // The merge dialog's result line request (UIItemMergeOptionDialog::RequestResultTalk,
            // uiitemmergeoptiondialog.cpp:1028, sent once the result is shown, in mode 6 or 4): the smith's line was
            // already sent after the result (ItemMergeManager), so nothing answers it in either mode.
            case ScriptEventType.EmpowerSelect:
                return;
            case ScriptEventType.EnchantComplete:
            case ScriptEventType.EnchantRetry:
                EnchantEvent(session, eventType);
                return;
        }
    }

    // NpcTalk 4, the enchant dialog opened by a field npc's talk (EnchantTalk). The item choice (1) is answered here only
    // for an item that cannot be enchanted: for any other, RequestItemEnchant 1 stages the item and sends the npc's
    // select line. Event 2 follows an enchant try (RequestItemEnchant 4 and 6), which answers on its own; mode 6 ignores
    // it too.
    private static void HandleEnchantWithNpc(GameSession session, IByteReader packet) {
        EnchantTalk.Event talkEvent = EnchantTalk.Read(packet);
        if (talkEvent.Type == ScriptEventType.EnchantSelect) {
            session.ItemEnchant.AnswerPick(talkEvent.ItemUid);
            return;
        }
        EnchantEvent(session, talkEvent.Type);
    }

    // The dialog's result (3: the npc's result line, then the staged item is cleared) and its retry button (4: the same
    // item staged again), for both talk modes.
    private static void EnchantEvent(GameSession session, ScriptEventType eventType) {
        switch (eventType) {
            case ScriptEventType.EnchantComplete:
                session.ItemEnchant.NpcTalkEvent(eventType);
                return;
            case ScriptEventType.EnchantRetry:
                session.ItemEnchant.Retry();
                return;
        }
    }

    private void HandleQuest(GameSession session, IByteReader packet) {
        if (session.NpcScript == null || WalkedAway(session)) {
            return;
        }

        int questId = packet.ReadInt();
        packet.ReadShort(); // 2 or 0. 2 = Start quest, 0 = Complete quest.

        FieldNpc? npc = session.NpcScript.Npc;
        if (npc == null) {
            session.Send(NpcTalkPacket.Close());
            return;
        }
        // Another quest's script is not this npc's to open: its talk runs the script's functions.
        if (!OpensAt(session, npc.Value.Id, questId)) {
            session.Send(NpcTalkPacket.Close());
            npc.StopTalk();
            session.NpcScript = null;
            return;
        }
        if (!session.ScriptMetadata.TryGet(questId, out ScriptMetadata? metadata)) {
            // No page to open: Close (s2c mode 0) ends the talk (UITalkManager::OnTalkPacket, uitalkcinematic.cpp:1030),
            // as the pick of a quest with no script does; a Respond left the talk scene open with dead buttons.
            session.Send(NpcTalkPacket.Close());
            npc.StopTalk();
            session.NpcScript = null;
            return;
        }

        ScriptState? state = NpcTalkUtil.GetQuestScriptState(session, metadata, npc.Value.Id);
        NpcPlace? place = session.NpcScript.Place;
        session.NpcScript = new NpcScriptManager(session, npc, metadata, state, NpcTalkType.Quest) { Place = place };

        if (!session.NpcScript.BeginQuest()) {
            session.NpcScript = null;
        }
    }

    // The client sends NpcTalk 7 from the talk scene only: the quest it has just accepted at this npc
    // (CQuestAcceptCinematicComponent::SendQuestAccept, cinematiccomponent.cpp:587, short 2; only when its start and
    // complete npc are this npc, questdata.cpp:1713) or the following quest of the one it has just completed here
    // (CQuestCompleteCinematicComponent::vfunc_2, cinematiccomponent.cpp:648, short 0; only when the following quest
    // starts at this npc). So the quest is one this npc offers now, one held and not done that starts and completes
    // here, or one not done that starts here and requires a quest completed here (it may have started already).
    internal static bool OpensAt(GameSession session, int npcId, int questId) {
        if (session.Quest.GetAvailableQuests(npcId).ContainsKey(questId)) {
            return true;
        }
        if (!session.QuestMetadata.TryGet(questId, out QuestMetadata? metadata) || metadata.Basic.StartNpc != npcId) {
            return false;
        }
        bool held = session.Quest.TryGetQuest(questId, out Quest? quest);
        if (held && quest!.State == QuestState.Completed) {
            return false;
        }
        if (held && metadata.Basic.CompleteNpc == npcId) {
            return true;
        }
        return (held || session.Quest.CanStart(metadata))
            && metadata.Require.Quest.Any(id => session.Quest.TryGetQuest(id, out Quest? done) && done.State == QuestState.Completed
                && done.Metadata.Basic.CompleteNpc == npcId);
    }

    private void HandleAcceptAllianceQuest(GameSession session, IByteReader packet) {
        if (session.NpcScript == null || WalkedAway(session)) {
            return;
        }

        // UIAllianceQuestDialog onAccept (unit_140bf60f0_uialliancequestdialog.cpp:288): the quest id, then 2 when the
        // client's quest manager holds the quest as ready to complete, or 0 when it may be started. The window lists
        // the alliance quests itself from the client's quest table, so only alliance quests are taken here.
        int questId = packet.ReadInt();
        short mode = packet.ReadShort();
        HandleAllianceQuest(session, questId, mode);
    }

    internal static void HandleAllianceQuest(GameSession session, int questId, short mode) {
        switch (mode) {
            case 0:
                if (!session.QuestMetadata.TryGet(questId, out QuestMetadata? metadata) || metadata.Basic.Type != QuestType.AllianceQuest) {
                    return;
                }
                // The window is open in a talk with an officer and lists its alliance's missions
                // (UIAllianceQuestDialog::FUN_140bf6af0): a mission of another alliance, or none in an officer's talk,
                // is refused as the Quest accept refuses it.
                int kind = session.NpcScript?.Npc?.Value.Metadata.Basic.Kind ?? 0;
                if (!QuestHandler.OfficerOf(session.TableMetadata.FameTable.OfficerNpcKinds, kind, metadata.Basic.Alliance)) {
                    session.Send(QuestPacket.Error(QuestError.s_quest_error_accept_fail));
                    return;
                }
                // The quest's start talk, as the client asks for it (see BeginAllianceQuest); a quest without a
                // start script is started at once.
                if (session.NpcScript?.Npc is { } npc && session.ScriptMetadata.TryGet(questId, out ScriptMetadata? script)) {
                    NpcScriptManager? previous = session.NpcScript;
                    var talk = new NpcScriptManager(session, npc, script, null, NpcTalkType.Quest) { Place = previous.Place };
                    session.NpcScript = talk;
                    if (talk.BeginAllianceQuest()) {
                        return;
                    }
                    session.NpcScript = previous;
                }
                QuestError error = session.Quest.Start(questId);
                if (error != QuestError.none) {
                    session.Send(QuestPacket.Error(error));
                }
                return;
            case 2:
                if (!session.Quest.TryGetQuest(questId, out Quest? quest) || quest.Metadata.Basic.Type != QuestType.AllianceQuest) {
                    return;
                }
                // The window's completion takes the checks of Quest 4 (QuestHandler): a held quest past its end
                // (182 KR alliance quests reset weekly, 5 have a duration) gets invalid_date and nothing, a dead
                // player its own text. Before, an expired quest whose conditions were met still paid out.
                if (session.Quest.IsExpired(quest)) {
                    session.Send(QuestPacket.Error(QuestError.s_quest_error_invalid_date));
                    return;
                }
                // Complete answers a full inventory itself.
                if (!session.Quest.CanComplete(quest)) {
                    session.Send(QuestPacket.Error(QuestError.s_quest_error_consume_fail));
                    return;
                }
                if (session.Player.IsDead) {
                    session.Send(QuestPacket.Error(QuestError.s_quest_error_fail_complete_by_dead));
                    return;
                }
                // The same window as mode 0, open only in a talk with an officer of the quest's alliance
                // (UIAllianceQuestDialog, unit_140bf60f0_uialliancequestdialog.cpp:288-309).
                if (!QuestHandler.OfficerOf(session.TableMetadata.FameTable.OfficerNpcKinds,
                        session.NpcScript?.Npc?.Value.Metadata.Basic.Kind ?? 0, quest.Metadata.Basic.Alliance)) {
                    session.Send(QuestPacket.Error(QuestError.s_quest_error_consume_fail));
                    return;
                }
                session.Quest.Complete(quest);
                return;
        }
    }

    private void HandleTalkAlliance(GameSession session) {
        NpcScriptManager? script = session.NpcScript;
        if (script == null || WalkedAway(session)) {
            return;
        }
        bool entered = script.EnterTalk();
        var dialogue = new NpcDialogue(script.State?.Id ?? 0, script.Index, script.Button);
        session.Send(NpcTalkPacket.AllianceTalk(script.TalkType, dialogue));
        if (entered) {
            script.ProcessScriptFunction();
        }
    }
}
