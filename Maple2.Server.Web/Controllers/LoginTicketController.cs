using System;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Grpc.Core;
using Maple2.Server.Global.Service;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Serilog;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;

namespace Maple2.Server.Web.Controllers;

// The web login: POST /login/ticket with {"id": ..., "password": ...} over HTTPS answers {"code": 0, "ticket": ...,
// "account": ...} with a one-use ticket for the login server (World's GlobalService.IssueTicket), or the login
// refusal's code ({"code": 3} for a wrong password or an unknown id). 429 when the id or the address has too many failed
// tries or the address too many requests. The login server offers this address to clients (LOGIN_TICKET_URL);
// plain HTTP gets 404, and neither the password nor the ticket is ever logged.
[Route("login")]
public class LoginTicketController : ControllerBase {
    private const int BodyLimit = 4096;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly AddressRateLimiter Requests = new(30, TimeSpan.FromMinutes(1));

    private readonly GlobalClient global;

    public LoginTicketController(GlobalClient global) {
        this.global = global;
    }

    public sealed class TicketBody {
        [JsonPropertyName("id")]
        public string? Id { get; set; }
        [JsonPropertyName("password")]
        public string? Password { get; set; }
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
            return Results.Json(new {
                code = (int) result.Code,
                message = result.Message,
            });
        }
        return Results.Json(new {
            code = 0,
            ticket = response.Ticket,
            account = result.AccountId,
        });
    }
}
