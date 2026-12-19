using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Maple2.File.Ingest.Utils;
using Maple2.Tools;
using NUnit.Framework;

namespace Maple2.Server.Tests.Ingest;

// The navmesh input key (NavmeshInput) holds the data a navmesh is built from, not the code that builds it. A change to
// that code must bump NavmeshInput.Format when navmeshes can come out different, or every stack keeps its old ones.
public class NavmeshInputFormatTests {
    [Test]
    public void BuildSourceChangeIsSeen() {
        string[] files = ["Maple2.File.Ingest/Helpers/MapColliders.cs", "Maple2.File.Ingest/Mapper/NavMeshMapper.cs",
            "Maple2.File.Ingest/Utils/DotRecast.cs", "Maple2.File.Ingest/Utils/NavmeshInput.cs",
            "Maple2.Tools/DotRecast/DotRecastHelper.cs", "Maple2.Tools/DotRecast/NavMeshWallTops.cs",
            "Maple2.Tools/VectorMath/Transform.cs"];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string file in files) {
            // without the BuildSources line itself (it holds this digest)
            string[] lines = System.IO.File.ReadAllText(Path.Combine(Paths.SOLUTION_DIR, file)).Replace("\r\n", "\n").Split('\n');
            hash.AppendData(Encoding.UTF8.GetBytes(file + "\n" +
                string.Join('\n', lines.Where(line => !line.Contains("public const string BuildSources = ")))));
        }
        string digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        Assert.That(digest, Is.EqualTo(NavmeshInput.BuildSources),
            $"navmesh build code changed: bump NavmeshInput.Format if navmeshes can differ, then set BuildSources = \"{digest}\"");
    }
}
