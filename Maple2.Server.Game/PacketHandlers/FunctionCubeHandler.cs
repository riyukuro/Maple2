using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Game.Util.Sync;
using Maple2.Tools;

namespace Maple2.Server.Game.PacketHandlers;

public class FunctionCubeHandler : FieldPacketHandler {

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required FunctionCubeMetadataStorage FunctionCubeMetadataStorage { private get; init; }
    public required ServerTableMetadataStorage ServerTableMetadataStorage { private get; init; }
    private ConstantsTable Constants => ServerTableMetadataStorage.ConstantsTable;
    // ReSharper restore All
    #endregion

    public override RecvOp OpCode => RecvOp.FunctionCube;

    // KMS 2525 client: both sub-types carry an i32 count and then (wstr cube id, u8) per cube.
    // Begin is sent when a gathering or nurturing state starts (StateHomemade::SendFunctionCubeMode4);
    // Use is sent when that state completes (SendFunctionCubeMode5) and when furniture is used
    // (StateUseFurniture, CFunctionCubeObject::vfunc_8, MyPC::SendFunctionCube).
    private enum Command : byte {
        Begin = 4,
        Use = 5,
        Close = 7,
    }

    // The global client: mode 4 is one cube (wstr cube id, u8) for each cube used, at the end of a harvest or a pet's
    // care as for furniture (0x1409a68a0, 0x1409af920); it says nothing when they begin. Mode 6 closes.
    private const byte GlobalUse = 4;
    private const byte GlobalClose = 6;

    // The client only lists the cubes within reach of the character.
    private const int MaxCubesPerRequest = 32;

    public override void Handle(GameSession session, IByteReader packet) {
        if (ClientVersion.IsGms2) {
            switch (packet.ReadByte()) {
                case GlobalUse:
                    HandleUseCube(session, packet.ReadUnicodeString(), packet.ReadByte());
                    break;
                case GlobalClose:
                    HandleClose(session, packet.ReadUnicodeString());
                    break;
            }
            return;
        }

        var command = packet.Read<Command>();
        switch (command) {
            case Command.Begin:
            case Command.Use:
                int count = packet.ReadInt();
                if (count < 0 || count > MaxCubesPerRequest) {
                    return;
                }
                if (command == Command.Begin) {
                    session.CubeStarted.Clear();
                }
                for (int i = 0; i < count; i++) {
                    string interactId = packet.ReadUnicodeString();
                    byte via = packet.ReadByte();
                    if (command == Command.Use) {
                        HandleUseCube(session, interactId, via);
                    } else {
                        HandleBeginCube(session, interactId);
                    }
                }
                break;
            case Command.Close:
                HandleClose(session, packet.ReadUnicodeString());
                break;
        }
    }

    // The dialog opened from the cube closed: the cube the sender holds in use goes back to its default state.
    private static void HandleClose(GameSession session, string interactId) {
        FieldFunctionInteract? fieldInteract = session.Field?.TryGetFieldFunctionInteract(interactId);
        if (fieldInteract is null) {
            return;
        }

        InteractCube cube = fieldInteract.InteractCube;
        if (!FunctionCubeCloseRule.Releases(fieldInteract.Value.ControlType, cube.State, cube.Metadata.DefaultState, cube.InteractingCharacterId, session.CharacterId)) {
            return;
        }

        cube.State = cube.Metadata.DefaultState;
        cube.InteractingCharacterId = 0;
        session.Field?.Broadcast(FunctionCubePacket.UpdateFunctionCube(cube));
        session.Field?.Broadcast(FunctionCubePacket.UseFurniture(session.CharacterId, cube));
    }

    // The client begins on the farming and breeding cubes within the MasteryObjectInteractionDistance
    // constant of the character (statehomemade.cpp:177); the use that follows is taken only for those.
    private void HandleBeginCube(GameSession session, string interactId) {
        FieldFunctionInteract? fieldInteract = session.Field?.TryGetFieldFunctionInteract(interactId);
        if (fieldInteract is null || !InteractRules.NeedsBegin(fieldInteract.Value.ControlType)) {
            return;
        }
        if (!InteractRules.InReach(session.Player.Position, fieldInteract.Position, Constants.MasteryObjectInteractionDistance)) {
            return;
        }
        session.CubeStarted.Add(interactId);
    }

