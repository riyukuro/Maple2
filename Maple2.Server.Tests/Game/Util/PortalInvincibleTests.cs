using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Util;

// A player back from a pocket realm is invincible for UserPortalInvincibleTick (5000 ms in the server constants): the
// client reads no body for InvincibleEffect (CSceneStateGame::OnInvincibleEffect) and ends the effect only when the
// time is over.
public class PortalInvincibleTests {
    [Test]
    public void InvincibleEffect_IsTheOpcodeOnly() {
        ByteWriter packet = PortalPacket.InvincibleEffect();
        Assert.That(packet.Length, Is.EqualTo(2));
        var reader = new ByteReader(packet.ToArray(), 0);
        Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.InvincibleEffect));
    }

    [TestCase(10_000, false)]
    [TestCase(14_999, false)]
    [TestCase(15_000, true)]
    [TestCase(20_000, true)]
    public void PortalWindow(long tick, bool takes) {
        long until = FieldPlayer.InvincibleUntil(0, 10_000, 5000);
        Assert.That(FieldPlayer.TakesDamage(false, tick, until), Is.EqualTo(takes));
    }

    [Test]
    public void ANewWindowDoesNotShortenARunningOne() {
        Assert.That(FieldPlayer.InvincibleUntil(30_000, 10_000, 5000), Is.EqualTo(30_000));
        Assert.That(FieldPlayer.InvincibleUntil(12_000, 10_000, 5000), Is.EqualTo(15_000));
    }

    // The original server sends InvincibleEffect only on a return from a pocket realm to a field that is not one; a portal, a
    // login (no field left) or a move between plain fields gives none.
    [TestCase(MapType.PocketRealm, MapType.None, true)]
    [TestCase(MapType.PocketRealm, MapType.Life, true)]
    [TestCase(MapType.PocketRealm, MapType.PocketRealm, false)]
    [TestCase(MapType.None, MapType.PocketRealm, false)]
    [TestCase(MapType.Life, MapType.None, false)]
    [TestCase(null, MapType.None, false)]
    public void ArrivalFromAPocketRealm(MapType? left, MapType entered, bool invincible) {
        Assert.That(GameSession.ArrivesInvincible(left, entered), Is.EqualTo(invincible));
    }
}
