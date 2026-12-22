using System;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A visit request (RequestMoveField 2) loads the whole home it names. Past the limit it is answered with the client's
// "cannot visit" notice without that load. A GM is not limited.
public class HomeVisitLimitTests {
    private TestGameSession owner = null!;
    private TestGameSession visitor = null!;

    [SetUp]
    public void Start() {
        owner = new TestGameSession();
        owner.Start();
        using (var context = new Maple2.Database.Context.Ms2Context(owner.Options)) {
            Maple2.Database.Model.UgcMap indoor = context.UgcMap.Single(map => map.OwnerId == owner.AccountId && map.Indoor);
            indoor.Name = "home";
            indoor.ExpiryTime = Maple2.Model.Game.Home.HomeExpiryTime;
            context.Home.Single(home => home.AccountId == owner.AccountId).Passcode = "123456";
            context.SaveChanges();
        }
        visitor = new TestGameSession(owner.Options);
        var map = TestGameSession.Map(2000001);
        visitor.AddMap(map);
        visitor.Start();
        visitor.EnterMap(map);
        visitor.TakeSent();
    }

    // Asks for the owner's home, which has a password; whether its password box came.
    private bool Visit() {
        new MoveFieldHandler().Handle(visitor.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteInt();
            writer.WriteInt();
            writer.WriteInt();
            writer.WriteLong(owner.AccountId);
            writer.WriteUnicodeString("");
        }));
        byte[] answer = visitor.TakeSent().Single();
        if (answer.SequenceEqual(EnterUgcMapPacket.RequestPassword(owner.AccountId).ToArray())) {
            return true;
        }
        Assert.That(answer, Is.EqualTo(EnterUgcMapPacket.CannotVisitThatCharacterHome().ToArray()));
        return false;
    }

    [Test]
    public void VisitsPastTheBurst_AreRefused() {
        for (int i = 0; i < AbuseLimitSetting.DefaultHomeVisitBurst; i++) {
            Assert.That(Visit(), Is.True, $"visit {i}");
        }
        // The visits above took some time, in which a few more came back in.
        int more = 0;
        while (Visit()) {
            Assert.That(++more, Is.LessThan(30));
        }

        long now = Environment.TickCount64;
        Assert.That(CharacterLimits.RefuseHomeVisit(visitor.Session, now + AbuseLimitSetting.DefaultHomeVisitRefillMs), Is.False, "one more after the refill");
        visitor.Session.Player.Value.Account.AdminPermissions = AdminPermissions.GameMaster;
        for (int i = 0; i < 30; i++) {
            Assert.That(Visit(), Is.True, "a GM is not limited");
        }
    }
}
