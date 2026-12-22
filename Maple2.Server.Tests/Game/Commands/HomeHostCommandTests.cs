using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.IO;
using System.Linq;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Commands.HomeCommands;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Commands;

// The host commands of a home take a number from any host. "nan" is one to the parser and passes every limit check, so
// it is taken as no value: gravity 0, a ball of the usual size.
public class HomeHostCommandTests {
    private TestGameSession test = null!;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry>()));
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        test.Start();
        session.Housing.InitNewHome("home", null);
        test.EnterHome();
        session.Player.Value.Character.MapId = Constant.DefaultHomeMapId;
        test.TakeSent();
    }

    [TestCase("nan", 0f)]
    [TestCase("-3", 0f)]
    [TestCase("5", 200f)]
    public void Gravity_IsANumberInItsRange(string value, float gravity) {
        Assert.That(new GravityCommand(session).Invoke([value], new TestConsole()), Is.EqualTo(0));

        byte[] packet = test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.FieldProperty);
        Assert.That(BitConverter.ToSingle(packet, packet.Length - 4), Is.EqualTo(-gravity));
    }

    [TestCase("nan", 60f)]
    [TestCase("1", 60f)]
    [TestCase("20", 330f)]
    public void Ball_HasASize(string value, float size) {
        Assert.That(new BallCommand(session).Invoke([value], new TestConsole()), Is.EqualTo(0));

        var writer = new ByteWriter();
        session.GuideObject!.Value.WriteTo(writer);
        Assert.That(BitConverter.ToSingle(writer.ToArray()), Is.EqualTo(size));
    }
}
