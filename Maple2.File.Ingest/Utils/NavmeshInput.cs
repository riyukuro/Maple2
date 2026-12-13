using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using DotRecast.Detour;
using DotRecast.Recast;
using DotRecast.Recast.Toolset;
using Maple2.File.Ingest.Helpers;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.IO.Nif;
using Maple2.File.Parser.MapXBlock;
using Maple2.Tools;
using Maple2.Tools.DotRecast;

namespace Maple2.File.Ingest.Utils;

// What a map's navmesh is built from, as one key per map. NavmeshHash only proves the .navmesh file is the one that
// was written; this key tells whether it was written from the current data. The key covers:
// - the key format, the parser and DotRecast versions and the navmesh build settings;
// - every flat/ file of Exported.m2d (the entity defaults the xblock entities take, such as cube sizes);
// - the map's xblock file;
// - the PhysX data NavMeshMapper reads from each nif the map's mesh entities point to.
// Keys are stored per map in NAVMESH_INPUT_DIR as "<xblock>-input": the key, then the nif llids the build looked up
// (they are only known after a build, so a check takes the list of the last build; a changed xblock changes the key
// anyway). A map without a stored key (such as every map the first time this runs) is built again once.
public sealed class NavmeshInput {
    // Bump when NavMeshMapper builds something different from the same input.
    private const string Format = "navmesh-input 1";

    // SHA256 of the navmesh build sources (NavmeshInputFormatTests); when that test says they changed, bump Format if
    // the built navmesh can differ, then set this to the value the test prints.
    public const string BuildSources = "9ba5a0438cf3c5d892af1b7d174a7fe9ad5b0eca91cf87ee83460e0de9f6dc68";

    private readonly M2dReader reader;
    private readonly Dictionary<string, PackFileEntry> xBlockEntries;
    private readonly string shared;
    private readonly ConcurrentDictionary<uint, string> nifDigests = new();

    public NavmeshInput(M2dReader reader) {
        this.reader = reader;
        xBlockEntries = new Dictionary<string, PackFileEntry>(StringComparer.Ordinal);
        foreach (PackFileEntry entry in reader.Files) {
            if (entry.Name.StartsWith("xblock/", StringComparison.Ordinal) && entry.Name.EndsWith(".xblock", StringComparison.Ordinal)) {
                xBlockEntries.TryAdd(entry.Name["xblock/".Length..^".xblock".Length], entry);
            }
        }
        shared = SharedDigest(reader);
    }

