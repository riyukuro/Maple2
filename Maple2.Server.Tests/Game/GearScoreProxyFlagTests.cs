using System;
using System.Collections.Generic;
using System.Reflection;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// The client's own gear score (dungeon room dialog, party minimum) is read from the player proxy, which carries it at
// field entry. A stat rebuild that changes it raises the proxy's gear score flag, so the next update carries the new
// value; a rebuild that leaves it alone raises nothing.
public class GearScoreProxyFlagTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Coat = 11400001;
    private const int Shoes = 11500001;

    private TestGameSession test = null!;
    private FieldPlayer Player => test.Session.Player;
    private long coatUid;
    private long shoesUid;

    private static ItemMetadata Worn(int id, EquipSlot slot, int gearScore) {
        ItemMetadata data = TestGameSession.Metadata(id, slot, type: 1, slotMax: 1);
        return data with { Property = data.Property with { GearScore = gearScore } };
    }

    // Two gear items in the bag and a session that runs whole stat rebuilds.
    private void Start() {
        test = new TestGameSession();
        test.SetTable(new SetItemTable(new Dictionary<int, SetItemTable.Entry>()));
        coatUid = test.Store(Worn(Coat, EquipSlot.CL, 50)).Uid;
        shoesUid = test.Store(Worn(Shoes, EquipSlot.SH, 50)).Uid;
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        // The fixture's player has no field of its own; the rebuild reads its map type.
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Player, test.Session.Field);

        GameSession session = test.Session;
        session.Ride = new RideManager(session);
        Character character = Player.Value.Character;
        var levels = new Dictionary<short, IReadOnlyDictionary<BasicAttribute, long>> {
            [character.Level] = new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 1000 },
        };
        session.Stats = new StatsManager(Player, new UserStatTable(new Dictionary<JobCode, IReadOnlyDictionary<short, IReadOnlyDictionary<BasicAttribute, long>>> {
            [character.Job.Code()] = levels,
        }));
        typeof(ConfigManager).GetField("session", Any)!.SetValue(session.Config, session);
        typeof(ConfigManager).GetField("statAttributes", Any)!.SetValue(session.Config, new StatAttributes(new Dictionary<string, int>()));
        session.Stats.Refresh();
        Player.Flag = PlayerObjectFlag.None;
    }

    private void Equip(long uid, EquipSlot slot) => Assert.That(test.Session.Item.Equips.Equip(uid, slot, isSkin: false), Is.True);

    // The update the next field tick broadcasts: its flag byte, and the gear score int when that flag is in it.
    private (PlayerObjectFlag Flag, int? GearScore) NextUpdate() {
        byte[] body = ProxyObjectPacket.UpdatePlayer(Player, Player.Flag).ToArray();
        // op (2), mode (1), object id (4), flags (1), then the fields in flag order.
        var flag = (PlayerObjectFlag) body[7];
        return (flag, flag.HasFlag(PlayerObjectFlag.GearScore) ? BitConverter.ToInt32(body, 8) : null);
    }

    [Test]
    public void AnEquipThatChangesTheGearScore_RaisesTheFlagAndTheUpdateCarriesIt() {
        Start();
        Assert.That(Player.Stats.Values.GearScore, Is.Zero);

        Equip(coatUid, EquipSlot.CL);

        int gearScore = Player.Stats.Values.GearScore;
        Assert.That(gearScore, Is.GreaterThan(0));
        Assert.That(Player.Flag.HasFlag(PlayerObjectFlag.GearScore), Is.True);
        Assert.That(NextUpdate().GearScore, Is.EqualTo(gearScore));
    }

    [Test]
    public void ARebuildThatLeavesTheGearScoreAlone_RaisesNothing() {
        Start();
        Equip(coatUid, EquipSlot.CL);
        Player.Flag = PlayerObjectFlag.None;

        Player.Stats.Refresh();

        Assert.That(Player.Flag.HasFlag(PlayerObjectFlag.GearScore), Is.False);
    }

    [Test]
    public void AnotherEquipAndAnUnequip_EachRaiseItAgain() {
        Start();
        Equip(coatUid, EquipSlot.CL);
        int first = Player.Stats.Values.GearScore;
        Player.Flag = PlayerObjectFlag.None;

        Equip(shoesUid, EquipSlot.SH);
        Assert.That(Player.Stats.Values.GearScore, Is.GreaterThan(first));
        Assert.That(NextUpdate().GearScore, Is.EqualTo(Player.Stats.Values.GearScore));
        Player.Flag = PlayerObjectFlag.None;

        Assert.That(test.Session.Item.Equips.Unequip(shoesUid), Is.True);
        Assert.That(Player.Stats.Values.GearScore, Is.EqualTo(first));
        Assert.That(NextUpdate().GearScore, Is.EqualTo(first));
    }
}
