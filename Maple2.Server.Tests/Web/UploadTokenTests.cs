using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Packets;
using Maple2.Server.Web.Controllers;
using Maple2.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.Web;

// The upload address of a login carries a token (UgcPacket.SetEndpoint), which the client keeps as a part of the path
// (CSoapClient, soapclient.cpp:66-78, 327). An upload whose address lacks the token of the account it names is logged,
// and refused with MS2_UPLOAD_TOKEN=refuse.
public class UploadTokenTests {
    private const long Account = 10000000001, OtherAccount = 10000000002, Owner = 20000000001;
    private static readonly byte[] Png = [0x89, (byte) 'P', (byte) 'N', (byte) 'G', 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private WebStorage web = null!;
    private GameStorage game = null!;
    private WebController controller = null!;
    private string? folder;

    [SetUp]
    public void SetUp() {
        web = new WebStorage(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, NullLogger<WebStorage>.Instance);
        game = new GameStorage(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            null!, null!, null!, null!, null!, null!, NullLogger<GameStorage>.Instance, null!);
        controller = new WebController(web, game, new MemoryCache(new MemoryCacheOptions()), null!, null!);
    }

    [TearDown]
    public void TearDown() {
        if (folder != null && Directory.Exists(folder)) {
            Directory.Delete(folder, true);
        }
    }

    // The packet log shows only the length of the address; other design packets are shown as they are.
    [Test]
    public void ThePacketLogHidesTheAddress() {
        const string token = "0123456789abcdef";
        byte[] endpoint = UgcPacket.SetEndpoint(new Uri("http://127.0.0.1:4000"), token).ToArray();
        byte[] other = UgcPacket.Error(UgcType.Item, 0).ToArray();

        Assert.Multiple(() => {
            Assert.That(Maple2.Server.Core.Network.Session.SendText(endpoint, endpoint.Length),
                Is.EqualTo($"{endpoint.Length} bytes (an upload address: not shown)"));
            Assert.That(Maple2.Server.Core.Network.Session.SendText(other, other.Length).Replace(" ", ""), Is.EqualTo(Convert.ToHexString(other)));
        });
    }

    private string NewToken(long account) {
        using GameStorage.Request db = game.Context();
        return db.NewUploadToken(account);
    }

    private long Resource() {
        using WebStorage.Request db = web.Context();
        long id = db.CreateUgc(UgcType.LayoutBlueprint, Owner, 0, DateTime.UtcNow.AddMinutes(5))!.Id;
        folder = Path.Combine(Paths.WEB_DATA_DIR, "blueprint", id.ToString());
        // Never touch a folder that a real upload made.
        Assume.That(Directory.Exists(folder), Is.False);
        return id;
    }

    private async Task<int> Post(string? token, long uid) {
        var writer = new ByteWriter();
        writer.WriteInt(1);
        writer.WriteInt((int) UgcType.LayoutBlueprint);
        writer.WriteLong(Account);
        writer.WriteLong(Owner);
        writer.WriteLong(uid);
        writer.WriteLong(0);
        writer.WriteLong(Png.Length);
        writer.WriteBytes(Png);
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(writer.Buffer[..writer.Length]);
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        IResult result = await controller.Upload(token);
        return (result as IStatusCodeHttpResult)?.StatusCode ?? 200;
    }

    [Test]
    public void ANewLogin_EndsTheOldToken() {
        string first = NewToken(Account), second = NewToken(Account), other = NewToken(OtherAccount);
        using GameStorage.Request db = game.Context();
        Assert.Multiple(() => {
            Assert.That(first, Does.Match("^[0-9a-f]{32}$"));
            Assert.That(second, Is.Not.EqualTo(first));
            Assert.That(db.IsUploadToken(Account, second), Is.True);
            Assert.That(db.IsUploadToken(Account, first), Is.False);
            Assert.That(db.IsUploadToken(Account, other), Is.False);
            Assert.That(db.IsUploadToken(Account + 5, second), Is.False, "an account without a token");
        });
    }

    // By default a wrong or absent token is only logged: the upload is stored.
    [Test]
    public async Task ByDefault_AWrongTokenIsTaken() {
        controller.RefusesWrongToken = WebController.RefuseToken(null);
        NewToken(Account);
        Assert.That(await Post(null, Resource()), Is.EqualTo(200));
    }

    // Refusing: the plain address and another account's token are refused and the upload stays open; the account's own
    // token takes the upload, and again for the client's retry.
    [Test]
    public async Task Refusing_OnlyTheAccountsOwnTokenIsTaken() {
        controller.RefusesWrongToken = WebController.RefuseToken(" Refuse ");
        string token = NewToken(Account), other = NewToken(OtherAccount);
        long uid = Resource();

        Assert.That(await Post(null, uid), Is.EqualTo(400));
        Assert.That(await Post(other, uid), Is.EqualTo(400));
        Assert.That(Directory.Exists(folder), Is.False);

        Assert.That(await Post(token, uid), Is.EqualTo(200));
        Assert.That(await Post(token, uid), Is.EqualTo(200));
    }

    // What the client makes of the address: all but its last 12 characters, with the page behind it. Each of the three
    // pages it posts to is served there, and at the plain address.
    [TestCase("urq.aspx", nameof(WebController.Upload))]
    [TestCase("irrq.aspx", nameof(WebController.Rankings))]
    [TestCase("ruq.aspx", nameof(WebController.Info))]
    public void TheAddress_KeepsTheTokenInTheClientsRequests(string page, string action) {
        ByteWriter packet = UgcPacket.SetEndpoint(new Uri("http://192.0.2.1:4000"), "abc");
        var reader = new ByteReader(packet.Buffer);
        reader.ReadShort();
        reader.ReadByte();
        string address = reader.ReadUnicodeString();
        Assert.That(address, Is.EqualTo("http://192.0.2.1:4000/u/abc/ws.asmx?wsdl"));
        Assert.That(reader.ReadUnicodeString(), Is.EqualTo("http://192.0.2.1:4000"), "the download host is as before");

        string path = new Uri(address[..^12] + page).AbsolutePath.TrimStart('/');
        string[] routes = typeof(WebController).GetMethod(action)!.GetCustomAttributes<HttpMethodAttribute>().Select(route => route.Template!).ToArray();
        Assert.That(routes.Select(route => route.Replace("{token}", "abc")), Is.EquivalentTo(new[] { page, path }));
    }
}
