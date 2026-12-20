using System;
using Maple2.Model.Enum;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;

namespace Maple2.Server.Tests.Game;

// The TrafficOptimizer game event: the record limits the client reads at its start (guide objects, mount standing and
// moving, the two map type parts, player standing and moving). Every KMS2 and GMS2 event carries 300, 300, 100, 0, 0,
// 300, 100.
public class TrafficOptimizerEventTests {
    [Test]
    public void Packet_RetailValues() {
        var row = new GameEventMetadata(10200007, GameEventType.TrafficOptimizer, DateTime.MinValue, DateTime.MaxValue,
            TimeSpan.Zero, TimeSpan.Zero, [], TrafficOptimizer.Retail, "", "", "", "");
        var gameEvent = new GameEvent(row);
        Assert.That(gameEvent.SentToClient, Is.True);
        var writer = new ByteWriter();
        gameEvent.WriteTo(writer);
        var reader = new ByteReader(writer.Buffer, 0);
        Assert.That(reader.ReadUnicodeString(), Is.EqualTo("TrafficOptimizer"));
        Assert.That(reader.ReadInt(), Is.EqualTo(10200007));
        var values = new int[7];
        for (int i = 0; i < values.Length; i++) {
            values[i] = reader.ReadInt();
        }
        Assert.That(values, Is.EqualTo(new[] { 300, 300, 100, 0, 0, 300, 100 }));
        Assert.That(reader.Position, Is.EqualTo(writer.Length));
    }
}
