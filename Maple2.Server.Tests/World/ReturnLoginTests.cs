using System;
using System.Linq;
using System.Security.Cryptography;
using Google.Protobuf;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Global.Service;
using Maple2.Server.World;
using Maple2.Server.World.Login;
using Maple2.Server.World.Restart;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Code = Maple2.Server.Global.Service.LoginResponse.Types.Code;
using Proof = Maple2.Server.Global.Service.ReturnProveResponse.Types.Code;

namespace Maple2.Server.Tests.World;

// The login with a planned restart's note at the World: it stands for the password and for nothing else, so a ban, the
// maintenance and a full server count as at any login; and the plan's row in the database.
public class ReturnLoginTests {
    private sealed class Gate : ILoginGate {
        public string? Maintenance { get; set; }
        public int Online;
        public int Channels = 1;

        public (int Online, int Channels) Load() => (Online, Channels);
        public bool AccountOnline(long accountId) => false;
    }

    private static readonly TimeSpan Ten = TimeSpan.FromMinutes(10);

    private readonly Guid machineId = Guid.NewGuid();
    private DbContextOptions options = null!;
    private GameStorage storage = null!;
    private HandClock clock = null!;
    private RestartPlans plans = null!;
    private Gate gate = null!;
    private GlobalService service = null!;
    private Returner client = null!;
    private byte[] plan = [];
    private long accountId;

    // An account with a note, and the World started again after the restart.
    [SetUp]
    public void SetUp() {
        options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        storage = new GameStorage(options, null!, null!, null!, null!, null!, null!, NullLogger<GameStorage>.Instance, null!);
        accountId = Account("player", AdminPermissions.None);
        gate = new Gate();
        clock = new HandClock();
        client = new Returner();
        using (var before = new RestartPlans(new RestartStore(storage), clock)) {
            plan = before.Set(Ten, Ten, "Update").Plan.Id;
            using (GameStorage.Request db = storage.Context()) {
                client.Take(before, plan, accountId, db.GetPasswordHash(accountId));
            }
            clock.Advance(Ten);
        }
        WorldStarts();
    }

    [TearDown]
    public void TearDown() {
        plans.Dispose();
        client.Dispose();
    }

    private void WorldStarts() {
        plans = new RestartPlans(new RestartStore(storage), clock);
        service = new GlobalService(storage, gate, restarts: plans);
    }

    // As LoginGateTests: a Debug build's CreateAccount makes every account Admin.
    private long Account(string name, AdminPermissions permissions) {
        long id;
        using (GameStorage.Request db = storage.Context()) {
            id = db.CreateAccount(new Account { Username = name, MachineId = machineId }, "secret").Id;
        }
        using var context = new Ms2Context(options);
        context.Account.Find(id)!.Permissions = permissions.ToString();
        context.SaveChanges();
        return id;
    }

    private LoginResponse Login(ReturnLogin login, string address = "127.0.0.1") => service.Login(new LoginRequest {
        Return = login,
        MachineId = machineId.ToString(),
        ClientIp = address,
    }, null!).Result;

    private LoginResponse Login(int purpose = 2) => Login(client.Login(plan, purpose));

    private ReturnProveResponse Prove(byte[]? id = null) => service.ReturnProve(new ReturnProveRequest {
        PlanId = ByteString.CopyFrom(id ?? plan),
        ClientNonce = ByteString.CopyFrom(new byte[32]),
        ServerNonce = ByteString.CopyFrom(new byte[32]),
    }, null!).Result;

    private int Rows() {
        using var context = new Ms2Context(options);
        return context.ServerInfo.Count(row => row.Key.StartsWith("Return-"));
    }

    [TestCase(1)]
    [TestCase(2)]
    public void TheNote_LogsItsAccountIn(int purpose) {
        Assert.That(Prove().Code, Is.EqualTo(Proof.Ok));
        LoginResponse response = Login(purpose);
        Assert.That((response.Code, response.AccountId), Is.EqualTo((Code.Ok, accountId)));
    }

    [Test]
    public void ABan_Holds() {
        using (GameStorage.Request db = storage.Context()) {
            db.CreateBan(accountId, "cheating", TimeSpan.FromDays(1));
        }
        LoginResponse response = Login();
        Assert.That((response.Code, response.Message), Is.EqualTo((Code.Restricted, "cheating")));
    }

    // Somebody had the account, and its owner (or the staff) gave it a new password while the server was down.
    [Test]
    public void AChangedPassword_Holds() {
        using (var context = new Ms2Context(options)) {
            context.Account.Find(accountId)!.Password = GameStorage.Request.HashPassword("another");
            context.SaveChanges();
        }
        Assert.That(Login().Code, Is.EqualTo(Code.ErrorPassport));
    }

