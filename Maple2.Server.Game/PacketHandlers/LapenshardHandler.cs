using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools;

namespace Maple2.Server.Game.PacketHandlers;

public class LapenshardHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Lapenshard;

    private enum Command : byte {
        Equip = 1,
        Unequip = 2,
        AddLapenshard = 3,
        AddFodder = 4,
        Upgrade = 5,
        Unknown = 6,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required TableMetadataStorage TableMetadata { private get; init; }
    public required ItemMetadataStorage ItemMetadata { private get; init; }
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Equip:
                HandleEquip(session, packet);
                return;
            case Command.Unequip:
                HandleUnequip(session, packet);
                return;
            case Command.AddLapenshard:
                HandleAddLapenshard(session, packet);
                return;
            case Command.AddFodder:
                HandleAddFodder(session, packet);
                return;
            case Command.Upgrade:
                HandleUpgrade(session, packet);
                return;
            case Command.Unknown: // "OnFillIngredientDebug": the dialog's debug-mode button
                if (!GmCheck.Allow(session, OpCode, (int) command)) {
                    return;
                }

                HandleUnknown(session, packet);
                return;
        }
    }

    // Limit content of a map on which no lapenshard is put on, taken off or upgraded.
    public const int LapenshardLimitContent = 0x200;

    // The client asks this right before each of these sends (FUN_140c62520, uilapenshardsystemdialog.cpp:2023, from
    // LapenshardSlot::SendLapenshard, "OnUnmountEquipSlot", "OnAction" and SendLapenshardMode3): no battle stance
    // (s_lapenshard_disable_battle) and no map with limit content 0x200 (s_lapenshard_disable_field). It shows the text
    // itself and sends nothing, so a request it could not send changes nothing here. Mode 4 has no such check.
    internal static bool Refused(GameSession session) {
        return session.Field != null && (session.Player.ShowsBattleStance(Environment.TickCount64)
                                         || (session.Field.Metadata.Property.LimitContent & LapenshardLimitContent) != 0);
    }

    private static void HandleEquip(GameSession session, IByteReader packet) {
        var slot = packet.Read<LapenshardSlot>();
        long itemUid = packet.ReadLong();
        if (Refused(session)) {
            return;
        }

        session.Config.EquipLapenshard(itemUid, slot);
    }

    private static void HandleUnequip(GameSession session, IByteReader packet) {
        var slot = packet.Read<LapenshardSlot>();
        if (Refused(session)) {
            return;
        }

        session.Config.UnequipLapenshard(slot);
    }

    private static void HandleAddLapenshard(GameSession session, IByteReader packet) {
        long itemUid = packet.ReadLong();
        int itemId = packet.ReadInt();
        var slot = packet.Read<LapenshardSlot>();

        if (Refused(session) || GetLapenshardId(session, itemUid, slot) != itemId) {
            return;
        }

        session.Send(LapenshardPacket.Preview());
    }

    private static void HandleAddFodder(GameSession session, IByteReader packet) {
        long itemUid = packet.ReadLong();
        int itemId = packet.ReadInt();
        packet.Read<LapenshardSlot>(); // You shouldn't be able to add an equip as fodder.
        int amount = packet.ReadInt();

        Item? item = session.Item.Inventory.Get(itemUid, InventoryType.Lapenshard);
        if (item == null || item.Id != itemId || item.Amount < amount) {
            return;
        }

        session.Send(LapenshardPacket.Preview());
    }

    private void HandleUpgrade(GameSession session, IByteReader packet) {
        long lapenshardUid = packet.ReadLong();
        int lapenshardId = packet.ReadInt();
        var slot = packet.Read<LapenshardSlot>();

        var fodders = new Dictionary<long, int>();
        int count = packet.ReadInt();
        for (int i = 0; i < count; i++) {
            long fodderUid = packet.ReadLong(); // Uid
            int fodderAmount = packet.ReadInt(); // Amount
            fodders[fodderUid] = fodderAmount;
        }

        if (Refused(session) || !TryUpgrade(session, lapenshardUid, lapenshardId, slot, fodders)) {
            // A refused upgrade answers as a failed one. The client sends mode 5 and waits in state 2 with the upgrade
            // animation running; only a Lapenshard 5 of the source's item id leaves that state, and with success false
            // it shows the result page as failed (src/ms2/guess/uilapenshardsystemdialog.cpp:1788 vfunc_9 case 5 ->
            // vfunc_2(7) -> ShowUpgradeResult(false), :2184 SendLapenshardMode5). Nothing was taken. The uid is the one
            // the success answer would carry (0 for a bag lapenshard); the client reads only the item id and the flag.
            session.Send(LapenshardPacket.Upgrade(lapenshardUid > 0 ? 0 : lapenshardUid, lapenshardId, slot, success: false));
        }
    }

    private bool TryUpgrade(GameSession session, long lapenshardUid, int lapenshardId, LapenshardSlot slot, Dictionary<long, int> fodders) {
        if (!TableMetadata.LapenshardUpgradeTable.Entries.TryGetValue(lapenshardId, out LapenshardUpgradeTable.Entry? entry)) {
            return false;
        }
        if (fodders.Values.Sum(amount => (long) amount) != entry.RequireCount) {
            return false;
        }
        // A last tier has no next item (NextItemId 0). The client lists only shards it can upgrade for this dialog
        // (FUN_140c60920 with bTableOnly, uilapenshardsystemdialog.cpp:2275/2310, the source panel at :1167), so it
        // never sends one. The worn upgrade wrote 0 into the slot, which no unequip or equip could free after that.
        if (entry.NextItemId <= 0 || !ItemMetadata.TryGet(entry.NextItemId, out ItemMetadata? nextItem)) {
            return false;
        }

        IReadOnlyList<(long Uid, int Amount)>? cost;
        Item? held;
        lock (session.Item) {
            if (GetLapenshardId(session, lapenshardUid, slot) != lapenshardId) {
                return false;
            }
            // An expired bag shard is not upgraded (the upgrade keeps its end time, Item.Mutate). A locked one is: the
            // client's source panel lists bound and locked shards (bWithBound 1, uilapenshardsystemdialog.cpp:1167).
            if (lapenshardUid > 0 && session.Item.Inventory.Get(lapenshardUid, InventoryType.Lapenshard)?.IsExpired() != false) {
                return false;
            }
            foreach ((long uid, int amount) in fodders) {
                Item? fodder = session.Item.Inventory.Get(uid, InventoryType.Lapenshard);
                if (fodder == null || !LapenshardRules.IsMaterialAmount(amount, fodder.Amount, uid == lapenshardUid)) {
                    return false; // Invalid amount for fodder
                }
                if (!fodder.IsSpendable()) {
                    return false; // A locked or expired fodder is not taken
                }
                if (!TableMetadata.LapenshardUpgradeTable.Entries.TryGetValue(fodder.Id, out LapenshardUpgradeTable.Entry? fodderEntry)) {
                    return false; // Fodder is not a valid lapenshard
                }
                if (fodderEntry.GroupId != entry.GroupId) {
                    return false; // Fodder group does not match lapenshard being upgraded
                }
            }
            if (session.Currency.CanAddMeso(-entry.Meso) != -entry.Meso) {
                return false;
            }

            cost = PlanCost(session, lapenshardUid, fodders, entry);
            if (cost == null) {
                return false;
            }
            held = session.Item.Inventory.Get(lapenshardUid, InventoryType.Lapenshard);
        }

        // Stored outside the bag lock: the save takes the account lock, which a session save holds while it waits for
        // the bag.
        if (lapenshardUid > 0) {
            if (held == null || !UpgradeInventoryLapenshard(session, held, nextItem, cost, entry)) {
                return false;
            }
            // KMS2 answers with uid 0 for a bag lapenshard too (the old item is gone by now).
            session.Send(LapenshardPacket.Upgrade(0, lapenshardId, slot));
            CountUpgrade(session, entry);
            return true;
        }
        if (!UpgradeEquipLapenshard(session, slot, lapenshardId, cost, entry)) {
            return false;
        }
        session.Config.LoadLapenshard();
        session.Send(LapenshardPacket.Upgrade(lapenshardUid, lapenshardId, slot));
        CountUpgrade(session, entry);
        return true;
    }

    // A fusion always succeeds: the upgrade table has no rate, so lapenshard_upgrade_fail (21100058) is never due.
    // A refusal is not a try, so it counts nothing.
    private void CountUpgrade(GameSession session, LapenshardUpgradeTable.Entry entry) {
        session.ConditionUpdate(ConditionType.lapenshard_upgrade_try);
        session.ConditionUpdate(ConditionType.lapenshard_upgrade_success);
        session.ConditionUpdate(ConditionType.lapenshard_upgrade_result,
            targetLong: LapenshardRules.ResultTier(TableMetadata.LapenshardUpgradeTable, entry));
    }

    // Gets the ItemId of the Lapenshard from either Inventory or Equip.
    private static int GetLapenshardId(GameSession session, long uid, LapenshardSlot slot) {
        if (uid > 0) {
            return session.Item.Inventory.Get(uid, InventoryType.Lapenshard)?.Id ?? -1;
        }
        return session.Config.TryGetLapenshard(slot);
    }

    // The cost in the order KMS2 takes it: the fodder lapenshards, the meso, then the ingredients.
    // The crystals are counted after the running SaleLapenshardUpgradeRGB events' highest rate
    // (CGameRule::GetLapenshardUpgradeSaleRate, the counts the dialog checks and shows).
    private static IngredientInfo[] CostIngredients(GameSession session, LapenshardUpgradeTable.Entry entry) {
        // The global client has no such event: its dialog shows the full counts.
        int saleRate = ClientVersion.IsGms2 ? 0 : EventSaleRules.HighestRate(session.FindEvent(GameEventType.SaleLapenshardUpgradeRGB));
        return entry.Ingredients
            .Select(ingredient => new IngredientInfo(ingredient.ItemTag,
                LapenshardRules.SaleIngredientAmount(ingredient.ItemTag, ingredient.Amount, saleRate)))
            .ToArray();
    }

    // The bag stacks an upgrade takes (the fodders, a bag lapenshard itself, then the crystals), each uid once, or null
    // when the bag does not hold them.
    private static IReadOnlyList<(long Uid, int Amount)>? PlanCost(GameSession session, long lapenshardUid, Dictionary<long, int> fodders, LapenshardUpgradeTable.Entry entry) {
        IReadOnlyList<(long Uid, int Amount)>? crystals = session.Item.Inventory.PlanConsume(CostIngredients(session, entry));
        if (crystals == null) {
            return null;
        }
        IEnumerable<(long, int)> source = lapenshardUid > 0 ? [(lapenshardUid, 1)] : [];
        return fodders.Select(fodder => (fodder.Key, fodder.Value)).Concat(source).Concat(crystals)
            .GroupBy(part => part.Item1)
            .Select(group => (group.Key, group.Sum(part => part.Item2)))
            .ToList();
    }

    // The upgraded lapenshard, the meso and the bag stacks are stored in one save or not at all (StoredGift). Before, all
    // of it was in memory until the next session save. It goes to the bag, or by mail when that is full (a piece taken
    // off a stack frees no slot).
    private static bool UpgradeInventoryLapenshard(GameSession session, Item held, ItemMetadata nextItem, IReadOnlyList<(long Uid, int Amount)> cost,
            LapenshardUpgradeTable.Entry entry) {
        Item upgraded = held.Clone(newRow: true).Mutate(nextItem, Constant.LapenshardGrade);
        upgraded.Amount = 1;
        long sends = session.Currency.MesoSends;
        if (!session.Currency.TryTakeMeso(entry.Meso, notify: false)) {
            return false;
        }
        if (!StoredGift.Give(session, [upgraded], cost, undo: () => session.Currency.ReturnHeldMeso(entry.Meso, sends))) {
            return false;
        }
        session.Currency.NotifyMeso();
        return true;
    }

    // The worn shard's next tier, the meso and the bag rows of the cost are stored in one save or not at all, as the
    // worn equip stores its rows (ConfigManager.EquipLapenshard). The cost was taken in memory only and the slot left
    // to the next session save, so an unequip in between stored the new tier without the cost. The old tier's
    // effects end with it; the new tier's start at once (they started only at the next field entry).
    private bool UpgradeEquipLapenshard(GameSession session, LapenshardSlot slot, int lapenshardId,
            IReadOnlyList<(long Uid, int Amount)> cost, LapenshardUpgradeTable.Entry entry) {
        if (!session.Currency.TryTakeMeso(entry.Meso, notify: false)) {
            return false;
        }
        session.Config.SetLapenshard(slot, entry.NextItemId);
        bool taken = true;
        var held = new List<int>();
        if (!session.TrySavePurchase(db => {
                session.Config.Save(db);
                foreach ((long uid, int amount) in cost) {
                    if (!session.Item.Inventory.SaveConsumed(db, uid, amount)) {
                        return false;
                    }
                }
                // Under the account lock, so no session save between the commit and memory writes the old amounts.
                db.AfterCommit(() => {
                    foreach ((long uid, int amount) in cost) {
                        taken &= session.Item.Inventory.ConsumeStored(uid, amount, held);
                    }
                });
                return true;
            }, undo: () => {
                session.Config.SetLapenshard(slot, lapenshardId);
                session.Currency.ReturnMeso(entry.Meso, notify: false);
            })) {
            return false;
        }
        session.Item.Inventory.UpdateHeld(held);
        session.Currency.NotifyMeso();
        if (!taken) {
            Logger.Error("Lapenshard upgrade of slot {Slot}: a stored cost was not taken from the bag of {CharacterId}", slot, session.CharacterId);
        }

        if (ItemMetadata.TryGet(lapenshardId, out ItemMetadata? old)) {
            session.Player.Buffs.Remove(old.AdditionalEffects.Select(effect => (effect.Id, session.Player.ObjectId)).ToArray());
        }
        session.Config.RefreshLapenshardBuffs();
        return true;
    }

    private static void HandleUnknown(GameSession session, IByteReader packet) {
        int itemId = packet.ReadInt();
    }
}
