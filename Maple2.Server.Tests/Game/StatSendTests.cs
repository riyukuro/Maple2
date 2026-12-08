using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// Who gets a player's stat updates: the original server sends one health update per loss (a fall too) to the
// player and the field, and spirit and stamina to the player alone; other players get a player's health only.
public class StatSendTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private TestGameSession test = null!;
    private TestGameSession watcher = null!;
    private FieldPlayer player => test.Session.Player;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        var field = test.Session.Field!;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(player, field);
        typeof(FieldPlayer).GetField("healthSync", Any)!.SetValue(player, new HealthSyncClock());
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(player, new RegenClock());
        typeof(FieldPlayer).GetField("regenStats", Any)!.SetValue(player, new Dictionary<BasicAttribute, System.Tuple<BasicAttribute, BasicAttribute>>());
        typeof(Actor<Player>).GetField("DamageDealers", Any)!.SetValue(player, new ConcurrentDictionary<int, DamageRecordTarget>());
        typeof(Actor<Player>).GetField("Logger", Any)!.SetValue(player, Serilog.Log.Logger.ForContext<FieldPlayer>());
        field.Players[player.ObjectId] = player;
        Set(BasicAttribute.Health, 10000);
        Set(BasicAttribute.Spirit, 100);
        Set(BasicAttribute.Stamina, 120);

        watcher = new TestGameSession(test.Options);
        watcher.Start();
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(watcher.Session.Player, player.ObjectId + 1);
        field.Players[player.ObjectId + 1] = watcher.Session.Player;
        watcher.Session.Field = field;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(watcher.Session.Player, field);
        test.TakeSent();
        watcher.TakeSent();
    }

    private void Set(BasicAttribute attribute, long value) {
        Stat stat = player.Stats.Values[attribute];
        (stat.Total, stat.Current) = (value, value);
    }

    // The first attribute of each of the player's Stat packets one session got (each here holds one).
    private static List<BasicAttribute> Stats(TestGameSession session, int objectId) =>
        session.TakeSent()
            .Where(packet => TestGameSession.Op(packet) == SendOp.Stat && System.BitConverter.ToInt32(packet, 2) == objectId)
            .Select(packet => packet[8])
            .Select(clientStat => System.Enum.GetValues<BasicAttribute>().First(attribute => attribute.ClientStat() == clientStat))
            .ToList();

    [Test]
    public void AHealthLoss_IsOneUpdateToThePlayerAndOneToTheField() {
        player.ConsumeHp(10);

        Assert.That(Stats(test, player.ObjectId), Is.EqualTo(new[] { BasicAttribute.Health }));
        Assert.That(Stats(watcher, player.ObjectId), Is.EqualTo(new[] { BasicAttribute.Health }));
    }

    [Test]
    public void AFall_IsOneHealthUpdateBeforeTheFallDamage() {
        player.FallDamage(100);

        List<byte[]> sent = test.TakeSent();
        List<SendOp> ops = sent.Select(TestGameSession.Op).Where(op => op is SendOp.Stat or SendOp.StateFallDamage).ToList();
        Assert.That(ops, Is.EqualTo(new[] { SendOp.Stat, SendOp.StateFallDamage }));
        Assert.That(Stats(watcher, player.ObjectId), Is.EqualTo(new[] { BasicAttribute.Health }));
    }

    // The original server broadcasts StateFallDamage (0x0065) to other players in the field right after the faller's Health Stat
    // update, carrying the faller's object id and damage amount.
    [Test]
    public void AFall_SendsHealthThenFallDamageToOtherPlayersInTheField() {
        player.FallDamage(100);

        List<byte[]> own = test.TakeSent();
        List<byte[]> watched = watcher.TakeSent();
        List<SendOp> watchedOps = watched.Select(TestGameSession.Op).Where(op => op is SendOp.Stat or SendOp.StateFallDamage).ToList();
        byte[] ownFall = own.Single(packet => TestGameSession.Op(packet) == SendOp.StateFallDamage);
        byte[]? watchedFall = watched.SingleOrDefault(packet => TestGameSession.Op(packet) == SendOp.StateFallDamage);

        Assert.Multiple(() => {
            Assert.That(watchedOps, Is.EqualTo(new[] { SendOp.Stat, SendOp.StateFallDamage }));
            Assert.That(watchedFall, Is.EqualTo(ownFall));
            Assert.That(System.BitConverter.ToInt32(ownFall, 2), Is.EqualTo(player.ObjectId));
            Assert.That(System.BitConverter.ToInt32(ownFall, 6), Is.GreaterThan(0));
        });
    }

    [Test]
    public void SpiritAndStaminaUse_GoToThePlayerAlone() {
        player.ConsumeSp(10);
        player.ConsumeStamina(10);

        Assert.That(Stats(test, player.ObjectId), Is.EqualTo(new[] { BasicAttribute.Spirit, BasicAttribute.Stamina }));
        Assert.That(Stats(watcher, player.ObjectId), Is.Empty);
    }
}