    [Test]
    public void ADeletedAccount_Holds() {
        using (var context = new Ms2Context(options)) {
            context.Account.Remove(context.Account.Find(accountId)!);
            context.SaveChanges();
        }
        Assert.That(Login().Code, Is.EqualTo(Code.ErrorPassport));
    }

    [Test]
    public void ABannedMachine_Holds() {
        long other = Account("other", AdminPermissions.None);
        using (GameStorage.Request db = storage.Context()) {
            db.CreateBan(other, "cheating", TimeSpan.FromDays(1), machineId: machineId);
        }
        Assert.That(Login().Code, Is.EqualTo(Code.Restricted));
    }

    // A server that is not open yet: the client waits, and the refused logins are not counted.
    [Test]
    public void WhileTheServerIsClosedOrFull_TheClientWaits_AndKeepsItsLogins() {
        gate.Maintenance = "checking";
        Assert.That(Prove().Code, Is.EqualTo(Proof.Wait));
        Assert.That(Prove().Signature, Is.Empty);
        for (int i = 0; i < RestartPlans.MAX_LOGINS + 5; i++) {
            Assert.That(Login().Code, Is.EqualTo(Code.Maintenance));
        }
        gate.Maintenance = null;
        gate.Channels = 0;
        Assert.That(Prove().Code, Is.EqualTo(Proof.Wait), "no channel yet");
        gate.Channels = 1;
        gate.Online = Target.ChannelCapacity;
        Assert.That(Login().Code, Is.EqualTo(Code.FullServer));
        gate.Online = 0;
        Assert.That(Prove().Code, Is.EqualTo(Proof.Ok));
        Assert.That(Login().Code, Is.EqualTo(Code.Ok));
    }

    // The player came back with the password, or with the web login's ticket: the note is nobody's any more.
    [TestCase(true)]
    [TestCase(false)]
    public void ALoginWithoutTheNote_EndsIt(bool ticket) {
        var tickets = new LoginTickets();
        service = new GlobalService(storage, gate, tickets, new LoginTryLimiter(), restarts: plans);
        LoginResponse Other(string password) => service.Login(new LoginRequest {
            Username = "player",
            Password = password,
            Ticket = ticket && password == "secret" ? tickets.Issue(accountId) : "",
            MachineId = machineId.ToString(),
            ClientIp = "127.0.0.1",
        }, null!).Result;

        Assert.That(Other("wrong").Code, Is.EqualTo(Code.ErrorPassword));
        gate.Maintenance = "checking";
        Assert.That(Other("secret").Code, Is.EqualTo(Code.Maintenance));
        gate.Maintenance = null;
        Assert.That(Rows(), Is.EqualTo(1));
        Assert.That(Login(1).Code, Is.EqualTo(Code.Ok), "nobody was in yet");

        Assert.That(Other("secret").Code, Is.EqualTo(Code.Ok));
        Assert.That(Login().Code, Is.EqualTo(Code.ErrorPassport));
    }

    // A World that starts once more in the middle of the return has no row: whatever was used stays used.
    [Test]
    public void TheRow_GoesWithTheFirstLogin_NotWithARefusedOne() {
        gate.Online = Target.ChannelCapacity;
        Assert.That(Login().Code, Is.EqualTo(Code.FullServer));
        Assert.That(Rows(), Is.EqualTo(1));
        gate.Online = 0;
        Assert.That(Login().Code, Is.EqualTo(Code.Ok));
        Assert.That(Rows(), Is.Zero);
        Assert.That(Login().Code, Is.EqualTo(Code.Ok), "this World still takes it");

        plans.Dispose();
        WorldStarts();
        Assert.That(Prove().Code, Is.EqualTo(Proof.Unknown));
        Assert.That(Login().Code, Is.EqualTo(Code.ErrorPassport));
    }

    [Test]
    public void ANote_TakesAFewEntriesOnly() {
        for (int i = 0; i < RestartPlans.MAX_ENTRIES; i++) {
            Assert.That(Login().Code, Is.EqualTo(Code.Ok));
        }
        Assert.That(Login().Code, Is.EqualTo(Code.ErrorPassport));
    }

    // Somebody who read the note on the line, without the key that stayed in the client.
    [Test]
    public void ACopiedNote_IsRefused() {
        using var thief = new Returner { Note = client.Note, ServerKey = client.ServerKey };
        Assert.That(Login(thief.Login(plan, 2)).Code, Is.EqualTo(Code.ErrorPassport));
    }

    // The note says whose it is under the World's signature: another account's number in it is no note.
    [Test]
    public void ANoteChangedToAnotherAccount_IsRefused() {
        long gm = Account("gm", AdminPermissions.Admin);
        using var thief = new Returner { Note = (byte[]) client.Note.Clone(), ServerKey = client.ServerKey };
        BitConverter.GetBytes(gm).CopyTo(thief.Note, 17);
        Assert.That(Login(thief.Login(plan, 2)).Code, Is.EqualTo(Code.ErrorPassport));
        client.Note = thief.Note;
        Assert.That(Login().Code, Is.EqualTo(Code.ErrorPassport));
    }

