using System;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Grpc.Core;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Global.Service;
using Maple2.Server.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Answer = Maple2.Server.Global.Service.RegisterResponse.Types.Answer;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;
using Rule = Maple2.Server.Global.Service.RegisterResponse.Types.Rule;

namespace Maple2.Server.Tests.Web;

// POST /login/register: what goes to the World, and what each of its answers becomes.
public class RegisterAnswerTests {
    private sealed class FakeGlobal : GlobalClient {
        public RegisterResponse? Response = new();
        public RegisterRequest? Request;

        public override AsyncUnaryCall<RegisterResponse> RegisterAsync(RegisterRequest request, CallOptions options) {
            Request = request;
            Task<RegisterResponse> answer = Response != null ? Task.FromResult(Response)
                : Task.FromException<RegisterResponse>(new RpcException(new Grpc.Core.Status(StatusCode.Unavailable, "")));
            return new AsyncUnaryCall<RegisterResponse>(answer, Task.FromResult(new Grpc.Core.Metadata()), () => Grpc.Core.Status.DefaultSuccess, () => [], () => { });
        }
    }

    private static readonly RegisterController.RegisterBody Body = JsonSerializer.Deserialize<RegisterController.RegisterBody>(
        "{\"version\":1,\"id\":\"Player\",\"region\":\"KR\",\"password\":\"a good one\",\"machine\":\"01020304-0000-0000-0000-000000000000\"}")!;

    // An address of its own for each call: the requests are counted per address.
    private static int next;

    private static IResult Post(FakeGlobal global, RegisterController.RegisterBody? body, bool https = true, IPAddress? address = null) {
        var context = new DefaultHttpContext();
        context.Request.Scheme = https ? "https" : "http";
        context.Connection.RemoteIpAddress = address ?? new IPAddress(new byte[] { 198, 18, 1, (byte) ++next });
        return new RegisterController(global) { ControllerContext = new ControllerContext { HttpContext = context } }.Register(body).Result;
    }

    private static int? StatusOf(IResult result) => (result as IStatusCodeHttpResult)?.StatusCode;

    [TestCase(Answer.Made, "{\"version\":1,\"status\":\"made\"}")]
    [TestCase(Answer.Taken, "{\"version\":1,\"status\":\"taken\"}")]
    [TestCase(Answer.Closed, "{\"version\":1,\"status\":\"closed\"}")]
    [TestCase(Answer.NotAllowed, "{\"version\":1,\"status\":\"not-allowed\",\"rule\":3,\"min\":8,\"max\":64}")]
    public void AnAnswer_IsAVersionedObject(Answer answer, string json) {
        var global = new FakeGlobal { Response = new RegisterResponse { Answer = answer } };
        if (answer == Answer.NotAllowed) {
            (global.Response.Rule, global.Response.Min, global.Response.Max) = (Rule.PasswordLength, 8, 64);
        }

        IResult result = Post(global, Body, address: IPAddress.Parse("203.0.113.7"));

        Assert.Multiple(() => {
            Assert.That(result, Is.InstanceOf<JsonHttpResult<RegisterController.RegisterAnswer>>());
            Assert.That(JsonSerializer.Serialize(((JsonHttpResult<RegisterController.RegisterAnswer>) result).Value), Is.EqualTo(json));
            Assert.That(global.Request, Is.EqualTo(new RegisterRequest {
                Id = "Player", Region = "KR", Password = "a good one", MachineId = "01020304-0000-0000-0000-000000000000", ClientIp = "203.0.113.7",
            }));
        });
    }

    [Test]
    public void TheOtherAnswers_AreHttpStatuses() {
        var global = new FakeGlobal();
        IResult Answered(Answer? answer) {
            global.Response = answer == null ? null : new RegisterResponse { Answer = answer.Value };
            return Post(global, Body);
        }
        Assert.Multiple(() => {
            Assert.That(StatusOf(Answered(Answer.Limited)), Is.EqualTo(429));
            Assert.That(StatusOf(Answered(Answer.Failed)), Is.EqualTo(503));
            Assert.That(StatusOf(Answered(null)), Is.EqualTo(503));
            Assert.That(StatusOf(Post(global, null)), Is.EqualTo(400));
        });
    }

    [Test]
    public void PlainHttp_IsNotServed() {
        var global = new FakeGlobal();
        Assert.That(StatusOf(Post(global, Body, https: false)), Is.EqualTo(404));
        Assert.That(global.Request, Is.Null);
    }

    // One count for tickets and new accounts.
    [Test]
    public void TheRequestsOfAnAddress_AreCountedWithItsTickets() {
        var global = new FakeGlobal();
        var address = IPAddress.Parse("198.18.2.1");
        for (int i = 0; i < 10; i++) {
            LoginTicketController.Requests.TryAcquire(AddressRateLimiter.Key(address), Environment.TickCount64);
        }
        for (int i = 0; i < 20; i++) {
            Assert.That(StatusOf(Post(global, Body, address: address)), Is.Not.EqualTo(429));
        }
        global.Request = null;
        Assert.That(StatusOf(Post(global, Body, address: address)), Is.EqualTo(429));
        Assert.That(global.Request, Is.Null);
    }
}