    // The byte after each cube id: 1 from the action key, the furniture state and the gathering states; 2 from a skill
    // hit (functioncubeobject.cpp:2838) on a cube the client marks for it: kind 3 of sub 2 (CFunctionCubeObject::vfunc_2
    // sets m_bLike, functioncubeobject.cpp:541, read by FUN_141236a60 at :489).
    private const byte UseBySkillHit = 2;

    // Whether the character reaches the cube: with the action key up to OtherReach, with a skill hit up to
    // SkillHitReach. The client tests a cube against the areas of its own magics only (CMagic::FUN_141462490,
    // magicdata.cpp:1594), so past the action key's reach there is a cast of the player whose magic may still land, or
    // a region of the player.
    private static bool InUseReach(GameSession session, FieldFunctionInteract fieldInteract, byte via) {
        if (InteractRules.InReach(session.Player.Position, fieldInteract.Position, InteractRules.OtherReach)) {
            return true;
        }
        if (via != UseBySkillHit || session.Field == null
            || !InteractRules.InReach(session.Player.Position, fieldInteract.Position, InteractRules.SkillHitReach)) {
            return false;
        }
        return session.Player.ActiveSkills.HasRecent(session.Field.FieldTick) || session.Field.HasAnyFieldSkill(session.Player)
            || !session.Progress.Refuses(session, ProgressCheck.CubeSkill,
                $"cube {fieldInteract.InteractCube.Id} hit by a skill at {fieldInteract.Position} from {session.Player.Position} with no cast or region");
    }

    // A home's PvP cube (ControlType PVP: 50400174 the console, which only the owner can use, 50400175 and 50400176
    // with team 1 and 2, which anyone can; CFunctionCubeObject::vfunc_8 sends the use of each). The client reads the
    // cube's team and does nothing with it, and has no match rule: the owner's use opens the PvP control dialog with
    // the home's last choices (HomeAction 14, 0), or ends the match that runs; any other use does nothing.
    private static void HandlePvpConsole(GameSession session, FieldFunctionInteract fieldInteract, byte via) {
        if (session.Field is not HomeFieldManager home || !HomeEditRules.OwnsPlot(home.OwnerId, session.AccountId)) {
            return;
        }
        if (!InUseReach(session, fieldInteract, via)) {
            return;
        }
        if (!home.StopPvp()) {
            session.Send(HomeActionPacket.PvpControl(home.PvpSettings));
        }
    }

