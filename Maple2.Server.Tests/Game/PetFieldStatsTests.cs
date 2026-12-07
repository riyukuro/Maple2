using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// A field change unsummons the player's pet without a stat rebuild (the pet is summoned again in the next field). An
// entry where the pet did not come back (the field allows no pet, the summon was refused) rebuilds the stats, so the
// pet's lines are gone from the server's values as they are from the client's after its UnSummon.
public class PetFieldStatsTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private TestGameSession test = null!;
    private FieldPlayer Player => test.Session.Player;

    private GameSession Start() {
        test = new TestGameSession();
        test.SetTable(new SetItemTable(new Dictionary<int, SetItemTable.Entry>()));
        test.SetServerTable(new EnchantOptionTable(new Dictionary<int, EnchantOptionMetadata>()));
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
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
        return session;
    }

    // The player left the last field with a pet out; its line is still in the values.
    private static void LeftWithPet(GameSession session) {
        typeof(GameSession).GetField("leftWithPet", Any)?.SetValue(session, true);
        session.Player.Stats.Values[BasicAttribute.PetBonusAtk].AddTotal(100);
    }

    [Test]
    public void AnEntryWithoutThePet_DropsItsStats() {
        GameSession session = Start();
        LeftWithPet(session);
        test.TakeSent();

        session.SendEntryStats(null, 2000023);

        Assert.That(session.Pet, Is.Null);
        Assert.That(session.Player.Stats.Values[BasicAttribute.PetBonusAtk].Total, Is.EqualTo(0));
        Assert.That(test.TakeSentOps().Count(op => op == SendOp.Stat), Is.EqualTo(1));
    }

    // A second move before the entry (a room timer, a trigger warp) leaves with no pet out: the flag of the first stays
    // for the entry. Before, the second leave cleared it and the pet's lines stayed for the whole map.
    [Test]
    public void ASecondLeaveBeforeTheEntry_StillDropsItsStats() {
        GameSession session = Start();
        LeftWithPet(session);
        typeof(GameSession).GetField(nameof(GameSession.ItemLockStaging), Any)!.SetValue(session, new long[18]);
        typeof(GameSession).GetField(nameof(GameSession.DismantleStaging), Any)!.SetValue(session, new (long Uid, int Amount)[100]);
        // The leave only: the test field has no scheduler to stop.
        var field = session.Field;
        session.Field = null;
        typeof(GameSession).GetMethod("LeaveField", Any)!.Invoke(session, null);
        session.Field = field;
        test.TakeSent();

        session.SendEntryStats(null, 2000023);

        Assert.That(session.Player.Stats.Values[BasicAttribute.PetBonusAtk].Total, Is.EqualTo(0));
    }

    // The flag is the last field change's only: the next entry without a pet left behind rebuilds nothing.
    [Test]
    public void TheNextEntry_RebuildsNothing() {
        GameSession session = Start();
        LeftWithPet(session);
        session.SendEntryStats(null, 2000023);
        session.Player.Stats.Values[BasicAttribute.PetBonusAtk].AddTotal(100);
        test.TakeSent();

        session.SendEntryStats(null, 2000001);

        Assert.That(session.Player.Stats.Values[BasicAttribute.PetBonusAtk].Total, Is.EqualTo(100));
        Assert.That(test.TakeSentOps().Count(op => op == SendOp.Stat), Is.EqualTo(1));
    }
}
