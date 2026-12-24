using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

// The card game page (UICardReverseGameDialog): one byte, 0 when the page opens (uicardreversegamedialog.cpp:162),
// 1 for the shuffle button (:281), 2 for a card click (:293; the card clicked stays in the client). The game is the one
// of the Ui object the player used (InteractObjectHandler), in that object's field only.
public class CardReverseGameHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.CardReverseGame;

    private enum Command : byte {
        Load = 0,
        Shuffle = 1,
        Pick = 2,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        CardReverseGame? game = session.CardReverseGame;
        if (game == null) {
            return;
        }
        if (game.Field != session.Field) {
            // Picks that could not be stored keep their game: the page's next message, another object used or the
            // session's end tries them again.
            if (PayPicksLeft(session)) {
                session.CardReverseGame = null;
            }
            return;
        }

        var command = (Command) packet.ReadByte();
        switch (command) {
            case Command.Load:
                // Picks that could not be stored now stay open and are tried again.
                if (PayPicksLeft(session)) {
                    game.Reset();
                }
                session.Send(CardReverseGamePacket.Deck(game.Game, game.Drop));
                return;
            case Command.Shuffle:
                HandleShuffle(session, game);
                return;
            case Command.Pick:
                HandlePick(session, game);
                return;
        }
    }

    private static void HandleShuffle(GameSession session, CardReverseGame game) {
        // The page shuffles again only once its picks are used; picks still open here are paid before they are replaced.
        if (!PayPicksLeft(session)) {
            session.Send(CardReverseGamePacket.LackCost());
            return;
        }
        // The coin and the three picks it pays are one store: a stop of the server keeps both or neither, and the picks
        // still open then are given at the next login (GiveStoredPicks).
        IReadOnlyList<(long Uid, int Amount)>? coin = session.Item.Inventory.PlanItemComponents([game.Game.ConsumeItem]);
        PendingItemResult picks = game.Shuffled();
        if (coin is not { Count: > 0 } || StoredGift.Store(session, [], take: coin, alsoSave: db => session.PendingItem.Save(db, picks.Kind, picks),
                afterCommit: () => {
                    session.PendingItem.Set(picks.Kind, picks);
                    game.Shuffle();
                }, writeBack: db => session.PendingItem.Save(db, picks.Kind, session.PendingItem.Get(picks.Kind))) == null) {
            session.Send(CardReverseGamePacket.LackCost());
            return;
        }
        session.Send(CardReverseGamePacket.Shuffle());
    }

    private void HandlePick(GameSession session, CardReverseGame game) {
        if (session.Field == null) {
            return;
        }
        int index = game.Draw();
        if (index < 0) {
            return;
        }

        // The card's item is made before the pick is used up: a card whose item id names no item keeps the pick.
        BonusGameTable.Drop.Item card = game.Drop.Items[index];
        Item? item = session.Field.ItemDrop.CreateItem(card.ItemComponent.ItemId, card.ItemComponent.Rarity, card.ItemComponent.Amount);
        if (item == null) {
            Logger.Warning("CardReverseGame: no item {ItemId} for card {Index} of game {GameId}", card.ItemComponent.ItemId, index, game.Game.Id);
            return;
        }
        // The card's item row is stored before the pick is used up: a failed write keeps the pick for another click.
        // Before, the pick was used up first and its item written after it, so a failed write lost the card.
        // The pick is used up under the same lock: a session move that pays the picks left while this one waits gives
        // the card once.
        if (Store(session, game, index, item) is not { } gift) {
            return;
        }
        session.Send(CardReverseGamePacket.Pick(index));
        // The notice links the held item (the bag's or the mail's row), not the made item without a uid.
        Item won = item;
        gift.Hand(added => won = added);
        BonusGameHandler.SendDropNotices(session, [(card, won)]);
    }

    // The card's item (none: a card that names no item) and its pick, used up and stored together. Null when nothing
    // was: the pick is still open, or it was used up by another call meanwhile (game.CanOpen is false then).
    private static StoredGift? Store(GameSession session, CardReverseGame game, int index, params Item[] items) {
        PendingItemResult? left = null;
        return StoredGift.Store(session, items, alsoSave: db => {
            if (!game.CanOpen(index)) {
                return false;
            }
            left = game.OpenPicks(index);
            return session.PendingItem.Save(db, PendingItemKind.CardPicks, left);
        }, afterCommit: () => {
            game.Open(index);
            session.PendingItem.Set(PendingItemKind.CardPicks, left);
        }, refused: () => !game.CanOpen(index));
    }

    // The picks a login finds stored: the last session ended without giving their cards (a stop of the server, or a
    // store that failed at its end). Their game is over, so the cards are given here, into the bag or by mail.
    internal static void GiveStoredPicks(GameSession session) {
        if (session.CardReverseGame != null || session.PendingItem.Get(PendingItemKind.CardPicks) is not { } picks) {
            return;
        }
        session.CardReverseGame = CardReverseGame.OfPicks(picks, session.ServerTableMetadata.BonusGameTable,
            itemId => CardReverseGame.Readable(session.ItemMetadata, itemId));
        if (session.CardReverseGame == null) {
            // The row stays: the table may have the game again, and the next shuffle takes its place.
            Serilog.Log.Warning("CardReverseGame: {Picks} stored picks of {CharacterId} are of game {GameId}, which the table does not have",
                picks.Rarity, session.CharacterId, picks.ItemId);
        } else if (PayPicksLeft(session)) {
            session.CardReverseGame = null;
        }
    }

    // The shuffle paid for three picks. Those not clicked when the game ends (the page opened anew, another object
    // used, the field left, the session's end) are drawn here and their cards given; before, they were dropped. False
    // when a card could not be stored: its pick stays open.
    internal static bool PayPicksLeft(GameSession session) {
        CardReverseGame? game = session.CardReverseGame;
        if (game == null) {
            return true;
        }
        for (int index = game.Draw(); index >= 0; index = game.Draw()) {
            ItemComponent component = game.Drop.Items[index].ItemComponent;
            Item? item = session.Item.CreateItem(component.ItemId, component.Rarity, component.Amount);
            if (item == null) {
                Serilog.Log.Warning("CardReverseGame: no item {ItemId} for card {Index} of game {GameId}", component.ItemId, index, game.Game.Id);
            }
            if (Store(session, game, index, item == null ? [] : [item]) is { } gift) {
                gift.Hand();
            } else if (game.CanOpen(index)) {
                Serilog.Log.Error("CardReverseGame: {Picks} paid picks of {CharacterId} not stored", game.Picks, session.CharacterId);
                return false;
            }
        }
        return true;
    }
}
