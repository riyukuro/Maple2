using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Maple2.Database.Context;
using Maple2.File.Ingest.TrophyPoints;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace Maple2.Server.Tests.Ingest;

// The trophy-points back-grant end to end on a scratch MySQL server: a data database with the played client's 21210001,
// a game database with characters past its grades, then a dry run (nothing written), a write (the points and the done
// flag in one transaction), a second plan (changes nothing), a restore from the write's log (the config and
// server-info tables back byte for byte: CHECKSUM TABLE and a digest of every column), a restore of a write log the
// tool was stopped before ending (no result line), logs not committed or cut short (refused), and a restore in
// another session time zone that leaves a character the server saved after the write, and so keeps the flag.
// MS2_TEST_TROPHY_POINTS_DB: a connection string without a database, to a server only for this test; it makes and
// drops the databases trophypoints_data and trophypoints_game. Without it the test calls Assert.Ignore.
[NonParallelizable]
public class TrophyPointsDatabaseTests {
    private const string DataDatabase = "trophypoints_data";
    private const string GameDatabase = "trophypoints_game";

    private static AchievementMetadata Trophy() {
        var grades = new Dictionary<int, AchievementMetadataGrade>();
        for (int grade = 1; grade <= 6; grade++) {
            AchievementMetadataReward? reward = grade switch {
                1 or 4 => new AchievementMetadataReward(AchievementRewardType.statpoint, 0, 2, 1),
                5 => new AchievementMetadataReward(AchievementRewardType.skillpoint, 0, 2, 1),
                3 => new AchievementMetadataReward(AchievementRewardType.title, 1, 1, 1),    // as KR Live's grade 3: a claim
                _ => null,
            };
            grades[grade] = new AchievementMetadataGrade(grade, new ConditionMetadata(ConditionType.npc, grade * 1000, null, null), reward);
        }
        return new AchievementMetadata(TrophyPointsCommand.TrophyId, "", false, AchievementCategory.Combat, [], grades);
    }

    private static (string Checksum, string Digest) Checksums(string connection, string table, string order) {
        using var db = new MySqlConnection(connection);
        db.Open();
        string checksum;
        using (var command = new MySqlCommand($"CHECKSUM TABLE `{table}` EXTENDED", db))
        using (MySqlDataReader reader = command.ExecuteReader()) {
            reader.Read();
            checksum = reader.GetValue(1).ToString()!;
        }
        string columns;
        using (var names = new MySqlCommand($"SELECT GROUP_CONCAT(CONCAT('COALESCE(HEX(`', COLUMN_NAME, '`), ''-'')') ORDER BY ORDINAL_POSITION) "
                   + $"FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{table}'", db)) {
            columns = names.ExecuteScalar()!.ToString()!;
        }
        new MySqlCommand("SET SESSION group_concat_max_len = 67108864", db).ExecuteNonQuery();
        using var digest = new MySqlCommand($"SELECT COALESCE(MD5(GROUP_CONCAT(CONCAT_WS('|', {columns}) ORDER BY {order} SEPARATOR ';')), '-') FROM `{table}`", db);
        return (checksum, digest.ExecuteScalar()!.ToString()!);
    }

    private static string State(string game) =>
        string.Join(" ", Checksums(game, "character-config", "CharacterId"), Checksums(game, "server-info", "`Key`"));

