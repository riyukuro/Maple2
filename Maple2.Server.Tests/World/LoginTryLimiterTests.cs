using System;
using System.Linq;
using System.Threading.Tasks;
using Maple2.Database.Storage;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Global.Service;
using Maple2.Server.World;
using Maple2.Server.World.Login;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.World;

// The counts of LoginTryLimiter, and that both logins share them.
public class LoginTryLimiterTests {
    private const string Home = "203.0.113.7";
    private const string Away = "198.51.100.1";

    private sealed class Gate : ILoginGate {
        public string? Maintenance { get; set; }
        public (int Online, int Channels) Load() => (0, 1);
        public bool AccountOnline(long accountId) => false;
    }

    private readonly Gate gate = new();
    private long now;
    private GameStorage storage = null!;

    [SetUp]
    public void SetUp() {
        now = 1_000_000;
        gate.Maintenance = null;
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        storage = new GameStorage(options, null!, null!, null!, null!, null!, null!, NullLogger<GameStorage>.Instance, null!);
    }

    private LoginTryLimiter Limiter(int perIdAddress = 5, int perId = 30, int perAddress = 20, int newAccounts = 0) =>
        new(perIdAddress, perId, perAddress, TimeSpan.FromMinutes(5), () => now, newAccounts);

    private GlobalService Service(LoginTryLimiter tries) => new(storage, gate, new LoginTickets(), tries);

    private static LoginResponse Password(GlobalService service, string id, string password, string address = Home) => service.Login(new LoginRequest {
        Username = id,
        Password = password,
        MachineId = new Guid(1, 2, 3, new byte[8]).ToString(),
        ClientIp = address,
    }, null!).Result;

    private static TicketResponse Web(GlobalService service, string id, string password, string address = Home) => service.IssueTicket(new TicketRequest {
        Username = id,
        Password = password,
        ClientIp = address,
        ClientKey = AddressKey.Of(address),
    }, null!).Result;

    [Test]
    public void TriesAtOnce_CannotPassTheLimitTogether() {
        LoginTryLimiter tries = Limiter();

        bool[] started = new bool[64];
        Parallel.For(0, started.Length, i => started[i] = tries.TryStart("known", Home, out _));

        Assert.That(started.Count(ok => ok), Is.EqualTo(5));
    }

    [Test]
    public void ACancelledTry_DoesNotCount() {
        LoginTryLimiter tries = Limiter();
        for (int i = 0; i < 50; i++) {
            Assert.That(tries.TryStart("known", Home, out _), Is.True);
            tries.Cancel("known", Home, now);
        }
        Assert.That(tries.TryStart("known", Home, out _), Is.True);
    }

    // The login waited for its check while the window ended and the next one began, with somebody guessing on: the next
    // window's tries stay counted, whatever becomes of the login.
    [TestCase(true)]
    [TestCase(false)]
    public void ATryOfAnEarlierWindow_TakesNothingOffTheNextOne(bool right) {
        LoginTryLimiter tries = Limiter(perAddress: 5);
        const int waiting = 5;
        var at = new long[waiting];
        for (int i = 0; i < waiting; i++) {
            Assert.That(tries.TryStart("known", Home, out at[i]), Is.True);
        }
        now += (long) TimeSpan.FromMinutes(5).TotalMilliseconds;
        for (int i = 0; i < 5; i++) {
            Assert.That(tries.TryStart("other", Home, out _), Is.True);
        }
        for (int i = 0; i < waiting; i++) {
            if (right) {
                tries.Succeeded("known", Home, at[i]);
            } else {
                tries.Cancel("known", Home, at[i]);
            }
        }
        Assert.That(tries.TryStart("third", Home, out _), Is.False, "per address");
    }

