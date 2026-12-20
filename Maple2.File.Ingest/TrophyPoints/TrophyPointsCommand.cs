using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Maple2.Database.Context;
using Maple2.Database.Extensions;
using Maple2.File.Ingest.ItemValues;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using StoredSkillPoint = Maple2.Database.Model.SkillPoint;

namespace Maple2.File.Ingest.TrophyPoints;

// The operator's one-time back-grant of the points the played client lists for trophy 21210001 and the data pack did
// not (FORK.md, played client's trophies; run as `Maple2.File.Ingest trophy-points ...`, servers stopped):
//   trophy-points plan --log <file> [--write] [--reached-before <epoch seconds>] [--data-db <name>] [--game-db <name>]
//                                    the characters past those grades and the points they get, logged; with --write
//                                    also given, in one transaction, with the done flag
//   trophy-points restore --log <file> [--write] [--game-db <name>] [--other-game-db]
//                                    puts back the point columns a written log changed
// The server gives a stat or skill point reward when the trophy's reward grade reaches that grade (AchievementManager
// GiveReward: AddStatPoint, AddSkillPoint with source Trophy), so a character whose reward grade was already past grade
// 1, 4 or 5 before the re-ingest never gets the points the played client's rows added there. This gives them once.
// Without --write nothing is written to a database. A log is never overwritten. The database settings, --data-db and
// --game-db are the item-values command's (ItemValuesCommand.ConnectionFor); its other helpers are private to it and
// are repeated here, so that command is left as it is.
public static class TrophyPointsCommand {
    public const string Name = "trophy-points";
    public const int TrophyId = 21210001;
    // The server-info row a committed write leaves: a second plan finds it and changes nothing.
    public static readonly string DoneKey = $"TrophyPoints{TrophyId}";
    private const string ConfigTable = "character-config";

    // The grades whose points the played client lists and the data pack did not (KR Live; the pack had no reward
    // there): 2 stat points at grades 1 and 4, 2 skill points of the first tree at grade 5.
    public static readonly (int Grade, AchievementRewardType Type, int Value)[] NewPoints = [
        (1, AchievementRewardType.statpoint, 2),
        (4, AchievementRewardType.statpoint, 2),
        (5, AchievementRewardType.skillpoint, 2),
    ];

    public sealed record StoredTrophy(long OwnerId, int CurrentGrade, int RewardGrade, IReadOnlyDictionary<int, long> Grades);
    public sealed record StoredConfig(long CharacterId, string? StatPoints, string? SkillPoint, string LastModified);
    public sealed record Grant(long CharacterId, int[] Grades, int Stat, int Skill, string? StatPoints, string? SkillPoint,
        string NewStatPoints, string NewSkillPoint, string LastModified);
    public sealed record Left(long OwnerId, string Reason, int[] Grades);
    public sealed record Result(List<Grant> Grants, List<Left> Left);

    public static int Run(string[] args, TextWriter output) {
        try {
            string[] rest = args.Length > 0 ? args[1..] : [];
            return args.FirstOrDefault() switch {
                "plan" => Plan(rest, output),
                "restore" => Restore(rest, output),
                _ => Usage(output),
            };
        } catch (Exception ex) when (ex is ArgumentException or IOException or MySqlException or InvalidDataException or FormatException) {
            output.WriteLine($"trophy-points: {ex.Message}");
            return 1;
        }
    }

    private static int Usage(TextWriter output) {
        output.WriteLine("usage: trophy-points plan --log <file> [--write] [--reached-before <epoch seconds>] [--data-db <name>] [--game-db <name>]");
        output.WriteLine("       trophy-points restore --log <file> [--write] [--game-db <name>] [--other-game-db]");
        return 2;
    }

    // The grades whose reward waits for the player's claim (GiveReward gives an item or a title only on ClaimReward),
    // so the reward grade stops there until the player claims it; 21210001's grade 3 (a title).
    public static IReadOnlySet<int> ClaimGrades(AchievementMetadata trophy) =>
        trophy.Grades.Where(grade => grade.Value.Reward?.Type is AchievementRewardType.item or AchievementRewardType.title)
            .Select(grade => grade.Key).ToHashSet();

