using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.LuaFunctions;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

public class RevivalHandler : FieldPacketHandler {
    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required ServerTableMetadataStorage ServerTableMetadata { private get; init; }
    // ReSharper restore All
    #endregion

    public override RecvOp OpCode => RecvOp.Revival;

    private enum Command : byte {
        SafeRevive = 0,
        CouponRevive = 1,
        InstantRevive = 2,
        SummonRevive = 3,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.SafeRevive:
                HandleSafeRevive(session);
                return;
            case Command.InstantRevive:
                HandleInstantRevive(session, packet);
                return;
            case Command.CouponRevive:
                HandleCouponRevive(session, packet);
                return;
            case Command.SummonRevive:
                HandleSummonRevive(session, packet);
                return;
        }
    }

    /// <summary>
    /// Handles normal revival (from tombstone hits or manual revival)
    /// </summary>
    private void HandleSafeRevive(GameSession session) {
        if (session.Field is null) return;
        // A map's doNotRevivalHere closes only the revives in place (modes 1 and 2): the client's safe button
        // (UIRevivalDialog::FUN_141abb600) sends mode 0 on every map, the survival lobby included, so refusing it left
        // the player dead until the map closed. A fallen participant of a running survival game stays down and watches.
        long characterId = session.CharacterId;
        if (RevivalRules.SafeReviveRefused(session.Field.Survival?.InRunningGame(characterId) == true,
                session.Field.Survival?.Playing(characterId) == true)) {
            Logger.Debug("Safe revive refused for {CharacterId}: fallen in a running survival game", characterId);
            return;
        }
        // With the room's default revival limit used up the client turns this button into "leave the dungeon"
        // (UIRevivalDialog::GetFirstButtonLabel) and does not send the request.
        bool inDungeon = session.Field is DungeonFieldManager;
        if (inDungeon && !session.Dungeon.HasDefaultRevivalLeft()) {
            Logger.Debug("Safe revive refused for {CharacterId}: dungeon revival limit used up", session.CharacterId);
            return;
        }
        // A map that sends its dead to another one: the player stays down until that map is open.
        int returnId = session.Field.Metadata.Property.RevivalReturnId;
        if (returnId != 0 && returnId != session.Field.Metadata.Id) {
            session.WhenMapReady(returnId, 0, 0, () => Revive(session, inDungeon));
        } else {
            Revive(session, inDungeon);
        }
    }

    private void Revive(GameSession session, bool inDungeon) {
        // Revive player - this will handle moving to spawn point
        if (session.Player.Revive()) {
            session.Player.Tombstone = null;
            if (inDungeon) {
                session.Dungeon.CountDefaultRevival();
            }
        } else {
            Logger.Debug("Safe revive ignored for {CharacterId}: dead {Dead}, tombstone {Tombstone}",
                session.CharacterId, session.Player.IsDead, session.Player.Tombstone != null);
        }
    }

    /// <summary>
    /// Handles instant revival (using mesos or voucher)
    /// </summary>
    private void HandleInstantRevive(GameSession session, IByteReader packet) {
        if (session.Field is null) return;
        bool useVoucher = packet.ReadBool();
        // The home's revival row leaves the client's dialog without its in-place button (UIRevivalDialog::FUN_141abcb90),
        // which is the only sender of 1 and 2.
        if (HomeRowCheck.Blocks(session, HomePermission.Revival)) {
            Logger.Debug("Instant revive refused for {CharacterId}: the home's revival row", session.CharacterId);
            return;
        }

        // The client prices this button with CalcRevivalMeso(level, remaining daily count, 0)
        // (UIRevivalDialog::RefreshMesoButton); CalcRevivalPrice is a different, much smaller fee.
        int totalMaxCount = Lua.GetMesoRevivalDailyMaxCount();
        int remaining = Math.Max(totalMaxCount - session.Config.InstantReviveCount, 0);
        // The third argument is the client's meso revival event flag (CGameRule::FUN_140477d10): 1 while a
        // MesoRevival event for everyone runs, a flat 10000 before the fee cut.
        ConstantsTable constants = ServerTableMetadata.ConstantsTable;
        bool homeField = session.Field.Metadata.Property.Type == MapType.Home;
        bool mesoEvent = RevivalRules.MesoEventOn(session.FindEvent(GameEventType.MesoRevival));
        long cost = useVoucher ? 0 : RevivalRules.MesoCost(Lua.CalcRevivalMeso(session.Player.Value.Character.Level, remaining, mesoEvent ? 1 : 0),
            constants.MesoRevivalFeeReduceLimit, (float) session.Player.Stats.Values[SpecialAttribute.ReduceMesoRevivalFee].Multiplier(),
            homeField);
        int debuffCode = constants.MeratRevivalDebuffCode;
        bool debuffEnabled = debuffCode != 0 && session.Player.Buffs.EnumerateBuffs(debuffCode).Any(buff => buff.Enabled);
        MesoReviveRefusal refusal = RevivalRules.MesoRevive(
            dead: session.Player.IsDead && session.Player.Tombstone != null,
            noRevivalHere: session.Field.Metadata.Property.NoRevivalHere,
            buffBlocks: HasNoRevivalBuff(session),
            useVoucher: useVoucher,
            hasVoucher: session.Item.Inventory.Find(ItemTag.FreeReviveCoupon).Any(),
            usedToday: session.Config.InstantReviveCount,
            dailyMax: totalMaxCount,
            meso: session.Currency.Meso,
            cost: cost,
            debuffAllows: RevivalRules.DebuffAllows(debuffCode, debuffEnabled, session.Field.Metadata.Property.InfiniteMeretRevival),
            homeField: homeField,
            dungeonDisables: RevivalRules.DungeonDisablesMeso(
                session.Field is DungeonFieldManager { DungeonMetadata.Limit.DisableMesoRevival: true },
                ServerTableMetadata.FeatureTable.IsOn(RevivalRules.DungeonLimitMesoRevivalFeature)),
            mesoEvent: mesoEvent);
        if (refusal != MesoReviveRefusal.None) {
            Logger.Debug("Instant revive refused for {CharacterId}: {Refusal}", session.CharacterId, refusal);
            return;
        }

        // The fee is held here without a packet (the revive sends packets, and a spend on another thread could
        // come in between) and given back when the revive does not happen; the packet goes out after the revive.
        if (!useVoucher && !session.Currency.TryTakeMeso(cost, notify: false)) {
            Logger.Debug("Instant revive refused for {CharacterId}: {Refusal}", session.CharacterId, MesoReviveRefusal.LackMeso);
            return;
        }
        // The coupon is taken before the revive, as the fee is: taken after it with the result not read, a coupon
        // gone meanwhile gave the revive for nothing. A revive that then does not happen keeps it taken (a race with
        // another revive), which loses a coupon rather than giving a revive free.
        if (useVoucher && !session.Item.Inventory.Consume([new IngredientInfo(ItemTag.FreeReviveCoupon, 1)])) {
            Logger.Debug("Instant revive refused for {CharacterId}: the coupon could not be taken", session.CharacterId);
            return;
        }

        // The count goes up first: the revive sends it. Paid only once the revive has happened. The free
        // revive of a home field and a meso revive while a meso revival event runs leave the count alone.
        bool counts = RevivalRules.CountsTowardDailyMax(homeField && !useVoucher, mesoEvent && !useVoucher);
        if (counts) {
            session.Config.InstantReviveCount++;
        }
        if (!session.Player.Revive(true)) {
            if (counts) {
                session.Config.InstantReviveCount--;
            }
            if (!useVoucher) {
                session.Currency.ReturnMeso(cost, notify: false);
            }
            return;
        }
        session.Player.Tombstone = null;
        if (useVoucher) {
            session.Send(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_revival_use_coupon));
        } else {
            session.Currency.NotifyMeso();
        }
    }

    // Client UIRevivalDialog::SendRevivalMode1: the meret revive in place. The byte is the "m_coupon" checkbox:
    // 1 = pay with a free revive coupon (item tag 4), 0 = pay the merets the button shows.
    private void HandleCouponRevive(GameSession session, IByteReader packet) {
        bool useCoupon = packet.ReadBool();
        if (session.Field is null) return;
        if (HomeRowCheck.Blocks(session, HomePermission.Revival)) {
            Logger.Debug("Meret revive refused for {CharacterId}: the home's revival row", session.CharacterId);
            return;
        }

        ConstantsTable constants = ServerTableMetadata.ConstantsTable;
        int debuffCode = constants.MeratRevivalDebuffCode;
        Buff? debuff = debuffCode == 0 ? null : session.Player.Buffs.EnumerateBuffs(debuffCode).FirstOrDefault();
        int stacks = debuff?.Stacks ?? 0;
        // "Can pay" on the client is CClientPlatformBase::vfunc_40 (ms2clientplatformbase.cpp:316): the meret
        // balance alone. The red meret balance (vfunc_41) counts only with feature 0x43, which is off here.
        long cost = RevivalRules.MeretCost(Lua.CalcRevivalMerat(session.Player.Value.Character.Level, stacks),
            constants.MeratRevivalFeeReduceLimit, (float) session.Player.Stats.Values[SpecialAttribute.ReduceMeretRevivalFee].Multiplier());
        // The payment is tested first and taken only once the revive has happened.
        MeretReviveRefusal refusal = RevivalRules.MeretRevive(
            dead: session.Player.IsDead && session.Player.Tombstone != null,
            noRevivalHere: session.Field.Metadata.Property.NoRevivalHere,
            dungeonDisables: session.Field is DungeonFieldManager { DungeonMetadata.Limit.DisableMeretRevival: true },
            buffBlocks: HasNoRevivalBuff(session),
            // The constant LimitMeratRevival closes the meret revive for a whole locale (1 for NA in the client's
            // table; UIRevivalDialog::FUN_141abc930 hides the button). Ingest takes the client's row for it.
            localeClosed: constants.LimitMeratRevival != 0,
            debuffAllows: RevivalRules.DebuffAllows(debuffCode, debuffCode != 0 && session.Player.Buffs.EnumerateBuffs(debuffCode).Any(buff => buff.Enabled),
                session.Field.Metadata.Property.InfiniteMeretRevival),
            // The client sends the ticked box without a coupon only through its meret confirm box, which this
            // mode does not carry; a ticked box with no coupon held is refused and no merets are taken.
            useCoupon: useCoupon,
            hasCoupon: session.Item.Inventory.Find(ItemTag.FreeReviveCoupon).Any(),
            meret: session.Currency.Meret,
            cost: cost);
        if (refusal == MeretReviveRefusal.LackMeret) {
            session.Send(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_err_lack_merat));
        }
        if (refusal != MeretReviveRefusal.None) {
            Logger.Debug("Meret revive refused for {CharacterId}: {Refusal}", session.CharacterId, refusal);
            return;
        }

        // The merets are taken before the revive, without a packet (another thread can take them too: a wedding hall
        // paid by the partner), shown after it as before, and given back when the revive does not happen.
        if (!useCoupon && !session.Currency.TryTakeMeret(cost, notify: false)) {
            session.Send(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_err_lack_merat));
            return;
        }
        // The coupon before the revive too (see the meso revive).
        if (useCoupon && !session.Item.Inventory.Consume([new IngredientInfo(ItemTag.FreeReviveCoupon, 1)])) {
            Logger.Debug("Meret revive refused for {CharacterId}: the coupon could not be taken", session.CharacterId);
            return;
        }
        if (!session.Player.Revive(true)) {
            if (!useCoupon) {
                session.Currency.ReturnMeret(cost);
            }
            return;
        }
        session.Player.Tombstone = null;
        if (useCoupon) {
            session.Send(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_revival_use_coupon));
        } else {
            session.Currency.NotifyMeretTaken(cost);
        }
        if (debuffCode != 0) {
            session.Player.Buffs.AddBuff(session.Player, session.Player, debuffCode, 1, session.Field.FieldTick);
        }
    }

    // Client UIRevivalDialog::FUN_141abdab0 (uirevivaldialog.cpp:801), called by both revive-in-place buttons
    // (:441 merets or coupon, :496 mesos): an enabled buff with disableRevivalHere refuses with
    // s_msg_revival_merat_cannot_here_debuff. The return-to-town revive (mode 0) has no such test.
    private static bool HasNoRevivalBuff(GameSession session) {
        return BuffManager.BlocksRevival(session.Player.Buffs.EnumerateBuffs());
    }

    // Client StateSummonRevive (statesummon.cpp:787): the pet of a dead owner sends this when its 3000 ms state runs
    // out, from every client that shows the pet; only the owner's own client counts. The pet revives its owner at once,
    // no cost; the Tombstone packet after the revive carries the pet flag.
    private void HandleSummonRevive(GameSession session, IByteReader packet) {
        int objectId = packet.ReadInt();
        if (session.Field?.Pets.TryGetValue(objectId, out FieldPet? pet) != true || pet.OwnerId != session.Player.ObjectId) {
            return;
        }
        if (!pet.TryRevive(session.Field.FieldTick, out string refusal)) {
            Logger.Debug("Revival by pet {ObjectId} of {CharacterId} refused: {Refusal}", objectId, session.CharacterId, refusal);
        }
    }
}
