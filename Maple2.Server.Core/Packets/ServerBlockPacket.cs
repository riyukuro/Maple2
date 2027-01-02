using System.IO.Compression;
using System.Text;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;

namespace Maple2.Server.Core.Packets;

// The numbers both sides of the extension ServerBlocks hold to. The client drops or folds what is over them, so the
// server stays below; what a client sends over them is dropped here.
public static class ServerBlockLimits {
    // Bodies, unpacked: a panel on the HUD, the filling of a place, all that is held together, all words together.
    public const int HudBody = 16 << 10;
    public const int PlaceBody = 64 << 10;
    public const int HeldBodies = 256 << 10;
    public const int WordBodies = 16 << 10;
    public const int BodyDepth = 16;
    public const int HudPanels = 3;
    public const int Places = 10;
    public const int Shows = 20;
    public const long ShowsMs = 10_000;

    // Values: numbers are counted over all panels (three live tables of 64 rows and 16 columns).
    public const int ValueNumbers = 3 * 64 * 16;
    public const int ValueText = 80;
    public const int ValuesPacket = 4 << 10;
    public const long ValuesEveryMs = 250;
    public const int ValuesPerSecond = 16 << 10;
    public const int ValuesAtOnce = 32 << 10;

    public const int MarksPacket = 32 << 10;
    public const long MarksEveryMs = 100;
    public const int MarksPerSecond = 16 << 10;
    public const int MarksAtOnce = 64 << 10;
    public const int MarksAtPlaces = 256;
    public const int MarksOnTags = 256;
    public const int MarkBody = 1 << 10;
    public const int Coordinate = 1_000_000;

    public const int WordsPerSecond = 5;
    public const int WordsAtOnce = 10;

    // What a client may send: the hello, a press, and presses a second (the client itself stops at 5).
    public const int Hello = 8 << 10;
    public const int Names = 512;
    public const int Press = 2 << 10;
    public const int Handed = 20;
    public const int HandedText = 500;
    public const int PressesPerSecond = 10;
}

// What a name of the client's hello is a name of.
public enum ServerBlockGroup : byte {
    Part = 0,
    // "hud", a place in a window of the game, or one of the spots of a mark: mark.world, mark.map, mark.edge, mark.tag.
    Place = 1,
    Sign = 2,
    Word = 3,
    Class = 4,
}

// A value of a panel: its number there, and a whole number or a text.
public readonly record struct ServerBlockValue(ushort Number, long Whole, string? Text = null) {
    public int Size => 3 + (Text != null ? 2 + Encoding.UTF8.GetByteCount(Text) : Whole is >= int.MinValue and <= int.MaxValue ? 4 : 8);
}

// One change to the marks. Body: the mark as JSON for a new or changed one.
public readonly record struct ServerBlockMark(ServerBlockMark.Act Does, uint Id, byte[]? Body = null, int X = 0, int Y = 0, int Z = 0) {
    public enum Act : byte { Put = 0, Move = 1, Remove = 2, RemoveAll = 3 }

    public int Size => 5 + Does switch { Act.Put => 2 + (Body?.Length ?? 0), Act.Move => 12, _ => 0 };
}

// What the server sends of the extension ServerBlocks (ExtensionCommand.ServerBlocks): a kind byte, then the kind's
// fields. A body is JSON: u8 packing (0 plain, 1 raw deflate), i32 size unpacked, i32 size here, the bytes.
public static class ServerBlockPacket {
    public const byte Format = 1;
    private const byte ShowKind = 1, ValuesKind = 2, HideKind = 3, MarksKind = 4, WordKind = 5;
    private const byte FromPack = 2;

    // Values and marks tell how things are now: a client whose line was lost gets the present ones, not those it missed.
    internal static bool OfTheMoment(ReadOnlySpan<byte> packet) =>
        packet.Length > 3 && packet[2] == (byte) ExtensionCommand.ServerBlocks && packet[3] is (ValuesKind or MarksKind);

    // A panel or the filling of a place ("where" in the body). forMap: it goes with the map, else with the connection.
    public static ByteWriter Show(uint panel, uint state, bool forMap, byte[] body) {
        ByteWriter pWriter = Shown(panel, state, forMap, body.Length + 9);
        return WriteBody(pWriter, body);
    }