    // The grants: for each owner of the trophy, the grades of NewPoints it finished whose reward the server already
    // passed (below the reward grade: RewardDue gave or skipped it with the pack's rows). A finished grade at or above
    // the reward grade is left: the server gives it from the current rows when the reward grade reaches it. With
    // reachedBefore (the servers already ran on the new rows from that time):
    // - a grade finished at or after that time (the grade's stored time, epoch seconds) is left: it was given from the
    //   new rows;
    // - a grade with a claim grade below it is left as reward-time-unknown: its reward came when the player claimed
    //   that grade, which may have been after the start (from the new rows), and the database keeps no claim time.
    //   The log lists them for a review by hand.
    public static Result Build(IEnumerable<StoredTrophy> trophies, IReadOnlyDictionary<long, StoredConfig> configs, long? reachedBefore,
            IReadOnlySet<int> claimGrades) {
        var grants = new List<Grant>();
        var left = new List<Left>();
        foreach (StoredTrophy trophy in trophies.OrderBy(trophy => trophy.OwnerId)) {
            var due = new List<(int Grade, AchievementRewardType Type, int Value)>();
            var pending = new List<int>();
            var late = new List<int>();
            var unknown = new List<int>();
            foreach ((int grade, AchievementRewardType type, int value) in NewPoints) {
                if (!trophy.Grades.TryGetValue(grade, out long reached)) {
                    continue;
                }
                if (grade >= trophy.RewardGrade) {
                    pending.Add(grade);
                } else if (reachedBefore != null && reached >= reachedBefore) {
                    late.Add(grade);
                } else if (reachedBefore != null && claimGrades.Any(claim => claim < grade)) {
                    unknown.Add(grade);
                } else {
                    due.Add((grade, type, value));
                }
            }
            if (pending.Count > 0) {
                left.Add(new Left(trophy.OwnerId, "reward-pending", pending.ToArray()));
            }
            if (late.Count > 0) {
                left.Add(new Left(trophy.OwnerId, "reached-after-cutoff", late.ToArray()));
            }
            if (unknown.Count > 0) {
                left.Add(new Left(trophy.OwnerId, "reward-time-unknown", unknown.ToArray()));
            }
            if (due.Count == 0) {
                continue;
            }
            int[] grades = due.Select(entry => entry.Grade).ToArray();
            if (!configs.TryGetValue(trophy.OwnerId, out StoredConfig? config)) {
                left.Add(new Left(trophy.OwnerId, "no-config", grades));
                continue;
            }
            int stat = due.Where(entry => entry.Type == AchievementRewardType.statpoint).Sum(entry => entry.Value);
            int skill = due.Where(entry => entry.Type == AchievementRewardType.skillpoint).Sum(entry => entry.Value);
            grants.Add(new Grant(trophy.OwnerId, grades, stat, skill, config.StatPoints, config.SkillPoint,
                AddStatPoints(config.StatPoints, stat), AddSkillPoints(config.SkillPoint, skill), config.LastModified));
        }
        return new Result(grants, left);
    }

    // The character's stat point sources with amount more from trophies, as ConfigManager.AddStatPoint adds them and
    // the session save stores them (StatPoints, a JSON object by source). A config without the column starts from the
    // sources the server starts from (every source 0).
    public static string AddStatPoints(string? json, int amount) {
        IDictionary<AttributePointSource, int> points = json == null
            ? new Maple2.Server.Game.Manager.Config.StatAttributes.PointSources().Points
            : JsonSerializer.Deserialize<Dictionary<AttributePointSource, int>>(json, PropertyBuilderExtensions.Options)
              ?? throw new InvalidDataException($"stat points {json} are not an object");
        if (amount == 0) {
            return json ?? JsonSerializer.Serialize(points, PropertyBuilderExtensions.Options);
        }
        points[AttributePointSource.Trophy] = points.TryGetValue(AttributePointSource.Trophy, out int had) ? had + amount : amount;
        return JsonSerializer.Serialize(points, PropertyBuilderExtensions.Options);
    }

    // The character's skill points with amount more from trophies at rank 0 (the first tree), as
    // ConfigManager.AddSkillPoint adds 21210001 grade 5's (subJobLevel 0) and the session save stores them (SkillPoint,
    // a JSON list of source, rank and points).
    public static string AddSkillPoints(string? json, int amount) {
        List<StoredSkillPoint> points = json == null
            ? []
            : JsonSerializer.Deserialize<List<StoredSkillPoint>>(json, PropertyBuilderExtensions.Options)
              ?? throw new InvalidDataException($"skill points {json} are not a list");
        if (amount == 0) {
            return json ?? JsonSerializer.Serialize(points, PropertyBuilderExtensions.Options);
        }
        StoredSkillPoint? trophy = points.FirstOrDefault(point => point.Source == SkillPointSource.Trophy && point.Rank == 0);
        if (trophy == null) {
            points.Add(new StoredSkillPoint { Source = SkillPointSource.Trophy, Rank = 0, Points = amount });
        } else {
            trophy.Points += amount;
        }
        return JsonSerializer.Serialize(points, PropertyBuilderExtensions.Options);
    }

