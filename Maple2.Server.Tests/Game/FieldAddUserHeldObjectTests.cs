using System;
using System.Linq;
using System.Numerics;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;
using NUnit.Framework;
using System.Collections.Generic;

namespace Maple2.Server.Tests.Game;

// FieldAddUser carries the item id of the object weapon the player holds: the client reads the int after the ride
// block (scene state game, field add player) and calls the held-item setter with it when it is not 0, so a player who
// joins a field while another one holds a weapon sees the weapon in that player's hands.
public class FieldAddUserHeldObjectTests {
    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000062));
        FieldEntryTests.Complete(test.Session.Field!);
        FieldEntryTests.Prepare(test.Session);
        test.SetTable(new InsigniaTable(new Dictionary<int, InsigniaTable.Entry>()));
        test.TakeSent();
    }

    private byte[] Packet() => TestGameSession.NoClock(FieldPacket.AddPlayer(test.Session).ToArray());

    // Holding a weapon changes one int and nothing else; that int is the item id.
    [Test]
    public void AddUser_HeldObjectWeapon_WritesItsItemId() {
        byte[] bare = Packet();

        const int itemId = 0x01020304;
        test.Session.HeldLiftup = new LiftupWeapon(new ObjectWeapon([itemId], 0, 0, Vector3.Zero, Vector3.Zero), itemId, 0, 1);
        byte[] held = Packet();

        Assert.That(held.Length, Is.EqualTo(bare.Length));
        int[] changed = Enumerable.Range(0, bare.Length).Where(i => bare[i] != held[i]).ToArray();
        Assert.That(changed, Has.Length.EqualTo(4));
        Assert.That(changed[3] - changed[0], Is.EqualTo(3));
        Assert.That(BitConverter.ToInt32(held, changed[0]), Is.EqualTo(itemId));
        Assert.That(BitConverter.ToInt32(bare, changed[0]), Is.EqualTo(0));
    }
}
