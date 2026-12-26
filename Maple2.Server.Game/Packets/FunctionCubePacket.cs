using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;
using Maple2.Tools;
using Maple2.Tools.Extensions;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Packets;

public static class FunctionCubePacket {
    private enum Command : byte {
        SendCubes = 2,
        Add = 3,
        Furniture = 6,
        SuccessLifeSkill = 9,
        FailLifeSkill = 10,
        Feed = 11,
        NurturingAct = 12,
        NurturingError = 13,
    }

    // The global client's modes are one lower from the furniture use on (0x1409ae1b8); the bodies are the same.
    private static void WriteCommand(this IByteWriter pWriter, Command command) =>
        pWriter.WriteByte((byte) (ClientVersion.IsGms2 && command >= Command.Furniture ? command - 1 : command));

    // The client reads a cube's state and the byte after it only for a cube id it holds (CFunctionCubeService::
    // ReadCubeState); an unknown id ends the record after the id. The client holds every placed function cube under
    // "4_<cell>" (all install objects are item subtypes 5, 6 and 7, object code 4), the id InteractCube sends,
    // except tree and animated cubes placed while it is in the decor planner (home plot mode 1). A planner field is a
    // new instance whose cubes start empty and only its owner enters it, so the list below never names such a cube;
    // a single Add or Update for one only leaves its tail unread at the end of the packet.
    public static ByteWriter SendCubes(ICollection<FieldFunctionInteract> cubes) {
        var pWriter = Packet.Of(SendOp.FunctionCube);
        pWriter.WriteCommand(Command.SendCubes);
        pWriter.WriteInt(cubes.Count);
        foreach (FieldFunctionInteract cube in cubes) {
            pWriter.WriteClass<InteractCube>(cube.InteractCube);
            pWriter.WriteByte();
        }
        return pWriter;
    }

    private const byte StateAdd = 0;
    private const byte StateUpdate = 1;

    public static ByteWriter AddFunctionCube(InteractCube interactCube) =>
        WriteFunctionCube(interactCube, StateAdd);

    public static ByteWriter UpdateFunctionCube(InteractCube interactCube) =>
        WriteFunctionCube(interactCube, StateUpdate);

    private static ByteWriter WriteFunctionCube(InteractCube interactCube, byte state) {
        var pWriter = Packet.Of(SendOp.FunctionCube);
        pWriter.WriteCommand(Command.Add);
        pWriter.WriteClass<InteractCube>(interactCube);
        pWriter.WriteByte(state); // 0 Add, 1 Update
        return pWriter;
    }

    public static ByteWriter UseFurniture(long characterId, InteractCube interactCube) {
        var pWriter = Packet.Of(SendOp.FunctionCube);
        pWriter.WriteCommand(Command.Furniture);
        pWriter.WriteLong(characterId);
        pWriter.WriteUnicodeString(interactCube.Id);
        pWriter.WriteBool(FunctionCubeUseRule.IsTaken(interactCube.Metadata.ControlType, interactCube.State, interactCube.Metadata.DefaultState));
        return pWriter;
    }

    public static ByteWriter SuccessLifeSkill(long characterId, InteractCube interactCube, int count = 1) {
        var pWriter = Packet.Of(SendOp.FunctionCube);
        pWriter.WriteCommand(Command.SuccessLifeSkill);
        pWriter.WriteLong(characterId);
        pWriter.WriteUnicodeString(interactCube.Id);
        pWriter.WriteLong(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        pWriter.WriteInt(count); // the client adds it to the recipe's gathers today (functioncubeobject.cpp case 9), one per gather
        return pWriter;
    }

    public static ByteWriter FailLifeSkill(long characterId, InteractCube interactCube) {
        var pWriter = Packet.Of(SendOp.FunctionCube);
        pWriter.WriteCommand(Command.FailLifeSkill);
        pWriter.WriteLong(characterId);
        pWriter.WriteUnicodeString(interactCube.Id);
        pWriter.WriteLong(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return pWriter;
    }

    // Client 2525 CFunctionCubeManager packet reader (functioncubeobject.cpp:2554) and MyPC::ReadDailyRecords
    // (mypc.cpp:4060): long character id (the packet is dropped unless it is the reader's own), text cube id,
    // then the daily record: long mark time, int count x long (cubes fed today), int count x long (cube uids
    // played with today). 11 and 12 make the pet act (CNurturingCubeObject, functioncubeobject.cpp:2011-2042); 11
    // also shows the fed / played notice with the list sizes as the day's counts (`notice`). 14 reads the record
    // only and has no writer here.
    public static ByteWriter Feed(long characterId, InteractCube cube, long markTime, IReadOnlyCollection<long> fedToday, IReadOnlyCollection<long> playedToday, bool notice = true) {
        var pWriter = Packet.Of(SendOp.FunctionCube);
        pWriter.WriteCommand(notice ? Command.Feed : Command.NurturingAct);
        pWriter.WriteLong(characterId);
        pWriter.WriteUnicodeString(cube.Id);
        pWriter.WriteLong(markTime);
        pWriter.WriteInt(fedToday.Count);
        foreach (long uid in fedToday) {
            pWriter.WriteLong(uid);
        }
        pWriter.WriteInt(playedToday.Count);
        foreach (long uid in playedToday) {
            pWriter.WriteLong(uid);
        }
        return pWriter;
    }

    // Client 2525 functioncubeobject.cpp:2580: long character id, text cube id, int error. The nurturing cube
    // shows: 1 no feed item, 2 fed the day's maximum, 3 played the day's maximum, 4 already played with this one.
    public static ByteWriter NurturingError(long characterId, InteractCube cube, int error) {
        var pWriter = Packet.Of(SendOp.FunctionCube);
        pWriter.WriteCommand(Command.NurturingError);
        pWriter.WriteLong(characterId);
        pWriter.WriteUnicodeString(cube.Id);
        pWriter.WriteInt(error);
        return pWriter;
    }
}