    private static (string? Stat, string? Skill) Points(string game, long character) {
        using var db = new MySqlConnection(game);
        db.Open();
        using var command = new MySqlCommand("SELECT `StatPoints`, `SkillPoint` FROM `character-config` WHERE `CharacterId` = @c", db);
        command.Parameters.AddWithValue("@c", character);
        using MySqlDataReader reader = command.ExecuteReader();
        reader.Read();
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private static int Trophy(string stat) => JsonDocument.Parse(stat).RootElement.GetProperty("Trophy").GetInt32();

    private static int SkillTrophy(string skill) => JsonDocument.Parse(skill).RootElement.EnumerateArray()
        .Where(point => point.GetProperty("Source").GetInt32() == (int) SkillPointSource.Trophy && !point.TryGetProperty("Rank", out _))
        .Sum(point => point.GetProperty("Points").GetInt32());

    private static List<JsonElement> Lines(string path) =>
        System.IO.File.ReadAllLines(path).Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToList();

    private static void Execute(string game, string sql) {
        using var db = new MySqlConnection(game);
        db.Open();
        new MySqlCommand(sql, db).ExecuteNonQuery();
    }

    [Test]
    public void PlanWriteAgainRestore() {
        string? server = Environment.GetEnvironmentVariable("MS2_TEST_TROPHY_POINTS_DB");
        if (string.IsNullOrEmpty(server)) {
            Assert.Ignore("MS2_TEST_TROPHY_POINTS_DB is not set to a scratch MySQL server");
        }
        string data = $"{server};Database={DataDatabase};oldguids=true";
        string game = $"{server};Database={GameDatabase};oldguids=true";
        string dir = Path.Combine(Path.GetTempPath(), $"trophypoints-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var output = new StringWriter();
        // Every step's output goes to the test log, as the transcript of the run.
        void Flush() {
            TestContext.Out.Write(output.ToString());
            output.GetStringBuilder().Clear();
        }
        try {
            using (var context = new MetadataContext(new DbContextOptionsBuilder().UseMySql(data, ServerVersion.AutoDetect(data)).Options)) {
                context.Database.EnsureDeleted();
                context.Database.EnsureCreated();
                context.AchievementMetadata.Add(Trophy());
                context.SaveChanges();
            }

            long all, first, again, pending, none;
            // The game server's context: its connections take the server's zone, so the rows' LastModified are as its saves fill them.
            using (var context = new Ms2Context(new DbContextOptionsBuilder().UseMySql(game, ServerVersion.AutoDetect(game))
                       .AddInterceptors(LocalTimeZoneInterceptor.Instance).Options)) {
                context.Database.EnsureDeleted();
                context.Database.EnsureCreated();
                Maple2.Database.Model.Account account = new Account { Username = "trophypoints" }!;
                context.Add(account);
                context.SaveChanges();
                long Character(string name, int rewardGrade, int reached, IDictionary<AttributePointSource, int>? stat,
                        IList<Maple2.Database.Model.SkillPoint>? skill) {
                    var character = new Character { AccountId = account.Id, Name = name, Job = Job.Knight, Mastery = new Mastery() };
                    character.ReturnMaps.Push(2000062);
                    Maple2.Database.Model.Character model = character!;
                    context.Add(model);
                    context.SaveChanges();
                    context.Add(new Maple2.Database.Model.CharacterConfig { CharacterId = model.Id, StatPoints = stat, SkillPoint = skill });
                    if (reached > 0) {
                        context.Add(new Maple2.Database.Model.Achievement {
                            OwnerId = model.Id, Id = TrophyPointsCommand.TrophyId, CompletedCount = reached, CurrentGrade = reached,
                            RewardGrade = rewardGrade, Category = AchievementCategory.Combat,
                            Grades = Enumerable.Range(1, reached).ToDictionary(grade => grade, grade => 1_700_000_000L + grade),
                        });
                    }
                    context.SaveChanges();
                    return model.Id;
                }
                all = Character("all", 7, 6, new Dictionary<AttributePointSource, int> { [AttributePointSource.Trophy] = 12, [AttributePointSource.Quest] = 3 },
                    [new Maple2.Database.Model.SkillPoint { Source = SkillPointSource.Trophy, Points = 4 }]);
                first = Character("first", 3, 2, new Dictionary<AttributePointSource, int> { [AttributePointSource.Quest] = 1 }, null);
                again = Character("again", 3, 2, new Dictionary<AttributePointSource, int> { [AttributePointSource.Quest] = 2 }, null);
                pending = Character("pending", 1, 1, null, null);
                none = Character("none", 0, 0, null, null);
            }
            Assert.That(none, Is.Not.Zero);

            // A dry run: the counts, a log, nothing written.
            string before = State(game);
            string dry = Path.Combine(dir, "dry.jsonl");
            Assert.That(TrophyPointsCommand.Plan(data, game, dry, false, output), Is.Zero, output.ToString());
            Assert.That(output.ToString(), Does.Contain("4 characters hold 21210001, 3 to change: 8 stat points and 2 skill points (grade 1: 3, grade 4: 1, grade 5: 1)"));
            Assert.That(output.ToString(), Does.Contain("left: reward-pending 1"));
            Assert.That(State(game), Is.EqualTo(before), "a dry run writes nothing");
            Assert.Throws<IOException>(() => TrophyPointsCommand.Plan(data, game, dry, false, output), "a log is never overwritten");
            Flush();
            // With a cut-off, all's grades 4 and 5 lie behind grade 3's claim (a title): left, listed in the log.
            string cut = Path.Combine(dir, "cut.jsonl");
            Assert.That(TrophyPointsCommand.Plan(data, game, cut, false, output, reachedBefore: 2_000_000_000), Is.Zero, output.ToString());
            Assert.That(output.ToString(), Does.Contain("3 to change: 6 stat points and 0 skill points (grade 1: 3, grade 4: 0, grade 5: 0)")
                .And.Contain("left: reward-pending 1, reward-time-unknown 1").And.Contain("reward-time-unknown: 1 characters"));
            JsonElement unknown = Lines(cut).Single(line => line.GetProperty("kind").GetString() == "leave" && line.GetProperty("reason").GetString() == "reward-time-unknown");
            Assert.That((unknown.GetProperty("owner").GetInt64(), string.Join(",", unknown.GetProperty("grades").EnumerateArray().Select(grade => grade.GetInt32()))),
                Is.EqualTo((all, "4,5")));
            Assert.That(State(game), Is.EqualTo(before));

            // The write.
            string write = Path.Combine(dir, "write.jsonl");
            Assert.That(TrophyPointsCommand.Plan(data, game, write, true, output), Is.Zero, output.ToString());
            List<JsonElement> lines = Lines(write);
            Assert.That(lines.Last().GetProperty("committed").GetBoolean(), Is.True);
            (string? allStat, string? allSkill) = Points(game, all);
            (string? firstStat, string? firstSkill) = Points(game, first);
            Assert.Multiple(() => {
                Assert.That(Trophy(allStat!), Is.EqualTo(16));
                Assert.That(SkillTrophy(allSkill!), Is.EqualTo(6));
                Assert.That(Trophy(firstStat!), Is.EqualTo(2));
                Assert.That(SkillTrophy(firstSkill!), Is.Zero);
                Assert.That(Points(game, pending), Is.EqualTo(((string?) null, (string?) null)), "the server gives grade 1 when its reward grade reaches it");
            });

            // Once only: a second plan finds the flag and changes nothing.
            string afterWrite = State(game);
            Flush();
            Assert.That(TrophyPointsCommand.Plan(data, game, Path.Combine(dir, "again.jsonl"), true, output), Is.Zero, output.ToString());
            Assert.That(output.ToString(), Does.Contain("already given").And.Contain("0 characters to change"));
            Assert.That(State(game), Is.EqualTo(afterWrite), "a second run changes nothing");

            // Restore refuses a dry run's log; a dry restore writes nothing; the restore gives the tables back byte for byte.
            Assert.That(TrophyPointsCommand.Restore(game, dry, true, output), Is.EqualTo(1));
            Flush();
            Assert.That(TrophyPointsCommand.Restore(game, write, false, output), Is.Zero, output.ToString());
            Assert.That(output.ToString(), Does.Contain("3 logged grants, 3 to restore, 0 played since (left), 0 changed since"));
            Assert.That(State(game), Is.EqualTo(afterWrite));
            Flush();
            Assert.That(TrophyPointsCommand.Restore(game, write, true, output), Is.Zero, output.ToString());
            Assert.That(output.ToString(), Does.Contain("3 restored, 0 played since (left), 0 changed since or gone (left); TrophyPoints21210001 removed"));
            Assert.That(State(game), Is.EqualTo(before), "restored byte for byte");

            // Stopped between the commit and the result line: the log has none. With the flag set after the log's
            // writtenAt the write committed, and restore takes it; without the flag, or with one set before it, not.
            string killed = Path.Combine(dir, "killed.jsonl");
            Assert.That(TrophyPointsCommand.Plan(data, game, killed, true, output), Is.Zero, output.ToString());
            List<string> killedLines = System.IO.File.ReadAllLines(killed).ToList();
            Assert.That(killedLines.Last(), Does.Contain("\"kind\":\"result\""));
            System.IO.File.WriteAllLines(killed, killedLines.SkipLast(1));
            string early = Path.Combine(dir, "early.jsonl");
            decimal killedAt = Lines(killed)[0].GetProperty("writtenAt").GetDecimal();
            System.IO.File.WriteAllLines(early, killedLines.SkipLast(1).Select((line, i) => i == 0
                ? line.Replace($"\"writtenAt\":{killedAt.ToString(System.Globalization.CultureInfo.InvariantCulture)}", $"\"writtenAt\":{(killedAt + 100_000).ToString(System.Globalization.CultureInfo.InvariantCulture)}")
                : line));
            Assert.That(System.IO.File.ReadLines(early).First(), Does.Not.Contain(killedAt.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Flush();
            Assert.That(TrophyPointsCommand.Restore(game, early, true, output), Is.EqualTo(1));
            Assert.That(output.ToString(), Does.Contain("no result line and TrophyPoints21210001 is set before the log's write began"));
            Flush();
            Assert.That(TrophyPointsCommand.Restore(game, killed, true, output), Is.Zero, output.ToString());
            Assert.That(output.ToString(), Does.Contain("has no result line; TrophyPoints21210001 was set after its write began")
                .And.Contain("3 restored, 0 played since (left), 0 changed since or gone (left); TrophyPoints21210001 removed"));
            Assert.That(State(game), Is.EqualTo(before), "restored byte for byte");
            Flush();
            Assert.That(TrophyPointsCommand.Restore(game, killed, false, output), Is.EqualTo(1));
            Assert.That(output.ToString(), Does.Contain("no result line and TrophyPoints21210001 is not in server-info"));

            // Written again; then the server saves one character (it played; it may have spent the points, which the
            // point columns do not show).
            string second = Path.Combine(dir, "second.jsonl");
            (string? firstStatBefore, string? firstSkillBefore) = Points(game, first);
            (string? againStatBefore, string? againSkillBefore) = Points(game, again);
            Flush();
            Assert.That(TrophyPointsCommand.Plan(data, game, second, true, output), Is.Zero, output.ToString());
            List<string> secondLines = System.IO.File.ReadAllLines(second).ToList();
            Assert.That(Lines(second).Where(line => line.GetProperty("kind").GetString() == "grant")
                .Select(line => line.GetProperty("characterSaved").GetString()), Has.All.Match(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{6}$"));
            // As the server's save fills it: ON UPDATE in the server's session zone (LocalTimeZoneInterceptor).
            string serverZone = LocalTimeZoneInterceptor.Offset(DateTime.UtcNow);
            Execute(game, $"SET time_zone = '{serverZone}'; UPDATE `character` SET `LastModified` = CURRENT_TIMESTAMP(6) + INTERVAL 1 SECOND WHERE `Id` = {all}");
            string afterSave = State(game);

            // A result line with committed false: refused, nothing changed.
            string notCommitted = Path.Combine(dir, "notcommitted.jsonl");
            Assert.That(secondLines.Last(), Does.Contain("\"committed\":true"));
            System.IO.File.WriteAllLines(notCommitted, secondLines.SkipLast(1).Append(secondLines.Last().Replace("\"committed\":true", "\"committed\":false")));
            Flush();
            Assert.That(TrophyPointsCommand.Restore(game, notCommitted, true, output), Is.EqualTo(1));
            Assert.That(output.ToString(), Does.Contain("(not committed); nothing to restore"));
            Assert.That(State(game), Is.EqualTo(afterSave), "a log not committed restores nothing");
            // A last line cut short (stopped in the middle of the append): refused by its line number, nothing changed.
            string truncated = Path.Combine(dir, "truncated.jsonl");
            System.IO.File.WriteAllLines(truncated, secondLines.SkipLast(1).Append(secondLines.Last()[..(secondLines.Last().Length / 2)]));
            Flush();
            Assert.That(TrophyPointsCommand.Restore(game, truncated, true, output), Is.EqualTo(1));
            Assert.That(output.ToString(), Does.Contain($"truncated line {secondLines.Count}; nothing restored"));
            Assert.That(State(game), Is.EqualTo(afterSave));
            // Grant lines without the character's logged save (an older log): each counts as saved since, so none is taken back.
            string unlogged = Path.Combine(dir, "unlogged.jsonl");
            System.IO.File.WriteAllLines(unlogged, secondLines.Select(line => System.Text.RegularExpressions.Regex.Replace(line, ",\"characterSaved\":\"[^\"]*\"", "")));
            Assert.That(System.IO.File.ReadAllText(unlogged), Does.Not.Contain("characterSaved"));
            Flush();
            Assert.That(TrophyPointsCommand.Restore(game, unlogged, false, output), Is.Zero, output.ToString());
            Assert.That(output.ToString(), Does.Contain("3 logged grants, 0 to restore, 3 played since (left), 0 changed since or gone (left)").And.Contain("kept"));

            // The restore in a session zone other than the server's (as a tool on a UTC host against a server on local
            // time): the saved character is still found, as the comparison is of the stored values. It is the only one
            // left, so the flag stays and its row is still in server-info.
            string toolZone = serverZone == "+00:00" ? "+10:00" : "+00:00";
            Flush();
            Assert.That(TrophyPointsCommand.Restore(game, second, false, output, sessionZone: toolZone), Is.Zero, output.ToString());
            Assert.That(output.ToString(), Does.Contain("3 logged grants, 2 to restore, 1 played since (left), 0 changed since or gone (left)").And.Contain("kept"));
            Flush();
            Assert.That(TrophyPointsCommand.Restore(game, second, true, output, sessionZone: toolZone), Is.Zero, output.ToString());
            Assert.That(output.ToString(), Does.Contain("3 logged grants, 2 restored, 1 played since (left), 0 changed since or gone (left)").And.Contain("kept"));
            Assert.Multiple(() => {
                Assert.That(Trophy(Points(game, all).Stat!), Is.EqualTo(16), "a character that played keeps its points");
                Assert.That(Points(game, first), Is.EqualTo((firstStatBefore, firstSkillBefore)), "the others are restored");
                Assert.That(Points(game, again), Is.EqualTo((againStatBefore, againSkillBefore)));
                using var db = new MySqlConnection(game);
                db.Open();
                Assert.That(Convert.ToInt32(new MySqlCommand($"SELECT COUNT(*) FROM `server-info` WHERE `Key` = '{TrophyPointsCommand.DoneKey}'", db).ExecuteScalar()),
                    Is.EqualTo(1), "the flag row stays");
            });
            // Again: the played one is still left, and the two restored ones no longer hold what the write left.
            Flush();
            Assert.That(TrophyPointsCommand.Restore(game, second, true, output), Is.Zero, output.ToString());
            Assert.That(output.ToString(), Does.Contain("3 logged grants, 0 restored, 1 played since (left), 2 changed since or gone (left)").And.Contain("kept"));
            Flush();
            Assert.That(TrophyPointsCommand.Plan(data, game, Path.Combine(dir, "third.jsonl"), true, output), Is.Zero, output.ToString());
            Assert.That(output.ToString(), Does.Contain("already given"));

            // A data database without the played client's rewards refuses.
            using (var context = new MetadataContext(new DbContextOptionsBuilder().UseMySql(data, ServerVersion.AutoDetect(data)).Options)) {
                context.AchievementMetadata.Remove(context.AchievementMetadata.Single(trophy => trophy.Id == TrophyPointsCommand.TrophyId));
                context.SaveChanges();
            }
            Flush();
            Assert.That(TrophyPointsCommand.Plan(data, game, Path.Combine(dir, "nodata.jsonl"), true, output), Is.EqualTo(1));
            Assert.That(output.ToString(), Does.Contain("no trophy 21210001"));
            Flush();
        } finally {
            foreach (string database in new[] { DataDatabase, GameDatabase }) {
                Execute(server, $"DROP DATABASE IF EXISTS `{database}`");
            }
            Directory.Delete(dir, true);
        }
    }
}