    private void HandleUseCube(GameSession session, string interactId, byte via) {
        if (!interactId.Contains('_')) {
            Logger.Error("Unexpected interactId {0}", interactId);
            return;
        }

        FieldFunctionInteract? fieldInteract = session.Field?.TryGetFieldFunctionInteract(interactId);
        if (fieldInteract is null) {
            Logger.Error("Interact cube not found for interactId {0}", interactId);
            return;
        }

        switch (fieldInteract.Value.ControlType) {
            case InteractCubeControlType.Nurturing:
                if (fieldInteract.InteractCube.Nurturing is not null) {
                    HandleNurturing(session, fieldInteract);
                }
                break;
            case InteractCubeControlType.PVP:
                HandlePvpConsole(session, fieldInteract, via);
                break;
            case InteractCubeControlType.Farming:
            case InteractCubeControlType.Breeding:
                // A crop or an animal in the design planner cost nothing; the client locks it there
                // (CHomemadeCubeObject::FUN_141229000) and asks for no harvest.
                if (fieldInteract.PlotNumber is { } number && session.Field!.Plots.TryGetValue(number, out Plot? plot) && plot.IsPlanner) {
                    return;
                }
                // The global client names no cube at the start of a harvest, so its reach is tested here.
                if (ClientVersion.IsGms2
                        ? !InteractRules.InReach(session.Player.Position, fieldInteract.Position, Constants.MasteryObjectInteractionDistance)
                        : !session.CubeStarted.Remove(interactId)) {
                    return;
                }
                FieldFunctionInteract? fieldFunctionInteract = session.Field?.TryGetFieldFunctionInteract(fieldInteract.InteractCube.Id);
                if (fieldFunctionInteract != null && fieldFunctionInteract.Use()) {
                    // The mastery, the drops, the cube's update, the result, then the experience.
                    session.Mastery.Gather(fieldFunctionInteract);
                }
                break;
            default:
                // A cube another player holds in use stays theirs. A cube's taken state depends on its default state: a
                // FunctionUI cube or a ride starts at 1 and is taken to 2, so its default state never reads as taken. A
                // switch has no holder: it is the field's, and anyone turns it on and off.
                bool isSwitch = fieldInteract.Value.ControlType == InteractCubeControlType.Switch;
                InteractCubeState taken = FunctionCubeUseRule.TakenState(fieldInteract.Value.ControlType, fieldInteract.InteractCube.Metadata.DefaultState);
                if (!isSwitch && fieldInteract.InteractCube.State == taken && fieldInteract.InteractCube.InteractingCharacterId != session.CharacterId) {
                    return;
                }
                bool isInDefaultState = fieldInteract.InteractCube.State == fieldInteract.InteractCube.Metadata.DefaultState;
                // The client takes a cube into use from its action key (CFunctionCubeObject::vfunc_8,
                // functioncubeobject.cpp:615), so only by the character, or from a skill hit within the skill's
                // area; a use from across the map toggled any furniture or switch of the field and counted for the
                // controller condition each time. A release is not checked: a player moved away from their seat
                // (a home shrink's safe move) still gets up from it.
                if (isInDefaultState && !InUseReach(session, fieldInteract, via)) {
                    return;
                }
                long tick = Environment.TickCount64;
                if (isSwitch) {
                    // A switch has no sitting state on the client, so no second request follows.
                } else if (isInDefaultState) {
                    // The client's second request for a seat it just left is not a new sit-down.
                    if (session.SeatRelease.Swallow(interactId, tick)) {
                        return;
                    }
                } else if (fieldInteract.InteractCube.InteractingCharacterId == session.CharacterId) {
                    session.SeatRelease.Released(interactId, tick);
                }
                fieldInteract.InteractCube.State = isInDefaultState ? taken : fieldInteract.InteractCube.Metadata.DefaultState;
                fieldInteract.InteractCube.InteractingCharacterId = isInDefaultState && !isSwitch ? session.CharacterId : 0;
                fieldInteract.StateSet();
                session.Field?.Broadcast(FunctionCubePacket.UpdateFunctionCube(fieldInteract.InteractCube));
                session.Field?.Broadcast(FunctionCubePacket.UseFurniture(session.CharacterId, fieldInteract.InteractCube));
                // A FunctionUI cube taken into use opens its window (CFunctionCubeObject::OpenSubKindDialog); a storage
                // cube's (sub-kind 4, uiobjectstoredialog.cpp:176) asks for the storage. The server does not read the
                // sub-kind, so any FunctionUI cube in reach lets one storage load through.
                if (isInDefaultState && fieldInteract.Value.ControlType == InteractCubeControlType.FunctionUI) {
                    session.BankOpened = true;
                }
                if (isInDefaultState) {
                    // Taking furniture into use counts for controller, with the furniture's item id as the code.
                    session.ConditionUpdate(ConditionType.controller, codeLong: fieldInteract.ItemId);
                    GiveFirstEffect(session, fieldInteract);
                }
                break;
        }
    }

    // A cube with a firstAdditionalEffect (the KR switch furnishings, 5070xxxx-5077xxxx) gives its buff when it goes
    // to its first state. Every one has target 0, the user, and range 150, so the user gets it within that range
    // of the cube. No other target is in the data, so none is given. The client keeps target and range without
    // reading them, so both are the server's reading. 18 of the 29 name an effect KR has no data for; those switch
    // on with no buff, and no error each time.
    private static void GiveFirstEffect(GameSession session, FieldFunctionInteract fieldInteract) {
        if (fieldInteract.Value.FirstEffect is not { } effect || effect.Target != 0 || session.Field is null) {
            return;
        }
        if (effect.Range > 0 && !InteractRules.InReach(session.Player.Position, fieldInteract.Position, effect.Range)) {
            return;
        }
        if (!session.Field.SkillMetadata.TryGetEffect(effect.Id, effect.Level, out _)) {
            return;
        }
        session.Player.Buffs.AddBuff(session.Player, session.Player, effect.Id, effect.Level, session.Field.FieldTick);
    }

