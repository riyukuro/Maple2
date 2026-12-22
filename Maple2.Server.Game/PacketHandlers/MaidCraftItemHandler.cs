using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.LuaFunctions;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.PacketHandlers;

// The maid craft dialog's requests (UIManufactureDialog, client/ms2/ui/uimanufacturedialog.cpp), each for a maid of the
// owner's home, named by its uid. Mode 4 starts a recipe of table/maidrecipe.xml, 6 receives a finished product, 7
// receives it at once for merets (the cost is the client's Lua calcManufactureCompleteByMerat of the seconds left), 10
// cancels a craft. Mode 5 is the dialog's debug craft and 9 its debug jackpot receive, both for AdminPermissions.Debug.
// Mode 8 is never sent (no caller of CManufactureManager::SendRequest8). A receive (6 or 7) gives the recipe's jackpot
// instead of its product at the server pack's rate (MaidRules.JackpotChance), answered with CraftJackpot. All maid
// and inventory changes run on the field thread of the maid's field, after the maid is found still placed there and
// owned by the requester.
public class MaidCraftItemHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.MaidCraftItem;

    private enum Command : byte {
        Craft = 4,
        DebugCraft = 5,
        Receive = 6,
        MeretReceive = 7,
        JackpotReceive = 9,
        Cancel = 10,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required TableMetadataStorage TableMetadata { private get; init; }
    public required ServerTableMetadataStorage ServerTableMetadata { private get; init; }
    private ConstantsTable Constants => ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    // The jackpot roll, a number in [0, 1); a jackpot when below the chance.
    internal Func<double> Roll { get; init; } = Random.Shared.NextDouble;

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Craft:
                HandleCraft(session, packet, false);
                return;
            case Command.DebugCraft:
                if (MaidRules.CanDebugCraft(session.Player.AdminPermissions)) {
                    HandleCraft(session, packet, true);
                }
                return;
            case Command.Receive:
                HandleReceive(session, packet, false);
                return;
            case Command.JackpotReceive:
                if (MaidRules.CanDebugCraft(session.Player.AdminPermissions)) {
                    HandleReceive(session, packet, true);
                }
                return;
            case Command.MeretReceive:
                HandleMeretReceive(session, packet);
                return;
            case Command.Cancel:
                HandleCancel(session, packet);
                return;
        }
    }

    // Mode 4, and mode 5 with |debug|: the dialog's OnCraftAdmin (uimanufacturedialog.cpp:308), whose button the
    // dialog shows only in debug mode (selectItem gets IsDebugMode, uimanufacturedialog.cpp:632). The client sends
    // it without the ingredient and meso checks of SendRequest4 (manufacturemanager.cpp:346) and has no reader for a
    // mode 5 answer, so it is answered as mode 4 (OnCraftResult). Chosen here: a debug craft needs no ingredients
    // and no workbench and takes nothing; the recipe, the contract and the lead time are as for mode 4.
    private void HandleCraft(GameSession session, IByteReader packet, bool debug) {
        int recipeId = packet.ReadInt();
        long maidUid = packet.ReadLong();
        FieldManager? field = session.Field;
        Maid? found = field?.GetMaid(maidUid);
        if (field == null || found == null || found.OwnerId != session.AccountId) {
            return;
        }
        MaidTable table = TableMetadata.MaidTable;
        MaidTable.Recipe? recipe = table.Recipes?.GetValueOrDefault(recipeId);
        field.Scheduler.Schedule(() => {
            Maid? maid = field.GetMaid(maidUid);
            if (!MaidRules.StillPlaced(maid, found) || session.Field != field) {
                return;
            }
            if (!MaidRules.CanStart(found, session.AccountId, recipe, table.RecipeGroups) || recipe == null) {
                return;
            }
            long now = DateTime.UtcNow.ToEpochSeconds();
            if (found.ExpiryTime <= now) {
                session.Send(MaidCraftItemPacket.CraftResult(MaidRules.CraftExpired));
                return;
            }
            // A product the server cannot make (an item id missing from the item data) is never started, so no
            // ingredients are taken for a craft that could not be received.
            if (field.ItemDrop.CreateItem(recipe.ProductItemId, recipe.ProductRank, recipe.ProductCount) == null) {
                Logger.Warning("Maid recipe {RecipeId}: no product item {ItemId}", recipe.Id, recipe.ProductItemId);
                return;
            }
            IEnumerable<PlotCube> ownedCubes = field.Plots.Values
                .Where(plot => plot.OwnerId == session.AccountId)
                .SelectMany(plot => plot.Cubes.Values)
                .ToList();
            if (!debug && !MaidRules.HasWorkbench(recipe.WorkbenchType, ownedCubes)) {
                session.Send(MaidCraftItemPacket.CraftResult(MaidRules.CraftNotEnough));
                return;
            }
            float reduceRate = (float) session.Player.Stats.Values[SpecialAttribute.ReduceMaidRecipe].Multiplier();
            List<(long Uid, int Amount)>? taken;
            lock (session.Item) {
                IList<Item> owned = session.Item.Inventory.Filter(item => recipe.Ingredients.Any(ingredient => MaidRules.Fills(ingredient, item)));
                taken = debug ? [] : MaidRules.TakeIngredients(owned, recipe, reduceRate);
                if (taken == null) {
                    session.Send(MaidCraftItemPacket.CraftResult(MaidRules.CraftNotEnough));
                    return;
                }
            }
            // The craft and the ingredients' rows (as the take leaves them, SaveConsumed) are stored in one transaction,
            // memory at the commit. Before, the craft was stored at once and the ingredients taken in memory only,
            // left to the next session save: a crash in between kept the craft and the ingredients. The craft is
            // stored against the one this field holds, so a craft another channel started first refuses the whole
            // transaction and takes nothing; so does an ingredient that left the bag since the count. The transaction
            // runs outside the bag lock, since a session save takes the account lock and then the bag lock.
            int duration = MaidRules.LeadTime(recipe, found.Mood);
            (int expectedRecipe, long expectedStart) = (found.CraftRecipeId, found.CraftStartTime);
            bool craftRefused = false;
            if (!session.TrySavePurchase(db => {
                    // The craft first, so a refused craft has written nothing.
                    if (!db.SetMaidCraft(found.Uid, expectedRecipe, expectedStart, recipe.Id, now, duration)) {
                        craftRefused = true;
                        return false;
                    }
                    foreach ((long uid, int amount) in taken) {
                        if (!session.Item.Inventory.SaveConsumed(db, uid, amount)) {
                            return false;
                        }
                    }
                    db.AfterCommit(() => {
                        (found.CraftRecipeId, found.CraftStartTime, found.CraftDuration) = (recipe.Id, now, duration);
                        foreach ((long uid, int amount) in taken) {
                            if (!session.Item.Inventory.ConsumeStored(uid, amount)) {
                                Logger.Error("Maid craft {RecipeId} of maid {MaidUid}: {Amount} of item {ItemUid} stored as taken but not taken from the bag",
                                    recipe.Id, maidUid, amount, uid);
                            }
                        }
                    });
                    return true;
                }, () => craftRefused, out _)) {
                if (craftRefused) {
                    field.ReloadMaidCraft(found);
                    SendRecord(session, found);
                } else {
                    session.Send(MaidCraftItemPacket.CraftResult(MaidRules.CraftNotEnough));
                }
                return;
            }
            session.Send(MaidCraftItemPacket.Add(found));
            session.Send(MaidCraftItemPacket.CraftResult(MaidRules.CraftStarted));
        });
    }

    // Mode 6, and mode 9 with |debug|. Mode 9 is the dialog's onRecieveJackpot (UIManufactureDialog::OnRecieveJackpot),
    // a debug-mode button like the debug craft's; SendRequest9 checks only that the maid has a craft, not that it is
    // ready (SendRequest6 answers 0xd itself then), and its answer is MaidCraftItem 9, read as the receive result.
    // Chosen here: mode 9 receives the craft ready or not and always gives the recipe's jackpot (its product when it
    // has none).
    private void HandleReceive(GameSession session, IByteReader packet, bool debug) {
        long maidUid = packet.ReadLong();
        FieldManager? field = session.Field;
        Maid? found = field?.GetMaid(maidUid);
        if (field == null || found == null || found.OwnerId != session.AccountId) {
            return;
        }
        MaidTable table = TableMetadata.MaidTable;
        field.Scheduler.Schedule(() => {
            Maid? maid = field.GetMaid(maidUid);
            if (!MaidRules.StillPlaced(maid, found) || found.OwnerId != session.AccountId || session.Field != field) {
                return;
            }
            long now = DateTime.UtcNow.ToEpochSeconds();
            RefreshCraft(session, field, found);
            int result = debug ? MaidRules.IsCrafting(found) ? MaidRules.CraftReceived : MaidRules.CraftNoRecord : MaidRules.ReceiveResult(found, now);
            if (result != MaidRules.CraftReceived) {
                session.Send(ReceiveAnswer(debug, result));
                return;
            }
            MaidTable.Recipe? recipe = table.Recipes?.GetValueOrDefault(found.CraftRecipeId);
            if (recipe == null) {
                return; // the recipe left the table: the craft stays until it is cancelled
            }
            (Item? product, bool jackpot) = MakeProduct(session, field, found, table, recipe, debug);
            if (product == null) {
                return;
            }
            lock (session.Item) {
                if (!session.Item.Inventory.HasRoomFor(product)) {
                    // The craft stays until there is room. The client has no receive result for a full bag and has
                    // already shown the maid's receive line (GetMaidText 2) when it sent the request, so the bag-full
                    // notice says why nothing came.
                    session.Send(ItemInventoryPacket.Error(ItemInventoryError.s_err_inventory));
                    return;
                }
            }
            GiveProduct(session, field, found, recipe, product, jackpot, 0, code => ReceiveAnswer(debug, code), () => {
                int? failed = debug ? MaidRules.IsCrafting(found) ? null : MaidRules.CraftNoRecord : MaidRules.FailedReceiveResult(found, now);
                if (failed != null) {
                    session.Send(ReceiveAnswer(debug, failed.Value));
                }
            });
        });
    }

    private static ByteWriter ReceiveAnswer(bool debug, int result) {
        return debug ? MaidCraftItemPacket.JackpotReceiveResult(result) : MaidCraftItemPacket.ReceiveResult(result);
    }

    // What a receive of recipe gives: its jackpot when |forceJackpot| or the roll is below MaidRules.JackpotChance,
    // else its product. A jackpot item the server cannot make (missing from the item data) gives the product.
    private (Item? Product, bool Jackpot) MakeProduct(GameSession session, FieldManager field, Maid maid, MaidTable table,
                                                      MaidTable.Recipe recipe, bool forceJackpot) {
        MaidTable.Jackpot? jackpot = recipe.Jackpot;
        if (jackpot != null && (forceJackpot || Roll() < MaidRules.JackpotChance(recipe, table.JackpotRates, Grade(session, maid)))) {
            Item? item = field.ItemDrop.CreateItem(jackpot.ItemId, jackpot.Rank, jackpot.Count);
            if (item != null) {
                return (item, true);
            }
            Logger.Warning("Maid recipe {RecipeId}: no jackpot item {ItemId}, the product given", recipe.Id, jackpot.ItemId);
        }
        return (field.ItemDrop.CreateItem(recipe.ProductItemId, recipe.ProductRank, recipe.ProductCount), false);
    }

    // The maid's grade for MaidGradeInfo.xml: the rarity of its furnishing item (inferred, see MaidRules.JackpotChance);
    // 0 when the item is not in the item data.
    private static int Grade(GameSession session, Maid maid) {
        return session.ItemMetadata.TryGet(maid.ItemId, out ItemMetadata? metadata) ? Item.DefaultRarity(metadata) : 0;
    }

    // A received craft counts for maid_get_item with the product (23500009 "Obtain ... from a ... maid {0} time(s)":
    // one per receive), and a closeness level-up for maid_affinity with the level reached (23500014 "Raise an
    // assistant's closeness to level {0}", values 2 to 10). A jackpot also counts once for maid_jackpot (no KR trophy
    // or quest lists it, so it carries no code).
    private static void CountReceive(GameSession session, Maid maid, int productItemId, int levelBefore, bool jackpot) {
        session.ConditionUpdate(ConditionType.maid_get_item, codeLong: productItemId);
        if (jackpot) {
            session.ConditionUpdate(ConditionType.maid_jackpot);
        }
        if (maid.Level > levelBefore) {
            session.ConditionUpdate(ConditionType.maid_affinity, counter: maid.Level);
        }
    }

    // Mode 7 (CManufactureManager::SendRequest7): the craft is received now, ready or not, for the merets the dialog
    // shows (UIManufactureDialog::OnRecieveByMerat). The client tests only the meret balance (vfunc_40; red merets
    // count only with feature 0x102, which FUN_14036d710 tests
    // only while feature 0x43 is on, and 0x43 is off here). The cost is worked out here from the stored craft and
    // stored with the receive (GiveProduct).
    private void HandleMeretReceive(GameSession session, IByteReader packet) {
        long maidUid = packet.ReadLong();
        FieldManager? field = session.Field;
        Maid? found = field?.GetMaid(maidUid);
        if (field == null || found == null || found.OwnerId != session.AccountId) {
            return;
        }
        MaidTable table = TableMetadata.MaidTable;
        field.Scheduler.Schedule(() => {
            Maid? maid = field.GetMaid(maidUid);
            if (!MaidRules.StillPlaced(maid, found) || found.OwnerId != session.AccountId || session.Field != field) {
                return;
            }
            RefreshCraft(session, field, found);
            if (!MaidRules.IsCrafting(found)) {
                session.Send(MaidCraftItemPacket.MeretReceiveResult(MaidRules.CraftNoRecord));
                return;
            }
            MaidTable.Recipe? recipe = table.Recipes?.GetValueOrDefault(found.CraftRecipeId);
            if (recipe == null) {
                return; // the recipe left the table: the craft stays until it is cancelled
            }
            (Item? product, bool jackpot) = MakeProduct(session, field, found, table, recipe, false);
            if (product == null) {
                return;
            }
            long now = DateTime.UtcNow.ToEpochSeconds();
            long cost = Math.Max(0L, Lua.CalcManufactureCompleteByMerat(MaidRules.CraftReadyTime(found) - now));
            lock (session.Item) {
                if (!HasMerets(session, cost)) {
                    session.Send(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_err_lack_merat));
                    return;
                }
                if (!session.Item.Inventory.HasRoomFor(product)) {
                    // The craft stays until there is room. The client has no receive result for a full bag and has
                    // already shown the maid's receive line (GetMaidText 2) when it sent the request, so the bag-full
                    // notice says why nothing came.
                    session.Send(ItemInventoryPacket.Error(ItemInventoryError.s_err_inventory));
                    return;
                }
                // TryTakeMeret checks and takes in one step, so a balance spent meanwhile is found before anything is
                // stored. Its packet and use_merat go out once the take is stored.
                if (cost > 0 && !session.Currency.TryTakeMeret(cost, notify: false)) {
                    session.Send(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_err_lack_merat));
                    return;
                }
            }
            GiveProduct(session, field, found, recipe, product, jackpot, cost, MaidCraftItemPacket.MeretReceiveResult, () => {
                if (!MaidRules.IsCrafting(found)) {
                    session.Send(MaidCraftItemPacket.MeretReceiveResult(MaidRules.CraftNoRecord));
                }
            });
        });
    }

    private static bool HasMerets(GameSession session, long cost) => session.Currency.CanAddMeret(-cost) == -cost;

    // The end of a receive (6, 7 or 9): the craft cleared, the closeness and mood it gives the maid, the |cost| merets
    // the caller took and the product's row are stored in one transaction, then the product goes into the bag. Before,
    // the clear was a commit of its own and the product was written after it: a crash or a failed write in between left
    // the craft received with nothing given.
    // The clear is tested against the craft this field holds: of two receives of one craft (the home open in two
    // channels) only one clears it, and only that one gives the product. Not stored: the merets come back, the craft
    // stays, and the client gets the craft as stored, then |notStored| answers.
    // Not under the bag lock, since a session save takes the account lock and then the bag lock; a bag filled since the
    // caller's room check gets the product by mail. It stays on the field thread, as every paid store of a field
    // handler: the save of a move runs there too, so it never falls between the store and the bag.
    private void GiveProduct(GameSession session, FieldManager field, Maid maid, MaidTable.Recipe recipe, Item product, bool jackpot,
                             long cost, Func<int, ByteWriter> answer, Action notStored) {
        IReadOnlyDictionary<int, int> exps = TableMetadata.MaidTable.Exps ?? new Dictionary<int, int>();
        float expRate = (float) session.Player.Stats.Values[SpecialAttribute.MaidExp].Multiplier();
        (int recipeId, long start, int duration) = (maid.CraftRecipeId, maid.CraftStartTime, maid.CraftDuration);
        (int level, int exp, int mood) = (maid.Level, maid.Exp, maid.Mood);
        int gained = 0;
        (int itemId, int amount, int rarity) = (product.Id, product.Amount, product.Rarity);
        bool craftRefused = false;
        StoredGift? gift = StoredGift.Store(session, [product], alsoSave: db => {
            craftRefused = !db.SetMaidCraft(maid.Uid, recipeId, start, 0, 0, 0);
            if (craftRefused) {
                return false;
            }
            gained = MaidRules.Finish(maid, recipe, expRate, exps, Constants.MaidAffinityMax);
            return db.SaveMaid(maid);
        }, undo: () => {
            (maid.Level, maid.Exp, maid.Mood) = (level, exp, mood);
            (maid.CraftRecipeId, maid.CraftStartTime, maid.CraftDuration) = (recipeId, start, duration);
            if (cost > 0) {
                session.Currency.ReturnMeret(cost);
            }
        }, refused: () => craftRefused);
        if (gift == null) {
            field.ReloadMaidCraft(maid);
            SendRecord(session, maid);
            notStored();
            return;
        }
        if (cost > 0) {
            session.Currency.NotifyMeretTaken(cost);
            Logger.Information("Maid craft {RecipeId} of maid {MaidUid} received for {Cost} merets by {CharacterId}",
                recipeId, maid.Uid, cost, session.CharacterId);
        }
        gift.Hand();
        field.ShowMaid(maid);
        CountReceive(session, maid, itemId, level, jackpot);
        session.Send(MaidCraftItemPacket.Remove(maid.Uid));
        session.Send(answer(jackpot ? MaidRules.CraftJackpot : MaidRules.CraftReceived));
        session.Send(MaidCraftItemPacket.Reward(itemId, amount, rarity, gained, jackpot));
    }

    // A cancelled craft gives nothing back.
    private static void HandleCancel(GameSession session, IByteReader packet) {
        long maidUid = packet.ReadLong();
        FieldManager? field = session.Field;
        Maid? found = field?.GetMaid(maidUid);
        if (field == null || found == null || found.OwnerId != session.AccountId) {
            return;
        }
        field.Scheduler.Schedule(() => {
            Maid? maid = field.GetMaid(maidUid);
            if (!MaidRules.StillPlaced(maid, found) || found.OwnerId != session.AccountId || session.Field != field) {
                return;
            }
            RefreshCraft(session, field, found);
            if (!MaidRules.IsCrafting(found)) {
                return;
            }
            if (!field.SetMaidCraft(found, 0, 0, 0)) {
                SendRecord(session, found);
                return;
            }
            session.Send(MaidCraftItemPacket.Remove(maidUid));
            session.Send(MaidCraftItemPacket.CancelResult(MaidRules.CraftCancelled));
        });
    }

    // A copy without a craft may predate one another channel started: it is read again from storage, and a craft
    // found there is sent as the maid's record before the receive or cancel answers from it.
    private static void RefreshCraft(GameSession session, FieldManager field, Maid maid) {
        if (MaidRules.IsCrafting(maid) || !field.ReloadMaidCraft(maid) || !MaidRules.IsCrafting(maid)) {
            return;
        }
        session.Send(MaidCraftItemPacket.Add(maid));
    }

    // The craft record of a maid as stored, after another channel changed it: the record while it crafts, else its
    // removal.
    private static void SendRecord(GameSession session, Maid maid) {
        session.Send(MaidRules.IsCrafting(maid) ? MaidCraftItemPacket.Add(maid) : MaidCraftItemPacket.Remove(maid.Uid));
    }
}
