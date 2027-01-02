using Maple2.PacketLib.Tools;

namespace Maple2.Server.Core.Network;

// Features beyond the original client that a connection turns on only when both sides have them (the MS2Godot
// client's docs/server-extensions.md). The number is the bit in the extension block.
public enum ServerExtension {
    // Per-channel load in the channel lists (extension command ChannelLoad).
    ChannelLoad = 0,
    // Smoother other players (game connections only): the client sends a copy of a movement record when the record
    // starts (extension command RemoteMotion) beside the UserSync or RideSync that carries it when it ends, and the
    // copy goes on to the players whose connection agreed on it as well.
    RemoteMotion = 2,
    // A session that outlives its connection (game connections only, offered with Target.SessionHold): after a lost
    // connection the character stays in its field for that time, and the client comes back into it with the
    // original's reconnect packets and the token of the extension command SessionResume (Network/Session.Resume.cs).
    SessionResume = 5,
    // Smaller packets (game connections only, offered with Target.PacketCompression): once the client logged in, the
    // server's packets go out as one compressed stream (extension command Compressed, Network/PacketCompressor.cs).
    // The client's own packets stay as they are.
    PacketCompression = 6,
    // A channel change on the same map without a loading screen (game connections only): the client asks for it with
    // extension command SeamlessChannel right before its Channel request, and keeps its field loaded only when the
    // server it leaves and the one it comes to both say so with the same command. Every other answer, or none, is the
    // original's channel change.
    // The bit also tells the client that the second flag of a trigger mesh (TriggerObjectMesh.Animate) is whether the
    // mesh's animations run: never offer it from a server that fills that flag with something else.
    SeamlessChannel = 7,
    // Web login (login connections only, offered when Target.LoginTicketUrl is set): extension command WebLogin gives
    // the HTTPS address where the client trades id and password for a one-use ticket, and the client logs in with the
    // ticket instead of the password (ResponseLoginData's ticket form).
    WebLogin = 8,
    // The numbers this server uses that the client also shows from its own files (game connections only): the server
    // names its set by hash at the entry, and gives it to a client that has no copy of it (extension command
    // BalanceTables).
    BalanceTables = 9,
    // Design lab scripts (game connections only): extension command DesignLabScript gives the owner the stored script of
    // the project its room holds, and an empty script in a Ugd Save is a wanted erase (DesignLabProjects.Save).
    DesignLabScript = 10,
    // Making an account (login connections only, offered unless MS2_REGISTER is off): extension command Register takes id
    // and password and says what became of them. A connection that also agreed on WebLogin gets an HTTPS address for
    // that instead, and no password is taken on it.
    Register = 11,

    // The server's own data (offered while DATA_PACK names a built pack): extension command ServerData names the pack
    // before the login, and the client, which loads and lays it before it logs in, says which one it runs with. Without
    // the bit a client is never refused for it.
    ServerData = 12,

    // The rates of the server (game connections only): extension command ServerRates tells them at the entry and at each
    // change, and carries the changes an admin makes in the client's window. Every other client reads a notice.
    ServerRates = 16,

    // Windows the server describes (game connections, offered while SERVER_WINDOWS names a folder): extension command
    // ServerWindows carries the description of a window, its changes and the buttons the player presses. The client draws
    // it; the description is data, never code.
    ServerWindows = 13,

    // Blocks of a server with features of its own (game connections, offered while a feature uses them,
    // ServerBlockFeatures): panels, fillings of a place in a game window, marks and words (extension command ServerBlocks).
    // The client says first which of them it knows, and is sent nothing else.
    ServerBlocks = 14,

    // Planned restarts (every connection). On a game connection extension command ServerRestart tells the plan (when, how
    // long, why), its end and "down now", and gives the client a note for its account; on a login connection after the
    // restart the client comes back with the note and the key it made for it instead of a password (ReturnProof).
    ServerRestart = 15,
    // What the server tells a client's server list (login connections only, offered while SERVER_INFO names a file):
    // extension command ServerInfo gives its text, picture, addresses and players online to a client that asks. The list
    // asks on a connection of its own that never logs in.
    ServerInfo = 17,
}

// A set of extension bits. Bits past 63 are dropped: none is defined, and a reader ignores bits it does not know.
public readonly record struct ExtensionSet(ulong Bits) {
    public static readonly ExtensionSet Empty = new(0);

    // The extensions every connection offers; a login or game session adds its own (Session.Offer).
    public static readonly ExtensionSet Implemented = Of(ServerExtension.ChannelLoad, ServerExtension.ServerRestart);

    public bool IsEmpty => Bits == 0;

    public bool Has(ServerExtension extension) => (Bits & Bit(extension)) != 0;

    public ExtensionSet Intersect(ExtensionSet other) => new(Bits & other.Bits);

    public ExtensionSet Union(ExtensionSet other) => new(Bits | other.Bits);

    public static ExtensionSet Of(params ServerExtension[] extensions) {
        ulong bits = 0;
        foreach (ServerExtension extension in extensions) {
            bits |= Bit(extension);
        }
        return new ExtensionSet(bits);
    }

    private static ulong Bit(ServerExtension extension) => (int) extension is >= 0 and < 64 ? 1UL << (int) extension : 0;
}

// The extension block: the server appends it to its hello (after the 19 bytes every client reads) and the client
// answers with one after ResponseVersion. u32 magic, u16 block version, u16 n, then n bytes of bits (bit i = byte
// i / 8, bit i % 8). A later block version keeps this start and may add fields after the bits, which are skipped.
public static class ExtensionBlock {
    public const uint Magic = 0x5845324D; // "M2EX"
    public const ushort Version = 1;
    private const int HeaderSize = 8;

    public static int Size(ExtensionSet set) => HeaderSize + BitBytes(set);

    public static void Write(IByteWriter writer, ExtensionSet set) {
        int n = BitBytes(set);
        writer.Write<uint>(Magic);
        writer.Write<ushort>(Version);
        writer.Write<ushort>((ushort) n);
        for (int i = 0; i < n; i++) {
            writer.WriteByte((byte) (set.Bits >> (i * 8)));
        }
    }

    // A block at the reader's position. False (and an empty set) when the bytes left are too few, the magic differs
    // or the bits run past the end: the connection then has no extensions. Only bytes of a complete block are read.
    public static bool TryRead(IByteReader reader, out ExtensionSet set) {
        set = ExtensionSet.Empty;
        if (reader.Available < HeaderSize || reader.Peek<uint>() != Magic) {
            return false;
        }
        reader.Read<uint>();
        ushort version = reader.Read<ushort>();
        int n = reader.Read<ushort>();
        if (version < 1 || reader.Available < n) {
            return false;
        }
        byte[] bytes = reader.ReadBytes(n);
        ulong bits = 0;
        for (int i = 0; i < Math.Min(n, 8); i++) {
            bits |= (ulong) bytes[i] << (i * 8);
        }
        set = new ExtensionSet(bits);
        return true;
    }

    private static int BitBytes(ExtensionSet set) {
        int n = 1;
        while (n < 8 && set.Bits >> (n * 8) != 0) {
            n++;
        }
        return n;
    }
}
