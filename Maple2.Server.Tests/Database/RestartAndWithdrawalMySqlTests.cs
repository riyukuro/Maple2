using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Tests.Game;
using Maple2.Server.Tests.Game.PacketHandlers;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// Changes that used to be more than one store and are one now: mesos moved to or from the storage, the extra reward of
// a player-opened mini game with the day's count, and the epic quest restart with its quests and points. A stop at any
// of their writes leaves the database and memory as before; a lost answer to a kept commit counts as stored.
public class RestartAndWithdrawalMySqlTests : MySqlSessionTests {
    private void Stop(string at) {
        switch (at) {
            case "storage":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.ItemStorage>().Any(entry => entry.State != EntityState.Unchanged);
                break;
            case "character":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Character>().Any(entry => entry.State != EntityState.Unchanged);
                break;
            case "quests":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Quest>().Any(entry => entry.State == EntityState.Deleted);
                break;
            case "mark":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.GameEventUserValue>().Any(entry => entry.State != EntityState.Unchanged);
                break;
            case "points":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.CharacterConfig>().Any(entry => entry.State != EntityState.Unchanged);
                break;
            case "commit":
                FailCommit(stored: false);
                break;
            case "answer":
                FailCommit(stored: true);
                break;
        }
    }

    private static bool IsStored(string at) => at is "none" or "answer";

    [Test]
    public void StorageMesos_AreStoredWithTheWallet([Values] bool withdraw, [Values("none", "storage", "commit", "answer")] string at) {
        Login();
        Start();
        session.Currency.Meso = 5000;
        using var storage = new StorageManager(session);
        storage.DepositMesos(2000);
        Assert.That((session.Currency.Meso, test.StoredMeso(), InStorage()), Is.EqualTo((3000L, 3000L, 2000L)));
        test.TakeSent();
        Stop(at);

        if (withdraw) {
            storage.WithdrawMesos(700);
        } else {
            storage.DepositMesos(700);
        }

        test.FailSave = null;
        long wallet = !IsStored(at) ? 3000 : withdraw ? 3700 : 2300;
        Assert.That((session.Currency.Meso, test.StoredMeso(), InStorage()), Is.EqualTo((wallet, wallet, 5000 - wallet)));

        // The storage in memory agrees: all of it can be taken out, once.
        storage.WithdrawMesos(5000 - wallet);
        storage.WithdrawMesos(1);
        Assert.That((session.Currency.Meso, test.StoredMeso(), InStorage()), Is.EqualTo((5000L, 5000L, 0L)));
        test.Errors.Clear();
    }

    private long InStorage() {
        using var context = new Ms2Context(test.Options);
        return context.ItemStorage.AsNoTracking().Where(row => row.AccountId == test.AccountId).Select(row => row.Meso).SingleOrDefault();
    }

    [Test]
    public void TheExtraRewardOfAMiniGame_IsStoredWithTheDaysCount([Values("none", "character", "commit", "answer")] string at) {
        Login();
        MiniGameExtraRewardTests.SetTables(test);
        Start();
        long before = session.Currency.Meso;
        MiniGameExtraRewardTests.StartRecord(session);
        Stop(at);

        MiniGameExtraRewardTests.GiveUserOpenReward(session);

        test.FailSave = null;
        (long, int) expected = IsStored(at) ? (before + MiniGameExtraRewardTests.Meso, 1) : (before, 0);
        Assert.That((session.Currency.Meso, session.Player.Value.Character.MassiveExtraRewardCount), Is.EqualTo(expected));
        Assert.That((test.StoredMeso(), test.StoredCharacter().MassiveExtraRewardCount), Is.EqualTo(expected));
        test.Errors.Clear();
    }

    [Test]
    public void TheEpicRestart_IsStoredWithItsQuestsAndPoints([Values("none", "quests", "mark", "points", "commit", "answer")] string at) {
        Login();
        EpicRestartTests.BeforeStart(test);
        Start();
        EpicRestartTests.AfterStart(test, session);
        int[] all = [EpicRestartTests.Kept, EpicRestartTests.InRange, EpicRestartTests.Dropped, EpicRestartTests.World];
        int[] left = [EpicRestartTests.Kept, EpicRestartTests.InRange, EpicRestartTests.World];
        using (GameStorage.Request db = test.Storage.Context()) {
            // The config row names the character's stored skill tab.
            session.Config.Skill.SkillBook.ActiveSkillTabId = test.CharacterId;
            Assert.That(db.SaveQuests(test.CharacterId, all.Select(id => session.Quest.TryGetQuest(id, out Maple2.Model.Game.Quest? quest) ? quest : null!).ToList())
                        && session.Config.Save(db), Is.True);
        }
        Assert.That((StoredQuests(), StoredPoints()), Is.EqualTo((string.Join(",", all), (2, 1, 7))));
        Stop(at);

        EpicRestartTests.Request(test, session);

        test.FailSave = null;
        AssertRestarted(IsStored(at));
        Assert.That(test.TakeSentOps().Contains(SendOp.Quest), Is.EqualTo(IsStored(at)));

        // A refused restart can be asked for again; a stored one is once per event.
        EpicRestartTests.Request(test, session);
        AssertRestarted(true);
        test.Errors.Clear();

        void AssertRestarted(bool done) {
            Assert.Multiple(() => {
                Assert.That(EpicRestartTests.Quests(session), Is.EqualTo(done ? left : all));
                Assert.That(StoredQuests(), Is.EqualTo(string.Join(",", done ? left : all)));
                Assert.That((session.Config.ExtraSkillPoints()[0], session.Config.ExtraSkillPoints()[1], session.Config.StatPoints(AttributePointSource.Quest)),
                    Is.EqualTo(done ? (0, 1, 4) : (2, 1, 7)));
                Assert.That(StoredPoints(), Is.EqualTo(done ? (0, 1, 4) : (2, 1, 7)));
                Assert.That(test.StoredEventValues(EpicRestartTests.EventId).GetValueOrDefault(GameEventUserValueType.EpicRestartDone, "0"), Is.EqualTo(done ? "1" : "0"));
            });
        }

        string StoredQuests() {
            using GameStorage.Request db = test.Storage.Context();
            return string.Join(",", all.Where(db.StoredQuests(test.CharacterId, all).Contains));
        }
    }

    private (int Base, int Awakening, int Stat) StoredPoints() {
        using var context = new Ms2Context(test.Options);
        Maple2.Database.Model.CharacterConfig config = context.CharacterConfig.AsNoTracking().Single(row => row.CharacterId == test.CharacterId);
        int Rank(short rank) => config.SkillPoint!.Where(point => point.Source == SkillPointSource.Chapter && point.Rank == rank).Sum(point => point.Points);
        return (Rank(0), Rank(1), config.StatPoints!.TryGetValue(AttributePointSource.Quest, out int stat) ? stat : 0);
    }
}
