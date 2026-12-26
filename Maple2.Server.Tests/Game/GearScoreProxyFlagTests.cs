using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game;

// The client's own gear score (dungeon room dialog, party minimum) is read from the player proxy, which carries it at
// field entry. A stat rebuild that changes it raises the proxy's gear score flag, so the next update carries the new
// value; a rebuild that leaves it alone raises nothing.
public class GearScoreProxyFlagTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Coat = 11400001;
    private const int Shoes = 11500001;
    // A coat at gear score 80 and rank 4: its grade adds to its level (GearScoreRules.EnchantLevel).
    private const int HighCoat = 11400002;
    private const int EpicCoat = 11400003;

    private TestGameSession test = null!;
    private FieldPlayer Player => test.Session.Player;
    private long coatUid;
    private long shoesUid;
    private long highCoatUid;
    private long epicCoatUid;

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
        highCoatUid = test.Store(Worn(HighCoat, EquipSlot.CL, 80), rarity: 4).Uid;
        epicCoatUid = test.Store(Worn(EpicCoat, EquipSlot.CL, 60), rarity: 4).Uid;
        test.SetServerTable(new EnchantOptionTable(new Dictionary<int, EnchantOptionMetadata>()));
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

    // Each client's own number, which the dungeon rooms' gear gate compares: the global client's script gives 1001 for a
    // coat of gear score 60 and rarity 4, KMS2 713.
    [Test]
    public void TheGearScore_IsTheOneTheClientShows() {
        Start();

        Equip(epicCoatUid, EquipSlot.CL);

        Assert.That(Player.Stats.Values.GearScore, Is.EqualTo(ClientVersion.IsGms2 ? 1001 : 713));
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

    // The field's update takes the raised flags before it sends them: a flag the session's thread raises while the
    // update goes out (here, at its send) is sent by the next update, not cleared with this one.
    [Test]
    public void AFlagRaisedWhileTheUpdateGoesOut_GoesInTheNextUpdate() {
        Start();
        Player.Flag = PlayerObjectFlag.Position;
        bool raised = false;
        test.OnSend = packet => {
            if (!raised && TestGameSession.Op(packet) == SendOp.ProxyGameObj) {
                raised = true;
                Player.RaiseFlag(PlayerObjectFlag.GearScore);
            }
        };

        Player.SendFlag(tickCount: 1);

        Assert.That(raised, Is.True);
        Assert.That(Player.Flag, Is.EqualTo(PlayerObjectFlag.GearScore));
    }

    // A rebuild keeps the last gear score until the new one is known: a field update read from its own thread during
    // a rebuild never sends 0 (a rebuild that ends at the same value raises no flag to correct it).
    [Test]
    public void ARebuild_NeverShowsAGearScoreOf0() {
        Start();
        Equip(coatUid, EquipSlot.CL);
        Assert.That(Player.Stats.Values.GearScore, Is.GreaterThan(0));

        int stop = 0;
        int zeros = 0;
        Task reader = Task.Run(() => {
            while (Volatile.Read(ref stop) == 0) {
                if (Player.Stats.Values.GearScore == 0) {
                    Interlocked.Increment(ref zeros);
                }
            }
        });
        for (int i = 0; i < 2000 && Volatile.Read(ref zeros) == 0; i++) {
            Player.Stats.Refresh();
        }
        Volatile.Write(ref stop, 1);
        reader.Wait();

        Assert.That(zeros, Is.Zero);
    }

    // The enchant window takes worn gear: a new grade of a worn item changes the gear score as an equip does.
    [Test]
    public void AnEnchantOfAWornItem_RaisesTheFlagWithItsNewGearScore() {
        Start();
        Equip(highCoatUid, EquipSlot.CL);
        int before = Player.Stats.Values.GearScore;
        Player.Flag = PlayerObjectFlag.None;

        Assert.That(test.Session.ItemEnchant.StageItem(EnchantType.Ophelia, highCoatUid), Is.True);
        Assert.That(test.Session.ItemEnchant.Enchant(highCoatUid, force: true), Is.True);

        Assert.That(Player.Stats.Values.GearScore, Is.GreaterThan(before));
        Assert.That(NextUpdate().GearScore, Is.EqualTo(Player.Stats.Values.GearScore));
    }
}
