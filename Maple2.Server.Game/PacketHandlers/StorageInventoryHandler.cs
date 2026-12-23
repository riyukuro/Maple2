using Maple2.Model.Error;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

public class StorageInventoryHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.RequestItemStorage;

    private enum Command : byte {
        Deposit = 0,
        Withdraw = 1,
        Move = 2,
        Mesos = 3,
        Expand = 6,
        Sort = 8,
        Delete = 10,
        Load = 12,
        Close = 15,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        // Items and mesos in and out of the account storage (shared by the account's characters): not from a design
        // lab room, whichever way the window was opened.
        if (command is Command.Deposit or Command.Withdraw or Command.Mesos && DesignLabRules.RefusesTransfer(session)) {
            return;
        }
        // A bank npc's window is used at the npc. Away from it nothing is taken, stored or shown; the storage stays open
        // and works again back at the npc.
        if (command != Command.Close && session.BankPlace is { } place && place.Left(session.Player)
            && session.Progress.Refuses(session, ProgressCheck.StorageReach, $"storage {command} from out of reach, {place.Describe(session.Player)}")) {
            session.Send(StorageInventoryPacket.Error(StorageInventoryError.s_store_err_code));
            return;
        }
        switch (command) {
            case Command.Deposit:
                HandleDeposit(session, packet);
                return;
            case Command.Withdraw:
                HandleWithdraw(session, packet);
                return;
            case Command.Move:
                HandleMove(session, packet);
                return;
            case Command.Mesos:
                HandleMesos(session, packet);
                return;
            case Command.Expand:
                HandleExpand(session, packet);
                return;
            case Command.Sort:
                HandleSort(session, packet);
                return;
            case Command.Delete:
                HandleDelete(session, packet);
                return;
            case Command.Load:
                packet.ReadLong(); // storage id
                HandleLoad(session);
                return;
            case Command.Close:
                HandleClose(session);
                return;
        }
    }

    private static void HandleDeposit(GameSession session, IByteReader packet) {
        packet.ReadLong(); // 0
        long uid = packet.ReadLong();
        short slot = packet.ReadShort();
        int amount = packet.ReadInt();

        session.Storage?.Deposit(uid, slot, amount);
    }

    private static void HandleWithdraw(GameSession session, IByteReader packet) {
        packet.ReadLong(); // 0
        long uid = packet.ReadLong();
        short slot = packet.ReadShort();
        int amount = packet.ReadInt();

        session.Storage?.Withdraw(uid, slot, amount);
    }

    private static void HandleMove(GameSession session, IByteReader packet) {
        packet.ReadLong(); // 0
        long uid = packet.ReadLong();
        short dstSlot = packet.ReadShort();

        session.Storage?.Move(uid, dstSlot);
    }

    private static void HandleMesos(GameSession session, IByteReader packet) {
        packet.ReadLong(); // 0
        bool deposit = packet.ReadBool();
        long amount = packet.ReadLong();

        if (deposit) {
            session.Storage?.DepositMesos(amount);
        } else {
            session.Storage?.WithdrawMesos(amount);
        }
    }

    private static void HandleExpand(GameSession session, IByteReader packet) {
        packet.ReadLong(); // 0

        session.Storage?.Expand();
    }

    private static void HandleSort(GameSession session, IByteReader packet) {
        packet.ReadLong(); // 0

        session.Storage?.Sort();
    }

    private static void HandleDelete(GameSession session, IByteReader packet) {
        long uid = packet.ReadLong();

        // The client's check before it offers to destroy a stored item (StoreSlot::vfunc_26, storeslot.cpp:427)
        // shows its own text for a dead player and sends nothing.
        if (session.Player.IsDead) {
            return;
        }

        session.Storage?.Delete(uid);
    }

    private static void HandleLoad(GameSession session) {
        // The client asks only from a storage window, never while dead (uistatuseventlistener.cpp:1089), and its
        // windows open from a bank npc (CNpc::OpenTalkUi), the home bank answer, the bank pass or a storage cube
        // (uiobjectstoredialog.cpp:176): each of those sets BankOpened, which the opening load takes. Before, a load
        // opened the account storage anywhere, while dead too.
        if (session.Player.IsDead) {
            return;
        }
        if (session.Storage == null) {
            if (!session.BankOpened) {
                return;
            }
            session.BankOpened = false;
        }
        // The client asks each time its window opens and shows what the answer holds; a storage left open (the
        // window closed without its close request, as on a map change) is sent again as it is.
        session.Storage ??= new StorageManager(session);
        session.Storage.Load();
    }

    private static void HandleClose(GameSession session) {
        session.Storage?.Dispose();
    }
}
