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

// The web login: POST /login/ticket with {"version": n, "id": ..., "password": ...} over HTTPS answers a versioned object
// (TicketAnswer): {"version": 1, "status": "ok", "ticket": ..., "account": ...} with a one-use ticket for the login server
// (World's GlobalService.IssueTicket), or {"version": 1, "status": "refused", "code": n, "message": ...} with the login
// refusal's code (3 for a wrong password or an unknown id). The request's version is the highest answer version the client
// reads (none = 1); later versions add statuses (a two-factor code) and fields (game server TLS), and the answer never uses
// one above the request's. 429 when the id or the address has too many failed tries or the address too many requests. The
// login server offers this address to clients (LOGIN_TICKET_URL); plain HTTP gets 404, and neither the password nor the
// ticket is ever logged.
[Route("login")]
public class LoginTicketController : ControllerBase {
    internal const int BodyLimit = 4096;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    // One count for this and the request for an account (RegisterController).
    internal static readonly AddressRateLimiter Requests = new(30, TimeSpan.FromMinutes(1));

    private readonly GlobalClient global;

    public LoginTicketController(GlobalClient global) {
        this.global = global;
    }

    public sealed class TicketBody {
        [JsonPropertyName("id")]
        public string? Id { get; set; }
        [JsonPropertyName("password")]
        public string? Password { get; set; }
        [JsonPropertyName("version")]
        public int? Version { get; set; }
    }

    // The answer of a 200. Version 1 has the statuses "ok" (ticket, account) and "refused" (code, message).
    public sealed class TicketAnswer {
        public const int CurrentVersion = 1;

        [JsonPropertyName("version")]
        public int Version { get; init; } = CurrentVersion;
        [JsonPropertyName("status")]
        public string Status { get; init; } = "";
        [JsonPropertyName("ticket")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Ticket { get; init; }
        [JsonPropertyName("account")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? Account { get; init; }
        [JsonPropertyName("code")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Code { get; init; }
        [JsonPropertyName("message")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Message { get; init; }

        public static TicketAnswer Ok(string ticket, long account) => new() { Status = "ok", Ticket = ticket, Account = account };
        public static TicketAnswer Refused(int code, string message) => new() { Status = "refused", Code = code, Message = message };
    }

    [HttpPost("ticket")]
    [RequestSizeLimit(BodyLimit)]
    public async Task<IResult> Ticket([FromBody] TicketBody? body) {
        if (!Request.IsHttps) {
            return Results.NotFound();
        }
        string key = AddressRateLimiter.Key(HttpContext.Connection.RemoteIpAddress);
        if (!Requests.TryAcquire(key, Environment.TickCount64)) {
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        if (body == null) {
            return Results.BadRequest();
        }

        TicketResponse response;
        try {
            response = await global.IssueTicketAsync(new TicketRequest {
                Username = body.Id ?? "",
                Password = body.Password ?? "",
                ClientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "",
                ClientKey = key,
            }, deadline: DateTime.UtcNow.Add(Deadline));
        } catch (RpcException ex) {
            Log.Logger.Warning("Web login: the world did not answer ({Status})", ex.StatusCode);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        if (response.Limited) {
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        LoginResponse result = response.Result ?? new LoginResponse { Code = LoginResponse.Types.Code.ErrorPassword };
        if (result.Code != LoginResponse.Types.Code.Ok || response.Ticket.Length == 0) {
            return Results.Json(TicketAnswer.Refused((int) result.Code, result.Message));
        }
        return Results.Json(TicketAnswer.Ok(response.Ticket, result.AccountId));
    }
}
