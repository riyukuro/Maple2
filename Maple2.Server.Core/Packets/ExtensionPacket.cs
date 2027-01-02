using System.Text;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Rates;
using Maple2.Server.Global.Service;
using Maple2.Server.World.Service;

namespace Maple2.Server.Core.Packets;

// The commands of the extension opcode (Network/ServerExtensions.cs): the byte after the op. Sent only on a connection
// that agreed on the command's extension; the original client never gets one.
public enum ExtensionCommand : byte {
    // Client: no body, asks for the load of each channel. Server: u16 count, then per channel i16 channel, u8 load %.
    ChannelLoad = 1,
    // Server only, on a login connection with WebLogin, right before RequestLogin: unicode string, the HTTPS address
    // of the ticket endpoint.
    WebLogin = 2,
    // Server only, on a game connection with DesignLabScript, right before the Ugd answer it belongs to: i64 project id,
    // i32 version, u16 byte count, the script's UTF-8 bytes.
    DesignLabScript = 3,
    // Client: bool ride, u8 sync number, one movement record, i32 client tick. Server, to the other players that agreed
    // on RemoteMotion: bool ride, i32 object id, the record.
    RemoteMotion = 4,
    // On a game connection with SessionResume. Server, once at the entry: 64 bytes, its public key; client: 64 bytes,
    // its own in answer (Network/ResumeProof.cs). Client, no body: it is about to close the connection on purpose, so
    // the session is not held.
    SessionResume = 5,
    // On a game connection with BalanceTables. Server, once at the entry: byte 0, 32 bytes, the SHA-256 of its set.
    // Client: no body, it has no copy of that set. Server, once per connection: byte 1, i32 size of the set, i32 size
    // deflated, the deflated bytes.
    BalanceTables = 6,
    // On a game connection with SeamlessChannel. Client, right before its Channel request: i16 the channel, i32 the map
    // it has loaded. Server: i32 map id, "this map stays": from the server the player leaves right before GameToGame,
    // from the one it comes to right before RequestFieldEnter.
    SeamlessChannel = 7,
    // On a game connection with ServerRates; every rate is an i32 in percent. Server: byte 0 (the rates, at the entry and
    // at each change), 1 (the same, and open the window) or 2 (bool done, unicode string, the answer to a request), then
    // in each: byte 1 when this player may change them, the four lasting rates (monster exp, quest exp, mesos, drops),
    // bool an event, with one its four rates, i64 the server's clock, i64 its start, i64 its end (Unix seconds; 0
    // without one), the four rates of now. Client: byte 0, byte action (0 none, 1 lasting, 2 event, 3 no event, 4 no
    // event and all 1x), four rates (0 as it is), i64 start (0 now), i64 end.
    ServerRates = 15,
    // Server only, on a game connection with PacketCompression: one or more whole packets, compressed
    // (Network/PacketCompressor.cs).
    Compressed = 9,
    // On a login connection with Register. Server, right before RequestLogin and only with WebLogin agreed too: byte 0,
    // unicode string, the HTTPS address that takes the request. Client, in the place of ResponseLogin and only without
    // WebLogin: unicode id, unicode password, unicode region (what the login writes behind the id), 16 bytes machine id.
    // Server: byte 1, byte answer, byte rule, i16 min, i16 max (RegisterResponse); then the connection is closed.
    Register = 10,
    // On a connection with ServerData. Server, right before RequestLogin or RequestKey: byte 0, 32 bytes, the SHA-256 of
    // the pack's list, byte 1 when players need it, i64 size of its files, unicode name, unicode address (ServerData).
    // Client, at once: byte 1, 32 bytes, the same of the pack it runs with, zeros for none.
    ServerData = 11,

    // Windows the server describes (ServerWindowPacket, ServerWindowRequest): a kind byte, then the kind's fields.
    // Server: 0 the menu entries, 1 a window, 2 a change of it, 3 its end, 4 the answer to a press. Client: 0 its
    // language and the parts it draws, 1 a menu entry chosen, 2 a button pressed, 3 a window closed, 4 a window asked
    // for again.
    ServerWindows = 12,
    // Both ways, a kind byte first. Client to server (ServerBlockRequest): 0 the client's hello, once a connection and
    // before its key, 6 a button pressed, 7 what the player sees. Server to client (ServerBlockPacket): 1 a panel or the
    // filling of a place, 2 its values, 3 it goes, 4 marks, 5 a word.
    ServerBlocks = 13,