    // The global client has no term tags: it asks for a running QuestTag game event of the tag (0x1409ab9a0, 0x1402fdf70).
    private static bool NurturingRuns(GameSession session, string tag) => ClientVersion.IsGms2
        ? session.FindEvent(GameEventType.QuestTag).Any(entry => entry.Metadata.Data is QuestTag questTag && questTag.Tag == tag)
        : session.TermTags.Find(session.ServerTableMetadata.TermTagTable, tag) is { } term &&
          TermTagState.Running(term, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    private void HandleNurturing(GameSession session, FieldFunctionInteract fieldCube) {
        if (session.Field is null) return;
        // A nest in a design lab does nothing: its growth, stage gifts and feed/play drops are rewards. Nothing is
        // stored or taken, so nothing is lost.
        if (session.Field.NoRewards) return;

        if (fieldCube.Value.Nurturing is null) {
            return;
        }

        // The client uses a nest only when its quest tag is the NurturingQuestTag constant and that term tag runs
        // (functioncubeobject.cpp:1934-1937), and only within MasteryObjectInteractionDistance of the character
        // (statenurturing.cpp:200-201); a use of any other nest is not taken. The global client's reach is a constant of
        // its own.
        string tag = fieldCube.Value.Nurturing.QuestTag;
        if (tag != Constants.NurturingQuestTag || !NurturingRuns(session, tag)) {
            return;
        }
        int reach = ClientVersion.IsGms2 ? Constants.NurturingInteractionDistance : Constants.MasteryObjectInteractionDistance;
        if (!InteractRules.InReach(session.Player.Position, fieldCube.Position, reach)) {
            return;
        }

        // The pet is the one of the owner of the plot the nest is placed in. The caller's own plot number was read
        // instead: on a map of many plots a visitor without a plot there could not play with any pet, and one with a
        // plot read the pet of that plot's owner into the nest.
        if (fieldCube.PlotNumber is not int plotNumber || !session.Field.Plots.TryGetValue(plotNumber, out Plot? plot)) {
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        Nurturing? dbNurturing = db.GetNurturing(plot.OwnerId, fieldCube.Value.Id, fieldCube.Value.Nurturing);
        if (dbNurturing is null) {
            Logger.Error("Nurturing not found for account id {0} and interact id {1}", session.AccountId, fieldCube.Value.Id);
            return;
        }

        if (dbNurturing.ClaimedGiftForStage > dbNurturing.NurturingMetadata.RequiredGrowth.Length) {
            // fully grown
            return;
        }

        // always update object reference
        fieldCube.InteractCube.Nurturing = dbNurturing;
        Nurturing? nurturing = fieldCube.InteractCube.Nurturing;

        if (session.AccountId != plot.OwnerId) {
            HandlePlayNurturing(session, plot, fieldCube, nurturing, db);
            return;
        }

        FunctionCubeMetadata.NurturingData.Growth requiredGrowth = nurturing.NurturingMetadata.RequiredGrowth.First(x => x.Stage == nurturing.ClaimedGiftForStage);
        // Claim reward
        if (nurturing.Exp >= requiredGrowth.Exp) {
            // The gift is made first: a gift that cannot be made leaves the stage unclaimed.
            Item? rewardStageItem = session.Field.ItemDrop.CreateItem(requiredGrowth.Reward.ItemId, rarity: requiredGrowth.Reward.Rarity, amount: requiredGrowth.Reward.Amount);
            if (rewardStageItem is null) {
                Logger.Error("Failed to create the reward item for account {0} and item {1}", session.AccountId, fieldCube.InteractCube.Metadata.Id);
                return;
            }
            // The claimed stage is stored before the gift drops. Before, the drop came first and the save's result was
            // not read: a failed save left the stage unclaimed in the database, which the next use reads again, so the
            // gift dropped once more. A failed save now drops nothing and leaves the stage unclaimed.
            // The stage is taken on the pet as stored (StoreNurturing): one claimed on another channel since the read,
            // or a growth that was not stored, is refused.
            short claimed = nurturing.ClaimedGiftForStage;
            Nurturing? claimedNurturing = db.UpdateNurturing(plot.OwnerId, fieldCube.InteractCube, stored => {
                if (stored.ClaimedGiftForStage != claimed || stored.Exp < requiredGrowth.Exp) {
                    return false;
                }
                stored.ClaimedGiftForStage++;
                return true;
            });
            if (claimedNurturing is null) {
                Logger.Error("Nurturing stage gift of account {AccountId}, cube {CubeId}: the claimed stage was not stored, no gift dropped",
                    session.AccountId, fieldCube.InteractCube.Metadata.Id);
                return;
            }
            fieldCube.InteractCube.Nurturing = claimedNurturing;
            // drop the item
            session.Field.DropItem(fieldCube.Position, fieldCube.Rotation, rewardStageItem, owner: session.Player, characterId: session.CharacterId);

            session.Field.Broadcast(FunctionCubePacket.UpdateFunctionCube(fieldCube.InteractCube));
            // Nothing was fed: mode 12, the pet acts and no fed notice is shown. The client does not show when
            // the server sends 12; taking a stage gift is the one pet action here that is not a feeding or a play.
            SendDailyRecord(session, db, fieldCube, session.AccountId, notice: false);
            return;
        }

        // Client: CNurturingCubeObject (functioncubeobject.cpp:1957-1968): with NurturingEatMaxCount (m_eat,
        // clientconstants.h:562) not 0 the feedings of the day, of all own pets, are compared with it.
        if (Constants.NurturingEatMaxCount != 0 && db.CountNurturingDaily(session.AccountId, played: false) >= Constants.NurturingEatMaxCount) {
            session.Send(FunctionCubePacket.NurturingError(session.CharacterId, fieldCube.InteractCube, 2));
            return;
        }

        RewardItem feedItem = nurturing.NurturingMetadata.Feed;
        // A locked or expired feed is not used (the client uses only an item it can use).
        Item? hasItem = session.Item.Inventory.Find(feedItem.ItemId, feedItem.Rarity).FirstOrDefault(item => item.IsSpendable());
        if (hasItem is null) {
            session.Send(FunctionCubePacket.NurturingError(session.CharacterId, fieldCube.InteractCube, 1));
            return;
        }

        // A pet without rewardItemByFeeding (item 0, e.g. 50800002) is fed without a drop. The drop is made before
        // the feed is taken: a drop that cannot be made keeps the feed and the pet unfed.
        RewardItem rewardFeedItem = nurturing.NurturingMetadata.RewardFeed;
        Item? rewardItem = null;
        if (rewardFeedItem.ItemId != 0) {
            rewardItem = session.Field.ItemDrop.CreateItem(rewardFeedItem.ItemId, rarity: rewardFeedItem.Rarity, amount: rewardFeedItem.Amount);
            if (rewardItem is null) {
                Logger.Error("Failed to create the reward item for account {0} and item {1}", session.AccountId, fieldCube.InteractCube.Metadata.Id);
                return;
            }
        }
        // The feeding (the pet's growth and the day's record) and the feed's take are stored in one transaction,
        // before the drop. The take was a save of its own after the feeding's: a take that failed kept the feed with
        // the growth stored. A failed store now changes nothing.
        long feedUid = hasItem.Uid;
        long exp = 0;
        Nurturing? fed = null;
        var held = new List<int>();
        if (!session.TrySavePurchase(save => {
                if (!session.Item.Inventory.SaveConsumed(save, feedUid, 1)) {
                    return false;
                }
                fed = save.RecordNurturing(session.AccountId, session.AccountId, fieldCube.InteractCube, played: false, stored => {
                    exp = stored.Exp;
                    stored.Feed(Constants.NurturingEatGrowth);
                    return true;
                });
                if (fed is null) {
                    return false;
                }
                save.AfterCommit(() => {
                    if (!session.Item.Inventory.ConsumeStored(feedUid, 1, held)) {
                        Logger.Error("Nurturing feed of account {AccountId}: the feed {ItemUid} stored as taken was not taken from the bag",
                            session.AccountId, feedUid);
                    }
                });
                return true;
            }) || fed is null) {
            Logger.Error("Nurturing feed of account {AccountId}, cube {CubeId} not stored, the feed kept", session.AccountId, fieldCube.InteractCube.Metadata.Id);
            return;
        }
        session.Item.Inventory.UpdateHeld(held);
        fieldCube.InteractCube.Nurturing = fed;
        nurturing = fed;
        if (rewardItem is not null) {
            session.Field.DropItem(fieldCube.Position, fieldCube.Rotation, rewardItem, owner: session.Player, characterId: session.CharacterId);
        }
        // 92000118 "Feed ... in your home" (nurturing_eat) and 92000096 "Contribute 100 growth points ... through
        // feeding or play" (nurturing_growth, the points the pet gained) count the owner's feeding.
        int trophyCode = nurturing.NurturingMetadata.TrophyCode(fieldCube.ItemId);
        session.ConditionUpdate(ConditionType.nurturing_eat, codeLong: trophyCode);
        if (nurturing.Exp > exp) {
            session.ConditionUpdate(ConditionType.nurturing_growth, counter: nurturing.Exp - exp, codeLong: trophyCode);
        }

        session.Field.Broadcast(FunctionCubePacket.UpdateFunctionCube(fieldCube.InteractCube));
        SendDailyRecord(session, db, fieldCube, session.AccountId);
    }

    private void HandlePlayNurturing(GameSession session, Plot plot, FieldFunctionInteract cube, Nurturing nurturing, GameStorage.Request db) {
        if (session.Field is null) return;

        if (nurturing.PlayedBy.Contains(session.AccountId)) {
            session.Send(FunctionCubePacket.NurturingError(session.CharacterId, cube.InteractCube, 4));
            return;
        }

        // Client: CNurturingCubeObject (functioncubeobject.cpp:1971-1981): a visitor who played with this cube
        // gets error 4; otherwise the plays of the day, of all pets, are compared with NurturingPlayMaxCount
        // (m_play, clientconstants.h:563) and error 3 is shown at the maximum.
        if (db.CountNurturingDaily(session.AccountId, played: true) >= Constants.NurturingPlayMaxCount) {
            session.Send(FunctionCubePacket.NurturingError(session.CharacterId, cube.InteractCube, 3));
            return;
        }

        // The drop (the pet's feed item) is made before the play counts: a drop that cannot be made leaves the pet
        // unplayed, so the play conditions are not counted for a play that is not recorded.
        RewardItem rewardPlay = nurturing.NurturingMetadata.Feed;
        Item? rewardItem = null;
        if (rewardPlay.ItemId != 0) {
            rewardItem = session.Field.ItemDrop.CreateItem(rewardPlay.ItemId, rarity: rewardPlay.Rarity, amount: rewardPlay.Amount);
            if (rewardItem is null) {
                Logger.Error("Failed to create the reward item for account {0} and item {1}", session.AccountId, cube.Value.Id);
                return;
            }
        }

        // The play is stored (the pet's growth, who played and the day's record) before it counts and drops, made on
        // the pet as stored (StoreNurturing): a play on another channel since the read is kept, and the visitor who
        // played there already gets error 4. A failed store changes nothing.
        long exp = 0;
        bool playedBefore = false;
        Nurturing? played = db.RecordNurturing(session.AccountId, plot.OwnerId, cube.InteractCube, played: true, stored => {
            exp = stored.Exp;
            playedBefore = stored.PlayedBy.Contains(session.AccountId);
            return stored.Play(session.AccountId, Constants.NurturingPlayGrowth, Constants.NurturingPlayMaxGrowth);
        });
        if (played is null && playedBefore) {
            session.Send(FunctionCubePacket.NurturingError(session.CharacterId, cube.InteractCube, 4));
            return;
        }
        if (played is null) {
            Logger.Error("Nurturing play of account {AccountId} with the pet of {OwnerId} not stored, no drop", session.AccountId, plot.OwnerId);
            return;
        }
        cube.InteractCube.Nurturing = played;
        nurturing = played;
        // 92000095 "Play with ... in someone's home" (nurturing_play) and nurturing_growth count the visitor's play.
        int trophyCode = nurturing.NurturingMetadata.TrophyCode(cube.ItemId);
        session.ConditionUpdate(ConditionType.nurturing_play, codeLong: trophyCode);
        if (nurturing.Exp > exp) {
            session.ConditionUpdate(ConditionType.nurturing_growth, counter: nurturing.Exp - exp, codeLong: trophyCode);
        }

        if (rewardItem is not null) {
            session.Field.DropItem(cube.Position, cube.Rotation, rewardItem, owner: session.Player, characterId: session.CharacterId);
        }

        session.Field.Broadcast(FunctionCubePacket.UpdateFunctionCube(cube.InteractCube));
        SendDailyRecord(session, db, cube, plot.OwnerId);

        // The owner's mail carries the feeding gift (rewardItemByFeeding); a pet without one sends no mail.
        if (nurturing.NurturingMetadata.RewardFeed.ItemId == 0) {
            return;
        }
        Mail? mail = CreateOwnerMail(session, plot.OwnerId, nurturing.NurturingMetadata);

        if (mail == null) {
            Logger.Error("Failed to create mail for account {0} and item {1}", session.AccountId, cube.Value.Id);
            return;
        }

        session.World.NotifyMail(new MailNotificationRequest {
            AccountId = plot.OwnerId,
            MailId = mail.Id,
        });
    }

    // The client replaces its whole daily record with each reply (MyPC::ReadDailyRecords, mypc.cpp:4060-4070,
    // empties both lists first), so both lists are sent whole: one entry per feeding and one per play of today.
    private static void SendDailyRecord(GameSession session, GameStorage.Request db, FieldFunctionInteract cube, long ownerId, bool notice = true) {
        int itemId = cube.InteractCube.Metadata.Id;
        List<long> fed = NurturingRecord.CubeIds(db.GetNurturingDaily(session.AccountId, played: false), ownerId, itemId, cube.CubeId);
        List<long> played = NurturingRecord.CubeIds(db.GetNurturingDaily(session.AccountId, played: true), ownerId, itemId, cube.CubeId);
        session.Send(FunctionCubePacket.Feed(session.CharacterId, cube.InteractCube, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), fed, played, notice));
    }

    private Mail? CreateOwnerMail(GameSession session, long ownerId, FunctionCubeMetadata.NurturingData nurturing) {
        using GameStorage.Request db = session.GameStorage.Context();

        string? contentId = Nurturing.OwnerMailContent(nurturing.QuestTag);
        if (contentId == null) {
            Logger.Warning("Unknown event tag {0} for nurturing mail", nurturing.QuestTag);
            return null;
        }

        // The gift is made before the mail: a gift that cannot be made sends no empty mail.
        RewardItem rewardPlay = nurturing.RewardFeed;
        Item? rewardItem = session.Field?.ItemDrop.CreateItem(rewardPlay.ItemId, rarity: rewardPlay.Rarity, amount: rewardPlay.Amount);
        if (rewardItem is null) {
            Logger.Error("Failed to create the reward item for account {0} and item {1}", session.AccountId, rewardPlay.ItemId);
            return null;
        }

        var mail = new Mail(Constants.MailExpiryDays) {
            ReceiverId = ownerId,
            Type = MailType.System,
            Content = contentId,
            SenderName = session.PlayerName,
        };

        // The gift's row is written first, with no owner, and moves to the mail in the mail's own transaction
        // (CreateMail). Before, the mail was written first and a failed item write left the owner an empty gift
        // mail. A mail that fails leaves the ownerless row to the world server's start-up purge.
        Item? item = db.CreateItem(0, rewardItem);
        if (item is null) {
            Logger.Error("Failed to create the reward item for account {0} and item {1}", session.AccountId, rewardPlay.ItemId);
            return null;
        }
        mail.Items.Add(item);
        Mail? stored = db.CreateMail(mail);
        if (stored is null) {
            Logger.Error("Failed to create mail for account {0}", session.AccountId);
            return null;
        }

        return stored;
    }
}
