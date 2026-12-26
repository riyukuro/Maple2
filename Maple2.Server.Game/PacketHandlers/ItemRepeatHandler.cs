using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Serilog;

namespace Maple2.Server.Game.PacketHandlers;

// The GM item window's repeat tool (CCCompareItemPacket): the create window's request plus a repeat count. The server
// rolls the item's options that many times and sends them back through 0x101 ItemOptionSimulator; the client saves them
// to a file. GM only. No item is given.
public class ItemRepeatHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.ItemRepeat;

    public override void Handle(GameSession session, IByteReader packet) {
        if (!GmCheck.Allow(session, OpCode, GmCreateRules.ItemPermission)) {
            return;
        }

        GmItemCreateRequest request = GmItemCreateRequest.Read(packet);
        int repeat = packet.ReadInt();
        Simulate(session, request, repeat, Logger, "ItemRepeat");
    }

    // Rolls the requested item's options `repeat` times and sends them through 0x101 ItemOptionSimulator. Shared with
    // ItemCompare, which sends the same request.
    internal static void Simulate(GameSession session, GmItemCreateRequest request, int repeat, ILogger logger, string name) {
        if (session.Field == null) {
            return;
        }

        int rolls = GmCreateRules.PlanRepeat(repeat, request.Rarity);
        if (rolls == 0) {
            logger.Warning("{Name}: repeat {Repeat} rank {Rarity} refused, account {AccountId}", name, repeat, request.Rarity, session.AccountId);
            return;
        }

        Item? item = session.Field.ItemDrop.CreateItem(request.ItemId, request.Rarity);
        if (item == null) {
            logger.Warning("{Name}: unknown item {ItemId} from account {AccountId}", name, request.ItemId, session.AccountId);
            return;
        }

        session.Send(ItemOptionSimulatorPacket.Start());
        var batch = new List<ItemStats>(GmCreateRules.RepeatBatch);
        for (int i = 0; i < rolls; i++) {
            // The first roll is the one CreateItem made; an item with no option data rolls empty blocks.
            ItemStats? stats = i == 0 ? item.Stats : session.Field.ItemStatsCalc.GetStats(item);
            batch.Add(stats ?? ItemStats.Default);
            if (batch.Count == GmCreateRules.RepeatBatch) {
                session.Send(ItemOptionSimulatorPacket.Options(item.Id, item.Rarity, batch, gem: item.Metadata.Property.Type is 13));
                batch.Clear();
            }
        }
        if (batch.Count > 0) {
            session.Send(ItemOptionSimulatorPacket.Options(item.Id, item.Rarity, batch, gem: item.Metadata.Property.Type is 13));
        }
        session.Send(ItemOptionSimulatorPacket.End());
    }
}
