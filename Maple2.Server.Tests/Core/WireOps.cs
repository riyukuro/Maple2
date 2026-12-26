using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Tools;

namespace Maple2.Server.Tests.Core;

// A test's client side of a connection, with either client version: the block number of its cipher, and the packet
// numbers as they are on the line.
public static class WireOps {
    public static readonly uint BlockIv = ClientVersion.IsGms2 ? 12u : 23u;

    private static readonly Dictionary<ushort, SendOp> Sent = Enum.GetValues<SendOp>().Distinct()
        .Where(op => WireNumbers.ToGms2(op) != WireNumbers.NONE).ToDictionary(WireNumbers.ToGms2);
    private static readonly Dictionary<RecvOp, ushort> Received = Enumerable.Range(0, 0x7F00).GroupBy(number => WireNumbers.FromGms2((ushort) number))
        .ToDictionary(numbers => numbers.Key, numbers => (ushort) numbers.First());

    // What the client reads as this number.
    public static SendOp Sending(ushort number) => ClientVersion.IsGms2 ? Sent[number] : (SendOp) number;
    // The number the client sends this request with.
    public static ushort Number(RecvOp op) => ClientVersion.IsGms2 ? Received[op] : (ushort) op;

    // A packet of the server's code as the client gets it.
    public static byte[] OnTheLine(byte[] packet) {
        byte[] line = [..packet];
        if (ClientVersion.IsGms2) BitConverter.TryWriteBytes(line, WireNumbers.ToGms2((SendOp) BitConverter.ToUInt16(packet)));
        return line;
    }
}
