using System;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

// The GM test hook's tape and packets (DebugCommand "flood").
public class PacketTapeTests {
    private static byte[] Skill(long castId, int castTick) {
        var writer = new ByteWriter();
        writer.Write<RecvOp>(RecvOp.Skill);
        writer.WriteByte(0);
        writer.WriteLong(castId);
        writer.WriteInt(castTick);
        writer.WriteInt(10000001);
        return writer.ToArray();
    }

    [Test]
    public void TapeKeepsTheLastPacketOfEachOp() {
        var tape = new PacketTape();
        byte[] first = Skill(5, 100), second = Skill(6, 200);
        tape.Record(first, first.Length, 10);
        tape.Record(second, second.Length, 20);
        byte[] sync = { 0x12, 0x00, 1, 2, 3 };
        tape.Record(sync, 3, 30);
        // The attack packet after the cast (Skill mode 1) is not kept: a replay casts again.
        byte[] attack = Skill(6, 200);
        attack[2] = 1;
        tape.Record(attack, attack.Length, 40);

        Assert.That(tape.Last(RecvOp.Skill)?.Packet, Is.EqualTo(second));
        Assert.That(tape.Last(RecvOp.Skill)?.At, Is.EqualTo(20));
        Assert.That(tape.Last(RecvOp.UserSync)?.Packet, Is.EqualTo(new byte[] { 0x12, 0x00, 1 }), "only the packet's own bytes");
        Assert.That(tape.Last(RecvOp.Trade), Is.Null);
    }

    // A held tape keeps the sync it had: a replay of it then lies where the player stood at the hold.
    [Test]
    public void HeldTapeRecordsNoMore() {
        var tape = new PacketTape();
        byte[] before = { 0x12, 0x00, 1 }, after = { 0x12, 0x00, 2 };
        tape.Record(before, before.Length, 10);
        tape.Held = true;
        tape.Record(after, after.Length, 20);
        Assert.That(tape.Last(RecvOp.UserSync)?.Packet, Is.EqualTo(before));

        tape.Held = false;
        tape.Record(after, after.Length, 30);
        Assert.That(tape.Last(RecvOp.UserSync)?.Packet, Is.EqualTo(after));
    }

    // A chat command (the flood command itself) is not kept, so the line before it is replayed; a whisper or club line
    // that starts with '/' is a line, not a command.
    [Test]
    public void ChatCommandsAreNotKept() {
        var tape = new PacketTape();
        byte[] line = PacketTape.ChatLine(ChatType.Normal, "hello");
        tape.Record(line, line.Length, 1);
        byte[] command = PacketTape.ChatLine(ChatType.Normal, "/debug flood replay UserChat 5");
        tape.Record(command, command.Length, 2);
        Assert.That(tape.Last(RecvOp.UserChat)?.Packet, Is.EqualTo(line));

        byte[] whisper = PacketTape.ChatLine(ChatType.WhisperTo, "/shrug", "someone");
        tape.Record(whisper, whisper.Length, 3);
        Assert.That(tape.Last(RecvOp.UserChat)?.Packet, Is.EqualTo(whisper));
        Assert.That(PacketTape.IsCommandLine(PacketTape.ChatLine(ChatType.Party, "/w"), 12), Is.True);
        Assert.That(PacketTape.IsCommandLine(PacketTape.ChatLine(ChatType.Club, "/x"), 12), Is.False);
        Assert.That(PacketTape.IsCommandLine(PacketTape.ChatLine(ChatType.Normal, ""), 16), Is.False);
    }

    // A replayed cast is a new cast: its own cast id, and the cast tick moved on by the time since it was recorded.
    [Test]
    public void ReplayedCastsGetTheirOwnIdAndTick() {
        byte[] cast = Skill(1000, 50000);
        for (int i = 0; i < 3; i++) {
            var reader = new ByteReader(PacketTape.ForReplay(cast, 100, 2100, i), 0);
            Assert.That(reader.Read<RecvOp>(), Is.EqualTo(RecvOp.Skill));
            Assert.That(reader.ReadByte(), Is.EqualTo(0));
            Assert.That(reader.ReadLong(), Is.EqualTo(1000 + PacketTape.ReplayCastIdStep * (i + 1)));
            Assert.That(reader.ReadInt(), Is.EqualTo(52000));
            Assert.That(reader.ReadInt(), Is.EqualTo(10000001));
        }
        Assert.That(cast, Is.EqualTo(Skill(1000, 50000)), "the tape's copy is not changed");

        // A skill packet of another mode, and any other op, is sent as recorded.
        byte[] attack = Skill(1000, 50000);
        attack[2] = 1;
        Assert.That(PacketTape.ForReplay(attack, 100, 2100, 0), Is.EqualTo(attack));
        byte[] sync = { 0x12, 0x00, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 };
        Assert.That(PacketTape.ForReplay(sync, 100, 2100, 0), Is.EqualTo(sync));
    }