    // True when the map's stored key is the key of the current input.
    public bool IsCurrent(string xblock) {
        string path = InputPath(xblock);
        if (!System.IO.File.Exists(path)) {
            return false;
        }

        string[] lines = System.IO.File.ReadAllLines(path);
        // the third line binds the key to the navmesh it was written for: a navmesh copied in from elsewhere (with its
        // hash) over a stored key is built again
        if (lines.Length < 3 || lines[2].Length == 0 || lines[2] != NavmeshHash.StoredHash(xblock)) {
            return false;
        }

        var llids = new List<uint>();
        foreach (string llid in lines[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
            if (!uint.TryParse(llid, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint value)) {
                return false;
            }
            llids.Add(value);
        }

        return lines[0] == Key(xblock, llids);
    }

    // Stores the key of the input a navmesh was just built from (after NavmeshHash.WriteHash).
    public void Write(string xblock, IEnumerable<uint> llids) {
        List<uint> sorted = llids.Distinct().Order().ToList();
        Directory.CreateDirectory(Paths.NAVMESH_INPUT_DIR);
        System.IO.File.WriteAllText(InputPath(xblock),
            Key(xblock, sorted) + "\n" + string.Join(' ', sorted.Select(llid => llid.ToString("x8", CultureInfo.InvariantCulture))) + "\n"
            + NavmeshHash.StoredHash(xblock) + "\n");
    }

    private static string InputPath(string xblock) => Path.Combine(Paths.NAVMESH_INPUT_DIR, $"{xblock}-input");

    private string Key(string xblock, IEnumerable<uint> llids) {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(shared));
        hash.AppendData(xBlockEntries.TryGetValue(xblock, out PackFileEntry? entry)
            ? SHA256.HashData(reader.GetBytes(entry))
            : Encoding.UTF8.GetBytes("no xblock"));
        foreach (uint llid in llids.Distinct().Order()) {
            hash.AppendData(Encoding.UTF8.GetBytes($"|{llid:x8}:{nifDigests.GetOrAdd(llid, NifDigest)}"));
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    // The fields of a nif that NavMeshMapper.GenerateNavMesh reads, in the order it reads them.
    private static string NifDigest(uint llid) {
        if (!NifParserHelper.nifDocuments.TryGetValue(llid, out NifDocument? document)) {
            return "missing";
        }

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true)) {
            writer.Write(document.PhysXProps.Count);
            foreach (NiPhysXProp prop in document.PhysXProps) {
                writer.Write(prop.PhysXToWorldScale);
                if (prop.Snapshot == null) {
                    writer.Write(false);
                    continue;
                }
                writer.Write(true);
                writer.Write(prop.Snapshot.Actors.Count);
                foreach (NiPhysXActorDesc actor in prop.Snapshot.Actors) {
                    writer.Write(actor.Poses.Count);
                    if (actor.Poses.Count > 0) {
                        Write(writer, actor.Poses[0]);
                    }
                    writer.Write(actor.ShapeDescriptions.Count);
                    foreach (NiPhysXShapeDesc shape in actor.ShapeDescriptions) {
                        if (shape.Mesh == null) {
                            writer.Write(false);
                            continue;
                        }
                        writer.Write(true);
                        Write(writer, shape.LocalPose);
                        writer.Write(shape.Mesh.MeshData.Length);
                        writer.Write(shape.Mesh.MeshData);
                    }
                }
            }
        }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }

    private static void Write(BinaryWriter writer, Matrix4x4 matrix) {
        for (int row = 0; row < 4; row++) {
            for (int column = 0; column < 4; column++) {
                writer.Write(matrix[row, column]);
            }
        }
    }

    // Everything that is the same for every map: format, versions, settings and the flat type files.
    private static string SharedDigest(M2dReader reader) {
        var text = new StringBuilder(Format);
        foreach (Assembly assembly in new[] {
                     typeof(XBlockParser).Assembly, typeof(NifDocument).Assembly, typeof(M2dReader).Assembly,
                     typeof(RcBuilder).Assembly, typeof(DtNavMesh).Assembly, typeof(RcNavMeshBuildSettings).Assembly,
                 }) {
            text.Append('|').Append(assembly.GetName().Name).Append(' ')
                .Append(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assembly.GetName().Version?.ToString());
        }
        foreach (FieldInfo field in typeof(RcNavMeshBuildSettings).GetFields(BindingFlags.Public | BindingFlags.Instance).OrderBy(field => field.Name, StringComparer.Ordinal)) {
            text.Append('|').Append(field.Name).Append('=').Append(Convert.ToString(field.GetValue(DotRecastHelper.NavMeshBuildSettings), CultureInfo.InvariantCulture));
        }
        text.Append("|verts per poly=").Append(DotRecastHelper.VERTS_PER_POLY);
        text.Append("|map rotation=").Append(DotRecastHelper.MapRotation.ToString());

        // flat/ as FlatTypeIndex reads it (every entry whose name starts with "flat"), hashed in parallel, then in name order.
        List<PackFileEntry> flat = reader.Files.Where(entry => entry.Name.StartsWith("flat", StringComparison.Ordinal))
            .OrderBy(entry => entry.Name, StringComparer.Ordinal).ToList();
        string[] digests = flat.AsParallel().AsOrdered().Select(entry => Convert.ToHexString(SHA256.HashData(reader.GetBytes(entry)))).ToArray();
        for (int i = 0; i < flat.Count; i++) {
            text.Append('|').Append(flat[i].Name).Append(':').Append(digests[i]);
        }
        return text.ToString();
    }
}
