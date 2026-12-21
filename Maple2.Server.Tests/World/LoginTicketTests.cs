using System;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Server.Core.Packets;
using Maple2.Server.Global.Service;
using Maple2.Server.World.Login;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.World;

// The web login (GlobalService.IssueTicket) and the ticket login (GlobalService.Login with a ticket), on an in-memory
// database: a right password gets a one-use ticket bound to the account that expires; a wrong password gets the
// password login's answer; failed tries are limited per id and per address.
public class LoginTicketTests {
    private const string Address = "203.0.113.7";
    private static readonly string MachineId = Guid.NewGuid().ToString();

    private GameStorage storage = null!;
    private GlobalService service = null!;
    private LoginTickets tickets = null!;
    private long now;

    [SetUp]
    public void SetUp() {
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        storage = new GameStorage(options, null!, null!, null!, null!, null!, null!, NullLogger<GameStorage>.Instance, null!);
        now = 1_000_000;
        tickets = new LoginTickets(TimeSpan.FromSeconds(60), () => now);
        var tries = new LoginTryLimiter(5, 30, 20, TimeSpan.FromMinutes(5), () => now);
        service = new GlobalService(storage, null, tickets, tries);
    }

    private TicketResponse Issue(string id, string password, string address = Address) =>
        service.IssueTicket(new TicketRequest { Username = id, Password = password, ClientIp = address, ClientKey = address }, null!).Result;

    private LoginResponse PasswordLogin(string id, string password) =>
        service.Login(new LoginRequest { Username = id, Password = password, MachineId = MachineId, ClientIp = Address }, null!).Result;

    private LoginResponse TicketLogin(string ticket) =>
        service.Login(new LoginRequest { Ticket = ticket, MachineId = MachineId, ClientIp = Address }, null!).Result;

    private long Account(string id) {
        using GameStorage.Request db = storage.Context();
        return db.GetAccount(id)?.Id ?? 0;
    }

