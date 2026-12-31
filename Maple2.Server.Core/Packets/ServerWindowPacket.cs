using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;

namespace Maple2.Server.Core.Packets;

// Why a window comes. The client checks it against what its player did, and shows a window nobody asked for (None) as a
// small notice first.
public enum ServerWindowCause : byte {
    None = 0,
    Act = 1,
    Npc = 2,
    Item = 3,
}

// What the server sends of the extension ServerWindows (ExtensionCommand.ServerWindows): a kind byte, the kind's fields,
// and for most of them a JSON body: u8 packing (0 plain, 1 raw deflate), i32 size unpacked, i32 size here, the bytes.
public static class ServerWindowPacket {
    public const byte Format = 1;
    // The most bytes a body may have unpacked; the client drops a longer one.
    public const int MaxBody = 65536;

    // Texts stay as they are written: \u escapes would make a Korean text twice as long.
    private static readonly JsonSerializerOptions Written = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static byte[] Bytes(JsonNode body) => Encoding.UTF8.GetBytes(body.ToJsonString(Written));

    // The menu entries: { "entries": [ { "id", "title" } ] }.
    public static ByteWriter Offer(JsonObject entries) {
        byte[] body = Bytes(entries);
        ByteWriter pWriter = Of(0, body.Length + 10);
        pWriter.WriteByte(Format);
        return WriteBody(pWriter, body);
    }

    // A window, or the same window anew under its number. body: Bytes of its description, at most MaxBody.
    public static ByteWriter Open(uint window, uint revision, ServerWindowCause cause, uint act, byte[] body) {
        ByteWriter pWriter = Of(1, body.Length + 22);
        pWriter.Write<uint>(window);
        pWriter.Write<uint>(revision);
        pWriter.WriteByte((byte) cause);
        pWriter.Write<uint>(act);
        return WriteBody(pWriter, body);
    }

    public static ByteWriter Change(uint window, uint revision, byte[] body) {
        ByteWriter pWriter = Of(2, body.Length + 17);
        pWriter.Write<uint>(window);
        pWriter.Write<uint>(revision);
        return WriteBody(pWriter, body);
    }

    public static ByteWriter Close(uint window) {
        ByteWriter pWriter = Of(3, 4);
        pWriter.Write<uint>(window);
        return pWriter;
    }

    // The answer every press gets; text is a line the window shows for a while.
    public static ByteWriter Answer(uint window, uint act, bool done, JsonNode? text) {
        var answer = new JsonObject();
        if (text != null) {
            answer["text"] = text.DeepClone();
        }
        byte[] body = Bytes(answer);
        ByteWriter pWriter = Of(4, body.Length + 18);
        pWriter.Write<uint>(window);
        pWriter.Write<uint>(act);
        pWriter.WriteByte((byte) (done ? 0 : 1));
        return WriteBody(pWriter, body);
    }

    private static ByteWriter Of(byte kind, int size) {
        ByteWriter pWriter = Packet.Of(SendOp.Extension, size + 4);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.ServerWindows);
        pWriter.WriteByte(kind);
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
