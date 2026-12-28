using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Web.Controllers;
using Maple2.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.Web;

// The whole upload action (urq.aspx) on an in-memory store: the request is the client's (CSoapClient::UploadUgcFile,
// soapclient.cpp:302: i32 user type, i32 kind, i64 account, i64 character, i64 resource uid, i64 the upload's own value,
// i64 size, the file), and what is checked is what a hostile client can do with it: a file of the wrong kind, a size
// that is not the file's, a request cut short, an upload to a resource that is not the character's, a repeat, a
// resource that does not exist. Files land under the web data folder, in the folders of resources made here (random
// ids) and are removed after the test.
public class UploadActionTests {
    private const long Account = 10000000001, Owner = 20000000001, Other = 20000000002;
    private static readonly byte[] Png = [0x89, (byte) 'P', (byte) 'N', (byte) 'G', 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private WebStorage web = null!;
    private WebController controller = null!;
    private string? folder;

    private SaveFault fault = null!;

    [SetUp]
    public void SetUp() {
        fault = new SaveFault();
        web = new WebStorage(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)).AddInterceptors(fault).Options, NullLogger<WebStorage>.Instance);
        var game = new GameStorage(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            null!, null!, null!, null!, null!, null!, NullLogger<GameStorage>.Instance, null!);
        controller = new WebController(web, game, new MemoryCache(new MemoryCacheOptions()), null!, null!);
    }

    [TearDown]
    public void TearDown() {
        if (folder != null && Directory.Exists(folder)) {
            Directory.Delete(folder, true);
        }
    }

    private static byte[] Body(int userType, int kind, long account, long character, long uid, long size, byte[] file) {
        var writer = new ByteWriter();
        writer.WriteInt(userType);
        writer.WriteInt(kind);
        writer.WriteLong(account);
        writer.WriteLong(character);
        writer.WriteLong(uid);
        writer.WriteLong(0);
        writer.WriteLong(size);
        writer.WriteBytes(file);
        return writer.Buffer[..writer.Length];
    }

    private async Task<(int Status, string Text)> Post(byte[] body) {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(body);
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        IResult result = await controller.Upload();
        return result switch {
            ContentHttpResult content => (200, content.ResponseContent ?? ""),
            Utf8ContentHttpResult utf8 => (200, System.Text.Encoding.UTF8.GetString(utf8.ResponseContent.Span)),
            IStatusCodeHttpResult status and IValueHttpResult value => (status.StatusCode ?? 0, value.Value?.ToString() ?? ""),
            IStatusCodeHttpResult status => (status.StatusCode ?? 0, ""),
            _ => (-1, result.GetType().Name),
        };
    }

    [Test]
    public async Task Blueprint_ThePngOfTheOwnerIsStoredAndASecondDifferentOneIsRefused() {
        using (WebStorage.Request db = web.Context()) {
            long id = db.CreateUgc(UgcType.LayoutBlueprint, Owner, 0, DateTime.UtcNow.AddMinutes(5))!.Id;
            folder = Path.Combine(Paths.WEB_DATA_DIR, "blueprint", id.ToString());
            // Never touch a folder that a real upload made.
            Assume.That(Directory.Exists(folder), Is.False);
            (int status, string text) = await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, Png.Length, Png));
            Assert.That(status, Is.EqualTo(200));
            Assert.That(text, Is.EqualTo($"0,blueprint/ms2/01/{id}/{id}.png"));
            Assert.That(System.IO.File.ReadAllBytes(Path.Combine(folder, $"{id}.png")), Is.EqualTo(Png));
            using WebStorage.Request read = web.Context();
            Assert.That(read.GetUgc(id)!.Path, Is.EqualTo($"blueprint/ms2/01/{id}/{id}.png"));

            // The client's retry with the same bytes is answered with the key; other bytes are refused, the file stays.
            Assert.That(await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, Png.Length, Png)), Is.EqualTo((200, text)));
            byte[] other = [.. Png.Take(8), 9, 9, 9];
            Assert.That(await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, other.Length, other)),
                Is.EqualTo((400, WebController.UploadTaken)));
            Assert.That(System.IO.File.ReadAllBytes(Path.Combine(folder, $"{id}.png")), Is.EqualTo(Png));
        }
    }

    private (string? Path, byte Parts) Row(long id) {
        using WebStorage.Request db = web.Context();
        UgcResource resource = db.GetUgc(id)!;
        return (resource.Path, (byte) (resource.UploadedParts & ~UgcRules.UploadUnconfirmed));
    }

    // The database fails on one save of the upload (the first, or the one after it): the file, the row's path and the
    // taken part agree after it (all there or none), and the client's next try stores the file with its path.
    [TestCase(1)]
    [TestCase(2)]
    public async Task ASaveThatFailsOnce_LeavesFilePathAndPartTogetherAndTheNextTryStoresThem(int failing) {
        long id;
        using (WebStorage.Request db = web.Context()) {
            id = db.CreateUgc(UgcType.LayoutBlueprint, Owner, 0, DateTime.UtcNow.AddMinutes(5))!.Id;
        }
        folder = Path.Combine(Paths.WEB_DATA_DIR, "blueprint", id.ToString());
        Assume.That(Directory.Exists(folder), Is.False);
        string file = Path.Combine(folder, $"{id}.png"), key = $"blueprint/ms2/01/{id}/{id}.png";
        byte[] body = Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, Png.Length, Png);

        fault.FailOn = failing;
        await Post(body);
        fault.FailOn = 0;
        (string? path, byte parts) = Row(id);
        bool stored = System.IO.File.Exists(file);
        Assert.That((path == key, parts == UgcRules.UploadFile), Is.EqualTo((stored, stored)), $"file {stored}, path '{path}', parts {parts}");

        Assert.That(await Post(body), Is.EqualTo((200, $"0,{key}")));
        Assert.That(Row(id), Is.EqualTo((key, UgcRules.UploadFile)));
        Assert.That(Directory.GetFiles(folder), Is.EqualTo(new[] { file }), "nothing else is left in the folder");
        Assert.That(System.IO.File.ReadAllBytes(file), Is.EqualTo(Png));
    }

    // A file that cannot get its name (a folder stands there): the part is free, the path empty, and a later try stores all.
    [Test]
    public async Task AFileThatCannotBePutInPlace_GivesPartAndPathBack() {
        long id;
        using (WebStorage.Request db = web.Context()) {
            id = db.CreateUgc(UgcType.LayoutBlueprint, Owner, 0, DateTime.UtcNow.AddMinutes(5))!.Id;
        }
        folder = Path.Combine(Paths.WEB_DATA_DIR, "blueprint", id.ToString());
        Assume.That(Directory.Exists(folder), Is.False);
        string file = Path.Combine(folder, $"{id}.png"), key = $"blueprint/ms2/01/{id}/{id}.png";
        byte[] body = Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, Png.Length, Png);
        Directory.CreateDirectory(file);

        Assert.That((await Post(body)).Status, Is.EqualTo(500));
        (string? path, byte parts) = Row(id);
        Assert.That((string.IsNullOrEmpty(path), parts), Is.EqualTo((true, (byte) 0)));
        Assert.That(Directory.GetFiles(folder), Is.Empty);

        Directory.Delete(file);
        Assert.That(await Post(body), Is.EqualTo((200, $"0,{key}")));
        Assert.That(Row(id), Is.EqualTo((key, UgcRules.UploadFile)));
    }

    // The server stopped after the save that took the part with its path and before the file got its name: the row names a
    // file that is not there, beside it lies what was written. The client's next try is the way back: it stores the file.
    [Test]
    public async Task APartTakenWithoutItsFile_TakesTheNextTry() {
        long id;
        using (WebStorage.Request db = web.Context()) {
            id = db.CreateUgc(UgcType.LayoutBlueprint, Owner, 0, DateTime.UtcNow.AddMinutes(5))!.Id;
        }
        folder = Path.Combine(Paths.WEB_DATA_DIR, "blueprint", id.ToString());
        Assume.That(Directory.Exists(folder), Is.False);
        string file = Path.Combine(folder, $"{id}.png"), key = $"blueprint/ms2/01/{id}/{id}.png";
        Directory.CreateDirectory(folder);
        System.IO.File.WriteAllBytes($"{file}.tmp", Png[..9]);
        using (WebStorage.Request db = web.Context()) {
            Assert.That(db.TakeUpload(id, UgcRules.UploadFile, DateTime.UtcNow, key), Is.True);
        }

        // Still only a file of the upload's kind.
        byte[] text = [.. "no picture"u8];
        Assert.That(await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, text.Length, text)), Is.EqualTo((400, WebController.UploadTaken)));
        Assert.That(System.IO.File.Exists(file), Is.False);

        Assert.That(await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, Png.Length, Png)), Is.EqualTo((200, $"0,{key}")));
        Assert.That(System.IO.File.ReadAllBytes(file), Is.EqualTo(Png));
        Assert.That(Directory.GetFiles(folder), Is.EqualTo(new[] { file }));
        Assert.That(Row(id), Is.EqualTo((key, UgcRules.UploadFile)));

        // It is there now: another file does not replace it.
        byte[] other = [.. Png.Take(8), 9, 9, 9];
        Assert.That(await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, other.Length, other)), Is.EqualTo((400, WebController.UploadTaken)));
        Assert.That(System.IO.File.ReadAllBytes(file), Is.EqualTo(Png));
    }

    // Fails the save of the given number, counted from when FailOn is set; 0 fails none.
    private sealed class SaveFault : SaveChangesInterceptor {
        private int failOn, saves;
        public int FailOn {
            set => (failOn, saves) = (value, 0);
        }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) {
            return ++saves == failOn ? throw new DbUpdateException("The test made this save fail") : result;
        }
    }

    // Uploads that nobody confirms: the oldest goes when there are more than UgcRules.UnconfirmedMax, with its files. A
    // confirmed one does not count and stays.
    [Test]
    public async Task MoreUnconfirmedUploadsThanTheLimit_TakeTheOldest() {
        var ids = new System.Collections.Generic.List<long>();
        string Folder(long id) => Path.Combine(Paths.WEB_DATA_DIR, "blueprint", id.ToString());
        try {
            for (int i = 0; i < UgcRules.UnconfirmedMax + 2; i++) {
                using WebStorage.Request db = web.Context();
                long id = db.CreateUgc(UgcType.LayoutBlueprint, Owner, 0, DateTime.UtcNow.AddMinutes(1 + i))!.Id;
                Assume.That(Directory.Exists(Folder(id)), Is.False); // never one of a real upload
                ids.Add(id);
                Assert.That((await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, Png.Length, Png))).Status, Is.EqualTo(200));
                if (i == 0) {
                    Assert.That(db.KeepUpload(id), Is.True);
                }
            }

            using WebStorage.Request read = web.Context();
            Assert.That(ids.Select(id => read.GetUgc(id) != null), Is.EqualTo(ids.Select((_, i) => i != 1)));
            Assert.That(ids.Select(id => Directory.Exists(Folder(id))), Is.EqualTo(ids.Select((_, i) => i != 1)));
        } finally {
            foreach (string made in ids.Select(Folder).Where(Directory.Exists)) {
                Directory.Delete(made, true);
            }
        }
    }

    [Test]
    public async Task ARequestCutShort_IsRefusedNotAServerError() {
        foreach (int length in new[] { 1, 8, WebController.UploadHeaderSize - 1 }) {
            (int status, _) = await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, 1, 0, []).Take(length).ToArray());
            Assert.That(status, Is.EqualTo(400), $"a body of {length} bytes");
        }
    }

    [Test]
    public async Task ASizeThatIsNotTheFilesSize_IsRefusedAndNothingIsTaken() {
        using WebStorage.Request db = web.Context();
        long id = db.CreateUgc(UgcType.LayoutBlueprint, Owner, 0, DateTime.UtcNow.AddMinutes(5))!.Id;
        folder = Path.Combine(Paths.WEB_DATA_DIR, "blueprint", id.ToString());
        // Never touch a folder that a real upload made.
        Assume.That(Directory.Exists(folder), Is.False);
        // Declared 5000 bytes, only 12 arrived: the upload was cut.
        Assert.That(await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, 5000, Png)), Is.EqualTo((400, WebController.SizeMismatch)));
        Assert.That(Directory.Exists(folder), Is.False);
        // The part is still free for the real upload.
        Assert.That((await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, Png.Length, Png)).ConfigureAwait(false)).Status, Is.EqualTo(200));
    }

    [Test]
    public async Task AnotherCharactersResourceAnAbsentOneAndAClosedWindow_AreRefused() {
        using WebStorage.Request db = web.Context();
        long mine = db.CreateUgc(UgcType.LayoutBlueprint, Owner, 0, DateTime.UtcNow.AddMinutes(5))!.Id;
        long closed = db.CreateUgc(UgcType.LayoutBlueprint, Owner, 0, DateTime.UtcNow.AddMinutes(-5))!.Id;
        folder = Path.Combine(Paths.WEB_DATA_DIR, "blueprint", mine.ToString());
        // Never touch a folder that a real upload made.
        Assume.That(Directory.Exists(folder), Is.False);
        Assert.That(await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Other, mine, Png.Length, Png)), Is.EqualTo((400, "Not the resource's owner.")));
        Assert.That((await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, 123456789, Png.Length, Png))).Status, Is.EqualTo(404));
        Assert.That(await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, closed, Png.Length, Png)), Is.EqualTo((400, "No upload open.")));
        Assert.That(Directory.Exists(folder), Is.False);
    }

    [TestCase(0)]
    [TestCase(1_048_576)]
    public async Task TheFileSizeOutsideTheClientsRange_IsRefused(int size) {
        using WebStorage.Request db = web.Context();
        long id = db.CreateUgc(UgcType.LayoutBlueprint, Owner, 0, DateTime.UtcNow.AddMinutes(5))!.Id;
        byte[] file = new byte[size];
        if (size > 8) {
            Png.AsSpan(0, 8).CopyTo(file);
        }
        (int status, string text) = await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, size, file));
        Assert.That((status, text), Is.EqualTo((400, "Invalid file size.")));
    }

    // A design is a zlib stream and a blueprint picture a PNG: the other kind's bytes are refused before the part is taken.
    [Test]
    public async Task AFileOfTheWrongFormat_IsRefusedAndTheUploadStaysOpen() {
        using WebStorage.Request db = web.Context();
        long id = db.CreateUgc(UgcType.LayoutBlueprint, Owner, 0, DateTime.UtcNow.AddMinutes(5))!.Id;
        folder = Path.Combine(Paths.WEB_DATA_DIR, "blueprint", id.ToString());
        // Never touch a folder that a real upload made.
        Assume.That(Directory.Exists(folder), Is.False);
        byte[] zlib = [0x78, 0x9C, 1, 2, 3];
        Assert.That(await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, zlib.Length, zlib)), Is.EqualTo((400, "Invalid file type.")));
        Assert.That(await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, 4, [1, 2, 3, 4])), Is.EqualTo((400, "Invalid file type.")));
        Assert.That((await Post(Body(1, (int) UgcType.LayoutBlueprint, Account, Owner, id, Png.Length, Png))).Status, Is.EqualTo(200));
    }

    // A kind with no resource but a resource id of the account's own: the kind decides the target, so an item upload
    // naming a blueprint's resource is refused as the wrong kind, and a profile picture names no resource at all.
    [Test]
    public async Task AKindThatDoesNotMatchTheResource_IsRefused() {
        using WebStorage.Request db = web.Context();
        long id = db.CreateUgc(UgcType.LayoutBlueprint, Owner, 0, DateTime.UtcNow.AddMinutes(5))!.Id;
        byte[] zlib = [0x78, 0x9C, 1, 2, 3];
        Assert.That(await Post(Body(1, (int) UgcType.Item, Account, Owner, id, zlib.Length, zlib)), Is.EqualTo((400, "Wrong UGC resource type.")));
        Assert.That(await Post(Body(1, 99999, Account, Owner, id, zlib.Length, zlib)), Is.EqualTo((400, "Wrong UGC resource type.")));
    }

    [Test]
    public async Task AnEmptyBody_IsRefused() {
        Assert.That(await Post([]), Is.EqualTo((400, "Request was empty")));
    }

    // The two small requests of the same server (irrq, ruq) refuse a body cut short as well, and an unknown info kind.
    [TestCase("Rankings", 3)]
    [TestCase("Rankings", 30)]
    [TestCase("Info", 5)]
    [TestCase("Info", 23)]
    public async Task TheSmallRequestsCutShort_AreRefusedNotAServerError(string action, int length) {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(new byte[length]);
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        IResult result = action == "Rankings" ? await controller.Rankings() : await controller.Info();
        Assert.That(((IStatusCodeHttpResult) result).StatusCode, Is.EqualTo(400));
    }
}
