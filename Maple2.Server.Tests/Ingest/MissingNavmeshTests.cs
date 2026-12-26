using System.IO;
using Maple2.File.Ingest.Mapper;

namespace Maple2.Server.Tests.Ingest;

// --missing-navmesh: the submodule's navmeshes have no stored input, so --run-navmesh builds every one of them again
// before the few hundred maps of the global client it lacks can be entered.
public class MissingNavmeshTests {
    [Test]
    public void OnlyTheMapsWithoutAFile_AreBuilt() {
        string folder = Directory.CreateTempSubdirectory("ms2-missing-navmesh-").FullName;
        try {
            System.IO.File.WriteAllText(Path.Combine(folder, "02000001_a.navmesh"), "a mesh of the submodule, without a hash");
            System.IO.File.WriteAllText(Path.Combine(folder, "02000002_b-hash"), "a hash is no mesh");

            Assert.That(NavMeshMapper.Missing(["02000001_a", "02000002_b", "02000003_c"], folder), Is.EqualTo(new[] { "02000002_b", "02000003_c" }));
            Assert.That(NavMeshMapper.Missing(["02000001_a"], Path.Combine(folder, "none")), Is.EqualTo(new[] { "02000001_a" }), "a folder that is not there has none");
        } finally {
            Directory.Delete(folder, true);
        }
    }

    [Test]
    public void AStoppedWrite_LeavesNoNavmesh() {
        string folder = Directory.CreateTempSubdirectory("ms2-missing-navmesh-").FullName;
        try {
            string path = Path.Combine(folder, "02000002_b.navmesh");
            Assert.Throws<IOException>(() => NavMeshMapper.WriteWhole(path, stream => {
                stream.WriteByte(1);
                throw new IOException("stopped");
            }));
            Assert.That(NavMeshMapper.Missing(["02000002_b"], folder), Is.EqualTo(new[] { "02000002_b" }), "built again by the next run");

            NavMeshMapper.WriteWhole(path, stream => stream.Write([1, 2, 3]));
            Assert.That(System.IO.File.ReadAllBytes(path), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(Directory.GetFiles(folder), Has.Length.EqualTo(1), "the part file has become the navmesh");
        } finally {
            Directory.Delete(folder, true);
        }
    }

    [TestCase(8, 4, ExpectedResult = 1, Description = "a small computer builds one at a time, as before")]
    [TestCase(16, 8, ExpectedResult = 2)]
    [TestCase(32, 16, ExpectedResult = 10)]
    [TestCase(64, 16, ExpectedResult = 16, Description = "never more than processors")]
    [TestCase(64, 32, ExpectedResult = 26)]
    public int MapsAtATime_FollowTheMemory(int gigabytes, int processors) {
        return NavMeshMapper.Workers(processors, gigabytes * (1L << 30));
    }
}
