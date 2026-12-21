using System.Text.Json;
using Maple2.Server.Web.Controllers;

namespace Maple2.Server.Tests.Web;

// The web login's answer is a versioned object with a status, so later versions (a two-factor code, game server TLS) add
// statuses and fields without changing these: "ok" carries the ticket and the account, "refused" the login refusal's code
// and message, and neither carries the other's fields.
public class LoginTicketAnswerTests {
    private static JsonElement Written(LoginTicketController.TicketAnswer answer) =>
        JsonDocument.Parse(JsonSerializer.Serialize(answer, new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement;

    [Test]
    public void AnOkAnswer_HasTheVersionTheStatusTheTicketAndTheAccount() {
        JsonElement json = Written(LoginTicketController.TicketAnswer.Ok("m2t.answer", 7));
        Assert.Multiple(() => {
            Assert.That(json.GetProperty("version").GetInt32(), Is.EqualTo(1));
            Assert.That(json.GetProperty("status").GetString(), Is.EqualTo("ok"));
            Assert.That(json.GetProperty("ticket").GetString(), Is.EqualTo("m2t.answer"));
            Assert.That(json.GetProperty("account").GetInt64(), Is.EqualTo(7));
            Assert.That(json.TryGetProperty("code", out _), Is.False);
            Assert.That(json.TryGetProperty("message", out _), Is.False);
        });
    }

    [Test]
    public void ARefusal_HasTheVersionTheStatusTheCodeAndTheMessage() {
        JsonElement json = Written(LoginTicketController.TicketAnswer.Refused(3, "Incorrect Password."));
        Assert.Multiple(() => {
            Assert.That(json.GetProperty("version").GetInt32(), Is.EqualTo(1));
            Assert.That(json.GetProperty("status").GetString(), Is.EqualTo("refused"));
            Assert.That(json.GetProperty("code").GetInt32(), Is.EqualTo(3));
            Assert.That(json.GetProperty("message").GetString(), Is.EqualTo("Incorrect Password."));
            Assert.That(json.TryGetProperty("ticket", out _), Is.False);
            Assert.That(json.TryGetProperty("account", out _), Is.False);
        });
    }

    [Test]
    public void ARequestReadsItsVersion() {
        var body = JsonSerializer.Deserialize<LoginTicketController.TicketBody>("{\"version\":1,\"id\":\"a\",\"password\":\"b\"}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.That((body.Version, body.Id), Is.EqualTo(((int?) 1, "a")));
        var old = JsonSerializer.Deserialize<LoginTicketController.TicketBody>("{\"id\":\"a\",\"password\":\"b\"}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.That(old.Version, Is.Null);
    }
}
