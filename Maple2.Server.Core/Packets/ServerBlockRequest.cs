using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;

namespace Maple2.Server.Core.Packets;

// What a client sends of the extension ServerBlocks, read from the bytes behind the command byte. Whatever a client
// sends, Read returns a whole message or null, and never throws: every length is tested before it is used.
public abstract record ServerBlockRequest {
    public const byte HelloKind = 0, PressKind = 6, AskedKind = 7;
    // Bytes of a message that says what the player sees: a kind, a word and a number.
    public const int AskedSize = 6;

    // What this client knows, each name with its version; it may know several of one name. Classes are those of the server's pack.
    public sealed record Hello(byte Format, bool Phone, string Language, IReadOnlySet<(ServerBlockGroup Group, string Name, byte Version)> Knows) : ServerBlockRequest {
        public bool Has(ServerBlockGroup group, string name, int version = 1) => version is > 0 and <= byte.MaxValue && Knows.Contains((group, name, (byte) version));
    }

    // A button of a panel or place, in the state the player saw, and what that place hands over with a press.
    public sealed record Press(uint Panel, uint State, string Part, string Row, string Button, IReadOnlyDictionary<string, Handed> Values) : ServerBlockRequest;

    public readonly record struct Handed(long Whole, string? Text = null);

    public enum Sight : byte {
        // The window of the game with this filled place was opened.
        Opened = 0,
        // The panel is not on the screen at the moment; why is not said.
        Hidden = 1,
        Shown = 2,
    }

    public sealed record Asked(Sight What, uint Panel) : ServerBlockRequest;

    // The most bytes of a message of this kind, the kind byte included. 0: no kind a client sends.
    public static int SizeOf(byte kind) => kind switch {
        HelloKind => ServerBlockLimits.Hello,
        PressKind => ServerBlockLimits.Press,
        AskedKind => AskedSize,
        _ => 0,
    };

    public static ServerBlockRequest? Read(ReadOnlySpan<byte> bytes) {
        if (bytes.IsEmpty || bytes.Length > SizeOf(bytes[0])) {
            return null;
        }
        var reader = new Reader(bytes[1..]);
        ServerBlockRequest? request = bytes[0] switch {
            HelloKind => ReadHello(ref reader),
            PressKind => ReadPress(ref reader),
            _ => ReadAsked(ref reader),
        };
        // A later format may add fields behind the hello's own; no other message has bytes left.
        return !reader.Failed && (reader.AtEnd || request is Hello { Format: > ServerBlockPacket.Format }) ? request : null;
    }

    private static Hello? ReadHello(ref Reader reader) {
        byte format = reader.Byte();
        byte flags = reader.Byte();
        string language = reader.Language();
        int count = reader.Short();
        if (format == 0 || count > ServerBlockLimits.Names || reader.Left < count * 4) {
            return null;
        }
        var knows = new HashSet<(ServerBlockGroup, string, byte)>(count);
        for (int i = 0; i < count && !reader.Failed; i++) {
            var group = (ServerBlockGroup) reader.Byte();
            string name = reader.Name(prefix: true);
            byte version = reader.Byte();
            // A group of a later client is nothing to this server; the same name twice is no honest list.
            if (group <= ServerBlockGroup.Class && !reader.Failed && (version == 0 || !knows.Add((group, name, version)))) {
                return null;
            }
        }
        return new Hello(format, (flags & 1) != 0, language, knows);
    }

    private static Press? ReadPress(ref Reader reader) {
        (uint panel, uint state) = (reader.UInt(), reader.UInt());
        (string part, string row, string button) = (reader.Name(), reader.Name(empty: true), reader.Name());
        int count = reader.Byte();
        if (panel == 0 || count > ServerBlockLimits.Handed) {
            return null;
        }
        var values = new Dictionary<string, Handed>(count);
        for (int i = 0; i < count && !reader.Failed; i++) {
            string name = reader.Name();
            byte type = reader.Byte();
            if (type > 1 || !values.TryAdd(name, type == 0 ? new Handed(reader.Long()) : new Handed(0, reader.Text()))) {
                return null;
            }
        }
        return new Press(panel, state, part, row, button, values);
    }

    private static Asked? ReadAsked(ref Reader reader) {
        var what = (Sight) reader.Byte();
        uint panel = reader.UInt();
        return what <= Sight.Shown && panel != 0 ? new Asked(what, panel) : null;
    }

    // Reads past the end give zeros and set Failed.
    private ref struct Reader(ReadOnlySpan<byte> bytes) {
        private ReadOnlySpan<byte> left = bytes;

        public bool Failed { get; private set; }
        public readonly bool AtEnd => left.IsEmpty;
        public readonly int Left => left.Length;

        private ReadOnlySpan<byte> Take(int count) {
            if (Failed || left.Length < count) {
                Failed = true;
                return default;
            }
            ReadOnlySpan<byte> taken = left[..count];
            left = left[count..];
            return taken;
        }

        public byte Byte() {
            ReadOnlySpan<byte> taken = Take(1);
            return Failed ? (byte) 0 : taken[0];
        }

        public ushort Short() {
            ReadOnlySpan<byte> taken = Take(2);
            return Failed ? (ushort) 0 : BinaryPrimitives.ReadUInt16LittleEndian(taken);
        }

        public uint UInt() {
            ReadOnlySpan<byte> taken = Take(4);
            return Failed ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(taken);
        }

        public long Long() {
            ReadOnlySpan<byte> taken = Take(8);
            return Failed ? 0 : BinaryPrimitives.ReadInt64LittleEndian(taken);
        }

        // Bytes outside ASCII become '?', which no name has.
        public string Name(bool empty = false, bool prefix = false) {
            string name = Encoding.ASCII.GetString(Take(Byte()));
            if (name.Length == 0 ? !empty : !ServerWindowRequest.IsName(name, prefix)) {
                Failed = true;
            }
            return name;
        }

        public string Language() {
            string language = Encoding.ASCII.GetString(Take(Byte()));
            if (language.Length > 16 || !language.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) {
                Failed = true;
            }
            return language;
        }

        // What a player typed: whole UTF-8 without control characters. The feature that asked for it checks it further.
        public string Text() {
            ReadOnlySpan<byte> taken = Take(Short());
            if (Failed || !Utf8.IsValid(taken)) {
                Failed = true;
                return string.Empty;
            }
            string text = Encoding.UTF8.GetString(taken);
            if (text.Length > ServerBlockLimits.HandedText || text.Any(char.IsControl)) {
                Failed = true;
            }
            return text;
        }
    }
}