    [Test]
    public void ACancelledTryOfAnEarlierWindow_LeavesTheIdsCount() {
        LoginTryLimiter tries = Limiter(perAddress: 0);
        Assert.That(tries.TryStart("known", Home, out long at), Is.True);
        now += (long) TimeSpan.FromMinutes(5).TotalMilliseconds;
        for (int i = 0; i < 5; i++) {
            Assert.That(tries.TryStart("known", Home, out _), Is.True);
        }
        tries.Cancel("known", Home, at);
        Assert.That(tries.TryStart("known", Home, out _), Is.False);
    }

    // The same for the new accounts of a day.
    [Test]
    public void AnAccountNotMadeInAnEarlierWindow_LeavesTheNextOnesCount() {
        LoginTryLimiter tries = Limiter(newAccounts: 2);
        Assert.That(tries.TryNewAccount(Home, out long at), Is.True);
        now += (long) LoginTryLimiter.NewAccountWindow.TotalMilliseconds;
        Assert.That(tries.TryNewAccount(Home, out _), Is.True);
        Assert.That(tries.TryNewAccount(Home, out _), Is.True);
        tries.CancelNewAccount(Home, at);
        Assert.That(tries.TryNewAccount(Home, out _), Is.False);
    }

    // Players behind one address: right passwords never use the address's count up.
    [Test]
    public void RightPasswords_DoNotCountForTheAddress() {
        LoginTryLimiter tries = Limiter(perAddress: 3);
        for (int i = 0; i < 50; i++) {
            Assert.That(tries.TryStart("player" + i, Home, out _), Is.True);
            tries.Succeeded("player" + i, Home, now);
        }
        for (int i = 0; i < 3; i++) {
            Assert.That(tries.TryStart("other" + i, Home, out _), Is.True);
        }
        Assert.That(tries.TryStart("player1", Home, out _), Is.False);
    }

    [Test]
    public void NoLimitPerAddress_WhenZero() {
        LoginTryLimiter tries = Limiter(perAddress: 0);
        Assert.That(Enumerable.Range(0, 200).All(i => tries.TryStart("id" + i, Home, out _)), Is.True);
        Assert.That(Enumerable.Range(0, 200).All(i => tries.TryNewAccount(Home, out _)), Is.True);
    }

    // Notes and passwords do not use up each other's tries.
    [Test]
    public void RefusedNotes_CountPerAddress_ApartFromThePasswords() {
        LoginTryLimiter tries = Limiter(perAddress: 3);
        for (int i = 0; i < 3; i++) {
            Assert.That(tries.MayReturn(Home), Is.True);
            tries.ReturnRefused(Home);
        }
        Assert.That(tries.MayReturn(Home), Is.False);
        Assert.That(tries.MayReturn(Away), Is.True);
        Assert.That(tries.TryStart("id", Home, out _), Is.True);

        now += (long) TimeSpan.FromMinutes(5).TotalMilliseconds;
        Assert.That(tries.MayReturn(Home), Is.True);

        LoginTryLimiter none = Limiter(perAddress: 0);
        for (int i = 0; i < 200; i++) {
            none.ReturnRefused(Home);
        }
        Assert.That(none.MayReturn(Home), Is.True);
    }

    // Wrong passwords from everywhere stop the id for a new address, not for the one its player logged in from.
    [Test]
    public void TriesFromElsewhere_DoNotKeepThePlayerOut() {
        LoginTryLimiter tries = Limiter();
        Assert.That(tries.TryStart("known", Home, out _), Is.True);
        tries.Succeeded("known", Home, now);
        for (int i = 0; i < 30; i++) {
            Assert.That(tries.TryStart("known", "198.51.100." + i, out _), Is.True);
        }

        Assert.Multiple(() => {
            Assert.That(tries.TryStart("known", "192.0.2.1", out _), Is.False);
            Assert.That(tries.TryStart("known", Home, out _), Is.True);
        });
        now += (long) TimeSpan.FromDays(7).TotalMilliseconds;
        for (int i = 0; i < 30; i++) {
            tries.TryStart("known", "198.51.100." + i, out _);
        }
        Assert.That(tries.TryStart("known", Home, out _), Is.False);
    }

