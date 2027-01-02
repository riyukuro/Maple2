using System.Buffers.Binary;
using System.IO.Compression;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;

namespace Maple2.Server.Core.Network;

// The packets to a client that agreed on the extension PacketCompression, as one deflate stream for the connection: each
// frame can point back to what the frames before it said, which is where most of the gain is (the same npcs and players,
// a little further on). One extension packet, command Compressed, holds one or more whole packets:
//   varint size of the plain bytes, then the deflated bytes without the 00 00 FF FF every flush ends with.
//   The plain bytes: per packet a varint length and the packet, its op first.
// A varint has 7 bits a byte, low ones first, the top bit set on all but the last.
//
// Used by the connection's send worker alone. It holds about 300 KB, so a connection has one only once it logged in.
public sealed class PacketCompressor : IDisposable {
    // The most plain bytes of one frame; the client refuses a frame that claims more. A longer packet goes out plain.
    public const int MAX_PLAIN = 1024 * 1024;
    // The worker puts what waits in its queue into one frame, up to about this much.
    public const int BATCH_BYTES = 64 * 1024;
    // A packet alone in its frame and shorter than this goes out plain: it would hardly get smaller.
    public const int MIN_BYTES = 16;

    private const int MAX_VARINT = 5;
    // The stream's buffer may grow to a long frame's size; past this it is not kept.
    private const int KEPT_BUFFER = 128 * 1024;

    private readonly byte[] varint = new byte[MAX_VARINT];
    private readonly MemoryStream frame;
    private readonly DeflateStream deflate;

    public PacketCompressor(MemoryStream? frame = null) {
        this.frame = frame ??= new MemoryStream();
        deflate = new DeflateStream(frame, CompressionLevel.Fastest, leaveOpen: true);
    }

    // False for a packet that has to go out as it is: too long for a frame, or one with a secret in it. How well a text
    // compresses tells how much of it was there before, so no secret shares the stream with texts of other players.
    public static bool Takes(byte[] packet) {
        if (packet.Length < 2 || packet.Length > MAX_PLAIN - MAX_VARINT) {
            return false;
        }
        return (SendOp) BinaryPrimitives.ReadUInt16LittleEndian(packet) switch {
            // The tokens of a move and of the web pages; the resume's context and keys; the note for a restart.
            SendOp.LoginToGame or SendOp.GameToGame or SendOp.GameToLogin or SendOp.NewsNotification or SendOp.Reconnect => false,
            SendOp.Extension => packet.Length < 3 || (ExtensionCommand) packet[2] is not (ExtensionCommand.SessionResume or ExtensionCommand.ServerRestart),
            _ => true,
        };
    }

    /// <summary>The packets as one frame's packet. The buffer is good until the next call.</summary>
    /// <param name="packets">At least one, each one Takes, together at most MAX_PLAIN with their lengths.</param>
    public (byte[] Buffer, int Length) Pack(IReadOnlyList<byte[]> packets) {
        int plain = 0;
        foreach (byte[] packet in packets) {
            plain += SizeOf(packet.Length) + packet.Length;
        }
        if (plain is 0 or > MAX_PLAIN) {
            throw new ArgumentException($"A frame of {plain} bytes");
        }

        if (frame.Capacity > KEPT_BUFFER) {
            frame.SetLength(0);
            frame.Capacity = 0;
        }
        frame.SetLength(3);
        frame.Position = 3;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.GetBuffer(), (ushort) SendOp.Extension);
        frame.GetBuffer()[2] = (byte) ExtensionCommand.Compressed;
        WriteVarint(frame, plain);
        foreach (byte[] packet in packets) {
            WriteVarint(deflate, packet.Length);
            deflate.Write(packet, 0, packet.Length);
        }
        deflate.Flush();

        int length = (int) frame.Length - 4;
        if (length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(frame.GetBuffer().AsSpan(length)) != 0xFFFF0000) {
            throw new InvalidOperationException("The deflate stream does not end with a flush");
        }
        return (frame.GetBuffer(), length);
    }

    public void Dispose() {
        try {
            deflate.Dispose();
        } finally {
            frame.Dispose();
        }
    }

    /// <summary>The bytes a packet's length takes in a frame.</summary>
    public static int SizeOf(int value) {
        int n = 1;
        while ((value >>= 7) != 0) {
            n++;
        }
        return n;
    }

    private void WriteVarint(Stream to, int value) {
        int n = 0;
        for (; value > 0x7F; value >>= 7) {
            varint[n++] = (byte) (value | 0x80);
        }
        varint[n++] = (byte) value;
        to.Write(varint, 0, n);
    }
}
