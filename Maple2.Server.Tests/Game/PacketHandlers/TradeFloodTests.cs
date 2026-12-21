using System;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// Trade requests past the bucket's burst (3, then one each 10 s) get the client's own "already requested" answer
// (Trade mode 14, s_trade_already_requested), and no trade is opened. Through the handler with two players:
// TradeRequestFlowTests.RequestsPastTheBurst_GetTheAlreadyRequestedAnswer.
public class TradeFloodTests {
    [Test]
    public void RequestsPastTheBurst_GetTheAlreadyRequestedAnswer() {
        var test = new TestGameSession();
        test.AddMap(TestGameSession.Map(2000023));
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000023));
        test.TakeSent();

        for (int i = 0; i < AbuseLimitSetting.DefaultTradeBurst; i++) {
            Assert.That(TradeHandler.RefuseFlood(session, 1000), Is.False, $"request {i}");
        }
        Assert.That(TradeHandler.RefuseFlood(session, 1000), Is.True);
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == Maple2.Server.Core.Constants.SendOp.Trade).Select(Convert.ToHexString),
            Is.EqualTo(new[] { Convert.ToHexString(TradePacket.AlreadyRequest().ToArray()) }));
        Assert.That(TradeHandler.RefuseFlood(session, 1000 + AbuseLimitSetting.DefaultTradeRefillMs), Is.False, "one more after the refill");

        session.Player.Value.Account.AdminPermissions = AdminPermissions.GameMaster;
        for (int i = 0; i < 50; i++) {
            Assert.That(TradeHandler.RefuseFlood(session, 20_000), Is.False, "a GM is not limited");
        }
    }
}
