using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.PacketHandlers;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The socket scroll's unlock (ItemSocketScrollHandler.Unlock): a scroll with tradableCountDeduction takes all the
// item's trades left (s_itemsocket_scroll_tradableCountDeduction_desc). A limited copy is then untradeable; a tradable
// copy keeps its trade bit and stays tradeable, as retail sends it (rule 4 at count 0, 11600126).
public class ItemSocketScrollUnlockTests {
    private static ItemSocketScrollMetadata Scroll(int deduction) {
        return new ItemSocketScrollMetadata(MinLevel: 50, MaxLevel: 50, ItemTypes: [12], Rarities: [4], SocketCount: 1,
            TradableCountDeduction: deduction);
    }

    private static Item Accessory(int remainTrades, TransferFlag flag = TransferFlag.LimitTrade) {
        return new Item(TestGameSession.Metadata(11200001), rarity: 4) {
            Socket = new ItemSocket(3, 0),
            Transfer = new ItemTransfer(flag, remainTrades),
        };
    }

    // A tradable accessory (the Trade bit) keeps it after the deduction: tradeable at 0 trades, and it still drops to
    // the field instead of being destroyed.
    [TestCase(0)]
    [TestCase(3)]
    public void DeductionScroll_Tradable_StaysTradeable(int tradesLeft) {
        Item item = Accessory(tradesLeft, TransferFlag.Trade | TransferFlag.Split);
        ItemSocketScrollHandler.Unlock(item, Scroll(1));
        Assert.Multiple(() => {
            Assert.That(item.Transfer!.RemainTrades, Is.EqualTo(0));
            Assert.That(item.Transfer.Flag, Is.EqualTo(TransferFlag.Trade | TransferFlag.Split));
            Assert.That(TradeRules.IsTradeable(item.Transfer.Flag, item.Transfer.RemainTrades, false), Is.True);
            Assert.That(ItemInventoryHandler.IsFieldDrop(item), Is.True);
        });
    }

    [Test]
    public void PlainScroll_FreelyTradable_StaysTradable() {
        Item item = Accessory(0, TransferFlag.Trade);
        ItemSocketScrollHandler.Unlock(item, Scroll(0));
        Assert.That(TradeRules.IsTradeable(item.Transfer!.Flag, item.Transfer.RemainTrades, false), Is.True);
    }

    // Before, the scroll took one trade: an item with 3 left kept 2 and could still be traded.
    [Test]
    public void DeductionScroll_LeavesNoTrades() {
        Item item = Accessory(3);
        ItemSocketScrollHandler.Unlock(item, Scroll(1));
        Assert.Multiple(() => {
            Assert.That(item.Socket!.UnlockSlots, Is.EqualTo(1));
            Assert.That(item.Transfer!.RemainTrades, Is.EqualTo(0));
            Assert.That(TradeRules.IsTradeable(item.Transfer.Flag, item.Transfer.RemainTrades, false), Is.False);
        });
    }

    [Test]
    public void PlainScroll_KeepsTrades() {
        Item item = Accessory(3);
        ItemSocketScrollHandler.Unlock(item, Scroll(0));
        Assert.Multiple(() => {
            Assert.That(item.Socket!.UnlockSlots, Is.EqualTo(1));
            Assert.That(item.Transfer!.RemainTrades, Is.EqualTo(3));
        });
    }
}
