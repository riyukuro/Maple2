using System;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Grpc.Core;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Global.Service;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Serilog;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;

namespace Maple2.Server.Web.Controllers;

// Making an account over HTTPS, beside the web login: POST /login/register with {"version": n, "id": ..., "region": ...,
// "password": ..., "machine": ...} answers a versioned object, {"version": 1, "status": "made" | "taken" | "not-allowed" |
// "closed"}, with "rule", "min" and "max" for "not-allowed" (World's GlobalService.Register; the numbers of rule are
// RegisterResponse's). 429 when there were too many tries or requests, 503 when the World does not answer. The answer is
// never a login: the player logs in afterwards. The login server sends this address to clients that agreed on both the
// web login and the making of accounts; plain HTTP gets 404, and the password is never logged.
[Route("login")]
public class RegisterController : ControllerBase {
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private readonly GlobalClient global;

    public RegisterController(GlobalClient global) {
        this.global = global;
    }

    public sealed class RegisterBody {
        [JsonPropertyName("version")]
        public int? Version { get; set; }
        [JsonPropertyName("id")]
        public string? Id { get; set; }
        [JsonPropertyName("region")]
        public string? Region { get; set; }
        [JsonPropertyName("password")]
        public string? Password { get; set; }
        [JsonPropertyName("machine")]
        public string? Machine { get; set; }
    }

    public sealed class RegisterAnswer {
        public const int CurrentVersion = 1;

        [JsonPropertyName("version")]
        public int Version { get; init; } = CurrentVersion;
        [JsonPropertyName("status")]
        public string Status { get; init; } = "";
        [JsonPropertyName("rule")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Rule { get; init; }
        [JsonPropertyName("min")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Min { get; init; }
        [JsonPropertyName("max")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Max { get; init; }

        // Null for an answer that is an HTTP status (Http).
        public static RegisterAnswer? Of(RegisterResponse response) => response.Answer switch {
            RegisterResponse.Types.Answer.Made => new RegisterAnswer { Status = "made" },
            RegisterResponse.Types.Answer.Taken => new RegisterAnswer { Status = "taken" },
            RegisterResponse.Types.Answer.NotAllowed => new RegisterAnswer {
                Status = "not-allowed", Rule = (int) response.Rule, Min = response.Min, Max = response.Max,
            },
            RegisterResponse.Types.Answer.Closed => new RegisterAnswer { Status = "closed" },
            _ => null,
        };
    }

    [HttpPost("register")]
    [RequestSizeLimit(LoginTicketController.BodyLimit)]
    public async Task<IResult> Register([FromBody] RegisterBody? body) {
        if (!Request.IsHttps) {
            return Results.NotFound();
        }
        if (!LoginTicketController.Requests.TryAcquire(AddressRateLimiter.Key(HttpContext.Connection.RemoteIpAddress), Environment.TickCount64)) {
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        if (body == null) {
            return Results.BadRequest();
        }

        RegisterResponse response;
        try {
            response = await global.RegisterAsync(new RegisterRequest {
                Id = body.Id ?? "",
                Region = body.Region ?? "",
                Password = body.Password ?? "",
                MachineId = body.Machine ?? "",
                ClientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "",
            }, deadline: DateTime.UtcNow.Add(Deadline));
        } catch (RpcException ex) {
            Log.Logger.Warning("New account: the world did not answer ({Status})", ex.StatusCode);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        return RegisterAnswer.Of(response) is { } answer ? Results.Json(answer)
            : Results.StatusCode(response.Answer == RegisterResponse.Types.Answer.Limited
                ? StatusCodes.Status429TooManyRequests : StatusCodes.Status503ServiceUnavailable);
    }
}
