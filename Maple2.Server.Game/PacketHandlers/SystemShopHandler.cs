using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

public class SystemShopHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.SystemShop;

    // Style Coin shop title entry (stringshoptitle.xml: 249, Style Coin Shop); preferred when ShopTable holds multiple StyleCrate shops.
    private const int StyleCrateShopId = 249;

    private enum Command : byte {
        Arena = 3,
        Fishing = 4,
        Mentee = 6,
        Mentor = 7,
        StyleCrate = 9,
        Item = 10,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required ServerTableMetadataStorage ServerTableMetadata { private get; init; }
    private ConstantsTable Constants => ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        if (DesignLabRules.RefusesTransfer(session)) {
            return;
        }
        switch (command) {
            case Command.Arena:
                HandleArena(session, packet);
                break;
            case Command.Fishing:
                HandleFishing(session, packet);
                break;
            case Command.Mentee:
                HandleMentee(session, packet);
                break;
            case Command.Mentor:
                HandleMentor(session, packet);
                break;
            case Command.StyleCrate:
                HandleStyleCrate(session, packet);
                break;
            case Command.Item:
                HandleItem(session, packet);
                break;
            default:
                HandleOther(session, packet, command);
                break;
        }
    }

    private void HandleArena(GameSession session, IByteReader packet) {
        bool openShop = packet.ReadBool();
        if (!openShop) {
            session.Shop.ClearActiveShop();
            return;
        }

        if (!session.NpcMetadata.TryGet(Constants.SystemShopNPCIDHonorToken, out NpcMetadata? npc)) {
            return;
        }

        session.Shop.Load(npc.Basic.ShopId, Constants.SystemShopNPCIDHonorToken);
        session.Send(SystemShopPacket.Arena());
    }

    private void HandleFishing(GameSession session, IByteReader packet) {
        bool openShop = packet.ReadBool();
        if (!openShop) {
            session.Shop.ClearActiveShop();
            return;
        }
        if (!session.NpcMetadata.TryGet(Constants.SystemShopNPCIDFishing, out NpcMetadata? npc)) {
            return;
        }

        session.Shop.Load(npc.Basic.ShopId, npc.Id);
        session.Send(SystemShopPacket.Fishing());
    }

    private void HandleMentee(GameSession session, IByteReader packet) {
        bool openShop = packet.ReadBool();
        if (!openShop) {
            session.Shop.ClearActiveShop();
            return;
        }

        if (!session.NpcMetadata.TryGet(Constants.SystemShopNPCIDMentee, out NpcMetadata? npc)) {
            return;
        }

        session.Shop.Load(npc.Basic.ShopId, npc.Id);
        session.Send(SystemShopPacket.Mentee());
    }

    private void HandleMentor(GameSession session, IByteReader packet) {
        bool openShop = packet.ReadBool();
        if (!openShop) {
            session.Shop.ClearActiveShop();
            return;
        }

        if (!session.NpcMetadata.TryGet(Constants.SystemShopNPCIDMentor, out NpcMetadata? npc)) {
            return;
        }

        session.Shop.Load(npc.Basic.ShopId, npc.Id);
        session.Send(SystemShopPacket.Mentor());
    }

    private sealed record StyleCrateCache(ShopTable Table, ShopMetadata? Shop);
    private volatile StyleCrateCache? styleCrateCache;

    // Style Coin shop (ToggleShopTab(9) in uigamemenudialog.cpp:2209 and uiitemlulluboxdialog.cpp:331;
    // UIShopDialog::vfunc_67 sends (9, 0) on close, uishopdialog.cpp:712-713; OnLoadComplete uses
    // ShopFrameType.StyleCrate (3) for UIShopDialogPSSB and s_shop_text_notice_pssb, uishopdialog.cpp:860-865, 3755).
    private void HandleStyleCrate(GameSession session, IByteReader packet) {
        bool openShop = packet.ReadBool();
        if (!openShop) {
            session.Shop.ClearSystemShop((byte) Command.StyleCrate);
            return;
        }

        ShopMetadata? shop = FindStyleCrateShop(session.ServerTableMetadata.ShopTable);
        if (shop == null) {
            Logger.Debug("System shop kind {Kind} opened by {CharacterId}: no StyleCrate shop in ShopTable", (byte) Command.StyleCrate, session.CharacterId);
            return;
        }

        session.Shop.Load(shop.Id, systemShopKind: (byte) Command.StyleCrate);
        session.Send(SystemShopPacket.StyleCrate());
    }

    internal ShopMetadata? FindStyleCrateShop(ShopTable table) {
        StyleCrateCache? cached = styleCrateCache;
        if (cached != null && ReferenceEquals(cached.Table, table)) {
            return cached.Shop;
        }

        ShopMetadata? found = ResolveStyleCrateShop(table);
        styleCrateCache = new StyleCrateCache(table, found);
        return found;
    }

    private static ShopMetadata? ResolveStyleCrateShop(ShopTable table) {
        if (table.Entries.TryGetValue(StyleCrateShopId, out ShopMetadata? preferred) && preferred.FrameType == ShopFrameType.StyleCrate) {
            return preferred;
        }

        ShopMetadata? fallback = null;
        if (table.Entries is Dictionary<int, ShopMetadata> dict) {
            foreach (ShopMetadata entry in dict.Values) {
                if (entry.FrameType == ShopFrameType.StyleCrate && (fallback == null || entry.Id < fallback.Id)) {
                    fallback = entry;
                }
            }
            return fallback;
        }

        foreach (ShopMetadata entry in table.Entries.Values) {
            if (entry.FrameType == ShopFrameType.StyleCrate && (fallback == null || entry.Id < fallback.Id)) {
                fallback = entry;
            }
        }
        return fallback;
    }

    private void HandleItem(GameSession session, IByteReader packet) {
        bool openShop = packet.ReadBool();
        if (!openShop) {
            session.Shop.ClearActiveShop();
            return;
        }

        // An item id, not a held item: the bag sends a shop item it holds (invenslot.cpp:855-866), but the Meret Market
        // home product's Coin Shop button (uimeratmarketdialog.cpp:4145) and the gacha box dialog (uiitemgachaboxdialog.cpp:422)
        // send the gacha's coin item, which the player need not hold. The shop is the item's own (CItemData::GetShopId).
        int itemId = packet.ReadInt();
        if (!session.ItemMetadata.TryGet(itemId, out ItemMetadata? metadata) || metadata.Property.ShopId == 0) {
            return;
        }

        session.Shop.Load(metadata.Property.ShopId);
        session.Send(SystemShopPacket.Item());
    }

    // Client CNetworkService::SendSystemShop (networkservice.cpp:530) writes the shop kind
    // (uishopdialog.cpp:713 sort kind, unit_141347b10.cpp:490 tab) and 1 to open or 0 to close.
    // The fork knows no NPC for the other kinds; closing still clears the active shop.
    private void HandleOther(GameSession session, IByteReader packet, Command kind) {
        bool openShop = packet.ReadBool();
        if (!openShop) {
            session.Shop.ClearActiveShop();
            return;
        }
        Logger.Debug("System shop kind {Kind} opened by {CharacterId}: no shop for this kind", (byte) kind, session.CharacterId);
    }
}
