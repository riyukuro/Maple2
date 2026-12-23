using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

public class InteractObjectHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.InteractObject;

    internal InteractCheckMode Checks = InteractCheckSetting.Mode;

    private enum Command : byte {
        DebugCreate = 9,
        Start = 11,
        End = 12,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Start:
                HandleStart(session, packet);
                return;
            case Command.End:
                HandleEnd(session, packet);
                return;
            case Command.DebugCreate:
                if (!GmCheck.Allow(session, OpCode, (int) command)) {
                    return;
                }

                HandleDebugCreate(session, packet);
                return;
        }
    }

    // The client's object create dialog (uiobjectcreatedialog.cpp:156), GM accounts only (above): the interact object
    // table row, four strings, a count, the GM's position and rotation. See DebugInteract.
    private void HandleDebugCreate(GameSession session, IByteReader packet) {
        int interactId = packet.ReadInt();
        string model = packet.ReadUnicodeString();
        string asset = packet.ReadUnicodeString();
        string normal = packet.ReadUnicodeString();
        string reactable = packet.ReadUnicodeString();
        int count = packet.ReadInt();
        var position = packet.Read<System.Numerics.Vector3>();
        var rotation = packet.Read<System.Numerics.Vector3>();

        FieldInteract? added = session.Field?.AddDebugInteractObject(interactId, model, asset, normal, reactable, position, rotation);
        if (added == null) {
            Logger.Debug("InteractObject DebugCreate from {CharacterId}: no interact object {InteractId}", session.CharacterId, interactId);
            return;
        }
        Logger.Debug("InteractObject DebugCreate from {CharacterId}: {EntityId} ({InteractId}), count {Count}",
            session.CharacterId, added.EntityId, interactId, count);
    }

    // Start and End carry a count, then that many object names (CInteractObject and StateInteraction senders).
    private void HandleStart(GameSession session, IByteReader packet) {
        // The tick of every start, kept or not: the client casts from it (InteractRules.EndTiming).
        (long arrived, long since) = packet.Times(session.Field?.FieldTick ?? Environment.TickCount64);
        session.InteractStartTick = arrived;
        session.InteractStartSilence = InteractRules.HeldUp(arrived - since, arrived, session.InteractCastTick);
        session.InteractStartMasteryReduce = EventSaleRules.HighestRate(session.FindEvent(GameEventType.MasteryReduce));
        // The names are kept: the end of a gathered object is taken only if this start named it.
        // The client starts only on an object within reach (interactobject.cpp:1075, stateinteractdata.cpp:283, 382).
        InteractRules.TakeStarts(session.InteractStarted, InteractRules.ReadNames(packet), name => {
            if (session.Field?.TryGetInteract(name, out FieldInteract? interact) != true) {
                return null;
            }
            return InReach(session, interact);
        });
        // The cast bar runs the cast of the nearest object, which need not be the one the end names
        // (StateInteraction::vfunc_4, stateinteractdata.cpp:268-293).
        session.InteractStartCast = null;
        foreach (string name in session.InteractStarted) {
            if (session.Field?.TryGetInteract(name, out FieldInteract? interact) == true) {
                int cast = CastTime(interact, session.InteractStartMasteryReduce);
                session.InteractStartCast = Math.Min(session.InteractStartCast ?? cast, cast);
            }
        }
    }

    private static int CastTime(FieldInteract interact, int masteryReduce) {
        return InteractRules.CastTime(interact.Value.Time.React, interact.Value.Type == InteractType.Gathering, masteryReduce);
    }

    private static bool InReach(GameSession session, FieldInteract interact) {
        float reach = interact.Value.Type == InteractType.Gathering
            ? session.ServerTableMetadata.ConstantsTable.MasteryObjectInteractionDistance
            : InteractRules.ObjectReach(interact.Value.InteractionDistance);
        return InteractRules.InReach(session.Player.Position, interact.Position, reach);
    }

    private void HandleEnd(GameSession session, IByteReader packet) {
        // The end of an object that is not gathered names the object the player chose, which the start
        // (the nearest one) need not have named: it is tested for reach instead.
        List<string> ends = InteractRules.TakeEnds(session.InteractStarted, InteractRules.ReadNames(packet), name => {
            if (session.Field?.TryGetInteract(name, out FieldInteract? interact) != true) {
                return null;
            }
            return (interact.Value.Type == InteractType.Gathering, InReach(session, interact));
        });
        (long arrived, _) = packet.Times(session.Field?.FieldTick ?? Environment.TickCount64);
        bool taken = false;
        foreach (string name in ends) {
            if (!RefuseEarlyEnd(session, name, arrived)) {
                taken = true;
                End(session, name);
            }
        }
        // The client sends one end packet for a start.
        if (taken) {
            session.InteractStartTick = null;
            session.InteractStartCast = null;
        }
    }

    // An end the client could not have sent yet: its cast bar runs the object's cast from the start (InteractRules.CastTime).
    // True when it is refused (InteractCheckSetting); the log line comes either way.
    private bool RefuseEarlyEnd(GameSession session, string name, long now) {
        if (session.Field is not { } field || !field.TryGetInteract(name, out FieldInteract? interact) || interact == null) {
            return false;
        }
        bool gathered = interact.Value.Type == InteractType.Gathering;
        // A used or hidden object takes no end whatever its time (End).
        if (!gathered && interact.State != InteractState.Reactable) {
            return false;
        }
        // The client takes the rate at the start; one running at either end is taken, the shorter cast.
        int masteryReduce = Math.Max(session.InteractStartMasteryReduce, EventSaleRules.HighestRate(session.FindEvent(GameEventType.MasteryReduce)));
        int castTime = CastTime(interact, masteryReduce);
        if (session.InteractStartCast is { } startCast) {
            castTime = Math.Min(castTime, startCast);
        }
        // An object that is not gathered and turned reactable after the last start (or with none) may have been cast on
        // without a start: the client casts on an object not usable yet and sends no start for it (FieldInteract.ReactableTick).
        if (!gathered && interact.ReactableTick != 0 && interact.ReactableTick > (session.InteractStartTick ?? long.MinValue)) {
            return false;
        }
        (InteractRules.EarlyEnd early, long byMs) = InteractRules.EndTiming(session.InteractStartTick, now, castTime, session.InteractStartSilence);
        if (early == InteractRules.EarlyEnd.None
            || early == InteractRules.EarlyEnd.Soon && session.Config.InteractLag.TryDraw(byMs, now)) {
            if (session.InteractStartTick is { } start) {
                session.InteractCastTick = Math.Min(now, start - session.InteractStartSilence + castTime);
            }
            return false;
        }

        bool refused = Checks == InteractCheckMode.Enforce || Checks == InteractCheckMode.Objects && !gathered;
        if (session.Config.InteractLog.Count(now) is > 0 and int unlogged) {
            Logger.Information("InteractObject end before its cast ({Outcome:l}): {Early}, {Elapsed} ms since the start of a {CastTime} ms cast, {Silence} ms silent before the start, object {Name} ({InteractId}), {Unlogged} since the last line, character {CharacterId}",
                refused ? "refused" : "logged only", early, now - session.InteractStartTick, castTime, session.InteractStartSilence, name, interact.Value.Id, unlogged, session.CharacterId);
        }
        // A gathered object answers every end, here as a failed try with no count (End). Another one that is not taken
        // gets no answer, as a used one: the client left its cast when it sent the end and waits for nothing.
        if (refused && gathered) {
            session.Send(InteractObjectPacket.Interact(interact, GatherResult.Fail, decreaseAmount: 0));
            session.Send(InteractObjectPacket.Result(InteractResult.none, interact));
        }
        return refused;
    }

    // The interaction (5) and the result (13) as KMS2 sends them for the object's kind.
    private static void SendAnswer(GameSession session, FieldInteract interact) {
        (bool sendInteract, bool sendResult) = InteractRules.Answer(interact.Value.Type);
        if (sendInteract) {
            session.Send(InteractObjectPacket.Interact(interact));
        }
        if (sendResult) {
            // Result 0 for every kind. For a telescope the client itself shows the "new telescope" notice when the
            // object's row is not yet in its own list (CSceneStateGame::OnInteractObject), so the named code and
            // none are the same byte.
            InteractResult result = interact.Value.Type == InteractType.Telescope ? InteractResult.s_interact_find_new_telescope : InteractResult.none;
            session.Send(InteractObjectPacket.Result(result, interact));
        }
    }

    private void End(GameSession session, string entityId) {
        if (session.Field?.TryGetInteract(entityId, out FieldInteract? interact) != true) {
            return;
        }

        // A used or hidden object that is not gathered answers nothing, before any gate: the client tests the state
        // first (CInteractObject::vfunc_4, interactobject.cpp:393) and shows no refusal for such an object.
        if (interact.Value.Type != InteractType.Gathering && interact.State != InteractState.Reactable) {
            return;
        }

        // The row's gates in the client's order (CInteractObject::vfunc_4), all before anything changes: the home
        // privilege, the arena team, the buff condition, the quest mask, the item (refused with its notice and nothing
        // changed when the bag does not hold it), then the mastery.
        if (Refusal(session, interact) is { } refused) {
            session.Send(InteractObjectPacket.Result(refused, interact));
            return;
        }
        if (ItemTake(session, interact.Value.Item) is not { } take) {
            session.Send(InteractObjectPacket.Result(InteractResult.s_interact_result_item, interact));
            return;
        }
        if (interact.Value.Gates is { MasteryType: not MasteryType.Unknown and var masteryType, MasteryGrade: > 0 and var grade }
            && session.Mastery.GetLevel(masteryType) < grade) {
            session.Send(InteractObjectPacket.Result(InteractResult.s_interact_result_mastery, interact));
            return;
        }

        if (interact.Value.Type == InteractType.Gathering) {
            // A gathered object answers every end. One that cannot give yet (this character's respawn
            // has not passed) answers as a failed try with no count: chosen here.
            if (!interact.Gather(session.CharacterId)) {
                session.Send(InteractObjectPacket.Interact(interact, GatherResult.Fail, decreaseAmount: 0));
                session.Send(InteractObjectPacket.Result(InteractResult.none, interact));
                return;
            }
            // No gathered row names an item; one that did gives nothing when it cannot be taken.
            if (!TakeItem(session, take)) {
                return;
            }
        } else if (InteractRules.KeepsState(interact.Value.Type)) {
            // A telescope or a UI object stays as it is: KMS2 sends no state for its end.
            if (interact.State != InteractState.Reactable) {
                return;
            }
            if (!TakeItem(session, take)) {
                session.Send(InteractObjectPacket.Result(InteractResult.s_interact_result_item, interact));
                return;
            }
        } else {
            // The item is taken once the object is known to be usable and before anything is given: the handler runs
            // on the field thread, so the object is still reactable at React below. A used or hidden object takes none.
            if (interact.State != InteractState.Reactable) {
                return;
            }
            if (!TakeItem(session, take)) {
                session.Send(InteractObjectPacket.Result(InteractResult.s_interact_result_item, interact));
                return;
            }
            // A map treasure chest drops its items before its state and result, as KMS2 sends them.
            if (interact.Chest != MapChestRules.Kind.None) {
                DropItems(session, interact);
            }
            if (!interact.React()) {
                return;
            }
        }

        // A golden chest returns with every set under the same id: it counts (the map's golden chest trophy) only
        // the first time this character opens it.
        bool firstOpen = interact.Chest == MapChestRules.Kind.Gold
                         && session.Player.Value.Unlock.InteractedObjects.Add(interact.Object.Id);
        if (MapChestRules.Counts(interact.Chest, firstOpen)) {
            session.ConditionUpdate(ConditionType.interact_object, codeLong: interact.Object.Id, targetLong: (long) interact.Value.Type);
        }
        session.ConditionUpdate(ConditionType.interact_object_rep, codeLong: interact.Object.Id, targetLong: (long) interact.Value.Type);
        session.Field?.Survival?.Interact(session.Player);
        session.Buffs.TriggerEvent(session.Player, session.Player, session.Player, EventConditionType.OnInvestigate);
        // Spring Farm: each use of a scored interact object adds its score (set_interact_score names the object id);
        // one that keeps its state (Ui, Telescope) scores once per object in the game.
        session.Field.SpringFarmInteracted(interact.Value.Id, interact.EntityId, InteractRules.KeepsState(interact.Value.Type));

        switch (interact.Value.Type) {
            case InteractType.Mesh:
                SendAnswer(session, interact);
                // A map treasure chest: its exp, more for a golden chest this character opens the first time.
                if (interact.Chest != MapChestRules.Kind.None) {
                    ExpType chestExp = MapChestRules.Exp(interact.Chest, firstOpen);
                    session.Exp.AddExp(chestExp);
                    GiveChestDropBoxes(session, chestExp);
                } else {
                    GiveRowExp(session, interact);
                }
                break;
            case InteractType.Ui:
                SendAnswer(session, interact);
                // The card game page (UICardReverseGameDialog) asks its deck once open (0x86 0); the object's ui value
                // names the BonusGame row of the deck, e.g. 31000002 value 6. Any other Ui object closes the last game.
                // Paid picks still open are given first; when they cannot be stored their game stays, so they are not lost.
                if (CardReverseGameHandler.PayPicksLeft(session)) {
                    session.CardReverseGame = CardReverseGame.Of(interact.Value.Ui, session.ServerTableMetadata.BonusGameTable, session.Field,
                        itemId => CardReverseGame.Readable(session.ItemMetadata, itemId));
                }
                if (interact.Value.Ui?.Swf == ItemDismantleHandler.DonationDialog) {
                    session.DonationBoxUsed = true;
                }
                break;
            case InteractType.Telescope:
                SendAnswer(session, interact);

                if (session.Player.Value.Unlock.InteractedObjects.Add(interact.Object.Id)) {
                    session.Exp.AddExp(ExpType.telescope);
                }
                break;
            case InteractType.Web:
            case InteractType.DisplayImage:
            case InteractType.GuildPoster:
            case InteractType.WatchTower:
                break;
            case InteractType.BillBoard: // AdBalloon
                session.Send(PlayerHostPacket.AdBalloonWindow((interact.Object as InteractBillBoardObject)!));
                break;
            case InteractType.Gathering:
                // The mastery, the drops, the interaction and its result, then the experience.
                session.Mastery.Gather(interact);
                if (session.Field.MapId != Constant.DefaultHomeMapId) {
                    session.Buffs.TriggerEvent(session.Player, session.Player, session.Player, EventConditionType.OnLifeSkillGather);
                }
                break;
        }

        // A ranking board in town (e.g. 50000001 maview:/Rank/Guild) or a news board opens its page.
        if (InteractRules.WebOpen(interact.Value.WebOpen?.Type ?? 0, interact.Value.WebOpen?.Url) is (byte kind, string url)) {
            session.Send(WebOpenPacket.Open(kind, url));
        }

        if (interact.Chest == MapChestRules.Kind.None) {
            DropItems(session, interact);
        }
        session.Field.SpawnInteractNpcs(interact);

        foreach (InteractObjectMetadataEffect.InvokeEffect invokeEffect in interact.Value.AdditionalEffect.Invoke) {
            if (invokeEffect.Probability < 10000 && invokeEffect.Probability / 100 < Random.Shared.Next(100)) {
                continue;
            }

            session.Player.Buffs.AddBuff(session.Player, session.Player, invokeEffect.Id, invokeEffect.Level, session.Field.FieldTick, notifyField: true);
        }

        if (interact.Value.AdditionalEffect.ModifyCode > 0) {
            session.Buffs.ModifyDuration(interact.Value.AdditionalEffect.ModifyCode, interact.Value.AdditionalEffect.ModifyTime);
        }
    }

    // The stacks the row's <item code rank consume> takes (none when it names no item or consume is 0), or null when the
    // object is refused. The client uses the object only while it holds the item at the row's rank, or the item's own
    // rank when the row's is 0, and at least consume of it (CInteractObject::CheckItemRequirement @0x1413fde40, from
    // vfunc_4 and InteractAction::vfunc_2, which shows notice 0x7c9 with the item's name); a row with consume 0 needs
    // one held and takes none. checkCount is not read by the client. The client looks at one stack; the bag's stacks
    // of that item and rank are counted together here, and the take is spread over them.
    // The first gate before the item that refuses the player, with its result: the client shows a notice for the
    // home privilege (5) and the quest (2) and none for the arena team and the buff (6). Null when all pass.
    internal static InteractResult? Refusal(GameSession session, FieldInteract interact) {
        InteractObjectMetadata row = interact.Value;
        InteractObjectMetadataGates? gates = row.Gates;
        if (gates is { HomePrivilege: true } && !HomePrivileged(session, row.Id)) {
            return InteractResult.s_interact_result_privilege;
        }
        if (gates is { ArenaTeam: not 0 } && (session.Field?.PvpZone?.Point(session.Player) ?? 0) != gates.ArenaTeam) {
            return InteractResult.s_interact_result_silent;
        }
        if (!HasConditionBuff(session, row.AdditionalEffect.Condition)) {
            return InteractResult.s_interact_result_silent;
        }
        if (gates?.Quest is { } mask && !QuestMaskRules.Visible(mask, session.Quest.MaskState)) {
            return InteractResult.s_interact_result_quest;
        }
        return null;
    }

    // CHomePrivilege::FUN_14050d890: in the field of the player's own plot, the plot's UGC group lists the row.
    private static bool HomePrivileged(GameSession session, int interactId) {
        Home home = session.Player.Value.Home;
        return home.PlotMapId != 0 && session.Field?.MapId == home.PlotMapId
               && session.MapMetadata.TryGetUgc(home.PlotMapId, out UgcMapMetadata? ugc)
               && ugc.Plots.TryGetValue(home.PlotNumber, out UgcMapGroup? plot)
               && plot.PrivilegeInteract?.Contains(interactId) == true;
    }

    // CInteractObject::HasAnyRequiredItem: a row with buff conditions needs one of them enabled on the player at
    // exactly its level (any level for 0); AdditionalCliList::FUN_140970020 with no count.
    private static bool HasConditionBuff(GameSession session, IReadOnlyList<InteractObjectMetadataEffect.ConditionEffect> conditions) {
        if (conditions.Count == 0) {
            return true;
        }
        return conditions.Any(condition => session.Player.Buffs.EnumerateBuffs(condition.Id)
            .Any(buff => buff.Enabled && (condition.Level == 0 || buff.Level == condition.Level)));
    }

    internal static IReadOnlyList<(long Uid, int Amount)>? ItemTake(GameSession session, InteractObjectMetadataItem item) {
        if (item.Id == 0) {
            return [];
        }
        if (!session.ItemMetadata.TryGet(item.Id, out ItemMetadata? metadata)) {
            return null;
        }
        int rarity = item.Rarity != 0 ? item.Rarity : Item.DefaultRarity(metadata);
        List<(long Uid, int Amount, int Rarity)>? stacks = session.Item.Inventory.PlanConsume(item.Id, rarity, Math.Max(1, item.Amount));
        if (stacks == null) {
            return null;
        }
        return item.Amount > 0 ? stacks.Select(stack => (stack.Uid, stack.Amount)).ToList() : [];
    }

    // Takes the planned stacks, stored at once (a crash after the object gave its drops or exp keeps no key). False
    // when they are no longer in the bag or the save is refused: the object is then not used and gives nothing.
    private static bool TakeItem(GameSession session, IReadOnlyList<(long Uid, int Amount)> take) {
        return take.Count == 0 || session.Item.Inventory.ConsumeNow(take);
    }

    // The row's <reward> (iodata.cpp:222-240) for an object that is not a map chest: its fixed exp, and the exp of its
    // exp type times its rate. A dungeon boss object (13000001-13000014, 11000011-11000012) has no common exp row: its
    // exp is the monster exp table's dungeon boss column at the object's level, as a kill of that boss would give.
    // The npc class whose monster exp column is the dungeon boss one (MonsterExpMetadata.ForClass).
    private const int DungeonBossClass = 6;

    private static void GiveRowExp(GameSession session, FieldInteract interact) {
        if (interact.Value.Reward is not { } reward || session.Field == null) {
            return;
        }
        if (reward.Exp > 0) {
            session.Exp.AddExp(reward.Exp);
        }
        if (!InteractRules.ExpValid(reward.ExpType, reward.Rate)) {
            return;
        }
        if (reward.ExpType == ExpType.dungeonBoss) {
            int level = InteractRules.RewardLevel(interact.Value.Drop.ObjectLevel, session.Field.Metadata.Drop.Level, session.Player.Value.Character.Level);
            // In decimal: the rate as written (0.329), not its float (0.32899999...), which takes 1 off 109152 x 0.329.
            long amount = (long) (session.Exp.MobExp(level, DungeonBossClass) * (decimal) reward.Rate);
            if (amount > 0) {
                session.Exp.AddExp(amount, ExpMessageCode.s_msg_take_exp, ExpType.dungeonBoss);
            }
            return;
        }
        session.Exp.AddExp(reward.ExpType, reward.Rate);
    }

    private static void DropItems(GameSession session, FieldInteract interact) {
        if (session.Field == null) {
            return;
        }

        // Each box is rolled for the player (groups, drop counts, weights, job and gender), as an opened item box.
        // Drop.Rarity is the object's objectDropRank, not an item grade.
        var items = new List<Item>();
        foreach (int individualDropBoxId in interact.Value.Drop.IndividualDropBoxIds) {
            items.AddRange(session.Field.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, individualDropBoxId));
        }

        // A global box rolls its groups at the object's level (drop objectLevel), as a monster's at the monster's.
        var globalDropBoxItems = new List<Item>();
        if (interact.Value.Drop.GlobalDropBoxIds.Length > 0) {
            int level = InteractRules.SourceLevel(interact.Value.Drop.ObjectLevel, session.Field.Metadata.Drop.Level, session.Player.Value.Character.Level);
            foreach (int globalDropBoxId in interact.Value.Drop.GlobalDropBoxIds) {
                globalDropBoxItems.AddRange(session.Field.ItemDrop.GetGlobalDropItems(globalDropBoxId, level, session));
            }
        }

        // Dropped at the object: the client finds the object under an interact drop (kind 33) and starts the drop at
        // the row's dropHeight above it, thrown dropDistance out (CDropItem::SetState, dropitem.cpp:451-462; the object
        // lookup, worldservice_1.cpp:4558). Adding the height here raised it twice and could lose the object.
        foreach (Item item in globalDropBoxItems.Concat(items)) {
            session.Field.DropItem(interact.Position, interact.Rotation, item, characterId: session.CharacterId, dropKind: ItemDropKind.InteractObject);
        }
    }

    // The chest special effects held (type 13): a chest whose opening gives the effect's exp type gives the items of
    // its drop boxes more, to the inventory or, when it is full, to the mail.
    internal static void GiveChestDropBoxes(GameSession session, ExpType chestExp) {
        if (session.Field == null) {
            return;
        }
        var items = new List<Item>();
        foreach (SpecialEffectMetadata effect in session.Buffs.TakeSpecialEffects(SpecialEffectRules.ChestDropBox,
                     effect => SpecialEffectRules.ChestApplies(effect, chestExp))) {
            int level = session.Player.Value.Character.Level;
            if (effect.GlobalDropBoxId != 0) {
                items.AddRange(session.Field.ItemDrop.GetGlobalDropItems(effect.GlobalDropBoxId, level, session));
            }
            if (effect.IndividualDropBoxId != 0) {
                items.AddRange(session.Field.ItemDrop.GetIndividualDropItems(session, level, effect.IndividualDropBoxId));
            }
        }
        foreach (Item item in items) {
            if (!session.Item.Inventory.Add(item, true)) {
                session.Item.MailOrKeep(item);
            }
        }
    }
}
