using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools;

namespace Maple2.Server.Game.PacketHandlers;

public class ItemMergeHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.ItemMerge;

    private enum Command : byte {
        Info = 0,
        Stage = 1,
        SelectCrystal = 2,
        Empower = 3,
        Choice = 4,
        Revert = 6,
        SelectMaterial = 7,
    }

    // With ItemMerge off the inventory hides its merge button (UIInventoryDialog, uiinventorydialog.cpp:998), the only
    // way to the merge window (ItemMergeOptionDialog, which sends 0-4 and 7); no script opens it. The revert (6) comes
    // from the revert scroll's use (InvenSlot, invenslot.cpp:1082) and is not tied to the feature.
    public const string Feature = "ItemMerge";

    // The global client asks for no pending choice (0) and makes none (4), and counts without them.
    private static Command ReadCommand(IByteReader packet) {
        byte mode = packet.ReadByte();
        if (!ClientVersion.IsGms2) return (Command) mode;
        return mode switch {
            0 => Command.Stage,
            1 => Command.SelectCrystal,
            2 => Command.Empower,
            4 => Command.Revert,
            5 => Command.SelectMaterial,
            _ => (Command) byte.MaxValue,
        };
    }

    public override void Handle(GameSession session, IByteReader packet) {
        Command command = ReadCommand(packet);
        if (command != Command.Revert && !session.ServerTableMetadata.FeatureTable.IsOn(Feature)) {
            return;
        }
        switch (command) {
            case Command.Info:
                HandleInfo(session);
                break;
            case Command.Stage:
                HandleStage(session, packet);
                break;
            case Command.SelectCrystal:
                HandleSelectCrystal(session, packet);
                break;
            case Command.Empower:
                HandleEmpower(session, packet);
                break;
            case Command.Choice:
                HandleChoice(session, packet);
                break;
            case Command.Revert:
                HandleRevert(session, packet);
                break;
            case Command.SelectMaterial:
                HandleSelectMaterial(session, packet);
                break;
        }
    }

    // Client UIItemMergeOptionDialog::RequestInfo, sent when the dialog has loaded (no payload).
    // The dialog takes no item until the answer arrives: nothing pending, or the merge result that
    // still waits for the player's choice.
    private static void HandleInfo(GameSession session) {
        session.ItemMerge.Info();
    }

    private void HandleStage(GameSession session, IByteReader packet) {
        long itemUid = packet.ReadLong();

        session.ItemMerge.Stage(itemUid);
    }

    private void HandleSelectCrystal(GameSession session, IByteReader packet) {
        long itemUid = packet.ReadLong();
        long catalystUid = packet.ReadLong();

        session.ItemMerge.SelectCrystal(itemUid, catalystUid);
    }

    private void HandleEmpower(GameSession session, IByteReader packet) {
        long itemUid = packet.ReadLong();
        long catalystUid = packet.ReadLong();

        session.ItemMerge.Empower(itemUid, catalystUid);

    }

    // Client UIItemMergeOptionDialog::RequestChoice: a bool, true to keep the new option.
    private void HandleChoice(GameSession session, IByteReader packet) {
        bool keepNew = packet.ReadBool();

        session.ItemMerge.Choose(keepNew);
    }

    // Client UIItemMergeRevertDialog: undo the merge options of an item with a revert item.
    // The revert item comes first, then the item to clear (uiitemmergerevertdialog.cpp:156).
    private void HandleRevert(GameSession session, IByteReader packet) {
        (long revertItemUid, long itemUid) = ReadRevert(packet);

        session.ItemMerge.Revert(revertItemUid, itemUid);
    }

    public static (long RevertItemUid, long ItemUid) ReadRevert(IByteReader packet) {
        long revertItemUid = packet.ReadLong();
        long itemUid = packet.ReadLong();
        return (revertItemUid, itemUid);
    }

    // Client UIItemMergeOptionDialog::RequestMaterial (uiitemmergeoptiondialog.cpp:1018): the dialog's GM debug button,
    // sent only from its onDebug callback and only at a GM level of 50 or more (:572). No reply in OnItemFusion is tied to
    // it, and a player's own material pick is mode 2 (SelectCrystal). Dropped.
    private void HandleSelectMaterial(GameSession session, IByteReader packet) {
        long itemUid = packet.ReadLong();
        long materialUid = packet.ReadLong();
        Logger.Debug("ItemMerge GM debug request (mode 7) for {ItemUid}, material {MaterialUid}: dropped", itemUid, materialUid);
    }
}