    [Test]
    public void ARightPassword_GetsATicket_ThatLogsInToItsAccount() {
        long account = PasswordLogin("known", "secret").AccountId;

        TicketResponse issued = Issue("Known", "secret");
        LoginResponse login = TicketLogin(issued.Ticket);

        Assert.Multiple(() => {
            Assert.That(account, Is.Not.Zero);
            Assert.That(issued.Result.Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
            Assert.That(issued.Result.AccountId, Is.EqualTo(account));
            Assert.That(issued.Ticket, Does.StartWith(ResponseLoginData.TicketPrefix));
            Assert.That(issued.Ticket.Length, Is.GreaterThanOrEqualTo(ResponseLoginData.TicketPrefix.Length + 43));
            Assert.That(login.Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
            Assert.That(login.AccountId, Is.EqualTo(account));
        });
    }

    // A new id makes its account (auto register, as a password login does); the ticket login stores the machine id.
    [Test]
    public void ANewId_MakesTheAccount() {
        TicketResponse issued = Issue("newname", "secret");
        LoginResponse login = TicketLogin(issued.Ticket);

        using GameStorage.Request db = storage.Context();
        Assert.Multiple(() => {
            Assert.That(issued.Result.AccountId, Is.EqualTo(Account("newname")).And.Not.Zero);
            Assert.That(login.AccountId, Is.EqualTo(issued.Result.AccountId));
            Assert.That(db.GetAccount("newname")!.MachineId, Is.EqualTo(new Guid(MachineId)));
            Assert.That(PasswordLogin("newname", "secret").Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
        });
    }

    [Test]
    public void ATicket_IsUsedOnce() {
        PasswordLogin("known", "secret");
        string ticket = Issue("known", "secret").Ticket;

        LoginResponse first = TicketLogin(ticket);
        LoginResponse second = TicketLogin(ticket);

        Assert.Multiple(() => {
            Assert.That(first.Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
            Assert.That(second.Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassport));
            Assert.That(second.AccountId, Is.Zero);
            Assert.That(tickets.Count, Is.Zero);
        });
    }

    [Test]
    public void ATicket_Expires() {
        PasswordLogin("known", "secret");
        string early = Issue("known", "secret").Ticket;
        string late = Issue("known", "secret").Ticket;

        now += 59_999;
        LoginResponse inTime = TicketLogin(early);
        now += 1;
        LoginResponse expired = TicketLogin(late);

        Assert.Multiple(() => {
            Assert.That(early, Is.Not.EqualTo(late));
            Assert.That(inTime.Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
            Assert.That(expired.Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassport));
            Assert.That(tickets.Count, Is.Zero);
        });
    }

    [TestCase("m2t.not-issued")]
    [TestCase("random")]
    public void AnUnknownTicket_IsRefused(string ticket) {
        PasswordLogin("known", "secret");
        Issue("known", "secret");

        LoginResponse login = TicketLogin(ticket);

        Assert.That(login.Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassport));
        Assert.That(login.AccountId, Is.Zero);
    }

    // A wrong password gets the password login's own answer and no ticket.
    [Test]
    public void AWrongPassword_GetsThePasswordLoginsAnswer() {
        PasswordLogin("known", "secret");

        TicketResponse issued = Issue("known", "wrong");
        LoginResponse password = PasswordLogin("known", "wrong");

        Assert.Multiple(() => {
            Assert.That(issued.Ticket, Is.Empty);
            Assert.That(issued.Limited, Is.False);
            Assert.That(issued.Result.Code, Is.EqualTo(password.Code));
            Assert.That(issued.Result.Message, Is.EqualTo(password.Message));
            Assert.That(issued.Result.AccountId, Is.Zero);
            Assert.That(tickets.Count, Is.Zero);
        });
    }

    // An id that looks like a ticket, an empty id or an empty password gets the same answer as a wrong password, and
    // no account is made for it.
    [TestCase("m2t.abc", "secret")]
    [TestCase("", "secret")]
    [TestCase("someone", "")]
    public void AnIdOrPasswordThatCannotLogIn_GetsTheSameAnswer(string id, string password) {
        TicketResponse issued = Issue(id, password);

        Assert.Multiple(() => {
            Assert.That(issued.Result.Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassword));
            Assert.That(issued.Ticket, Is.Empty);
            Assert.That(Account(id.Trim().ToLower()), Is.Zero);
        });
    }

    // Five failed tries for an id from one address refuse that id from that address (even with the right password)
    // until the window ends. The player from another address still gets in: someone who knows the id cannot lock
    // its player out with a few wrong passwords.
    [Test]
    public void FailedTries_AreLimitedPerIdFromOneAddress() {
        PasswordLogin("known", "secret");
        for (int i = 0; i < 5; i++) {
            Assert.That(Issue("known", "wrong", "198.51.100.1").Limited, Is.False);
        }

        TicketResponse limited = Issue("known", "secret", "198.51.100.1");
        TicketResponse player = Issue("known", "secret", "198.51.100.2");
        TicketResponse other = Issue("other", "secret", "198.51.100.1");
        now += (long) TimeSpan.FromMinutes(5).TotalMilliseconds;
        TicketResponse after = Issue("known", "secret", "198.51.100.1");

        Assert.Multiple(() => {
            Assert.That(limited.Limited, Is.True);
            Assert.That(limited.Ticket, Is.Empty);
            Assert.That(player.Ticket, Is.Not.Empty);
            Assert.That(other.Ticket, Is.Not.Empty);
            Assert.That(after.Ticket, Is.Not.Empty);
        });
    }

    // Thirty failed tries for an id spread over many addresses refuse the id from any address until the window ends.
    [Test]
    public void FailedTries_AreLimitedPerIdOverAllAddresses() {
        PasswordLogin("known", "secret");
        for (int i = 0; i < 30; i++) {
            Assert.That(Issue("known", "wrong", "198.51.100." + i % 10).Limited, Is.False);
        }

        TicketResponse limited = Issue("known", "secret", "192.0.2.1");
        now += (long) TimeSpan.FromMinutes(5).TotalMilliseconds;
        TicketResponse after = Issue("known", "secret", "192.0.2.1");

        Assert.Multiple(() => {
            Assert.That(limited.Limited, Is.True);
            Assert.That(after.Ticket, Is.Not.Empty);
        });
    }

    // Twenty failed tries from one address (any ids) refuse the address; a right password clears only its id's count.
    [Test]
    public void FailedTries_AreLimitedPerAddress() {
        PasswordLogin("known", "secret");
        for (int i = 0; i < 4; i++) {
            PasswordLogin("name" + i, "secret");
        }
        for (int i = 0; i < 20; i++) {
            Assert.That(Issue("name" + (i % 4), "wrong" + i).Limited, Is.False);
        }

        TicketResponse limited = Issue("known", "secret");
        TicketResponse otherAddress = Issue("known", "secret", "192.0.2.1");

        Assert.Multiple(() => {
            Assert.That(limited.Limited, Is.True);
            Assert.That(limited.Ticket, Is.Empty);
            Assert.That(otherAddress.Ticket, Is.Not.Empty);
        });
    }

    // A right password clears the id's counts from all addresses and from its own address.
    [Test]
    public void ARightPassword_ClearsTheIdsCount() {
        PasswordLogin("known", "secret");
        for (int i = 0; i < 4; i++) {
            Issue("known", "wrong");
        }
        for (int i = 0; i < 25; i++) {
            Issue("known", "wrong", "198.51.100." + i % 10);
        }
        Assert.That(Issue("known", "secret").Ticket, Is.Not.Empty);
        for (int i = 0; i < 4; i++) {
            Issue("known", "wrong");
        }

        Assert.That(Issue("known", "secret").Ticket, Is.Not.Empty);
    }

    // Without the ticket store (a world built without it) no ticket is given or taken.
    [Test]
    public void NoStore_NoTickets() {
        var bare = new GlobalService(storage);
        PasswordLogin("known", "secret");

        TicketResponse issued = bare.IssueTicket(new TicketRequest { Username = "known", Password = "secret", ClientKey = Address }, null!).Result;
        string ticket = Issue("known", "secret").Ticket;
        LoginResponse login = bare.Login(new LoginRequest { Ticket = ticket, MachineId = MachineId, ClientIp = Address }, null!).Result;

        Assert.Multiple(() => {
            Assert.That(issued.Ticket, Is.Empty);
            Assert.That(login.Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassport));
        });
    }

    [Test]
    public void Tickets_AreRandom() {
        string[] issued = Enumerable.Range(0, 50).Select(i => tickets.Issue(i)).ToArray();

        Assert.That(issued.Distinct().Count(), Is.EqualTo(50));
    }
}
