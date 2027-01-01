using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Maple2.Model.Enum;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace Maple2.Server.Tests.Web;

// irrq.aspx and urq.aspx take requests without a login: a short body is refused instead of read past its end, the
// ranking requests of one address are counted, and the page cache holds a bounded number of entries.
public class WebRequestBoundsTests {
    private static byte[] RankingBody(string search, int? namedLength = null) {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0x22);
        writer.Write(0);
        writer.Write(7L);
        writer.Write(1001L);
        writer.Write(0L);
        writer.Write(10);
        writer.Write(285);
        byte[] text = Encoding.Unicode.GetBytes(search);
        writer.Write(namedLength ?? text.Length);
        writer.Write(text);
        writer.Flush();
        return stream.ToArray();
    }

    [Test]
    public void RankingRequest_ClientBody_Read() {
        GameRankingRequest? request = GameRankingRequest.TryRead(RankingBody("Abc"));
        Assert.That(request, Is.Not.Null);
        Assert.That(request!.Type, Is.EqualTo(GameRankingType.DarkDescentPreviousSeason));
        Assert.That(request.UserName, Is.EqualTo("Abc"));
    }

    [Test]
    public void RankingRequest_CutHeader_Refused() {
        byte[] body = RankingBody("");
        Assert.That(GameRankingRequest.TryRead(body[..20]), Is.Null);
    }

    [Test]
    public void RankingRequest_SearchLengthPastTheBody_Refused() {
        Assert.That(GameRankingRequest.TryRead(RankingBody("Abc", namedLength: 4000)), Is.Null);
    }

    [Test]
    public void Upload_ShorterThanTheHeader_Refused() {
        Assert.That(WebController.ReadUpload(new byte[WebController.UploadHeaderSize - 1]), Is.Null);
    }

    [Test]
    public void Upload_HeaderAndFile_Read() {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0);
        writer.Write((int) UgcType.Item);
        writer.Write(7L);
        writer.Write(1001L);
        writer.Write(55L);
        writer.Write(0L);
        writer.Write(2L);
        writer.Write(new byte[] { 1, 2 });
        writer.Flush();
        WebController.UploadRequest? upload = WebController.ReadUpload(stream.ToArray());
        Assert.That(upload, Is.Not.Null);
        Assert.That(upload!.AccountId, Is.EqualTo(7));
        Assert.That(upload.CharacterId, Is.EqualTo(1001));
        Assert.That(upload.UgcUid, Is.EqualTo(55));
        Assert.That(upload.Size, Is.EqualTo(2));
        Assert.That(upload.File, Is.EqualTo(new byte[] { 1, 2 }));
    }

    [Test]
    public void RankingRequests_OfOneAddress_LimitedPerMinute() {
        var limiter = new AddressRateLimiter(WebController.RankingLimit, WebController.RankingWindow);
        for (int i = 0; i < WebController.RankingLimit; i++) {
            Assert.That(limiter.TryAcquire("198.51.100.7", 1000), Is.True, $"request {i + 1}");
        }
        Assert.That(limiter.TryAcquire("198.51.100.7", 1000), Is.False);
        Assert.That(limiter.TryAcquire("198.51.100.8", 1000), Is.True);
    }

    // A body that fails when read: the refused request must be answered without it.
    private sealed class UnreadStream : MemoryStream {
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("body read");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, System.Threading.CancellationToken token) => throw new InvalidOperationException("body read");
        public override System.Threading.Tasks.ValueTask<int> ReadAsync(Memory<byte> buffer, System.Threading.CancellationToken token = default) => throw new InvalidOperationException("body read");
        public override Task CopyToAsync(Stream destination, int bufferSize, System.Threading.CancellationToken token) => throw new InvalidOperationException("body read");
    }

    // An address over the limit gets the empty answer before its body is copied. Before, each refused request still
    // copied up to the request size limit.
    [Test]
    public async Task RankingRequest_OverTheLimit_AnsweredWithoutReadingTheBody() {
        var controller = new WebController(null!, null!, null!, null!, null!);
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.9");
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        for (int i = 0; i < WebController.RankingLimit; i++) {
            context.Request.Body = new MemoryStream();
            await controller.Rankings();
        }

        context.Request.Body = new UnreadStream();
        IResult result = await controller.Rankings();

        Assert.That(result, Is.InstanceOf<FileContentHttpResult>());
    }

    // The same for the uploads: over the limit a post is refused with its body unread; another address still posts.
    [Test]
    public async Task Upload_OverTheLimit_RefusedWithoutReadingTheBody() {
        var controller = new WebController(null!, null!, null!, null!, null!);
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        for (int i = 0; i < WebController.UploadLimit; i++) {
            context.Request.Body = new MemoryStream();
            Assert.That((await controller.Upload() as BadRequest<string>)?.Value, Is.EqualTo("Request was empty"), $"post {i + 1}");
        }

        context.Request.Body = new UnreadStream();
        IResult refused = await controller.Upload();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.11");
        context.Request.Body = new MemoryStream();
        IResult other = await controller.Upload();

        Assert.Multiple(() => {
            Assert.That((refused as BadRequest<string>)?.Value, Is.EqualTo("Too many uploads."));
            Assert.That((other as BadRequest<string>)?.Value, Is.EqualTo("Request was empty"));
        });
    }

    [Test]
    public void RankPage_InASizeLimitedCache_Kept() {
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = WebController.WebCacheEntries });
        int builds = 0;
        string Build() {
            builds++;
            return "page";
        }
        Assert.That(RankController.CachedPage(cache, "trophy", Build, TimeSpan.FromMinutes(5)), Is.EqualTo("page"));
        Assert.That(RankController.CachedPage(cache, "trophy", Build, TimeSpan.FromMinutes(5)), Is.EqualTo("page"));
        Assert.That(builds, Is.EqualTo(1));
    }

    [Test]
    public void CachedEntries_NeverPassTheLimit() {
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 8 });
        for (int i = 0; i < 100; i++) {
            WebController.SetCached(cache, $"Trophy_name:{i}", new byte[] { 1 }, TimeSpan.FromHours(1));
        }
        Assert.That(cache.Count, Is.LessThanOrEqualTo(8));
    }
}