    // The data database's 21210001 must give NewPoints at those grades (a data database ingested with the played
    // client); otherwise there is nothing to give back (NA, or KR without the played client), and the plan refuses.
    public static string? DataMismatch(AchievementMetadata? trophy) {
        if (trophy == null) {
            return $"the data db has no trophy {TrophyId}";
        }
        if (trophy.AccountWide) {
            return $"{TrophyId} is account-wide in the data db; its owner is an account, not a character";
        }
        foreach ((int grade, AchievementRewardType type, int value) in NewPoints) {
            AchievementMetadataReward? reward = trophy.Grades.GetValueOrDefault(grade)?.Reward;
            if (reward == null || reward.Type != type || reward.Value != value || (type == AchievementRewardType.skillpoint && reward.SubJobLevel == 1)) {
                string found = reward == null ? "no reward" : $"{reward.Type} {reward.Value}";
                return $"the data db's {TrophyId} grade {grade} gives {found}, not {type} {value} (ingested without the played client?)";
            }
        }
        return null;
    }

    private static int Plan(string[] args, TextWriter output) {
        Dictionary<string, string?>? options = Options(args, ["--log", "--reached-before", "--data-db", "--game-db"], ["--write"], out List<string> rest);
        string? log = options?.GetValueOrDefault("--log");
        if (options == null || rest.Count != 0 || log == null) {
            return Usage(output);
        }
        long? reachedBefore = options.GetValueOrDefault("--reached-before") is { } text ? long.Parse(text, CultureInfo.InvariantCulture) : null;
        return Plan(ItemValuesCommand.ConnectionFor("DATA_DB_NAME", options.GetValueOrDefault("--data-db")),
            ItemValuesCommand.ConnectionFor("GAME_DB_NAME", options.GetValueOrDefault("--game-db")), log, options.ContainsKey("--write"), output, reachedBefore);
    }

