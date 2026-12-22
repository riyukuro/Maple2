using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Global.Service;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Maple2.Server.Tests.World;

// TEST_ACCOUNTS (TestAccounts): off by default; on, new accounts get the test gifts and every server says so at its start.
[NonParallelizable] // TestAccounts.Enabled is process wide
public class TestAccountsTests {
    private sealed class Sink : ILogger<GameStorage> {
        public readonly List<string> Warnings = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
            if (level == LogLevel.Warning) {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private readonly Sink sink = new();
    private bool before;

    [SetUp]
    public void SetUp() {
        before = TestAccounts.Enabled;
        sink.Warnings.Clear();
    }

    [TearDown]
    public void TearDown() {
        TestAccounts.Enabled = before;
    }

    private DbContextOptions options = null!;

    private GameStorage Storage() {
        options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new GameStorage(options, null!, null!, null!, null!, null!, null!, sink, null!);
    }

    private long Merets(long accountId) {
        using var context = new Ms2Context(options);
        return context.Account.Find(accountId)!.Currency.Meret;
    }

    private static LoginResponse Login(GameStorage storage, string id, string password) => new GlobalService(storage).Login(new LoginRequest {
        Username = id,
        Password = password,
        MachineId = Guid.NewGuid().ToString(),
        ClientIp = "203.0.113.7",
    }, null!).Result;

    [TestCase(null, ExpectedResult = false)]
    [TestCase("", ExpectedResult = false)]
    [TestCase("1", ExpectedResult = false)]
    [TestCase("yes", ExpectedResult = false)]
    [TestCase("false", ExpectedResult = false)]
    [TestCase("true", ExpectedResult = true)]
    [TestCase("True", ExpectedResult = true)]
    public bool OnlyTrueTurnsItOn(string? value) => TestAccounts.Parse(value);

    [Test]
    public void Off_GivesNothing() {
        TestAccounts.Enabled = false;
        GameStorage storage = Storage();

        LoginResponse login = Login(storage, "newname", "secret");

        using GameStorage.Request db = storage.Context();
        Assert.Multiple(() => {
            Assert.That(sink.Warnings, Is.Empty);
            Assert.That(db.GetAccount(login.AccountId)!.AdminPermissions, Is.EqualTo(AdminPermissions.None));
            Assert.That(Merets(login.AccountId), Is.Zero);
            Assert.That(GameStorage.Request.PasswordMatches("secret", ""), Is.False);
            Assert.That(GameStorage.Request.PasswordMatches("secret", null), Is.False);
        });
    }

    [Test]
    public void On_GivesTheGiftsAndWarnsAtTheStart() {
        TestAccounts.Enabled = true;
        GameStorage storage = Storage();

        LoginResponse login = Login(storage, "newname", "secret");
        LoginResponse empty = Login(storage, "other", "");

        using GameStorage.Request db = storage.Context();
        Assert.Multiple(() => {
            Assert.That(sink.Warnings, Is.EqualTo(new[] { TestAccounts.Warning }));
            Assert.That(db.GetAccount(login.AccountId)!.AdminPermissions, Is.EqualTo(AdminPermissions.Admin));
            Assert.That(Merets(login.AccountId), Is.EqualTo(9_999_999));
            Assert.That(empty.Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
            Assert.That(GameStorage.Request.PasswordMatches("secret", ""), Is.True);
        });
    }
}
