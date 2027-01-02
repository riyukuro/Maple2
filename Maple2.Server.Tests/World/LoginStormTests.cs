using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Global.Service;
using Maple2.Server.World;
using Maple2.Server.World.Login;
using Maple2.Server.World.Restart;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Code = Maple2.Server.Global.Service.LoginResponse.Types.Code;

namespace Maple2.Server.Tests.World;

// More logins at once than there is time to check passwords for (PasswordWork), at the World's login: what the ones
// without a place are told, and who needs no place.
[NonParallelizable] // the line of password checks is the process's, Target too
public class LoginStormTests {
    private const int Players = 200;
    private const string Address = "203.0.113.7";
    private static readonly PasswordWork Passwords =
        (PasswordWork) typeof(GlobalService).GetField("passwords", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
    private static readonly string PasswordHash = GameStorage.Request.HashPassword("secret");
    private static readonly TimeSpan Ten = TimeSpan.FromMinutes(10);

    private sealed class Call(CancellationToken gone) : ServerCallContext {
        protected override string MethodCore => "Login";
        protected override string HostCore => "";
        protected override string PeerCore => "";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Grpc.Core.Metadata RequestHeadersCore { get; } = [];
        protected override CancellationToken CancellationTokenCore => gone;
        protected override Grpc.Core.Metadata ResponseTrailersCore { get; } = [];
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new("", new Dictionary<string, List<AuthProperty>>());
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) => throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Grpc.Core.Metadata responseHeaders) => Task.CompletedTask;
    }

    private sealed class Maintained : ILoginGate {
        public string? Maintenance => "Update";
        public (int Online, int Channels) Load() => (0, 1);
        public bool AccountOnline(long accountId) => false;
    }

    private readonly List<Task<bool>> line = [];
    private ManualResetEventSlim hold = null!;
    private DbContextOptions options = null!;
    private GameStorage storage = null!;

    [SetUp]
    public void SetUp() {
        options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        storage = new GameStorage(options, null!, null!, null!, null!, null!, null!, NullLogger<GameStorage>.Instance, null!);
        hold = new ManualResetEventSlim();
    }

    [TearDown]
    public void TearDown() {
        LetGo();
        hold.Dispose();
        Target.Register = RegisterMode.Login;
    }

    // Every place taken, every slot by a check that goes on until LetGo.
    private void FillTheLine() {
        while (Passwords.TryRun(() => hold.Wait(TimeSpan.FromMinutes(1))) is { } check) {
            AddToLine(check);
        }
    }

    // A line without an end is a failed test, not a full memory.
    private void AddToLine(Task<bool> check) {
        line.Add(check);
        Assert.That(line, Has.Count.LessThan(Passwords.Slots * 100), "the line has an end");
    }

    private void LetGo() {
        hold.Set();
        foreach (Task<bool> check in line) {
            try {
                check.Wait();
            } catch (AggregateException) {
                // Its turn came too late.
            }
        }
        line.Clear();
    }

    private long Account(string name) {
        using GameStorage.Request db = storage.Context();
        return db.CreateAccountWithHash(new Account { Username = name, MachineId = Machine(name) }, PasswordHash).Id;
    }

    private static Guid Machine(string name) => new(name.GetHashCode(), 1, 1, new byte[8]);

    private static LoginRequest Request(string name, string password = "secret", string address = Address) => new() {
        Username = name,
        Password = password,
        MachineId = Machine(name).ToString(),
        ClientIp = address,
    };

    // After a planned restart everybody is back within seconds, many behind one address. Their notes, and the web login's
    // tickets, are good without a password check, so they get in while every place for one is taken.
    [TestCase(true)]
    [TestCase(false)]
    public void PlayersWithANoteOrATicket_DoNotWaitBehindThePasswords(bool note) {
        string[] names = Enumerable.Range(0, Players).Select(i => $"player{i}").ToArray();
        long[] accounts = names.Select(Account).ToArray();
        Returner[] clients = names.Select(_ => new Returner()).ToArray();
        var clock = new HandClock();
        byte[] plan;
        using (var before = new RestartPlans(new RestartStore(storage), clock)) {
            plan = before.Set(Ten, Ten, "Update").Plan.Id;
            for (int i = 0; i < Players; i++) {
                clients[i].Take(before, plan, accounts[i], PasswordHash);
            }
            clock.Advance(Ten);
        }
        using var plans = new RestartPlans(new RestartStore(storage), clock);
        var tickets = new LoginTickets();
        var service = new GlobalService(storage, null, tickets, new LoginTryLimiter(), plans);
        LoginRequest[] requests = names.Select((name, i) => {
            LoginRequest request = Request("", "");
            request.MachineId = Machine(name).ToString();
            if (note) {
                request.Return = clients[i].Login(plan, 2);
            } else {
                request.Ticket = tickets.Issue(accounts[i]);
            }
            return request;
        }).ToArray();

        FillTheLine();
        LoginResponse stranger = service.Login(Request("player0", address: "198.51.100.1"), null!).Result;
        LoginResponse[] back = Task.WhenAll(requests.Select(request => Task.Run(() => service.Login(request, null!)))).Result;
        bool held = line.Take(Passwords.Slots).All(check => !check.IsCompleted);
        foreach (Returner client in clients) {
            client.Dispose();
        }

        Assert.Multiple(() => {
            Assert.That(stranger.Code, Is.EqualTo(Code.FullServer), "no place for a password");
            Assert.That(back.Select(response => response.Code), Is.All.EqualTo(Code.Ok));
            Assert.That(back.Select(response => response.AccountId), Is.EqualTo(accounts));
            Assert.That(held, Is.True, "no slot was free in all that time");
        });
    }

    // Without a place the answer is the same bytes for a right and a wrong password and for an id nobody has, and the
    // player may try again as often as it takes: no try and no new account is counted.
    [TestCase(RegisterMode.Login)]
    [TestCase(RegisterMode.Window)]
    public void WithoutAPlace_EveryIdGetsTheSameAnswer_AndNoTryIsCounted(RegisterMode mode) {
        Target.Register = mode;
        Account("known");
        var service = new GlobalService(storage, null, new LoginTickets(), new LoginTryLimiter(2, 60, 2, TimeSpan.FromMinutes(5), () => 0, newAccounts: 1));
        FillTheLine();
        var answers = new List<ByteString>();
        for (int i = 0; i < 4; i++) {
            answers.Add(service.Login(Request("known"), null!).Result.ToByteString());
            answers.Add(service.Login(Request("known", "wrong"), null!).Result.ToByteString());
            answers.Add(service.Login(Request("nobody"), null!).Result.ToByteString());
            TicketResponse ticket = service.IssueTicket(new TicketRequest { Username = "nobody", Password = "secret", ClientIp = Address, ClientKey = Address }, null!).Result;
            answers.Add(ticket.Result.ToByteString());
            Assert.That(ticket.Limited, Is.False);
        }
        LetGo();

        Assert.That(answers, Is.All.EqualTo(new LoginResponse { Code = Code.FullServer }.ToByteString()));
        Assert.That(service.Login(Request("known"), null!).Result.Code, Is.EqualTo(Code.Ok));
        Assert.That(service.Login(Request("nobody"), null!).Result.Code, Is.EqualTo(mode == RegisterMode.Login ? Code.Ok : Code.ErrorPassword));
    }

    // The refusal comes before the id is looked up: what would be answered by then (a new id's maintenance) is not, and the
    // time of the answer tells no more than the answer.
    [Test]
    public void WithoutAPlace_TheIdIsNotLookedUp() {
        Account("known");
        var service = new GlobalService(storage, new Maintained(), new LoginTickets(), new LoginTryLimiter());
        Assert.That(service.Login(Request("nobody"), null!).Result.Code, Is.Not.EqualTo(Code.FullServer), "with a place");
        FillTheLine();

        Assert.That(service.Login(Request("known"), null!).Result.Code, Is.EqualTo(Code.FullServer));
        Assert.That(service.Login(Request("nobody"), null!).Result.Code, Is.EqualTo(Code.FullServer));
    }

    // A new account whose hash never got its turn has told that the id is free, so it stays counted as a try, as an id
    // that is taken does.
    [Test]
    public void ANewAccountWhoseTurnNeverCame_StaysCounted() {
        var service = new GlobalService(storage, null, new LoginTickets(), new LoginTryLimiter(1, 60, 1, TimeSpan.FromMinutes(5), () => 0, newAccounts: 1));
        Task<RegisterResponse> Ask(ServerCallContext call) => service.Register(new RegisterRequest {
            Id = "newcomer", Region = "KR", Password = "a good one", MachineId = Machine("newcomer").ToString(), ClientIp = Address,
        }, call);
        for (int i = 0; i < Passwords.Slots; i++) {
            line.Add(Passwords.TryRun(() => hold.Wait(TimeSpan.FromMinutes(1)))!);
        }
        using var gone = new CancellationTokenSource();
        Task<RegisterResponse> waits = Ask(new Call(gone.Token));
        Assert.That(waits.IsCompleted, Is.False);
        gone.Cancel();
        Assert.That(waits.Result.Answer, Is.EqualTo(RegisterResponse.Types.Answer.Limited));
        LetGo();

        Assert.That(Ask(null!).Result.Answer, Is.EqualTo(RegisterResponse.Types.Answer.Limited), "the one try there is was used");
    }

    // The call ended while the login waited for its slot: neither a check nor an account comes of it, and no try.
    [TestCase("known")]
    [TestCase("nobody")]
    public void ALoginWhoseCallerIsGone_ComesToNothing(string name) {
        Account("known");
        var service = new GlobalService(storage, null, new LoginTickets(), new LoginTryLimiter(1, 60, 1, TimeSpan.FromMinutes(5), () => 0, newAccounts: 1));
        for (int i = 0; i < Passwords.Slots; i++) {
            line.Add(Passwords.TryRun(() => hold.Wait(TimeSpan.FromMinutes(1)))!);
        }
        using var gone = new CancellationTokenSource();
        Task<LoginResponse> login = service.Login(Request(name, "wrong"), new Call(gone.Token));
        Assert.That(login.IsCompleted, Is.False);
        gone.Cancel();

        Assert.That(login.Result.Code, Is.EqualTo(Code.FullServer));
        Assert.That(line.All(check => !check.IsCompleted), Is.True);
        LetGo();
        using (GameStorage.Request db = storage.Context()) {
            Assert.That(db.GetAccount("nobody"), Is.Null);
        }
        Assert.That(service.Login(Request(name), null!).Result.Code, Is.EqualTo(Code.Ok), "the one try there is was not used");
    }

    // One address sends all it can: somebody elsewhere still gets a place. With the count by address off there is no share.
    [TestCase(60)]
    [TestCase(0)]
    public void OneAddress_LeavesPlacesForTheOthers(int perAddress) {
        Account("known");
        var service = new GlobalService(storage, null, new LoginTickets(), new LoginTryLimiter(10, 60, perAddress, TimeSpan.FromMinutes(5), () => 0));
        for (int i = 0; i < Passwords.Slots; i++) {
            line.Add(Passwords.TryRun(() => hold.Wait(TimeSpan.FromMinutes(1)), perAddress > 0 ? Address : "")!);
        }
        while (Passwords.TryRun(() => true, perAddress > 0 ? Address : "") is { } check) {
            AddToLine(check);
        }
        Task<LoginResponse> here = service.Login(Request("known"), null!);
        Task<LoginResponse> elsewhere = service.Login(Request("known", address: "198.51.100.1"), null!);
        bool refused = here.IsCompleted, waits = !elsewhere.IsCompleted;
        LetGo();

        Assert.Multiple(() => {
            Assert.That(refused, Is.True);
            Assert.That(here.Result.Code, Is.EqualTo(Code.FullServer));
            Assert.That(waits, Is.EqualTo(perAddress > 0));
            Assert.That(elsewhere.Result.Code, Is.EqualTo(perAddress > 0 ? Code.Ok : Code.FullServer));
        });
    }
}
