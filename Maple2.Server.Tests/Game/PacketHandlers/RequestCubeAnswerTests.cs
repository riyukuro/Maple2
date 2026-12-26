using System;
using System.Linq;
using Maple2.Model.Error;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// RequestCube commands that ended without a word to the player: the plot was given up or ran out while its window was
// open, or the change was refused. The client shows the error of answer 0x02 (ShowBuildNotice, scenestategame.cpp:9913),
// and that of 0x28, 0x2e and 0x40 for the commands that have an answer of their own.
public class RequestCubeAnswerTests {
    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
    }

    private string[] Answers(byte command, Action<ByteWriter>? body = null) {
        test.TakeSent();
        new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            body?.Invoke(writer);
        }));
        return test.TakeSent().Select(Convert.ToHexString).ToArray();
    }

    private static string[] Only(ByteWriter packet) => [Convert.ToHexString(packet.ToArray())];

    // In a map without a plot of the player's.
    [TestCase(31)] // take all cubes off
    [TestCase(35)] // the bill of a saved layout
    [TestCase(48)] // a saved layout's apply
    [TestCase(65)] // a blueprint slot's
    [TestCase(68)] // a blueprint's preview
    [TestCase(70)] // a blueprint item's
    public void WithoutAPlot_IsAnswered(byte command) {
        Assert.That(Answers(command, writer => writer.WriteLong(1)), Is.EqualTo(Only(CubePacket.Error(UgcMapError.s_ugcmap_dont_have_ownership))));
    }

    [TestCase(46, false)]
    [TestCase(64, true)]
    public void ASaveWithoutAPlot_IsAnswered(byte command, bool blueprint) {
        Assert.That(Answers(command, writer => {
            writer.WriteInt(1);
            writer.WriteUnicodeString("slot");
        }), Is.EqualTo(Only(CubePacket.SaveLayoutError(UgcMapError.s_ugcmap_dont_have_ownership, blueprint))));
    }

    [Test]
    public void ACheckInWithoutAPlot_IsAnswered() {
        Assert.That(Answers(40), Is.EqualTo(Only(CubePacket.InteriorCheckInError(UgcMapError.s_ugcmap_dont_have_ownership))));
    }

    // The bill of a blueprint item whose blueprint is no longer staged (the player changed the map with the bill open).
    [Test]
    public void ABlueprintNoLongerStaged_IsAnswered() {
        test.EnterHome();
        Assert.That(Answers(70, writer => writer.WriteLong(5)), Is.EqualTo(Only(CubePacket.Error(UgcMapError.s_ugcmap_db))));
    }

    // A blueprint neither owned nor on the market: sold or taken off it while the window was open.
    [Test]
    public void ABlueprintNoLongerListed_IsAnswered() {
        test.EnterHome();
        Assert.That(Answers(66, writer => {
            writer.WriteLong(5);
            writer.WriteBool(true);
        }), Is.EqualTo(Only(CubePacket.Error(UgcMapError.s_ugcmap_db))));
    }

    // The home's settings in another player's home (moved there with the window open).
    [TestCase(37)]
    [TestCase(44)]
    [TestCase(42)]
    [TestCase(43)]
    [TestCase(51)]
    [TestCase(52)]
    [TestCase(54)]
    public void ASettingInAnotherHome_IsAnswered(byte command) {
        test.EnterHome(990001);
        Assert.That(Answers(command, writer => writer.WriteShort(1)), Is.EqualTo(Only(CubePacket.Error(UgcMapError.s_ugcmap_dont_have_ownership))));
    }

    [TestCase(37)]
    [TestCase(44)]
    [TestCase(42)]
    [TestCase(43)]
    [TestCase(51)]
    [TestCase(52)]
    [TestCase(54)]
    public void ASettingPastTheSaveLimit_IsAnswered(byte command) {
        test.EnterHome();
        long now = Environment.TickCount64;
        while (test.Session.Limits.Saves.TryTake(now, out _)) { }
        Assert.That(Answers(command, writer => writer.WriteShort(1)), Is.EqualTo(Only(CubePacket.Error(UgcMapError.s_ugcmap_db))));
    }
}
