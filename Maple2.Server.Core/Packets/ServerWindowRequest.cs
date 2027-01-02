using System.Buffers.Binary;
using System.Text;

namespace Maple2.Server.Core.Packets;

// What a client sends of the extension ServerWindows, read from the bytes behind the command byte. Whatever a client
// sends, Read returns a whole message or null, and never throws: every length is tested before it is used, and every
// name is one of the few characters a name may have.
public abstract record ServerWindowRequest {
    // The kind byte of the hello, which the server takes before the player is in the field.
    public const byte HelloKind = 0, PressKind = 2;
    // The most bytes of a message, the command byte included: a press with its 20 values is under 1 KB.
    public const int MaxSize = 4096;
    public const int MaxParts = 64;
    public const int MaxValues = 20;
    private const int MaxName = 40;

    // The client's language and the kinds of part it draws; its answer to the first Offer.
    public sealed record Hello(byte Format, string Language, IReadOnlyList<string> Parts) : ServerWindowRequest;

    // The player chose a menu entry.
    public sealed record Ask(uint Act, string Entry) : ServerWindowRequest;

    // A button: its part ("foot" for a foot button), its row (empty outside a list), and the value of every number and
    // choice of the window (a choice as the place of its option).
    public sealed record Press(uint Act, uint Window, uint Revision, string Part, string Row, string Button,
        IReadOnlyList<KeyValuePair<string, int>> Values) : ServerWindowRequest;

    // The window went on the client.
    public sealed record Closed(uint Window) : ServerWindowRequest;

    // A change did not fit there: the window is wanted whole.
    public sealed record Again(uint Window) : ServerWindowRequest;

    public static ServerWindowRequest? Read(ReadOnlySpan<byte> bytes) {
        var reader = new Reader(bytes);
        byte kind = reader.Byte();
        ServerWindowRequest? request = kind switch {
            HelloKind => ReadHello(ref reader),
            1 => new Ask(reader.UInt(), reader.Name()),
            PressKind => ReadPress(ref reader),
            3 => new Closed(reader.UInt()),
            4 => new Again(reader.UInt()),
            _ => null,
        };
        // A later format may add fields behind the hello's own; no other message has bytes left.
        return !reader.Failed && (reader.AtEnd || request is Hello { Format: > ServerWindowPacket.Format }) ? request : null;
    }

    // An id, or the name of a part kind with its owner's prefix ("myserver:wheel").
    public static bool IsName(string name, bool prefix = false) =>
        name.Length is > 0 and <= MaxName && name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' or '.' || prefix && c == ':');

    private static Hello? ReadHello(ref Reader reader) {
        byte format = reader.Byte();
        string language = reader.Language();
        int count = reader.Byte();
        if (format == 0 || count > MaxParts) {
            return null;
        }
        var parts = new List<string>(count);
        for (int i = 0; i < count && !reader.Failed; i++) {
            parts.Add(reader.Name(prefix: true));
        }
        return new Hello(format, language, parts);
    }

    private static Press? ReadPress(ref Reader reader) {
        (uint act, uint window, uint revision) = (reader.UInt(), reader.UInt(), reader.UInt());
        (string part, string row, string button) = (reader.Name(), reader.Name(empty: true), reader.Name());
        int count = reader.Byte();
        if (count > MaxValues) {
            return null;
        }
        var values = new List<KeyValuePair<string, int>>(count);
        for (int i = 0; i < count && !reader.Failed; i++) {
            values.Add(new KeyValuePair<string, int>(reader.Name(), (int) reader.UInt()));
        }
        return new Press(act, window, revision, part, row, button, values);
    }

    // Reads past the end give zeros and set Failed.
    private ref struct Reader(ReadOnlySpan<byte> bytes) {
        private ReadOnlySpan<byte> left = bytes;

        public bool Failed { get; private set; }
        public readonly bool AtEnd => left.IsEmpty;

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

        public uint UInt() {
            ReadOnlySpan<byte> taken = Take(4);
            return Failed ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(taken);
        }

        // Bytes outside ASCII become '?', which no name has.
        public string Name(bool empty = false, bool prefix = false) {
            string name = Encoding.ASCII.GetString(Take(Byte()));
            if (name.Length == 0 ? !empty : !IsName(name, prefix)) {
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
    }
}
