using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.Server.Tests.Login;
using Maple2.Server.Web;
using Maple2.Server.Web.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.Web;

// The files of uploads that were never confirmed are deleted with their row, and never a confirmed one's.
public class AbandonedUploadsTests {
    private const long Owner = 20000000001, Target = 11300902;
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    private readonly DateTime now = DateTime.UtcNow;
    // One for all cases: each root makes Entity Framework build its services again, and it refuses after twenty in one run.
    private static readonly InMemoryDatabaseRoot Root = new();

    private DbContextOptions options = null!;
    private WebStorage web = null!;
    private string root = null!;

    [SetUp]
    public void SetUp() {
        Use(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString(), Root)
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        root = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"uploads-{Guid.NewGuid()}");
        Directory.CreateDirectory(root);
    }

    private void Use(DbContextOptions database) {
        options = database;
        web = new WebStorage(database, NullLogger<WebStorage>.Instance);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, true);

    private static UgcType? IconOf(UgcType type) => type switch {
        UgcType.LayoutBlueprint => UgcType.BlueprintIcon,
        UgcType.Item or UgcType.Furniture or UgcType.Mount => UgcType.ItemIcon,
        _ => null,
    };

    // An upload whose files arrived; its window ended the given time ago.
    private (long Id, string[] Files) Upload(UgcType type, TimeSpan ended) {
        using WebStorage.Request db = web.Context();
        UgcResource resource = db.CreateUgc(type, Owner, Target, now + TimeSpan.FromMinutes(1))!;
        UgcType[] kinds = IconOf(type) is { } icon ? [type, icon] : [type];
        string[] files = kinds.Select(kind => {
            Assert.That(db.TakeUpload(resource.Id, UgcRules.UploadPart(kind), now), Is.True);
            WebController.UploadTarget target = WebController.Target(kind, Owner, resource, "")!;
            Directory.CreateDirectory(Path.Combine(root, target.Folder));
            string file = Path.Combine(root, target.Folder, target.File);
            System.IO.File.WriteAllBytes(file, [1]);
            return file;
        }).ToArray();
        using var context = new Ms2Context(options);
        context.UgcResource.Single(row => row.Id == resource.Id).UploadUntil = now - ended;
        context.SaveChanges();
        return (resource.Id, files);
    }

    private bool Stored(long id) {
        using WebStorage.Request db = web.Context();
        return db.GetUgc(id) != null;
    }

    private static readonly TimeSpan Old = UgcRules.UnconfirmedKept + TimeSpan.FromSeconds(1);

    [TestCase(UgcType.Item)]
    [TestCase(UgcType.Furniture)]
    [TestCase(UgcType.Mount)]
    [TestCase(UgcType.Banner)]
    [TestCase(UgcType.GuildEmblem)]
    [TestCase(UgcType.GuildBanner)]
    [TestCase(UgcType.LayoutBlueprint)]
    public void AnOldUnconfirmedUploadGoesAndNothingElse(UgcType type) {
        (long id, string[] files) = Upload(type, Old);
        (long fresh, string[] freshFiles) = Upload(type, UgcRules.UnconfirmedKept - TimeSpan.FromSeconds(1));
        (long confirmed, string[] confirmedFiles) = Upload(type, Old);
        using (WebStorage.Request db = web.Context()) {
            Assert.That(db.KeepUpload(confirmed), Is.True);
        }

        Assert.That(AbandonedUploads.Clean(web, root, now), Is.EqualTo(1));

        Assert.That((Stored(id), Stored(fresh), Stored(confirmed)), Is.EqualTo((false, true, true)));
        Assert.That(files.Where(System.IO.File.Exists), Is.Empty);
        Assert.That(freshFiles.Concat(confirmedFiles).All(System.IO.File.Exists), Is.True);
        Assert.That(Directory.Exists(Path.GetDirectoryName(files[0])), Is.EqualTo(type != UgcType.LayoutBlueprint), "only a blueprint has a folder of its own");
    }

    // A row without the mark (made before it existed, or with no upload): nothing tells whether something names it.
    [Test]
    public void ARowWithoutTheMarkStays() {
        long id;
        using (WebStorage.Request db = web.Context()) {
            id = db.CreateUgc(UgcType.Item, Owner, Target)!.Id;
        }

        Assert.That(AbandonedUploads.Clean(web, root, now.AddYears(1)), Is.Zero);
        Assert.That(Stored(id), Is.True);
    }

    [Test]
    public void MoreThanOneBatch() {
        long[] ids = Enumerable.Range(0, 230).Select(_ => Upload(UgcType.Banner, Old).Id).ToArray();

        Assert.That(AbandonedUploads.Clean(web, root, now), Is.EqualTo(ids.Length));
        Assert.That(Directory.GetFiles(root, "*", SearchOption.AllDirectories), Is.Empty);
    }

    // The upload that is gone is not confirmed any more.
    [Test]
    public void ADeletedUploadIsNotKept() {
        long id = Upload(UgcType.Banner, Old).Id;
        AbandonedUploads.Clean(web, root, now);
        using WebStorage.Request db = web.Context();
        Assert.That(db.KeepUpload(id), Is.False);
    }

    // The limit counts every character of the account.
    [Test]
    public void TheCharactersOfAnAccount() {
        var test = new TestLoginSession();
        long[] own = [test.AddCharacter("First", 7), test.AddCharacter("Second", 7)];
        test.AddCharacter("Other", 8);
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.CharactersOfItsAccount(own[0]), Is.EquivalentTo(own));
        Assert.That(db.CharactersOfItsAccount(own[1] + 1000), Is.Empty);
    }

    // On MySQL: a file that cannot be deleted keeps the row, and a confirmation during the delete waits for its end.
    [TestCase(false)]
    [TestCase(true)]
    public void AConfirmationDuringTheDelete(bool filesGo) {
        if (Connection == null) {
            Assert.Ignore("the row's lock needs a real database: set MS2_TEST_GAME_DB");
        }
        Use(new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection)).Options);
        long id = Upload(UgcType.Banner, Old).Id;
        Task<bool> confirm = null!;

        using (WebStorage.Request db = web.Context()) {
            Assert.That(db.DeleteUpload(id, _ => {
                confirm = Task.Run(() => {
                    using WebStorage.Request other = web.Context();
                    return other.KeepUpload(id);
                });
                Assert.That(confirm.Wait(500), Is.False, "the row is locked");
                return filesGo;
            }), Is.EqualTo(filesGo));
        }

        Assert.That(confirm.Result, Is.EqualTo(!filesGo));
        Assert.That(Stored(id), Is.EqualTo(!filesGo));
        using WebStorage.Request after = web.Context();
        Assert.That(after.DeleteUpload(id, _ => true), Is.False, "gone, or confirmed");
    }
}
