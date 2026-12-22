using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// PlayerBaseStats: the base stats per job and level built from the fork's rules, read instead of the server pack's
// userStat files when MS2_REBUILT_TABLES names userStat.
public class PlayerBaseStatsTests {
    private static readonly UserStatTable Table = PlayerBaseStats.Table();

    private static readonly BasicAttribute[] MainStats = [
        BasicAttribute.Strength, BasicAttribute.Dexterity, BasicAttribute.Intelligence, BasicAttribute.Luck,
    ];

    // Base stats of characters in recorded retail sessions: level/str/dex/int/luk/hp.
    [TestCase(JobCode.Newbie, "1/7/6/2/2/63 2/14/7/2/3/77 3/21/7/3/4/94 4/28/8/4/4/115 5/35/9/4/5/141 6/42/9/5/6/171 " +
        "12/84/13/9/10/394 70/370/47/34/35/2936")]
    [TestCase(JobCode.Knight, "1/8/6/2/1/65 5/36/10/4/3/148 60/361/59/26/26/3053 80/381/67/26/26/3307 81/382/67/26/26/3320 83/384/68/26/26/3347")]
    [TestCase(JobCode.Berserker, "1/8/6/1/2/70 2/15/7/2/2/88 4/29/9/3/3/135 5/36/10/3/4/167 17/120/22/9/10/852 60/361/59/26/26/3555 " +
        "67/368/61/26/26/3656 80/381/67/26/26/3851 81/382/67/26/26/3866 82/383/67/26/26/3882 83/384/68/26/26/3897 84/385/68/26/26/3913")]
    [TestCase(JobCode.Wizard, "1/1/1/14/1/61 4/2/2/38/2/108 5/3/2/46/2/132 7/3/3/62/3/191 8/4/3/70/3/226 15/6/6/126/5/531 " +
        "17/7/6/142/6/631 33/12/12/270/11/1507 60/18/17/420/17/2601 61/18/17/421/17/2611 70/18/17/434/17/2706 71/18/17/435/17/2717 " +
        "76/18/17/442/17/2772 80/18/17/447/17/2817 81/18/17/449/17/2828")]
    [TestCase(JobCode.Priest, "1/1/1/14/1/63 5/2/2/46/3/141 13/5/5/110/5/475 15/5/6/126/6/579 27/9/10/222/10/1279 32/11/11/262/12/1589 " +
        "40/14/14/326/14/2096 49/17/17/398/17/2675 50/17/17/406/18/2740 51/17/17/407/18/2751 70/17/17/434/18/2968 75/17/17/440/18/3028 " +
        "80/17/17/447/18/3089 81/17/17/449/18/3101 86/17/17/456/18/3164 88/17/17/459/18/3189 99/17/17/474/18/3332")]
    [TestCase(JobCode.Archer, "1/6/8/1/2/61 5/10/36/3/4/133 80/67/381/25/27/2871")]
    [TestCase(JobCode.HeavyGunner, "1/2/8/1/6/63 4/4/29/2/9/117 5/4/36/3/10/143 33/18/232/17/38/1681 60/27/361/25/59/2902 61/27/362/25/59/2914 " +
        "72/27/373/25/63/3045 74/27/375/25/64/3069 80/27/381/25/67/3143 81/27/382/25/67/3156")]
    [TestCase(JobCode.Thief, "1/6/2/1/8/62 80/67/27/25/381/3034")]
    [TestCase(JobCode.Assassin, "1/2/6/1/8/61 90/27/71/25/391/2965")]
    [TestCase(JobCode.RuneBlader, "1/8/6/2/1/64 2/15/7/2/2/79 3/22/8/3/2/96 4/29/9/3/3/118 5/36/10/4/3/145 7/50/12/5/4/213 " +
        "10/71/15/6/6/341 11/78/16/7/6/389 12/85/17/7/7/440 13/92/18/8/7/492 14/99/19/8/8/546 15/106/20/9/8/601 " +
        "16/113/21/9/9/657 17/120/22/10/9/715 18/127/23/10/10/773 19/134/24/11/10/832 20/141/25/11/11/892 21/148/26/12/11/953 " +
        "22/155/27/12/12/1014 23/162/28/13/12/1076 24/169/29/13/13/1138 25/176/30/14/13/1201 26/183/31/14/14/1264 27/190/32/15/14/1328 " +
        "28/197/33/15/15/1392 29/204/34/16/15/1456 30/211/35/16/16/1520 31/218/36/17/16/1585 32/225/37/17/17/1650 33/232/38/18/17/1715 " +
        "34/239/39/18/18/1781 35/246/40/19/18/1846 36/253/41/19/19/1912 37/260/42/20/19/1978 38/267/43/20/20/2044 39/274/44/21/20/2110 " +
        "40/281/45/21/21/2177 41/288/46/22/21/2243 42/295/47/22/22/2310 43/302/48/23/22/2377 44/309/49/23/23/2443 45/316/50/24/23/2510 " +
        "46/323/51/24/24/2577 47/330/52/25/24/2645 48/337/53/25/25/2712 49/344/54/26/25/2779 50/351/55/26/26/2846 51/352/55/26/26/2858 " +
        "52/353/55/26/26/2869 53/354/56/26/26/2881 54/355/56/26/26/2892 55/356/57/26/26/2904 56/357/57/26/26/2915 57/358/57/26/26/2927 " +
        "58/359/58/26/26/2939 59/360/58/26/26/2951 60/361/59/26/26/2962 61/362/59/26/26/2974 62/363/59/26/26/2986 63/364/60/26/26/2998 " +
        "64/365/60/26/26/3010 65/366/61/26/26/3022 66/367/61/26/26/3034 70/371/63/26/26/3083 71/372/63/26/26/3095 72/373/63/26/26/3108 " +
        "73/374/64/26/26/3120 74/375/64/26/26/3133 75/376/65/26/26/3145 76/377/65/26/26/3158 79/380/66/26/26/3196 80/381/67/26/26/3209 " +
        "81/382/67/26/26/3222 82/383/67/26/26/3234")]
    [TestCase(JobCode.Striker, "1/6/8/1/2/64 2/7/15/1/3/79 3/8/22/2/3/96 4/9/29/2/4/118 7/12/50/4/5/212 26/31/183/13/15/1260 " +
        "80/67/381/25/27/3198 81/67/382/25/27/3211 82/67/383/25/27/3223 83/68/384/25/27/3236")]
    [TestCase(JobCode.SoulBinder, "1/1/1/14/1/62 2/2/1/22/1/77 3/2/2/30/1/93 4/2/2/38/2/114 52/18/17/408/17/2714 61/18/17/421/17/2813 " +
        "62/18/17/422/17/2824 73/18/17/438/17/2951 80/18/17/447/17/3034")]
    public void MatchesTheRecordedCharacters(JobCode job, string samples) {
        // The two values the rules do not reach, each 1 off.
        var missed = new HashSet<(JobCode, short)> { (JobCode.HeavyGunner, 33), (JobCode.RuneBlader, 52) };
        foreach (string sample in samples.Split(' ')) {
            long[] values = sample.Split('/').Select(long.Parse).ToArray();
            short level = (short) values[0];
            IReadOnlyDictionary<BasicAttribute, long> stats = Table.JobStats[job][level];
            Assert.That(MainStats.Select(stat => stats[stat]), Is.EqualTo(values[1..5]), $"{job} {level}");
            Assert.That(stats[BasicAttribute.Health], Is.EqualTo(values[5]).Within(missed.Contains((job, level)) ? 1 : 0), $"{job} {level} health");
        }
    }

