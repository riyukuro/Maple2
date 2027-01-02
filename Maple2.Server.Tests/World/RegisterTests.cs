using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Global.Service;
using Maple2.Server.World;
using Maple2.Server.World.Login;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Answer = Maple2.Server.Global.Service.RegisterResponse.Types.Answer;
using Rule = Maple2.Server.Global.Service.RegisterResponse.Types.Rule;

namespace Maple2.Server.Tests.World;

// Making an account by a request (GlobalService.Register) and by a first login, under each MS2_REGISTER setting: the
// answers, the rules, and every limit and check a first login has.
[NonParallelizable] // Target and TestAccounts are process wide
public class RegisterTests {
    private const string Address = "203.0.113.7";
    private const string Elsewhere = "198.51.100.1";
    private const string Password = "a good one";
    private static readonly Guid Machine = new(1, 2, 3, new byte[8]);

    private sealed class Gate : ILoginGate {
        public string? Maintenance { get; set; }
        public int Online;
        public (int Online, int Channels) Load() => (Online, 1);
        public bool AccountOnline(long accountId) => false;
    }

    private DbContextOptions options = null!;
    private GameStorage storage = null!;
    private Gate gate = null!;
    private GlobalService service = null!;

    [SetUp]
    public void SetUp() {
        options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        storage = new GameStorage(options, null!, null!, null!, null!, null!, null!, NullLogger<GameStorage>.Instance, null!);
        gate = new Gate();
        Limits(new LoginTryLimiter());
    }

    [TearDown]
    public void TearDown() {
        Target.Register = RegisterMode.Login;
        TestAccounts.Enabled = false;
    }

    private void Limits(LoginTryLimiter tries) => service = new GlobalService(storage, gate, new LoginTickets(), tries);

    private Task<RegisterResponse> Start(string id, string password = Password, string address = Address, Guid? machine = null, string region = "KR") =>
        service.Register(new RegisterRequest {
            Id = id,
            Region = region,
            Password = password,
            MachineId = (machine ?? Machine).ToString(),
            ClientIp = address,
        }, null!);

    private Answer Register(string id, string password = Password, string address = Address, Guid? machine = null) =>
        Start(id, password, address, machine).Result.Answer;

    private LoginResponse Login(string name, string password = Password, string address = Address) => service.Login(new LoginRequest {
        Username = name,
        Password = password,
        MachineId = Machine.ToString(),
        ClientIp = address,
    }, null!).Result;

    private TicketResponse Ticket(string name, string password = Password) => service.IssueTicket(new TicketRequest {
        Username = name,
        Password = password,
        ClientIp = Address,
        ClientKey = AddressKey.Of(Address),
    }, null!).Result;

    private int Accounts() {
        using var context = new Ms2Context(options);
        return context.Account.Count();
    }

    private Account? Stored(string name) {
        using GameStorage.Request db = storage.Context();
        return db.GetAccount(name);
    }

    [TestCase(null, ExpectedResult = RegisterMode.Login)]
    [TestCase("", ExpectedResult = RegisterMode.Login)]
    [TestCase("login", ExpectedResult = RegisterMode.Login)]
    [TestCase(" Window ", ExpectedResult = RegisterMode.Window)]
    [TestCase("off", ExpectedResult = RegisterMode.Off)]
    [TestCase("windows", ExpectedResult = RegisterMode.Off)]
    [TestCase("false", ExpectedResult = RegisterMode.Off)]
    public RegisterMode TheSetting(string? value) => Target.ParseRegister(value);

    // An owner sees at the start why nobody can make an account.
    [TestCase(null, true, false)]
    [TestCase("login", true, false)]
    [TestCase("login", false, false)]
    [TestCase(" Window ", true, false)]
    [TestCase("window", false, true)]
    [TestCase(" OFF ", true, false)]
    [TestCase("windows", true, true)]
    [TestCase("on", false, true)]
    public void ASettingThatLetsNobodyIn_IsToldAtTheStart(string? value, bool serverExtensions, bool told) {
        string? problem = RegisterSetting.Problem(value, serverExtensions);
        Assert.That(problem != null, Is.EqualTo(told));
        if (told) Assert.That(problem, Does.Contain(value).And.Contain("nobody can make an account"));
    }

