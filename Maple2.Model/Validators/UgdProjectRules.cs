using System.Buffers.Binary;
using System.Text;
using Maple2.Model.Game;

namespace Maple2.Model.Validators;

// Design lab projects (UgdProject): what an account may keep and how its cubes are stored.
//
// Chosen here: 5 projects an account, each up to a full room (4000 cubes, the room's cap) and a script up to 65535
// UTF-8 bytes (the length the client's Ugd 0x1e string carries, and what a MySQL TEXT column holds). A name is 1-30
// characters after trimming, without control characters.
//
// Cubes are stored as one blob: a format byte (1), the count (int, little-endian), then 8 bytes a cube: the item id
// (int), the cell x, y, z (sbyte each) and the quarter turns (byte). A full room is 32005 bytes.
public static class UgdProjectRules {
    public const int MaxProjects = 5;
    public const int MaxCubes = 4000;
    public const int MaxScriptBytes = ushort.MaxValue;
    public const int MaxNameLength = 30;

    public const byte CubeFormat = 1;
    public const int CubeBytes = 8;
    private const int HeaderBytes = 5;

    public enum Error {
        None,
        // The name is empty, too long or holds a control character.
        Name,
        // The script is over MaxScriptBytes.
        Script,
        // Over MaxCubes, two cubes in one cell, or a turn past 3.
        Cubes,
        // The account already keeps MaxProjects.
        Full,
        // No project with that id for this account (another account's project is not found either).
        NotFound,
        // The database refused the write.
        Failed,
    }

    public static string Message(Error error) => error switch {
        Error.Name => $"A project name is 1-{MaxNameLength} characters.",
        Error.Script => $"A project script is at most {MaxScriptBytes} bytes.",
        Error.Cubes => $"A project holds at most {MaxCubes} cubes, one a cell.",
        Error.Full => $"You can keep at most {MaxProjects} projects.",
        Error.NotFound => "There is no such project.",
        Error.Failed => "The project could not be saved.",
        _ => string.Empty,
    };

    // The trimmed name, or null when it is refused.
    public static string? Name(string? name) {
        string trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > MaxNameLength || trimmed.Any(char.IsControl)) {
            return null;
        }
        return trimmed;
    }

    public static int ScriptBytes(string script) => Encoding.UTF8.GetByteCount(script);

    public static Error Check(string script, IReadOnlyCollection<UgdCube> cubes) {
        if (ScriptBytes(script) > MaxScriptBytes) return Error.Script;
        if (cubes.Count > MaxCubes) return Error.Cubes;
        var cells = new HashSet<(sbyte, sbyte, sbyte)>();
        foreach (UgdCube cube in cubes) {
            if (cube.Turns > 3 || !cells.Add((cube.X, cube.Y, cube.Z))) return Error.Cubes;
        }
        return Error.None;
    }

    public static byte[] Encode(IReadOnlyCollection<UgdCube> cubes) {
        byte[] bytes = new byte[HeaderBytes + cubes.Count * CubeBytes];
        bytes[0] = CubeFormat;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), cubes.Count);
        int offset = HeaderBytes;
        foreach (UgdCube cube in cubes) {
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), cube.ItemId);
            bytes[offset + 4] = unchecked((byte) cube.X);
            bytes[offset + 5] = unchecked((byte) cube.Y);
            bytes[offset + 6] = unchecked((byte) cube.Z);
            bytes[offset + 7] = cube.Turns;
            offset += CubeBytes;
        }
        return bytes;
    }

    // The cubes of a blob; null when it is not one Encode wrote (another format, a count that does not fit its length).
    public static List<UgdCube>? Decode(ReadOnlySpan<byte> bytes) {
        if (bytes.Length < HeaderBytes || bytes[0] != CubeFormat) return null;
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes[1..]);
        if (count < 0 || count > MaxCubes || bytes.Length != HeaderBytes + count * CubeBytes) return null;
        var cubes = new List<UgdCube>(count);
        for (int offset = HeaderBytes; offset < bytes.Length; offset += CubeBytes) {
            cubes.Add(new UgdCube(BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]), unchecked((sbyte) bytes[offset + 4]),
                unchecked((sbyte) bytes[offset + 5]), unchecked((sbyte) bytes[offset + 6]), bytes[offset + 7]));
        }
        return cubes;
    }
}