    // Planned restarts, a kind byte first (the MS2Godot client's docs/planned-restarts.md). Game server: 0 the plan,
    // 1 no plan any more, 2 down now, 3 the note. Game client: 0 its key. Login server: 4 its proof, 5 not now or
    // never. Login client: 1 asks for the proof, 2 the note with its own proof.
    ServerRestart = 14,
    // On a login connection with ServerInfo. Client: byte 0, it asks for the info; byte 1, for the picture; each is answered
    // once per connection. Server: byte 0, u8 version 1, u16 count, then per field u8 id, u16 length, its bytes (a reader
    // skips an id it does not know): 1 i32 players online, 2 i32 the most, 3 the text, 4 the Discord address, 5 the website
    // (UTF-8), 6 the picture's SHA-256 (32 bytes) and i32 size. What the server does not have or know is left out.
    // Server: byte 1, i32 offset, u16 count, that many bytes of the picture; all pieces at once, in order.
    ServerInfo = 16,
}

public static class ExtensionPacket {
    public static ByteWriter WebLogin(string url) {
        var pWriter = Packet.Of(SendOp.Extension, 5 + url.Length * 2);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.WebLogin);
        pWriter.WriteUnicodeString(url);
        return pWriter;
    }

    public static ByteWriter ServerData(ServerData data) {
        var pWriter = Packet.Of(SendOp.Extension, 17 + Network.ServerData.HashSize + (data.Name.Length + data.Address.Length) * 2);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.ServerData);
        pWriter.WriteByte(0);
        pWriter.WriteBytes(data.Hash);
        pWriter.WriteBool(data.Needed);
        pWriter.WriteLong(data.Size);
        pWriter.WriteUnicodeString(data.Name);
        pWriter.WriteUnicodeString(data.Address);
        return pWriter;
    }

    // players: how many are online, null when that is not known. rates: those of now, null at 1x; left: the seconds their event
    // still runs, null when they last.
    public static ByteWriter ServerInfo(ServerInfo info, int? players, RateSet? rates = null, int? left = null) {
        var fields = new List<(byte Id, byte[] Bytes)>();
        if (info.ShowsPlayers && players != null) {
            fields.Add((1, BitConverter.GetBytes(players.Value)));
        }
        if (info.Most != null) {
            fields.Add((2, BitConverter.GetBytes(info.Most.Value)));
        }
        foreach ((byte id, string text) in new[] { ((byte) 3, info.Text), ((byte) 4, info.Discord), ((byte) 5, info.Website) }) {
            if (text.Length > 0) {
                fields.Add((id, Encoding.UTF8.GetBytes(text)));
            }
        }
        if (info.Picture.Length > 0) {
            fields.Add((6, [.. info.PictureHash, .. BitConverter.GetBytes(info.Picture.Length)]));
        }
        if (info.ShowsRates && rates is { } now) {
            fields.Add((7, [.. BitConverter.GetBytes(now.KillExp), .. BitConverter.GetBytes(now.QuestExp), .. BitConverter.GetBytes(now.Meso), .. BitConverter.GetBytes(now.Drop)]));
            if (left != null) {
                fields.Add((8, BitConverter.GetBytes(left.Value)));
            }
        }

        var pWriter = Packet.Of(SendOp.Extension, 7 + fields.Sum(field => 3 + field.Bytes.Length));
        pWriter.Write<ExtensionCommand>(ExtensionCommand.ServerInfo);
        pWriter.WriteByte(0);
        pWriter.WriteByte(1);
        pWriter.Write<ushort>((ushort) fields.Count);
        foreach ((byte id, byte[] bytes) in fields) {
            pWriter.WriteByte(id);
            pWriter.Write<ushort>((ushort) bytes.Length);
            pWriter.WriteBytes(bytes);
        }
        return pWriter;
    }

    public const int PicturePiece = 16 << 10;

    public static ByteWriter ServerPicture(byte[] picture, int offset) {
        byte[] piece = picture.AsSpan(offset, Math.Min(PicturePiece, picture.Length - offset)).ToArray();
        var pWriter = Packet.Of(SendOp.Extension, 10 + piece.Length);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.ServerInfo);
        pWriter.WriteByte(1);
        pWriter.WriteInt(offset);
        pWriter.Write<ushort>((ushort) piece.Length);
        pWriter.WriteBytes(piece);
        return pWriter;
    }

    public static ByteWriter RegisterAddress(string url) {
        var pWriter = Packet.Of(SendOp.Extension, 6 + url.Length * 2);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.Register);
        pWriter.WriteByte(0);
        pWriter.WriteUnicodeString(url);
        return pWriter;
    }

    public static ByteWriter RegisterAnswer(RegisterResponse response) {
        var pWriter = Packet.Of(SendOp.Extension, 9);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.Register);
        pWriter.WriteByte(1);
        pWriter.WriteByte((byte) response.Answer);
        pWriter.WriteByte((byte) response.Rule);
        pWriter.WriteShort((short) response.Min);
        pWriter.WriteShort((short) response.Max);
        return pWriter;
    }

    public static ByteWriter ResumeKey(byte[] key) {
        var pWriter = Packet.Of(SendOp.Extension, 3 + key.Length);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.SessionResume);
        pWriter.WriteBytes(key);
        return pWriter;
    }

    public static ByteWriter BalanceHash(byte[] hash) {
        var pWriter = Packet.Of(SendOp.Extension, 4 + hash.Length);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.BalanceTables);
        pWriter.WriteByte(0);
        pWriter.WriteBytes(hash);
        return pWriter;
    }

    public static ByteWriter BalanceSet(int rawSize, byte[] deflated) {
        var pWriter = Packet.Of(SendOp.Extension, 12 + deflated.Length);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.BalanceTables);
        pWriter.WriteByte(1);
        pWriter.WriteInt(rawSize);
        pWriter.WriteInt(deflated.Length);
        pWriter.WriteBytes(deflated);
        return pWriter;
    }

    private static ByteWriter Restart(int size, byte kind) {
        var pWriter = Packet.Of(SendOp.Extension, 2 + size);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.ServerRestart);
        pWriter.WriteByte(kind);
        return pWriter;
    }

    // The time left and not the time of day: the client's clock may be wrong.
    public static ByteWriter RestartPlan(RestartState plan, long millisecondsLeft) {
        ByteWriter pWriter = Restart(ReturnProof.PLAN_SIZE + 14 + plan.Reason.Length * 2, 0);
        pWriter.WriteBytes(plan.PlanId.ToByteArray());
        pWriter.WriteInt((int) Math.Min(int.MaxValue, millisecondsLeft));
        pWriter.WriteInt(plan.DownSeconds);
        pWriter.WriteInt(plan.SpreadSeconds);
        pWriter.WriteUnicodeString(plan.Reason);
        return pWriter;
    }

    public static ByteWriter RestartEnded() => Restart(0, 1);

    public static ByteWriter RestartDown(RestartState plan) {
        ByteWriter pWriter = Restart(ReturnProof.PLAN_SIZE + 8, 2);
        pWriter.WriteBytes(plan.PlanId.ToByteArray());
        pWriter.WriteInt(plan.DownSeconds);
        pWriter.WriteInt(plan.SpreadSeconds);
        return pWriter;
    }

    public static ByteWriter RestartNote(ReadOnlySpan<byte> planId, ReadOnlySpan<byte> serverKey, ReadOnlySpan<byte> note) {
        ByteWriter pWriter = Restart(ReturnProof.PLAN_SIZE + ReturnProof.KEY_SIZE + ReturnProof.NOTE_SIZE, 3);
        pWriter.WriteBytes([.. planId, .. serverKey, .. note]);
        return pWriter;
    }

    public static ByteWriter ReturnProven(ReadOnlySpan<byte> serverNonce, ReadOnlySpan<byte> signature) {
        ByteWriter pWriter = Restart(ReturnProof.NONCE_SIZE + ReturnProof.SIGNATURE_SIZE, 4);
        pWriter.WriteBytes([.. serverNonce, .. signature]);
        return pWriter;
    }

    // Never: this server knows no such restart (any more), and the player logs in. Else the client asks again later.
    public static ByteWriter ReturnNotNow(bool never) {
        ByteWriter pWriter = Restart(1, 5);
        pWriter.WriteBool(never);
        return pWriter;
    }

    public static ByteWriter SeamlessChannel(int mapId) {
        var pWriter = Packet.Of(SendOp.Extension, 7);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.SeamlessChannel);
        pWriter.WriteInt(mapId);
        return pWriter;
    }

    // A design lab project's stored script, for its owner. Null when it is longer than its u16 length says (none is
    // stored so: UgdProjectRules.MaxScriptBytes).
    public static ByteWriter? DesignLabScript(long projectId, int version, string script) {
        byte[] bytes = Encoding.UTF8.GetBytes(script);
        if (bytes.Length > ushort.MaxValue) {
            return null;
        }
        var pWriter = Packet.Of(SendOp.Extension, 17 + bytes.Length);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.DesignLabScript);
        pWriter.WriteLong(projectId);
        pWriter.WriteInt(version);
        pWriter.Write<ushort>((ushort) bytes.Length);
        pWriter.WriteBytes(bytes);
        return pWriter;
    }

    // The load of each listed channel: its characters over Target.ChannelCapacity, 0 to 100. Null when the World
    // sent no count per channel (a World older than the counts): nothing is sent then and the lists stay as they are.
    public static ByteWriter? ChannelLoad(ChannelsResponse response, int capacity) {
        if (response.ChannelOnline.Count != response.Channels.Count) {
            return null;
        }
        var pWriter = Packet.Of(SendOp.Extension, 5 + response.Channels.Count * 3);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.ChannelLoad);
        pWriter.Write<ushort>((ushort) response.Channels.Count);
        for (int i = 0; i < response.Channels.Count; i++) {
            pWriter.WriteShort((short) response.Channels[i]);
            pWriter.WriteByte((byte) ServerListPacket.TrafficPercent(response.ChannelOnline[i], 1, capacity));
        }
        return pWriter;
    }
}
