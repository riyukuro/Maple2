using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools;

namespace Maple2.Server.Game.PacketHandlers;

public class BonusGameHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.BonusGame;

    private enum Command : byte {
        Load = 0,
        Spin = 2,
        Close = 3,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required TableMetadataStorage TableMetadata { private get; init; }
    public required ServerTableMetadataStorage ServerTableMetadata { private get; init; }
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Load:
                HandleLoad(session, packet);
                break;
            case Command.Spin:
                HandleSpin(session);
                break;
            case Command.Close:
                // UIRouletteDialog sends this when the last spin has shown its result. The game already ended at
                // the spin (BonusGameId is cleared there) and the client then ends the talk itself (NpcTalk 0),
                // so nothing is left to do.
                break;
        }
    }

    // The client sends a load only when an npc talk opens RouletteDialog, with the dialog's argument as the game id
    // (UITalkManager::FUN_141b1eb90, uitalkcinematic.cpp:1133-1140; atoi of the argument). Any other id is another
    // npc's roulette, which the spin would then play with this talk's spin count.
    public static int? OfferedGame(string uiName, string uiArg) {
        if (!string.Equals(uiName, "RouletteDialog", StringComparison.OrdinalIgnoreCase)) {
            return null;
        }
        string arg = (uiArg ?? "").TrimStart();
        int end = arg.Length > 0 && (arg[0] == '-' || arg[0] == '+') ? 1 : 0;
        while (end < arg.Length && char.IsAsciiDigit(arg[end])) {
            end++;
        }
        return int.TryParse(arg.AsSpan(0, end), out int id) ? id : 0;
    }

    private void HandleLoad(GameSession session, IByteReader packet) {
        int gameId = packet.ReadInt();
        if (gameId == 0 || gameId != session.BonusGameOffered) {
            Logger.Debug("BonusGame load of {GameId}, offered {Offered}", gameId, session.BonusGameOffered);
            return;
        }

        if (!ServerTableMetadata.BonusGameTable.Games.TryGetValue(gameId, out BonusGameTable.Game? game) ||
            !ServerTableMetadata.BonusGameTable.Drops.TryGetValue(gameId, out BonusGameTable.Drop? drop)) {
            return;
        }

        session.BonusGameId = gameId;
        session.Send(BonusGamePacket.Load(drop.Items.Select(item => item.ItemComponent).ToList()));
    }

    private void HandleSpin(GameSession session) {
        if (session.NpcScript?.State is null || session.NpcScript.Npc is null) {
            session.BonusGameId = 0;
            return;
        }

        if (!ServerTableMetadata.BonusGameTable.Games.TryGetValue(session.BonusGameId, out BonusGameTable.Game? game) ||
            !ServerTableMetadata.BonusGameTable.Drops.TryGetValue(session.BonusGameId, out BonusGameTable.Drop? drop)) {
            session.BonusGameId = 0;
            return;
        }

        // Find out how many spins the player is choosing
        if (!session.ServerTableMetadata.ScriptConditionTable.Entries.TryGetValue(session.NpcScript.Npc.Value.Id, out Dictionary<int, ScriptConditionMetadata>? scriptConditions) ||
            !scriptConditions.TryGetValue(session.NpcScript.State.Id, out ScriptConditionMetadata? scriptCondition)) {
            session.BonusGameId = 0;
            return;
        }

        // We're getting only the first in the list, assuming it will always be only a list of one item
        int spins = scriptCondition.Items.FirstOrDefault().Key.Amount;

        int summedWeight = drop.Items.Sum(item => item.Probability);

        var dropItems = new WeightedSet<(BonusGameTable.Drop.Item, int)>(); // Item, index on wheel
        for (int i = 0; i < drop.Items.Length; i++) {
            dropItems.Add((drop.Items[i], i), drop.Items[i].Probability);
        }


        IList<KeyValuePair<Item, int>> rewardedItems = new List<KeyValuePair<Item, int>>(); // Item, Index on wheel
        List<(BonusGameTable.Drop.Item Drop, Item Won)> wins = [];
        for (int spin = 0; spin < spins; spin++) {
            (BonusGameTable.Drop.Item DropItem, int Index) result = dropItems.Get();
            Item? createdItem = session.Field?.ItemDrop.CreateItem(result.DropItem.ItemComponent.ItemId, result.DropItem.ItemComponent.Rarity, result.DropItem.ItemComponent.Amount);
            if (createdItem == null) {
                break;
            }

            // Each spin's ticket and its item's row are stored in one transaction (StoredGift). Before, the item was
            // written after the ticket's own save, so a crash or a failed write in between lost it.
            IReadOnlyList<(long Uid, int Amount)>? ticket = session.Item.Inventory.PlanItemComponents([game.ConsumeItem]);
            StoredGift? gift = ticket == null ? null : StoredGift.Store(session, [createdItem], ticket);
            if (gift == null) {
                // TODO: Close the bonus game if items count is 0
                break;
            }

            // The notice links the item that is held: the bag's row (or the stack it merged into) or the mail's row.
            // The made item has no uid; the bag and the mail store a copy of it.
            Item won = createdItem;
            gift.Hand(added => won = added);
            rewardedItems.Add(new KeyValuePair<Item, int>(createdItem, result.Index));
            wins.Add((result.DropItem, won));
        }

        session.Send(BonusGamePacket.Spin(rewardedItems));
        session.BonusGameId = 0;
        SendDropNotices(session, wins);
        if (wins.Any(win => win.Drop.Notice)) {
            session.Field?.BonusGameWins.Add(session.CharacterId, BonusGameWins.NoticeType);
        }
    }

    // A won item whose BonusGameDrop row has notice="1" is announced with ItemDropNotice (0xBA, client
    // CSceneStateGame::OnItemDropNotice: string 0x342 with the player's name and the item link). The notice is sent
    // after the item is held (in the bag or the mail), so its link carries the item's uid.
    // Chosen here: the notice goes to every player of the winner's channel; no data or client code names who hears it.
    internal static void SendDropNotices(GameSession session, IEnumerable<(BonusGameTable.Drop.Item Drop, Item Won)> wins) {
        string name = session.Player.Value.Character.Name;
        foreach ((BonusGameTable.Drop.Item drop, Item won) in wins) {
            if (drop.Notice) {
                session.ChannelBroadcast(ItemDropNoticePacket.Notice(name, won));
            }
        }
    }
}
