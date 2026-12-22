using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.IO;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.Session;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Game.Commands;

// The log names who changed whose permissions and who banned whom, by id, without the banned address or machine.
public class StaffCommandLogTests {
    private sealed class Lines(List<string> lines) : ILogEventSink {
        public void Emit(LogEvent logEvent) => lines.Add(logEvent.RenderMessage());
    }

    private static List<string> Logged(System.Action run) {
        List<string> lines = [];
        ILogger before = Log.Logger;
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(new Lines(lines)).CreateLogger();
        try {
            run();
        } finally {
            Log.Logger = before;
        }
        return lines;
    }

    private static GameSession Start(out TestGameSession test) {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        return session;
    }

    [Test]
    public void Permission_GrantAndRemove_NameTheStaffAndTheAccount() {
        GameSession session = Start(out _);
        string name = session.Player.Value.Character.Name;

        List<string> lines = Logged(() => {
            new AdminPermissionCommand(session).Invoke(["set", name, $"{(int) AdminPermissions.Warp}"], new TestConsole());
            new AdminPermissionCommand(session).Invoke(["remove", name, $"{(int) AdminPermissions.Warp}"], new TestConsole());
        });

        string[] changes = lines.Where(line => line.Contains("permission Warp")).ToArray();
        Assert.Multiple(() => {
            Assert.That(changes, Has.Length.EqualTo(2));
            Assert.That(changes, Has.All.Contains($"Staff account {session.AccountId} character {session.CharacterId} "));
            Assert.That(changes, Has.All.Contains($"account {session.AccountId} character {session.CharacterId}"));
            Assert.That(changes[0], Does.Contain("granted"));
            Assert.That(changes[1], Does.Contain("removed"));
        });
    }

    [Test]
    public void BanAndUnban_NameTheStaffAndTheAccount() {
        GameSession session = Start(out TestGameSession test);
        long accountId;
        using (GameStorage.Request db = test.Storage.Context()) {
            Account account = db.CreateAccount(new Account { Username = "target", MachineId = System.Guid.NewGuid() }, "password")!;
            accountId = account.Id;
            var target = new Character { AccountId = accountId, Name = "Target", Mastery = new Mastery(), MapId = 2000001 };
            target.ReturnMaps.Push(target.MapId);
            db.CreateCharacter(target);
        }

        List<string> lines = Logged(() => {
            new BanCommand(session).Invoke(["Target", "-d", "1d", "reason"], new TestConsole());
            new UnbanCommand(session).Invoke(["1"], new TestConsole());
        });

        Assert.Multiple(() => {
            Assert.That(lines, Has.Some.Contains($"Staff account {session.AccountId} character {session.CharacterId} banned account {accountId}"));
            Assert.That(lines, Has.Some.Contains($"Staff account {session.AccountId} character {session.CharacterId} removed "));
            // The kick names the account: the player may be on another of its characters.
            Assert.That(() => test.World.Disconnects.ToArray().Select(request => request.AccountId), Is.EqualTo(new[] { accountId }).After(3000, 20));
        });
    }
}
