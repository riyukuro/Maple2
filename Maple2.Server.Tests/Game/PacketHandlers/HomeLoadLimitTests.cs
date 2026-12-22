using System;
using Maple2.Model.Enum;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A home load (RequestLoadUgcMap in a home) reads the whole home from the database. The client asks once per map load;
// past the limit a request goes without an answer and without the read. A GM is not limited, nor is another map.
public class HomeLoadLimitTests {
    private TestGameSession test = null!;

    [SetUp]
    public void Start() {
        test = new TestGameSession();
        test.Start();
        test.EnterHome();
        test.TakeSent();
    }

    // Whether the load was answered.
    private bool Load() {
        new LoadUgcMapHandler { GameStorage = test.Storage }.Handle(test.Session, TestGameSession.Packet(writer => writer.WriteInt(GameSession.FIELD_KEY)));
        return test.TakeSent().Count > 0;
    }

    [Test]
    public void LoadsPastTheBurst_AreDropped() {
        for (int i = 0; i < AbuseLimitSetting.DefaultHomeLoadBurst; i++) {
            Assert.That(Load(), Is.True, $"load {i}");
        }
        // The loads above took some time, in which a few more came back in.
        int more = 0;
        while (Load()) {
            Assert.That(++more, Is.LessThan(30));
        }

        long now = Environment.TickCount64;
        Assert.That(CharacterLimits.RefuseHomeLoad(test.Session, now + AbuseLimitSetting.DefaultHomeLoadRefillMs), Is.False, "one more after the refill");
        test.Session.Player.Value.Account.AdminPermissions = AdminPermissions.GameMaster;
        for (int i = 0; i < 30; i++) {
            Assert.That(Load(), Is.True, "a GM is not limited");
        }
    }

    [Test]
    public void AnotherMap_IsNotLimited() {
        test.EnterMap(TestGameSession.Map(2000062));
        for (int i = 0; i < AbuseLimitSetting.DefaultHomeLoadBurst * 3; i++) {
            Assert.That(Load(), Is.True, $"load {i}");
        }
    }
}