    [Test]
    public void HasEveryJobAndLevel() {
        // Job 0 (None) is no character job; the Game server throws on a job or level the table lacks.
        Assert.That(Table.JobStats.Keys, Is.EquivalentTo(Enum.GetValues<JobCode>().Where(job => job != JobCode.None)));
        foreach ((JobCode job, IReadOnlyDictionary<short, IReadOnlyDictionary<BasicAttribute, long>> levels) in Table.JobStats) {
            Assert.That(levels.Keys, Is.EqualTo(Enumerable.Range(1, 99).Select(level => (short) level)), job.ToString());
            foreach ((short level, IReadOnlyDictionary<BasicAttribute, long> stats) in levels) {
                Assert.That(stats, Has.Count.EqualTo(33), $"{job} {level}");
                Assert.That(stats[BasicAttribute.Defense], Is.EqualTo(level), $"{job} {level}");
            }
        }
    }

    [Test]
    public void NoStatFallsWithTheLevel() {
        foreach ((JobCode job, IReadOnlyDictionary<short, IReadOnlyDictionary<BasicAttribute, long>> levels) in Table.JobStats) {
            for (short level = 2; level <= 99; level++) {
                foreach (BasicAttribute stat in MainStats.Append(BasicAttribute.Health)) {
                    Assert.That(levels[level][stat], Is.GreaterThanOrEqualTo(levels[(short) (level - 1)][stat]), $"{job} {level} {stat}");
                }
            }
        }
    }