    // Which of the two ways makes an account under each setting; the ticket goes the login's way.
    [TestCase(RegisterMode.Login, true, true)]
    [TestCase(RegisterMode.Window, false, true)]
    [TestCase(RegisterMode.Off, false, false)]
    public void EachSetting_LetsItsWaysMakeAccounts(RegisterMode mode, bool login, bool request) {
        Target.Register = mode;

        LoginResponse first = Login("byloginkr");
        TicketResponse ticket = Ticket("byticketkr");
        Answer asked = Register("byrequest");

        Assert.Multiple(() => {
            Assert.That(first.Code, Is.EqualTo(login ? LoginResponse.Types.Code.Ok : LoginResponse.Types.Code.ErrorPassword));
            Assert.That(ticket.Ticket.Length > 0, Is.EqualTo(login));
            Assert.That(asked, Is.EqualTo(request ? Answer.Made : Answer.Closed));
            Assert.That(Accounts(), Is.EqualTo((login ? 2 : 0) + (request ? 1 : 0)));
        });
    }

    // The account of a request is the one the login asks for: id and region are its name, in small letters.
    [TestCase(RegisterMode.Login)]
    [TestCase(RegisterMode.Window)]
    public void AMadeAccount_LogsIn(RegisterMode mode) {
        Target.Register = mode;

        RegisterResponse made = Start("New-Player_1").Result;
        Account stored = Stored("new-player_1kr")!;
        LoginResponse right = Login("New-Player_1KR");
        LoginResponse wrong = Login("New-Player_1KR", "another one");

        Assert.Multiple(() => {
            Assert.That(made, Is.EqualTo(new RegisterResponse { Answer = Answer.Made }), "nothing but the answer");
            Assert.That(stored.MachineId, Is.EqualTo(Machine));
            Assert.That(stored.AdminPermissions, Is.EqualTo(AdminPermissions.None));
            Assert.That((right.Code, right.AccountId), Is.EqualTo((LoginResponse.Types.Code.Ok, stored.Id)));
            Assert.That(wrong.Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassword));
            Assert.That(Accounts(), Is.EqualTo(1));
        });
    }

    // The same rows and gifts as those of an account a first login made.
    [TestCase(false)]
    [TestCase(true)]
    public void AMadeAccount_IsTheOneAFirstLoginMakes(bool testAccounts) {
        TestAccounts.Enabled = testAccounts;

        long byLogin = Login("byloginkr").AccountId;
        Register("byrequest");
        long byRequest = Stored("byrequestkr")!.Id;

        using var context = new Ms2Context(options);
        (string?, long, int, int) Rows(long id) {
            var account = context.Account.Find(id)!;
            return (account.Permissions, account.Currency.Meret, context.Home.Count(home => home.AccountId == id), context.UgcMap.Count(map => map.OwnerId == id));
        }
        Assert.That(Rows(byRequest), Is.EqualTo(Rows(byLogin)));
        Assert.That(Rows(byRequest).Item2, Is.EqualTo(testAccounts ? 9_999_999 : 0));
    }

    // The right password gives no other answer than a wrong one, and nothing of the account changes.
    [Test]
    public void AnIdThatIsThere_IsTaken_WhateverThePassword() {
        Register("known");
        Account before = Stored("knownkr")!;

        RegisterResponse right = Start("known", machine: Guid.NewGuid()).Result;
        RegisterResponse wrong = Start("KNOWN", "another one").Result;

        Assert.Multiple(() => {
            Assert.That(right, Is.EqualTo(new RegisterResponse { Answer = Answer.Taken }));
            Assert.That(wrong, Is.EqualTo(right));
            Assert.That(Stored("knownkr")!.MachineId, Is.EqualTo(before.MachineId));
            Assert.That(Login("knownkr").Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
            Assert.That(Login("knownkr", "another one").Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassword));
        });
    }

    [Test]
    public void TwoRequestsAtOnce_MakeOneAccount() {
        Answer[] answers = Task.WhenAll(Start("wanted"), Start("wanted", "another one", Elsewhere)).Result.Select(response => response.Answer).ToArray();
        Assert.That(answers, Is.EquivalentTo(new[] { Answer.Made, Answer.Taken }));
        Assert.That(Accounts(), Is.EqualTo(1));
    }

    [TestCase("ab", Password, Rule.IdLength, RegisterRules.MinId, RegisterRules.MaxId)]
    [TestCase("abcdefghijklmnopqrstu", Password, Rule.IdLength, RegisterRules.MinId, RegisterRules.MaxId)]
    [TestCase("", Password, Rule.IdLength, RegisterRules.MinId, RegisterRules.MaxId)]
    [TestCase("with space", Password, Rule.IdCharacters, 0, 0)]
    [TestCase("m2t.ticket", Password, Rule.IdCharacters, 0, 0)]
    [TestCase("\u00e9t\u00e9", Password, Rule.IdCharacters, 0, 0)]
    [TestCase("player", "1234567", Rule.PasswordLength, RegisterRules.MinPassword, RegisterRules.MaxPassword)]
    [TestCase("player", "", Rule.PasswordLength, RegisterRules.MinPassword, RegisterRules.MaxPassword)]
    [TestCase("player", " leading space", Rule.PasswordCharacters, 0, 0)]
    [TestCase("player", "trailing space ", Rule.PasswordCharacters, 0, 0)]
    [TestCase("player", "tab\tinside", Rule.PasswordCharacters, 0, 0)]
    [TestCase("player", "caf\u00e9 caf\u00e9", Rule.PasswordCharacters, 0, 0)]
    [TestCase("LongPlayer", "longplayer", Rule.PasswordIsId, 0, 0)]
    public void ARule_IsAnsweredWithItsLimits(string id, string password, Rule rule, int min, int max) {
        Assert.That(Start(id, password).Result, Is.EqualTo(new RegisterResponse { Answer = Answer.NotAllowed, Rule = rule, Min = min, Max = max }));
        Assert.That(Accounts(), Is.Zero);
    }

    [Test]
    public void TheLongestAndShortestTexts_AreTaken() {
        string longest = new('p', RegisterRules.MaxPassword);
        Assert.Multiple(() => {
            Assert.That(Register("abc", "12345678"), Is.EqualTo(Answer.Made));
            Assert.That(Register(new string('a', RegisterRules.MaxId), longest), Is.EqualTo(Answer.Made));
            Assert.That(Login(new string('a', RegisterRules.MaxId) + "KR", longest[..^1]).Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassword));
            Assert.That(Login(new string('a', RegisterRules.MaxId) + "KR", longest).Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
        });
    }

    [Test]
    public void ARegion_IsTwoLettersOrNothing() {
        Assert.Multiple(() => {
            Assert.That(Start("noregion", region: "").Result.Answer, Is.EqualTo(Answer.Made));
            Assert.That(Stored("noregion"), Is.Not.Null);
            Assert.That(Start("other", region: "K1").Result.Rule, Is.EqualTo(Rule.IdCharacters));
            Assert.That(Start("other", region: "KRKR").Result.Rule, Is.EqualTo(Rule.IdCharacters));
        });
    }

    // A ban of the address or the machine is answered before the id is looked up: the same for one that is there.
    [TestCase(true)]
    [TestCase(false)]
    public void ABannedAddressOrMachine_IsClosed(bool address) {
        Register("known");
        using (GameStorage.Request db = storage.Context()) {
            db.CreateBan(0, "test", ipAddress: address ? Elsewhere : null, machineId: address ? null : new Guid(9, 9, 9, new byte[8]));
        }
        Guid machine = address ? Machine : new Guid(9, 9, 9, new byte[8]);

        Assert.Multiple(() => {
            Assert.That(Register("newcomer", address: Elsewhere, machine: machine), Is.EqualTo(Answer.Closed));
            Assert.That(Register("known", address: Elsewhere, machine: machine), Is.EqualTo(Answer.Closed));
            Assert.That(Accounts(), Is.EqualTo(1));
            Assert.That(Register("newcomer"), Is.EqualTo(Answer.Made), "another address and machine");
        });
    }

    [Test]
    public void MaintenanceAndAFullServer_AreClosed_ForAnyId() {
        Register("known");
        gate.Maintenance = "Back at 10:00";
        Answer[] maintenance = [Register("newcomer"), Register("known")];
        gate.Maintenance = null;
        gate.Online = Target.ChannelCapacity;
        Answer[] full = [Register("newcomer"), Register("known")];
        gate.Online = 0;

        Assert.Multiple(() => {
            Assert.That(maintenance, Is.All.EqualTo(Answer.Closed));
            Assert.That(full, Is.All.EqualTo(Answer.Closed));
            Assert.That(Accounts(), Is.EqualTo(1));
            Assert.That(Register("newcomer"), Is.EqualTo(Answer.Made));
        });
    }

    // One count with the accounts first logins make, and past it no word on whether an id is there.
    [Test]
    public void NewAccounts_AreCappedPerAddress_WithThoseOfTheLogin() {
        Limits(new LoginTryLimiter(10, 60, 60, TimeSpan.FromMinutes(5), () => 0, newAccounts: 3));
        Login("firstkr");
        Register("second");
        Register("third");

        Assert.Multiple(() => {
            Assert.That(Register("fourth"), Is.EqualTo(Answer.Limited));
            Assert.That(Register("second"), Is.EqualTo(Answer.Limited));
            Assert.That(Login("fourthkr").Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassword));
            Assert.That(Register("fourth", address: Elsewhere), Is.EqualTo(Answer.Made));
        });
    }

    // What makes no account takes no place among the new ones.
    [Test]
    public void ARefusedRequest_TakesNoPlace() {
        Limits(new LoginTryLimiter(10, 60, 60, TimeSpan.FromMinutes(5), () => 0, newAccounts: 2));
        Register("known");
        for (int i = 0; i < 5; i++) {
            Assert.That(Register("known"), Is.EqualTo(Answer.Taken));
        }
        Assert.That(Register("another"), Is.EqualTo(Answer.Made));
    }

    // Asking for ids that are there counts with the wrong passwords, per id and per address.
    [Test]
    public void TakenIds_CountAsTries() {
        Limits(new LoginTryLimiter(3, 60, 5, TimeSpan.FromMinutes(5), () => 0));
        foreach (string id in new[] { "one", "two", "three" }) {
            Register(id);
        }
        for (int i = 0; i < 3; i++) {
            Assert.That(Register("one", address: Elsewhere), Is.EqualTo(Answer.Taken));
        }
        Assert.That(Register("one", address: Elsewhere), Is.EqualTo(Answer.Limited), "per id and address");
        Assert.That(Login("onekr", address: Elsewhere).Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassword), "the login's count is the same one");
        Register("two", address: Elsewhere);
        Register("three", address: Elsewhere);
        Assert.That(Register("newcomer", address: Elsewhere), Is.EqualTo(Answer.Limited), "per address");
        Assert.That(Login("onekr").Code, Is.EqualTo(LoginResponse.Types.Code.Ok), "not the player elsewhere");
    }

    // A made account counts as no failed try: players behind one address do not use up each other's.
    [Test]
    public void AMadeAccount_IsNoTry() {
        Limits(new LoginTryLimiter(3, 60, 2, TimeSpan.FromMinutes(5), () => 0));
        for (int i = 0; i < 4; i++) {
            Assert.That(Register("player" + i), Is.EqualTo(Answer.Made));
        }
    }

    // With too many password checks waiting no account is made, and it costs the player neither a try nor a new account.
    // An id that is there gets the same answer, so the answers do not tell which ids are free.
    [Test]
    public void ARequestPastTheWaitingChecks_IsLimited_AndIsNoTry() {
        var passwords = (PasswordWork) typeof(GlobalService).GetField("passwords", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Limits(new LoginTryLimiter(3, 60, 2, TimeSpan.FromMinutes(5), () => 0, newAccounts: 2));
        Register("known");
        using var free = new ManualResetEventSlim();
        var waiting = new List<Task<bool>>();
        try {
            while (passwords.TryRun(() => free.Wait(TimeSpan.FromMinutes(1))) is { } check) {
                waiting.Add(check);
            }
            for (int i = 0; i < 4; i++) {
                Assert.That(Register("player"), Is.EqualTo(Answer.Limited));
                Assert.That(Register("known"), Is.EqualTo(Answer.Limited));
            }
            Assert.That(Accounts(), Is.EqualTo(1));
        } finally {
            free.Set();
            Task.WaitAll(waiting.ToArray());
        }
        Assert.That(Register("player"), Is.EqualTo(Answer.Made));
    }

    // The slow hash does not run on the thread that took the call.
    [Test]
    public void TheHash_DoesNotHoldTheCallersThread() {
        Task<RegisterResponse> made = Start("player");
        bool atOnce = made.IsCompleted;
        Assert.That(made.Result.Answer, Is.EqualTo(Answer.Made));
        Assert.That(atOnce, Is.False);
    }

    // Without accounts from the login an unknown id is a wrong password in every byte of the answer, and takes the time of
    // a password check: the fastest of three each, as a busy machine only makes a try slower.
    [TestCase(RegisterMode.Window)]
    [TestCase(RegisterMode.Off)]
    public void AnUnknownId_IsAWrongPassword(RegisterMode mode) {
        Register("known");
        Target.Register = mode;
        LoginResponse unknown = null!, wrong = null!;
        TimeSpan Fastest(Action login) => Enumerable.Range(0, 3).Min(_ => {
            var watch = Stopwatch.StartNew();
            login();
            return watch.Elapsed;
        });

        TimeSpan wrongTime = Fastest(() => wrong = Login("knownkr", "another one"));
        TimeSpan unknownTime = Fastest(() => unknown = Login("unknownkr", "another one"));

        Assert.Multiple(() => {
            Assert.That(unknown, Is.EqualTo(wrong));
            Assert.That(unknown.Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassword));
            Assert.That(unknownTime, Is.GreaterThan(wrongTime / 3));
            Assert.That(unknownTime, Is.LessThan(wrongTime * 3));
            Assert.That(Ticket("unknownkr").Result, Is.EqualTo(wrong));
            Assert.That(Accounts(), Is.EqualTo(1));
        });
    }
}