    // The same, with the body the client has in the server's pack (blocks/panels/<name>.json).
    public static ByteWriter ShowFromPack(uint panel, uint state, bool forMap, string name) {
        ByteWriter pWriter = Shown(panel, state, forMap, name.Length + 2);
        pWriter.WriteByte(FromPack);
        return WriteName(pWriter, name);
    }

    public static ByteWriter Values(uint panel, uint state, IReadOnlyCollection<ServerBlockValue> values) {
        ByteWriter pWriter = Of(ValuesKind, 10 + values.Sum(value => value.Size));
        pWriter.Write<uint>(panel);
        pWriter.Write<uint>(state);
        pWriter.Write<ushort>((ushort) values.Count);
        foreach (ServerBlockValue value in values) {
            pWriter.Write<ushort>(value.Number);
            if (value.Text != null) {
                pWriter.WriteByte(2);
                byte[] text = Encoding.UTF8.GetBytes(value.Text);
                pWriter.Write<ushort>((ushort) text.Length);
                pWriter.WriteBytes(text);
            } else if (value.Whole is >= int.MinValue and <= int.MaxValue) {
                pWriter.WriteByte(0);
                pWriter.WriteInt((int) value.Whole);
            } else {
                pWriter.WriteByte(1);
                pWriter.WriteLong(value.Whole);
            }
        }
        return pWriter;
    }

    public static ByteWriter Hide(uint panel) {
        ByteWriter pWriter = Of(HideKind, 4);
        pWriter.Write<uint>(panel);
        return pWriter;
    }

    public static ByteWriter Marks(IReadOnlyCollection<ServerBlockMark> marks) {
        ByteWriter pWriter = Of(MarksKind, 2 + marks.Sum(mark => mark.Size));
        pWriter.Write<ushort>((ushort) marks.Count);
        foreach (ServerBlockMark mark in marks) {
            pWriter.WriteByte((byte) mark.Does);
            pWriter.Write<uint>(mark.Id);
            if (mark.Does == ServerBlockMark.Act.Put) {
                pWriter.Write<ushort>((ushort) mark.Body!.Length);
                pWriter.WriteBytes(mark.Body);
            } else if (mark.Does == ServerBlockMark.Act.Move) {
                pWriter.WriteInt(mark.X);
                pWriter.WriteInt(mark.Y);
                pWriter.WriteInt(mark.Z);
            }
        }
        return pWriter;
    }

    // body null: back to normal.
    public static ByteWriter Word(string name, byte[]? body) {
        ByteWriter pWriter = Of(WordKind, name.Length + 11 + (body?.Length ?? 0));
        pWriter.WriteByte((byte) (body == null ? 1 : 0));
        WriteName(pWriter, name);
        return body == null ? pWriter : WriteBody(pWriter, body);
    }

    private static ByteWriter Of(byte kind, int size) {
        ByteWriter pWriter = Packet.Of(SendOp.Extension, size + 4);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.ServerBlocks);
        pWriter.WriteByte(kind);
        return pWriter;
    }

    private static ByteWriter Shown(uint panel, uint state, bool forMap, int size) {
        ByteWriter pWriter = Of(ShowKind, size + 9);
        pWriter.Write<uint>(panel);
        pWriter.Write<uint>(state);
        pWriter.WriteByte((byte) (forMap ? 1 : 0));
        return pWriter;
    }

    private static ByteWriter WriteName(ByteWriter pWriter, string name) {
        pWriter.WriteByte((byte) name.Length);
        pWriter.WriteBytes(Encoding.ASCII.GetBytes(name));
        return pWriter;
    }

    private static ByteWriter WriteBody(ByteWriter pWriter, byte[] body) {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true)) {
            deflate.Write(body);
        }
        bool packed = output.Length < body.Length;
        byte[] sent = packed ? output.ToArray() : body;
        pWriter.WriteByte((byte) (packed ? 1 : 0));
        pWriter.WriteInt(body.Length);
        pWriter.WriteInt(sent.Length);
        pWriter.WriteBytes(sent);
        return pWriter;
    }
}
