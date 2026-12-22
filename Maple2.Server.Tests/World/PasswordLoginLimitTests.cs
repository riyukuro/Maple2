using System;
using System.Threading.Tasks;
using Maple2.Database.Storage;
using Maple2.Server.Global.Service;
using Maple2.Server.World.Login;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.World;

// The login dialog's password login under the World's own limits (LoginTryLimiter as the container makes it).
public class PasswordLoginLimitTests {
    private const string Address = "203.0.113.7";

    private GlobalService service = null!;

    [SetUp]
    public void SetUp() {
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var storage = new GameStorage(options, null!, null!, null!, null!, null!, null!, NullLogger<GameStorage>.Instance, null!);
        service = new GlobalService(storage, tickets: new LoginTickets(), tries: new LoginTryLimiter());
    }

    private Task<LoginResponse> Start(string id, string password, string address) => service.Login(new LoginRequest {
        Username = id,
        Password = password,
        MachineId = new Guid(1, 2, 3, new byte[8]).ToString(),
        ClientIp = address,
    }, null!);

    private LoginResponse Login(string id, string password, string address = Address) => Start(id, password, address).Result;

    [Test]
    public void WrongTries_EndInARefusal_ButNotForThePlayerElsewhere() {
        Assert.That(Login("known", "secret").Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
        for (int i = 0; i < 12; i++) {
            Assert.That(Login("known", "wrong" + i, "198.51.100.1").Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassword));
        }

        Assert.Multiple(() => {
            Assert.That(Login("known", "secret", "198.51.100.1").Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassword));
            Assert.That(Login("known", "secret").Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
        });
    }

    // A few wrong passwords, then the right one, as often as a player likes.
    [Test]
    public void APlayerWhoMistypes_GetsIn() {
        Login("known", "secret");
        for (int round = 0; round < 4; round++) {
            for (int i = 0; i < 4; i++) {
                Login("known", "wrong");
            }
            Assert.That(Login("known", "secret").Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
        }
    }

    [Test]
    public void NewAccounts_AreCappedPerAddress() {
        for (int i = 0; i < 20; i++) {
            Assert.That(Login("name" + i, "secret").Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
        }

        LoginResponse wrong = Login("name1", "wrong");
        LoginResponse refused = Login("onemore", "secret");
        Assert.Multiple(() => {
            // The answer of a wrong password.
            Assert.That(refused, Is.EqualTo(wrong));
            Assert.That(Login("name0", "secret").Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
            Assert.That(Login("onemore", "secret", "198.51.100.1").Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
        });
    }

    // The slow part does not run on the thread that took the call.
    [Test]
    public void ThePasswordCheck_DoesNotHoldTheCallersThread() {
        Task<LoginResponse> made = Start("known", "secret", Address);
        bool madeAtOnce = made.IsCompleted;
        Assert.That(made.Result.Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
        Task<LoginResponse> right = Start("known", "secret", Address);
        bool rightAtOnce = right.IsCompleted;
        Task<LoginResponse> wrong = Start("known", "wrong", Address);
        bool wrongAtOnce = wrong.IsCompleted;

        Assert.Multiple(() => {
            Assert.That(madeAtOnce, Is.False);
            Assert.That(rightAtOnce, Is.False);
            Assert.That(wrongAtOnce, Is.False);
            Assert.That(right.Result.Code, Is.EqualTo(LoginResponse.Types.Code.Ok));
            Assert.That(wrong.Result.Code, Is.EqualTo(LoginResponse.Types.Code.ErrorPassword));
        });
    }
}