    public static int Plan(string dataConnection, string gameConnection, string log, bool write, TextWriter output, long? reachedBefore = null) {
        output.WriteLine($"trophy-points: data db {Describe(dataConnection)}, game db {Describe(gameConnection)}");
        if (System.IO.File.Exists(log)) {
            throw new IOException($"{log} exists; a log is never overwritten");
        }
        AchievementMetadata? metadata;
        using (var context = new MetadataContext(new DbContextOptionsBuilder().UseMySql(dataConnection, ServerVersion.AutoDetect(dataConnection)).Options)) {
            metadata = context.AchievementMetadata.AsNoTracking().FirstOrDefault(trophy => trophy.Id == TrophyId);
        }
        if (DataMismatch(metadata) is { } mismatch) {
            output.WriteLine($"trophy-points: {mismatch}; nothing to give, refused");
            return 1;
        }

        using MySqlConnection connection = OpenGame(gameConnection);
        using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
        string serverUuid = ServerUuid(connection, transaction);
        string? done = DoneAt(connection, transaction, write);
        decimal writtenAt = Now(connection, transaction);
        if (done != null) {
            transaction.Rollback();
            output.WriteLine($"trophy-points: already given ({DoneKey} in server-info, {done}); 0 characters to change, nothing written");
            return 0;
        }
        List<StoredTrophy> trophies = ReadTrophies(connection, transaction, write);
        Dictionary<long, StoredConfig> configs = ReadConfigs(connection, transaction, write, trophies.Select(trophy => trophy.OwnerId));
        Result plan = Build(trophies, configs, reachedBefore, ClaimGrades(metadata!));
        // Each granted character's row version as the database holds it (locked with a write): restore compares it as
        // stored, so neither side's time zone comes into it. The write leaves the character row alone.
        Dictionary<long, string> saved = ReadCharacterSaves(connection, transaction, write, plan.Grants.Select(grant => grant.CharacterId));
        int stat = plan.Grants.Sum(grant => grant.Stat);
        int skill = plan.Grants.Sum(grant => grant.Skill);

        // The log is complete on disk before any row is written.
        using (var stream = new FileStream(log, FileMode.CreateNew)) {
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)) {
                WriteLine(writer, json => {
                    json.WriteString("kind", "header");
                    json.WriteString("mode", write ? "write" : "dry-run");
                    json.WriteNumber("trophy", TrophyId);
                    json.WriteString("dataDb", Database(dataConnection));
                    json.WriteString("gameDb", Database(gameConnection));
                    json.WriteString("serverUuid", serverUuid);
                    if (reachedBefore != null) {
                        json.WriteNumber("reachedBefore", reachedBefore.Value);
                    }
                    json.WriteString("utc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                    // The database's clock in this transaction (epoch seconds): restore takes a log with no result
                    // line when the done flag was set at or after it.
                    json.WriteNumber("writtenAt", writtenAt);
                });
                foreach (Grant grant in plan.Grants) {
                    WriteLine(writer, json => {
                        json.WriteString("kind", "grant");
                        json.WriteNumber("character", grant.CharacterId);
                        WriteGrades(json, grant.Grades);
                        json.WriteNumber("stat", grant.Stat);
                        json.WriteNumber("skill", grant.Skill);
                        json.WriteString("statPoints", grant.StatPoints);
                        json.WriteString("newStatPoints", grant.NewStatPoints);
                        json.WriteString("skillPoint", grant.SkillPoint);
                        json.WriteString("newSkillPoint", grant.NewSkillPoint);
                        json.WriteString("lastModified", grant.LastModified);
                        json.WriteString("characterSaved", saved.GetValueOrDefault(grant.CharacterId));
                    });
                }
                foreach (Left entry in plan.Left) {
                    WriteLine(writer, json => {
                        json.WriteString("kind", "leave");
                        json.WriteString("reason", entry.Reason);
                        json.WriteNumber("owner", entry.OwnerId);
                        WriteGrades(json, entry.Grades);
                    });
                }
                WriteLine(writer, json => {
                    json.WriteString("kind", "summary");
                    json.WriteNumber("owners", trophies.Count);
                    json.WriteNumber("grants", plan.Grants.Count);
                    json.WriteNumber("stat", stat);
                    json.WriteNumber("skill", skill);
                    foreach (IGrouping<string, Left> group in plan.Left.GroupBy(entry => entry.Reason).OrderBy(group => group.Key)) {
                        json.WriteNumber($"leave:{group.Key}", group.Count());
                    }
                });
            }
            stream.Flush(true);
        }

        output.WriteLine($"trophy-points: {trophies.Count} characters hold {TrophyId}, {plan.Grants.Count} to change: {stat} stat points and {skill} skill points "
                         + $"({string.Join(", ", NewPoints.Select(point => $"grade {point.Grade}: {plan.Grants.Count(grant => grant.Grades.Contains(point.Grade))}"))})");
        output.WriteLine($"trophy-points: left: {(plan.Left.Count == 0 ? "none" : string.Join(", ", plan.Left.GroupBy(entry => entry.Reason).OrderBy(group => group.Key).Select(group => $"{group.Key} {group.Count()}")))}");
        List<Left> unknownLeft = plan.Left.Where(entry => entry.Reason == "reward-time-unknown").ToList();
        if (unknownLeft.Count > 0) {
            output.WriteLine($"trophy-points: reward-time-unknown: {unknownLeft.Count} characters with a grade whose reward came with a claim of a grade "
                             + "below it, maybe after the start; not given, check them by hand (the log's leave lines)");
        }
        output.WriteLine($"trophy-points: log {log}");
        if (!write) {
            transaction.Rollback();
            output.WriteLine("trophy-points: dry run, nothing written (--write writes)");
            return 0;
        }