    [Test]
    public void ALongId_IsCountedAsItself() {
        LoginTryLimiter tries = Limiter();
        string id = new('x', 5000);
        for (int i = 0; i < 5; i++) {
            Assert.That(tries.TryStart(id, Home, out _), Is.True);
        }
        Assert.That(tries.TryStart(id, Home, out _), Is.False);
        Assert.That(tries.TryStart(id + "y", Home, out _), Is.True);
    }

    [Test]
    public void NewAccounts_CountForADay() {
        LoginTryLimiter tries = Limiter(newAccounts: 2);
        Assert.That(tries.TryNewAccount(Home, out _), Is.True);
        Assert.That(tries.TryNewAccount(Home, out _), Is.True);
        tries.CancelNewAccount(Home, now);
        Assert.That(tries.TryNewAccount(Home, out _), Is.True);

        Assert.That(tries.TryNewAccount(Home, out _), Is.False);
        Assert.That(tries.TryNewAccount(Away, out _), Is.True);
        now += (long) TimeSpan.FromHours(24).TotalMilliseconds;
        Assert.That(tries.TryNewAccount(Home, out _), Is.True);
    }

    [TestCase("203.0.113.7", "203.0.113.7")]
    [TestCase("::ffff:203.0.113.7", "203.0.113.7")]
    [TestCase("2001:db8:1:2:aaaa::1", "2001:db8:1::/56")]
    [TestCase("2001:db8:1::/56", "2001:db8:1::/56")]
    [TestCase("", "")]
    public void AddressKeys(string address, string key) => Assert.That(AddressKey.Of(address), Is.EqualTo(key));

    // Wrong passwords of the web login and of the login dialog are one count, also over an IPv6 home's addresses.
    [TestCase(Home, Home)]
    [TestCase("2001:db8:1:2::1", "2001:db8:1:3::9")]
    public void BothLogins_ShareTheCounts(string web, string dialog) {
        GlobalService service = Service(Limiter(perIdAddress: 4));
        Password(service, "known", "secret", dialog);
        for (int i = 0; i < 2; i++) {
            Web(service, "known", "wrong", web);
            Password(service, "known", "wrong", dialog);
        }

        Assert.Multiple(() => {
            Assert.That(Password(service, "known", "secret", dialog).Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassword));
            Assert.That(Web(service, "known", "secret", web).Limited, Is.True);
            Assert.That(Password(service, "known", "secret", Away).Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
        });
    }

    [Test]
    public void BothLogins_ShareTheNewAccounts() {
        GlobalService service = Service(Limiter(newAccounts: 2));
        Assert.That(Password(service, "one", "secret").Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
        Assert.That(Web(service, "two", "secret").Ticket, Is.Not.Empty);

        LoginResponse password = Password(service, "three", "secret");
        TicketResponse web = Web(service, "four", "secret");

        using GameStorage.Request db = storage.Context();
        Assert.Multiple(() => {
            Assert.That(password.Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassword));
            Assert.That(web.Result, Is.EqualTo(password));
            Assert.That(web.Ticket, Is.Empty);
            Assert.That(web.Limited, Is.False);
            Assert.That(db.GetAccount("three"), Is.Null);
            Assert.That(db.GetAccount("four"), Is.Null);
        });
    }

    // New players who try during a maintenance have all their tries, and their address its accounts, once it is over.
    [Test]
    public void Maintenance_CountsNothing() {
        GlobalService service = Service(Limiter(newAccounts: 1));
        gate.Maintenance = "Back at 10:00";
        for (int i = 0; i < 30; i++) {
            Assert.That(Password(service, "newname", "secret").Code, Is.EqualTo(LoginResponse.Types.Code.Maintenance));
        }
        gate.Maintenance = null;

        Assert.That(Password(service, "newname", "secret").Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
    }
}
