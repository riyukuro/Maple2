using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Tests.Game;
using Maple2.Tools;
using GameLua = Maple2.Server.Game.LuaFunctions.Lua;

namespace Maple2.Server.Tests.Global;

// calc_pc_cap and calc_cad of the global client's formulas get the field's type: on a field of type 14 a player's critical
// rate goes up to 0.9 and the critical damage up to 4, elsewhere to 0.4 and 2.5 as in the Korean client. Before, the server
// kept the lower limits there while the client's character info showed the higher ones.
public class EventFieldLimitsTests : TriggerTestBase {
    [TestCase(false, MapType.Event2, 0.4f, 2.5f)]
    [TestCase(true, MapType.None, 0.4f, 2.5f)]
    [TestCase(true, MapType.Event, 0.4f, 2.5f)]
    [TestCase(true, null, 0.4f, 2.5f)]
    [TestCase(true, MapType.Event2, 0.9f, 4f)]
    public void Limits(bool global, MapType? field, float rate, float damage) {
        bool raised = GameLua.RaisesCritLimits(global, field);
        Assert.Multiple(() => {
            Assert.That(GameLua.CalcPlayerCritRate((int) JobCode.Knight, 5000, 3000, 50, 0, 0, raised), Is.EqualTo(rate));
            Assert.That(GameLua.CalcCritDamage(3000 + 1000, raised: raised), Is.EqualTo(damage));
            // Below the limits the field changes nothing.
            Assert.That(GameLua.CalcCritDamage(500, raised: raised), Is.EqualTo(1.5f));
        });
    }

    [TestCase(MapType.None)]
    [TestCase(MapType.Event2)]
    public void OfThePlayersField(MapType type) {
        Start();
        MapMetadata map = TestGameSession.Map(2000001);
        test.EnterMap(map with { Property = map.Property with { Type = type } });
        StatsManager stats = test.Session.Player.Stats;
        typeof(StatsManager).GetProperty(nameof(StatsManager.Actor))!.SetValue(stats, test.Session.Player); // the test session's stats and player have none
        typeof(Actor<Player>).GetField("<Field>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Session.Player, Field);
        stats.Values[BasicAttribute.CriticalRate].AddTotal(100_000);
        stats.Values[BasicAttribute.CriticalDamage].AddTotal(100_000);
        bool raised = ClientVersion.IsGms2 && type == MapType.Event2;
        Assert.Multiple(() => {
            Assert.That(stats.CriticalChance(50), Is.EqualTo(raised ? 0.9 : 0.4).Within(1e-6));
            Assert.That(stats.GetCriticalDamage(0), Is.EqualTo(raised ? 4f : 2.5f));
        });
    }
}