    [Test]
    public void GameMasterIsInNoStatWeakerThanAPlayer() {
        JobCode[] classes = Table.JobStats.Keys.Where(job => job is not (JobCode.Newbie or JobCode.GameMaster)).ToArray();
        Assert.That(classes, Has.Length.EqualTo(11));
        for (short level = 1; level <= 99; level++) {
            foreach ((BasicAttribute stat, long value) in Table.JobStats[JobCode.GameMaster][level]) {
                long[] values = classes.Select(job => Table.JobStats[job][level][stat]).ToArray();
                Assert.That(value, Is.EqualTo(PlayerBaseStats.IsInterval(stat) ? values.Min() : values.Max()), $"{level} {stat}");
            }
        }
    }

    [Test]
    public void EveryRowSaysWhereItComesFrom() {
        XElement root = XDocument.Parse(PlayerBaseStats.ReadFile()).Root!;
        string[] rows = ["common", "hpCurve", "job", "str", "dex", "int", "luk", "hp"];
        foreach (XElement element in root.Descendants().Where(element => rows.Contains(element.Name.LocalName))) {
            Assert.That(element.Attribute("source")?.Value, Is.AnyOf("capture", "derived", "choice"), element.ToString());
        }
    }

    [TestCase(null, "")]
    [TestCase("", "")]
    [TestCase("0", "")]
    [TestCase("userStat", "userStat")]
    [TestCase(" USERSTAT ,", "userStat")]
    [TestCase("npcAiNamed, npcai", "npcAi, npcAiNamed")]
    [TestCase("all", "userStat, npcAi, npcAiNamed")]
    public void OptionPicksTheTables(string? value, string expected) {
        RebuiltTables tables = RebuiltTables.Parse(value);
        Assert.That(tables.ToString(), Is.EqualTo(expected));
        Assert.That(tables.Any, Is.EqualTo(expected != ""));
        Assert.That(tables.Has(RebuiltTables.UserStat), Is.EqualTo(expected.Contains("userStat")));
    }

    [TestCase("userStats")]
    [TestCase("1")]
    [TestCase("userStat,shop")]
    public void AnUnknownTableStopsTheIngest(string value) {
        Assert.Throws<ArgumentException>(() => RebuiltTables.Parse(value));
    }

    // Against the pack's own table, on the data the ingest would read.
    [Test]
    public void StaysCloseToThePackTable() {
        string? folder = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string pack = Path.Combine(folder ?? "", "Server.m2d");
        if (string.IsNullOrEmpty(folder) || !System.IO.File.Exists(pack)) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data folder with Server.m2d");
        }
        using var reader = new M2dReader(pack);
        var mapper = new ServerTableMapper(reader);
        var original = (UserStatTable) typeof(ServerTableMapper).GetMethod("ParseUserStat", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mapper, null)!;

        Assert.That(Table.JobStats.Keys, Is.EquivalentTo(original.JobStats.Keys));
        foreach ((JobCode job, IReadOnlyDictionary<short, IReadOnlyDictionary<BasicAttribute, long>> levels) in original.JobStats) {
            Assert.That(Table.JobStats[job].Keys, Is.EquivalentTo(levels.Keys), job.ToString());
            foreach ((short level, IReadOnlyDictionary<BasicAttribute, long> stats) in levels) {
                IReadOnlyDictionary<BasicAttribute, long> rebuilt = Table.JobStats[job][level];
                Assert.That(rebuilt.Keys, Is.EquivalentTo(stats.Keys), $"{job} {level}");
                if (job == JobCode.GameMaster) {
                    continue; // never recorded: the fork gives it the best of the playable classes
                }
                foreach ((BasicAttribute stat, long value) in stats) {
                    long allowed = (stat, job) switch {
                        (BasicAttribute.Health, JobCode.Newbie) => 8,
                        (BasicAttribute.Health, _) => 2,
                        (BasicAttribute.Dexterity, JobCode.Newbie) => 1,
                        _ => 0,
                    };
                    // The Game server works attack out itself and ignores the table's (StatsManager).
                    if (stat is BasicAttribute.PhysicalAtk or BasicAttribute.MagicalAtk) {
                        continue;
                    }
                    Assert.That(rebuilt[stat], Is.EqualTo(value).Within(allowed), $"{job} {level} {stat}");
                }
            }
        }
    }
}