    [Test]
    public void TradePacketsReadAsTheClientWritesThem() {
        var reader = new ByteReader(PacketTape.TradeRequest(123456789L), 0);
        Assert.That(reader.Read<RecvOp>(), Is.EqualTo(RecvOp.Trade));
        Assert.That(reader.ReadByte(), Is.EqualTo(0));
        Assert.That(reader.ReadLong(), Is.EqualTo(123456789L));
        Assert.That(reader.Available, Is.EqualTo(0));
        reader = new ByteReader(PacketTape.TradeDecline(987654321L), 0);
        Assert.That(reader.Read<RecvOp>(), Is.EqualTo(RecvOp.Trade));
        Assert.That(reader.ReadByte(), Is.EqualTo(4));
        Assert.That(reader.ReadLong(), Is.EqualTo(987654321L));
        Assert.That(reader.Available, Is.EqualTo(0));
    }

    // The hook is off unless the server is started with MS2_DEBUG_FLOOD=on: a GM is not limited, so it could
    // flood players.
    [Test]
    public void FloodHookIsOffUnlessNamed() {
        Assert.That(AbuseLimitSetting.ParseOn(null), Is.False);
        Assert.That(AbuseLimitSetting.ParseOn(""), Is.False);
        Assert.That(AbuseLimitSetting.ParseOn("yes"), Is.False);
        Assert.That(AbuseLimitSetting.ParseOn("off"), Is.False);
        Assert.That(AbuseLimitSetting.ParseOn(" ON "), Is.True);

        GameSession session = new TestGameSession().Start();
        DebugCommand.FloodCommand.Plan plan = DebugCommand.FloodCommand.Build(session, new[] { "chat", "Normal", "2", "x" }, 0, enabled: false);
        Assert.That(plan.Packets, Is.Null);
        Assert.That(plan.Error, Is.True);
        Assert.That(plan.Text, Does.Contain(AbuseLimitSetting.DebugFlood));
    }

    [Test]
    public void FloodHookHandsOverTheLines() {
        GameSession session = new TestGameSession().Start();
        DebugCommand.FloodCommand.Plan plan = DebugCommand.FloodCommand.Build(session, new[] { "chat", "Normal", "2", "x" }, 0, enabled: true);
        Assert.That(plan.Error, Is.False);
        Assert.That(plan.Packets, Is.Not.Null);
        Assert.That(plan.Packets!.Select(entry => entry.From), Is.All.SameAs(session));
        Assert.That(plan.Packets!.Select(entry => entry.Packet),
            Is.EqualTo(new[] { PacketTape.ChatLine(ChatType.Normal, "x 1"), PacketTape.ChatLine(ChatType.Normal, "x 2") }));
    }

    // A flood line that is a command would run it once for each line (a nested flood hands over up to MaxCount
    // squared packets): such a line is refused, chat or whisper, and nothing is handed over.
    [Test]
    public void FloodTextCannotBeACommand() {
        GameSession session = new TestGameSession().Start();
        foreach (string[] args in new[] {
                     new[] { "chat", "Normal", "2", "/debug", "flood", "chat", "Normal", "2", "x" },
                     new[] { "chat", "Party", "200", "/debug", "flood", "trade", "200" },
                     new[] { "whisper", "2", "Someone", "/debug", "flood", "chat", "Normal", "2", "x" },
                 }) {
            DebugCommand.FloodCommand.Plan plan = DebugCommand.FloodCommand.Build(session, args, 0, enabled: true);
            Assert.That(plan.Packets, Is.Null, string.Join(' ', args));
            Assert.That(plan.Error, Is.True, string.Join(' ', args));
        }
        // A '/' inside the text is a line.
        Assert.That(DebugCommand.FloodCommand.Build(session, new[] { "chat", "Normal", "1", "a/b" }, 0, enabled: true).Packets, Has.Count.EqualTo(1));
    }

    // Replay is for the cast and position checks: a recorded chat line (which could be a command), trade or other
    // packet is not handed over again.
    [Test]
    public void ReplayTakesOnlyCastsAndPositions() {
        GameSession session = new TestGameSession().Start();
        session.Tape = new PacketTape();
        byte[] line = PacketTape.ChatLine(ChatType.Normal, "hello");
        session.Tape.Record(line, line.Length, 10);
        byte[] cast = Skill(5, 100);
        session.Tape.Record(cast, cast.Length, 20);
        Assert.That(FloodCommandReplays(session, "UserChat"), Is.Null);
        Assert.That(FloodCommandReplays(session, "Trade"), Is.Null);
        Assert.That(FloodCommandReplays(session, "RequestItemUse"), Is.Null);
        Assert.That(FloodCommandReplays(session, "Skill"), Has.Count.EqualTo(2));
        Assert.That(DebugCommand.FloodCommand.ReplayOps, Is.EquivalentTo(new[] { RecvOp.Skill, RecvOp.UserSync }));
    }

    private static System.Collections.Generic.List<(GameSession From, byte[] Packet)>? FloodCommandReplays(GameSession session, string op) {
        return DebugCommand.FloodCommand.Build(session, new[] { "replay", op, "2" }, 1000, enabled: true).Packets;
    }
}
