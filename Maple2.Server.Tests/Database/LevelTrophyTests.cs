using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.IO;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.Tests.Game.PacketHandlers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Maple2.Server.Tests.Database;

// The "reach level N" trophy (21100051, account wide, goals 10, 15, 20 ...) holds the highest level of the account, by
// whatever way the level came; it counted the level ups. The rows are the account's, so the tests run on the in-memory
// store and, with MS2_TEST_GAME_DB, on MySQL.
[TestFixture(false)]
[TestFixture(true)]
[NonParallelizable]
public class LevelTrophyTests(bool mysql) {
    private const int LevelTrophy = 21100051;
    private const int CharacterTrophy = 21100054;
    private const int Town = 2000062;
    private const int EventId = 90000200;

    private DbContextOptions? options;
    private TestGameSession test = null!;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        string? connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
        if (mysql && connection == null) {
            Assert.Ignore("set MS2_TEST_GAME_DB for the MySQL part");
        }
        options = mysql ? new DbContextOptionsBuilder().UseMySql(connection, ServerVersion.AutoDetect(connection)).Options : null;
        if (mysql) {
            using var context = new Ms2Context(options!);
            context.Database.EnsureCreated();
            // The first migration's id ranges, which the model does not have: a trophy's owner is an account or a character.
            context.Database.ExecuteSqlRaw("ALTER TABLE `account` AUTO_INCREMENT = 10000000000");
            context.Database.ExecuteSqlRaw("ALTER TABLE `character` AUTO_INCREMENT = 20000000000");
        }
        // The storage deletes by query, which the in-memory store does through a second context.
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = _ => new Ms2Context(test.Options);
        test = Player();
    }

    [TearDown]
    public void TearDown() {
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = null;
    }

    // A character of a new account, or one more character of the account of `other`.
    private TestGameSession Player(TestGameSession? other = null) {
        TestGameSession player = other == null ? new TestGameSession(options) : new TestGameSession(other.Options, accountId: other.AccountId);
        player.AddAchievement(
            TestGameSession.Trophy(LevelTrophy, ConditionType.level, [10, 15, 20, 25, 30, 35, 40, 45, 50]) with { AccountWide = true },
            TestGameSession.Trophy(CharacterTrophy, ConditionType.level, [15, 25, 35]));
        player.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>> {
            [1] = Enumerable.Range(1, 99).ToDictionary(level => level, level => level * 10L),
        }, Enumerable.Range(1, 99).ToDictionary(level => level, _ => 100L)));
        player.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        player.SetServerTable(player.ServerTableMetadata.ConstantsTable with { characterMaxLevel = 99 });
        return player;
    }

    // A login of the character at the level it has stored (set here), on its first field.
    private GameSession Login(TestGameSession player, short level) {
        using (var context = new Ms2Context(player.Options)) {
            Maple2.Database.Model.Character row = context.Character.Single(character => character.Id == player.CharacterId);
            row.Level = level;
            context.SaveChanges();
        }
        test = player;
        test.Start();
        test.SavingConfig(session);
        test.EnterMap(TestGameSession.Map(Town));
        test.TakeSent();
        return session;
    }

    private (long Count, int Grades) Trophy(int id = LevelTrophy) {
        return session.Achievement.TryGetAchievement(id, out Achievement? trophy) ? (trophy.Counter, trophy.Grades.Count) : (0, 0);
    }

    private void Potion(int target) {
        ItemMetadata metadata = TestGameSession.Metadata(20301234,
            function: new ItemMetadataFunction(ItemFunction.LevelPotion, "LevelPotion", $"<v targetLevel=\"{target}\"/>", false), type: 2);
        test.Register(metadata);
        Assert.That(session.Item.Inventory.Add(new Item(metadata), commit: true), Is.True);
        Item potion = session.Item.Inventory.Find(20301234).Single();
        var handler = new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = null! };
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteLong(potion.Uid)));
    }

    private void LevelCommand(int level) {
        var console = new TestConsole();
        Assert.That(new PlayerCommand(session, null!).Invoke(["level", level.ToString()], console), Is.EqualTo(0), console.Error.ToString());
    }

    [Test]
    public void OneLevelByExp_IsTheLevel() {
        Login(test, 9);

        session.Exp.AddStaticExp(100);

        Assert.That(session.Player.Value.Character.Level, Is.EqualTo(10));
        Assert.That(Trophy(), Is.EqualTo((10L, 1)));
        Assert.That(test.Errors, Is.Empty);
    }

    [Test]
    public void SeveralLevelsAtOnce_AreTheLastOne() {
        Login(test, 9);

        session.Exp.AddStaticExp(700);

        Assert.That(session.Player.Value.Character.Level, Is.EqualTo(16));
        Assert.That(Trophy(), Is.EqualTo((16L, 2)));
        Assert.That(Trophy(CharacterTrophy), Is.EqualTo((16L, 1)));
    }

    [Test]
    public void APotion_IsItsLevel() {
        Login(test, 5);

        Potion(50);

        Assert.That(Trophy(), Is.EqualTo((50L, 9)));
        Assert.That(test.Errors, Is.Empty);
    }

    // A level set lower leaves the highest one.
    [Test]
    public void TheLevelCommand_IsItsLevel() {
        Login(test, 5);

        LevelCommand(31);
        LevelCommand(12);

        Assert.That(session.Player.Value.Character.Level, Is.EqualTo(12));
        Assert.That(Trophy(), Is.EqualTo((31L, 5)));
    }

    // The picked burning levelup character gains two levels more from 10 on.
    [Test]
    public void ALevelWithItsBurningBonus_IsTheLevelLandedOn() {
        GameEvent gameEvent = test.AddEvent(EventId, GameEventType.BurningLevelup, new BurningLevelup(9, 70, 2, 90000838, "", "", "", "", 47, [], [], null));
        var picked = new GameEventUserValue(GameEventUserValueType.BurningLevelupCharacter, gameEvent.EndTime, EventId);
        picked.SetValue(test.CharacterId.ToString());
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SaveAccountEventValues(test.AccountId, [picked]), Is.True);
        }
        Login(test, 9);

        session.Exp.AddStaticExp(100);

        Assert.That(session.Player.Value.Character.Level, Is.EqualTo(12));
        Assert.That(Trophy(), Is.EqualTo((12L, 1)));
    }

    // The account's trophy keeps the higher character's level and sends nothing; the character's own one counts its own.
    [Test]
    public void ALowerCharactersLevelUp_LeavesTheHighest() {
        Login(test, 29);
        session.Exp.AddStaticExp(100);
        session.SessionSave();
        TestGameSession lower = Player(test);
        Login(lower, 13);

        session.Exp.AddStaticExp(100);

        Assert.That(Trophy(), Is.EqualTo((30L, 5)));
        Assert.That(Trophy(CharacterTrophy), Is.EqualTo((14L, 0)));
        Assert.That(test.TakeSentOps().Count(op => op == SendOp.Achieve), Is.EqualTo(1));

        session.Exp.AddStaticExp(1700);

        Assert.That(Trophy(), Is.EqualTo((31L, 5)));
        Assert.That(test.Errors, Is.Empty);
    }

    // The row a login finds: the grades up to `grades` finished.
    private static void StoreTrophy(TestGameSession player, long count, int grades, int id = LevelTrophy) {
        using GameStorage.Request db = player.Storage.Context();
        AchievementMetadata metadata = TestGameSession.Trophy(id, ConditionType.level, id == LevelTrophy ? [10, 15, 20, 25, 30, 35, 40, 45, 50] : [15, 25, 35])
            with { AccountWide = id == LevelTrophy };
        var trophy = new Achievement(metadata) {
            Counter = count,
            CurrentGrade = Math.Min(grades + 1, metadata.Grades.Count),
            RewardGrade = grades + 1,
        };
        for (int grade = 1; grade <= grades; grade++) {
            trophy.Grades[grade] = 1000;
        }
        Assert.That(db.CreateAchievement(id == LevelTrophy ? player.AccountId : player.CharacterId, trophy), Is.Not.Null);
    }

    private (long Count, int Grades) Stored(int id = LevelTrophy) {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetAchievements(id == LevelTrophy ? test.AccountId : test.CharacterId).TryGetValue(id, out Achievement? trophy)
            ? (trophy.Counter, trophy.Grades.Count) : (0, 0);
    }

    // An account from before: a level 31 character and a level 12 one that logs in, and a count of 4 level ups.
    [Test]
    public void ALogin_RaisesTheCountToTheHighestLevelOnce() {
        StoreTrophy(test, 4, 0);
        TestGameSession higher = test;
        Login(higher, 31);
        TestGameSession lower = Player(higher);
        Login(lower, 12);

        session.Achievement.CatchUpLevel();

        Assert.That(Trophy(), Is.EqualTo((31L, 5)));
        Assert.That(Trophy(CharacterTrophy), Is.EqualTo((12L, 0)));
        Assert.That(session.Achievement.TryGetAchievement(LevelTrophy, out Achievement? trophy) ? trophy.RewardGrade : 0, Is.EqualTo(6));
        test.TakeSent();
        session.Achievement.CatchUpLevel();
        Assert.That(test.TakeSent(), Is.Empty);
        session.SessionSave();
        Assert.That(Stored(), Is.EqualTo((31L, 5)));

        // The other character's login finds it done, but for its own trophy.
        Login(higher, 31);
        session.Achievement.CatchUpLevel();
        Assert.That(Trophy(), Is.EqualTo((31L, 5)));
        Assert.That(Trophy(CharacterTrophy), Is.EqualTo((31L, 2)));
        Assert.That(test.Errors, Is.Empty);
    }

    // A crash before the session's save: nothing of it is stored, and the next login does all of it.
    [Test]
    public void ALoginWithoutItsSave_IsRepeatedByTheNext() {
        StoreTrophy(test, 4, 0);
        Login(test, 31);
        session.Achievement.CatchUpLevel();
        Assert.That(Stored(), Is.EqualTo((4L, 0)));

        Login(test, 31);
        session.Achievement.CatchUpLevel();
        session.SessionSave();

        Assert.That(Stored(), Is.EqualTo((31L, 5)));
        Assert.That(test.Errors, Is.Empty);
    }

    [Test]
    public void ALevelOneCharacter_StartsNoTrophy() {
        Login(test, 1);
        session.Achievement.CatchUpLevel();

        Assert.That(session.Achievement.TryGetAchievement(LevelTrophy, out _), Is.False);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // The level of a character deleted since stays reached.
    [Test]
    public void ADeletedCharactersLevel_StaysReached() {
        StoreTrophy(test, 48, 8);
        Login(test, 20);

        session.Achievement.CatchUpLevel();

        Assert.That(Trophy(), Is.EqualTo((48L, 8)));
        Assert.That(test.TakeSentOps().Count(op => op == SendOp.Achieve), Is.EqualTo(1), "only the character's own trophy");
    }

    private void Migrate() {
        using var context = new Ms2Context(test.Options);
        foreach (MigrationOperation operation in new Maple2.Server.World.Migrations.LevelTrophyHighest().UpOperations) {
            context.Database.ExecuteSqlRaw(((SqlOperation) operation).Sql);
        }
    }

    // The migration lowers a count of level ups above the highest level, but not below the goal of a grade already
    // earned (the character that reached it can be deleted since), and only that: the grades stay.
    [TestCase(70, 5, 31, 31)] // two characters' level ups together
    [TestCase(70, 9, 31, 50)] // finished: "50 / 50" stays
    [TestCase(48, 8, 31, 45)]
    [TestCase(47, 8, 46, 46)]
    [TestCase(20, 1, 5, 12)] // the other character is the highest
    [TestCase(4, 0, 31, 4)] // the login raises it
    [TestCase(31, 5, 31, 31)]
    public void TheMigration_LowersACountAboveTheHighestLevel(long count, int grades, short level, long migrated) {
        if (!mysql) {
            Assert.Ignore("the statements are MySQL's");
        }
        StoreTrophy(test, count, grades);
        StoreTrophy(test, 40, 2, CharacterTrophy);
        Login(test, level);
        Login(Player(test), 12);
        StoreTrophy(test, 40, 2, CharacterTrophy);

        Migrate();
        Migrate();

        Assert.That(Stored(), Is.EqualTo((migrated, grades)));
        Assert.That(Stored(CharacterTrophy), Is.EqualTo((25L, 2)), "the character's own level is 12, its second grade's goal 25");
        Login(test, 12);
        session.Achievement.CatchUpLevel();
        int highest = Math.Max((int) level, 12);
        Assert.That(Trophy(), Is.EqualTo((Math.Max(migrated, highest), Math.Max(grades, (highest - 5) / 5))));
        Assert.That(test.Errors, Is.Empty);
    }
}
