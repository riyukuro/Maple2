using System;
using System.IO;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Global.Service;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.World;

// What the first login of a new id makes, in any build: a player account with nothing extra.
public class NewAccountTests {
    private GameStorage storage = null!;

    [SetUp]
    public void SetUp() {
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        storage = new GameStorage(options, null!, null!, null!, null!, null!, null!, NullLogger<GameStorage>.Instance, null!);
    }

    private LoginResponse Login(string id, string password) => new GlobalService(storage).Login(new LoginRequest {
        Username = id,
        Password = password,
        MachineId = Guid.NewGuid().ToString(),
        ClientIp = "203.0.113.7",
    }, null!).Result;

    [Test]
    public void NewAccount_IsAPlainPlayer() {
        LoginResponse login = Login("newname", "secret");

        using GameStorage.Request db = storage.Context();
        Account account = db.GetAccount(login.AccountId)!;
        Assert.Multiple(() => {
            Assert.That(login.Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
            Assert.That(account.AdminPermissions, Is.EqualTo(AdminPermissions.None));
        });
    }

    [TestCase("", "secret", LoginResponse.Types.Code.ErrorId)]
    [TestCase("  ", "secret", LoginResponse.Types.Code.ErrorId)]
    [TestCase("newname", "", LoginResponse.Types.Code.ErrorPassword)]
    [TestCase("newname", " ", LoginResponse.Types.Code.ErrorPassword)]
    public void EmptyIdOrPassword_IsRefused(string id, string password, LoginResponse.Types.Code code) {
        LoginResponse login = Login(id, password);

        using GameStorage.Request db = storage.Context();
        Assert.Multiple(() => {
            Assert.That(login.Code, Is.EqualTo(code));
            Assert.That(db.GetAccount(id.Trim()), Is.Null);
        });
    }

    // The images a public server runs are Release builds.
    [Test]
    public void DockerImages_AreReleaseBuilds() {
        DirectoryInfo? root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (root != null && !System.IO.File.Exists(Path.Combine(root.FullName, "Maple2.sln"))) {
            root = root.Parent;
        }
        if (root == null) {
            Assert.Ignore("The tests do not run in the source tree.");
        }

        string[] dockerfiles = root!.GetDirectories("Maple2.Server.*")
            .Select(project => Path.Combine(project.FullName, "Dockerfile")).Where(System.IO.File.Exists).ToArray();
        Assert.That(dockerfiles, Has.Length.EqualTo(4));
        foreach (string dockerfile in dockerfiles) {
            string text = System.IO.File.ReadAllText(dockerfile);
            Assert.That(text, Does.Contain("-c Release").And.Contain("/bin/Release/").And.Not.Contain("Debug"), dockerfile);
        }
    }
}