        int updated = 0;
        try {
            foreach (Grant grant in plan.Grants) {
                updated += SetPoints(connection, transaction, grant.CharacterId, grant.StatPoints, grant.SkillPoint, grant.NewStatPoints, grant.NewSkillPoint, null);
            }
            if (updated != plan.Grants.Count) {
                transaction.Rollback();
                AppendResult(log, false, updated, "rows changed since they were read");
                output.WriteLine($"trophy-points: {updated} of {plan.Grants.Count} rows matched; rolled back, nothing written");
                return 1;
            }
            using (MySqlCommand flag = connection.CreateCommand()) {
                flag.Transaction = transaction;
                flag.CommandText = "INSERT INTO `server-info` (`Key`, `LastModified`) VALUES (@key, UTC_TIMESTAMP(6))";
                flag.Parameters.AddWithValue("@key", DoneKey);
                flag.ExecuteNonQuery();
            }
            transaction.Commit();
        } catch (Exception ex) {
            // Nothing is committed (or, if the commit itself failed, not known to be): the log says so, and restore
            // takes only a log with a committed result. A new plan shows what the database holds.
            TryRollback(transaction);
            AppendResult(log, false, updated, ex.Message);
            throw;
        }
        AppendResult(log, true, updated);
        output.WriteLine($"trophy-points: {updated} characters given their points, {DoneKey} set in server-info, committed");
        return 0;
    }

    private static int Restore(string[] args, TextWriter output) {
        Dictionary<string, string?>? options = Options(args, ["--log", "--game-db"], ["--write", "--other-game-db"], out List<string> rest);
        string? log = options?.GetValueOrDefault("--log");
        if (options == null || rest.Count != 0 || log == null) {
            return Usage(output);
        }
        return Restore(ItemValuesCommand.ConnectionFor("GAME_DB_NAME", options.GetValueOrDefault("--game-db")), log, options.ContainsKey("--write"), output,
            options.ContainsKey("--other-game-db"));
    }

    // Puts back the point columns (and the row's LastModified) of every logged grant whose row still holds what the
    // write left and whose character was not saved since the write (character.LastModified, the row version the
    // session save moves, still the one the grant line logged; a grant line without it counts as saved): a character that played may have spent the points (in StatAllocation or its skill tabs,
    // which the point columns do not show), and taking them back would leave more spent than held (the server then
    // resets the whole stat allocation). Such a character, or a row changed since, is left and counted. The done flag
    // is removed only when every grant was put back: with one left, a new plan would give that character its points
    // twice. Only the log of a committed write is taken, and only on the game db it was written on (same name and
    // mysql server uuid); otherGameDb overrides that. A write log with no result line (the tool stopped between the
    // commit and that line) is taken when the done flag is in server-info, set at or after the log's writtenAt.
    // sessionZone: the session's time zone (an offset, "+00:00"); null takes this host's, as the game server's own
    // connections do. Nothing the restore compares depends on it.
    public static int Restore(string gameConnection, string log, bool write, TextWriter output, bool otherGameDb = false, string? sessionZone = null) {
        output.WriteLine($"trophy-points: game db {Describe(gameConnection)}");
        var grants = new List<(long Character, string? StatPoints, string? SkillPoint, string NewStatPoints, string NewSkillPoint, string LastModified,
            string? CharacterSaved)>();
        string? mode = null;
        string? logGame = null;
        string? logServer = null;
        bool? committed = null;
        decimal? writtenAt = null;
        int number = 0;
        foreach (string line in System.IO.File.ReadLines(log)) {
            number++;
            JsonDocument document;
            try {
                document = JsonDocument.Parse(line);
            } catch (JsonException) {
                // A line cut short (the tool stopped in the middle of an append) or not JSON: not this tool's log as written.
                output.WriteLine($"trophy-points: {log}: truncated line {number}; nothing restored");
                return 1;
            }
            using JsonDocument parsed = document;
            JsonElement root = parsed.RootElement;
            switch (root.GetProperty("kind").GetString()) {
                case "header":
                    mode = Text(root, "mode");
                    logGame = Text(root, "gameDb");
                    logServer = Text(root, "serverUuid");
                    writtenAt = root.TryGetProperty("writtenAt", out JsonElement at) && at.ValueKind == JsonValueKind.Number ? at.GetDecimal() : null;
                    break;
                case "result":
                    committed = root.GetProperty("committed").GetBoolean() && committed != false;
                    break;
                case "grant":
                    grants.Add((root.GetProperty("character").GetInt64(), Text(root, "statPoints"), Text(root, "skillPoint"),
                        Text(root, "newStatPoints")!, Text(root, "newSkillPoint")!, Text(root, "lastModified")!, Text(root, "characterSaved")));
                    break;
            }
        }
        if (mode != "write" || committed == false || writtenAt == null) {
            string why = mode != "write" ? mode ?? "no header" : committed == false ? "not committed" : "no writtenAt in the header";
            output.WriteLine($"trophy-points: {log} is not the log of a committed write ({why}); nothing to restore");
            return 1;
        }

        using MySqlConnection connection = OpenGame(gameConnection, sessionZone);
        using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
        string server = ServerUuid(connection, transaction);
        if (logGame != Database(gameConnection) || logServer != server) {
            string where = $"game db {logGame ?? "(none)"} on mysql server {logServer ?? "(none)"}; this is {Database(gameConnection)} on {server}";
            if (!otherGameDb) {
                output.WriteLine($"trophy-points: the log was written on {where}; refused (--other-game-db restores it here anyway)");
                return 1;
            }
            output.WriteLine($"trophy-points: the log was written on {where}; --other-game-db given");
        }
        if (committed == null) {
            // Killed between the commit and the result line: the done flag says whether the write committed.
            decimal? flagAt = DoneAtEpoch(connection, transaction, write);
            if (flagAt == null || flagAt < writtenAt) {
                transaction.Rollback();
                string flag = flagAt == null ? "not in server-info" : "set before the log's write began";
                output.WriteLine($"trophy-points: {log} has no result line and {DoneKey} is {flag}; not committed, nothing to restore");
                return 1;
            }
            output.WriteLine($"trophy-points: {log} has no result line; {DoneKey} was set after its write began, so the write committed");
        }
        int restored = 0, differ = 0, played = 0;
        foreach ((long character, string? statPoints, string? skillPoint, string newStatPoints, string newSkillPoint, string lastModified, string? characterSaved) in grants) {
            if (SavedSince(connection, transaction, write, character, characterSaved)) {
                played++;
                continue;
            }
            int rows = write
                ? SetPoints(connection, transaction, character, newStatPoints, newSkillPoint, statPoints, skillPoint, lastModified)
                : MatchesPoints(connection, transaction, character, newStatPoints, newSkillPoint);
            if (rows == 1) {
                restored++;
            } else {
                differ++;
            }
        }
        bool clearFlag = differ == 0 && played == 0;
        if (write && clearFlag) {
            using MySqlCommand flag = connection.CreateCommand();
            flag.Transaction = transaction;
            flag.CommandText = "DELETE FROM `server-info` WHERE `Key` = @key";
            flag.Parameters.AddWithValue("@key", DoneKey);
            flag.ExecuteNonQuery();
        }
        if (write) {
            transaction.Commit();
        } else {
            transaction.Rollback();
        }
        output.WriteLine($"trophy-points: {grants.Count} logged grants, {restored} {(write ? "restored" : "to restore")}, {played} played since (left), {differ} changed since or gone (left); "
                         + $"{DoneKey} {(clearFlag ? write ? "removed" : "to remove" : "kept (a grant is left, so a new plan must not give it again)")}");
        if (!write) {
            output.WriteLine("trophy-points: dry run, nothing written (--write writes)");
        }
        return 0;
    }

    // Sets the two point columns where the row still holds the expected ones (JSON compared as values). lastModified
    // null lets the row's LastModified (ON UPDATE CURRENT_TIMESTAMP) move as for any write; a restore puts the logged one back.
    private static int SetPoints(MySqlConnection connection, MySqlTransaction transaction, long character, string? statPoints, string? skillPoint,
            string? newStatPoints, string? newSkillPoint, string? lastModified) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE `{ConfigTable}` SET `StatPoints` = CAST(@newStat AS JSON), `SkillPoint` = CAST(@newSkill AS JSON)"
                              + (lastModified == null ? "" : ", `LastModified` = @lastModified")
                              + $" WHERE {PointsMatch}";
        command.Parameters.AddWithValue("@character", character);
        command.Parameters.AddWithValue("@stat", (object?) statPoints ?? DBNull.Value);
        command.Parameters.AddWithValue("@skill", (object?) skillPoint ?? DBNull.Value);
        command.Parameters.AddWithValue("@newStat", (object?) newStatPoints ?? DBNull.Value);
        command.Parameters.AddWithValue("@newSkill", (object?) newSkillPoint ?? DBNull.Value);
        if (lastModified != null) {
            command.Parameters.AddWithValue("@lastModified", lastModified);
        }
        return command.ExecuteNonQuery();
    }

    private static int MatchesPoints(MySqlConnection connection, MySqlTransaction transaction, long character, string statPoints, string skillPoint) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT COUNT(*) FROM `{ConfigTable}` WHERE {PointsMatch}";
        command.Parameters.AddWithValue("@character", character);
        command.Parameters.AddWithValue("@stat", statPoints);
        command.Parameters.AddWithValue("@skill", skillPoint);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private const string PointsMatch = "`CharacterId` = @character AND `StatPoints` <=> CAST(@stat AS JSON) AND `SkillPoint` <=> CAST(@skill AS JSON)";

    private static string? DoneAt(MySqlConnection connection, MySqlTransaction transaction, bool forUpdate) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT DATE_FORMAT(`LastModified`, '%Y-%m-%d %H:%i:%s UTC') FROM `server-info` WHERE `Key` = @key" + (forUpdate ? " FOR UPDATE" : "");
        command.Parameters.AddWithValue("@key", DoneKey);
        return command.ExecuteScalar() as string;
    }

    // The flag's time as epoch seconds (LastModified holds UTC_TIMESTAMP, so counted from the epoch as UTC).
    private static decimal? DoneAtEpoch(MySqlConnection connection, MySqlTransaction transaction, bool forUpdate) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT TIMESTAMPDIFF(MICROSECOND, '1970-01-01 00:00:00', `LastModified`) / 1000000 FROM `server-info` WHERE `Key` = @key"
                              + (forUpdate ? " FOR UPDATE" : "");
        command.Parameters.AddWithValue("@key", DoneKey);
        object? value = command.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
    }

    // The game db in the game server's session zone (LocalTimeZoneInterceptor: its UTC offset now), so the config row's
    // LastModified the write moves (ON UPDATE CURRENT_TIMESTAMP) is in the zone the server's own writes use.
    private static MySqlConnection OpenGame(string gameConnection, string? sessionZone = null) {
        var connection = new MySqlConnection(gameConnection);
        connection.Open();
        using MySqlCommand zone = connection.CreateCommand();
        zone.CommandText = "SET time_zone = @zone";
        zone.Parameters.AddWithValue("@zone", sessionZone ?? LocalTimeZoneInterceptor.Offset(DateTime.UtcNow));
        zone.ExecuteNonQuery();
        return connection;
    }

    // The database's clock now, epoch seconds (UNIX_TIMESTAMP of NOW(6)).
    private static decimal Now(MySqlConnection connection, MySqlTransaction transaction) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT UNIX_TIMESTAMP(NOW(6))";
        return Convert.ToDecimal(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // Whether the character's row was saved after the write; locked with the write. Its LastModified is a datetime(6)
    // the database sets on every save (ON UPDATE CURRENT_TIMESTAMP(6)); the write logged it as stored, and any other
    // value now is a save since. Compared as stored, so no session zone (the server's or this tool's, or a DST change
    // between) reads into it. A grant line without it (none logged) counts as saved. A gone character is not saved
    // since: its config row no longer matches either, and it is counted as gone.
    private static bool SavedSince(MySqlConnection connection, MySqlTransaction transaction, bool forUpdate, long character, string? logged) {
        if (logged == null) {
            return true;
        }
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT NOT (`LastModified` <=> CAST(@logged AS DATETIME(6))) FROM `character` WHERE `Id` = @character" + (forUpdate ? " FOR UPDATE" : "");
        command.Parameters.AddWithValue("@character", character);
        command.Parameters.AddWithValue("@logged", logged);
        object? value = command.ExecuteScalar();
        return value is not (null or DBNull) && Convert.ToInt64(value, CultureInfo.InvariantCulture) == 1;
    }

    // The characters' LastModified as stored (a datetime(6), written out with every digit).
    private static Dictionary<long, string> ReadCharacterSaves(MySqlConnection connection, MySqlTransaction transaction, bool forUpdate, IEnumerable<long> characters) {
        var saves = new Dictionary<long, string>();
        foreach (long[] chunk in characters.Chunk(500)) {
            using MySqlCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            string[] names = chunk.Select((_, i) => $"@c{i}").ToArray();
            command.CommandText = "SELECT `Id`, DATE_FORMAT(`LastModified`, '%Y-%m-%d %H:%i:%s.%f') "
                                  + $"FROM `character` WHERE `Id` IN ({string.Join(", ", names)})" + (forUpdate ? " FOR UPDATE" : "");
            for (int i = 0; i < chunk.Length; i++) {
                command.Parameters.AddWithValue(names[i], chunk[i]);
            }
            using MySqlDataReader reader = command.ExecuteReader();
            while (reader.Read()) {
                saves[reader.GetInt64(0)] = reader.GetString(1);
            }
        }
        return saves;
    }

    private static List<StoredTrophy> ReadTrophies(MySqlConnection connection, MySqlTransaction transaction, bool forUpdate) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT `OwnerId`, `CurrentGrade`, `RewardGrade`, `Grades` FROM `achievement` WHERE `Id` = @id ORDER BY `OwnerId`"
                              + (forUpdate ? " FOR UPDATE" : "");
        command.Parameters.AddWithValue("@id", TrophyId);
        var trophies = new List<StoredTrophy>();
        using MySqlDataReader reader = command.ExecuteReader();
        while (reader.Read()) {
            Dictionary<int, long> grades = JsonSerializer.Deserialize<Dictionary<int, long>>(reader.GetString(3), PropertyBuilderExtensions.Options)
                                           ?? throw new InvalidDataException($"owner {reader.GetInt64(0)}: grades {reader.GetString(3)} are not an object");
            trophies.Add(new StoredTrophy(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), grades));
        }
        return trophies;
    }

    private static Dictionary<long, StoredConfig> ReadConfigs(MySqlConnection connection, MySqlTransaction transaction, bool forUpdate, IEnumerable<long> characters) {
        var configs = new Dictionary<long, StoredConfig>();
        foreach (long[] chunk in characters.Chunk(500)) {
            using MySqlCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            string[] names = chunk.Select((_, i) => $"@c{i}").ToArray();
            command.CommandText = "SELECT `CharacterId`, `StatPoints`, `SkillPoint`, DATE_FORMAT(`LastModified`, '%Y-%m-%d %H:%i:%s.%f') "
                                  + $"FROM `{ConfigTable}` WHERE `CharacterId` IN ({string.Join(", ", names)})" + (forUpdate ? " FOR UPDATE" : "");
            for (int i = 0; i < chunk.Length; i++) {
                command.Parameters.AddWithValue(names[i], chunk[i]);
            }
            using MySqlDataReader reader = command.ExecuteReader();
            while (reader.Read()) {
                configs[reader.GetInt64(0)] = new StoredConfig(reader.GetInt64(0), Nullable(reader, 1), Nullable(reader, 2), reader.GetString(3));
            }
        }
        return configs;
    }

    private static void WriteGrades(Utf8JsonWriter json, int[] grades) {
        json.WriteStartArray("grades");
        foreach (int grade in grades) {
            json.WriteNumberValue(grade);
        }
        json.WriteEndArray();
    }

    private static string? Nullable(MySqlDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

    private static string ServerUuid(MySqlConnection connection, MySqlTransaction transaction) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT @@server_uuid";
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "";
    }

    private static void WriteLine(TextWriter writer, Action<Utf8JsonWriter> write) {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer)) {
            json.WriteStartObject();
            write(json);
            json.WriteEndObject();
        }
        writer.Write(Encoding.UTF8.GetString(buffer.ToArray()));
        writer.Write('\n');
    }

    // The result line, fsynced. The log's directory is not fsynced (FORK.md: keep a copy of the log elsewhere).
    private static void AppendResult(string log, bool committed, int updated, string? error = null) {
        using var stream = new FileStream(log, FileMode.Append);
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)) {
            WriteLine(writer, json => {
                json.WriteString("kind", "result");
                json.WriteBoolean("committed", committed);
                json.WriteNumber("updated", updated);
                if (error != null) {
                    json.WriteString("error", error);
                }
            });
        }
        stream.Flush(true);
    }

    private static void TryRollback(MySqlTransaction transaction) {
        try {
            transaction.Rollback();
        } catch (Exception ex) when (ex is MySqlException or InvalidOperationException) {
            // The connection is gone; the server rolls the transaction back.
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // The options of a command, as item-values reads them: each valued name takes the next argument, each switch
    // stands alone; the other arguments are returned as positional. Null for an unknown option or a valued one
    // without its value.
    private static Dictionary<string, string?>? Options(string[] args, string[] valued, string[] switches, out List<string> positional) {
        var options = new Dictionary<string, string?>();
        positional = [];
        for (int i = 0; i < args.Length; i++) {
            if (valued.Contains(args[i])) {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)) {
                    return null;
                }
                options[args[i]] = args[++i];
            } else if (switches.Contains(args[i])) {
                options[args[i]] = null;
            } else if (args[i].StartsWith("--", StringComparison.Ordinal)) {
                return null;
            } else {
                positional.Add(args[i]);
            }
        }
        return options;
    }

    private static string Database(string connection) => new MySqlConnectionStringBuilder(connection).Database;

    private static string Describe(string connection) {
        var builder = new MySqlConnectionStringBuilder(connection);
        return $"{builder.Database} @ {builder.Server}:{builder.Port}";
    }
}