    // Bad notes of one address: after as many as it has wrong passwords, none is looked at there for a while.
    [Test]
    public void BadNotes_AreCountedByAddress() {
        service = new GlobalService(storage, gate, tries: new LoginTryLimiter(3, 60, 5, TimeSpan.FromMinutes(5), () => 0), restarts: plans);
        ReturnLogin bad = client.Login(plan, 2);
        bad.Signature = ByteString.CopyFrom(new byte[64]);
        for (int i = 0; i < 4; i++) {
            Assert.That(Login(bad).Code, Is.EqualTo(Code.ErrorPassport));
        }
        Assert.That(Login(1).Code, Is.EqualTo(Code.Ok), "under the limit");
        Assert.That(Login(bad).Code, Is.EqualTo(Code.ErrorPassport));
        Assert.That(Login(1).Code, Is.EqualTo(Code.ErrorPassport), "over it");
        Assert.That(Login(client.Login(plan, 1), "203.0.113.7").Code, Is.EqualTo(Code.Ok), "another address");
    }

    // A group behind one router, more of them than the limit, both logins of each at once; some are refused first
    // because the server is not open.
    [Test]
    public void AGroupBehindOneAddress_ComesBackAtOnce() {
        const int players = 12;
        plans.Cancel();
        byte[] id = plans.Set(Ten, Ten, "Again").Plan.Id;
        var group = new (Returner Client, long Account)[players];
        for (int i = 0; i < players; i++) {
            long account = Account($"friend{i}", AdminPermissions.None);
            using GameStorage.Request db = storage.Context();
            group[i] = (new Returner().Take(plans, id, account, db.GetPasswordHash(account)), account);
        }
        clock.Advance(Ten);
        plans.Dispose();
        plans = new RestartPlans(new RestartStore(storage), clock);
        service = new GlobalService(storage, gate, tries: new LoginTryLimiter(3, 60, 5, TimeSpan.FromMinutes(5), () => 0), restarts: plans);

        gate.Maintenance = "checking";
        Assert.That(group.Select(one => Login(one.Client.Login(id, 1)).Code), Is.All.EqualTo(Code.Maintenance));
        gate.Maintenance = null;
        foreach (int purpose in new[] { 1, 2 }) {
            Assert.That(group.Select(one => Login(one.Client.Login(id, purpose)).AccountId), Is.EqualTo(group.Select(one => one.Account)));
        }
        foreach ((Returner one, _) in group) {
            one.Dispose();
        }
    }

    // The note comes before the name and the password of the same request, so neither is tried.
    [Test]
    public void ABadNote_IsNotTriedAsAPassword() {
        ReturnLogin bad = client.Login(plan, 2);
        bad.Signature = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(64));
        LoginResponse response = service.Login(new LoginRequest {
            Return = bad,
            Username = "player",
            Password = "secret",
            MachineId = machineId.ToString(),
            ClientIp = "127.0.0.1",
        }, null!).Result;
        Assert.That(response.Code, Is.EqualTo(Code.ErrorPassport));
    }

    [Test]
    public void AnUnknownPlan_OrAServerWithoutRestarts_SendsTheClientToTheLogin() {
        Assert.That(Prove(new byte[16]).Code, Is.EqualTo(Proof.Unknown));
        service = new GlobalService(storage, gate);
        Assert.That(Prove().Code, Is.EqualTo(Proof.Unknown));
        Assert.That(Login().Code, Is.EqualTo(Code.ErrorPassport));
    }

    // The database: one row from the command to the plan's end, and none for an owner who never gives the command.
    [Test]
    public void TheRow_ComesWithTheCommand_AndGoesWithThePlan() {
        Assert.That(Rows(), Is.EqualTo(1));
        clock.Advance(Ten + RestartPlans.Late);
        plans.Dispose();
        WorldStarts();
        Assert.That(Rows(), Is.Zero, "an ended plan's row goes at the next start");

        plans.Set(Ten, Ten, "Again");
        Assert.That(Rows(), Is.EqualTo(1));
        plans.Set(Ten + Ten, Ten, "Later");
        Assert.That(Rows(), Is.EqualTo(1), "moved");
        plans.Cancel();
        Assert.That(Rows(), Is.Zero);
    }

    [Test]
    public void WithoutTheCommand_TheDatabaseIsNotWritten() {
        using (var context = new Ms2Context(options)) {
            context.ServerInfo.RemoveRange(context.ServerInfo);
            context.SaveChanges();
        }
        plans.Dispose();
        WorldStarts();
        clock.Advance(TimeSpan.FromDays(3));
        Assert.That(Prove().Code, Is.EqualTo(Proof.Unknown));
        plans.Cancel();

        using var after = new Ms2Context(options);
        Assert.That(after.ServerInfo.Count(), Is.Zero);
    }
}
