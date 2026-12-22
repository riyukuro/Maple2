using System.Globalization;
using System.Xml.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

// The base stats of a character per job and level, built from the fork's own rules (ServerData/PlayerBaseStats.xml,
// embedded in the ingest) instead of the server pack's 13 userStat files. The rules and where each constant comes from
// (recorded, derived or the fork's choice) are in that file. Read when MS2_REBUILT_TABLES names userStat.
public static class PlayerBaseStats {
    public const string File = "ServerData/PlayerBaseStats.xml";
    // Up to this level a main stat grows by its gain, after it by its late gain.
    private const int GainLevels = 50;

    public static UserStatTable Table() => Build(XDocument.Parse(ReadFile()));

    public static string ReadFile() {
        using Stream stream = typeof(PlayerBaseStats).Assembly.GetManifestResourceStream(File)
                              ?? throw new FileNotFoundException($"{File} is not embedded in the ingest");
        using var text = new StreamReader(stream);
        return text.ReadToEnd();
    }

    public static UserStatTable Build(XDocument document) {
        XElement root = document.Root!;
        int levels = Int(root, "levels");
        XElement common = root.Element("common")!;
        XElement curveElement = root.Element("hpCurve")!;
        double hpBase = Number(curveElement, "base");
        double[] curve = Numbers(curveElement.Value);
        double[] hpRegen = Numbers(common.Attribute("hpRegen")!.Value);
        if (curve.Length != levels) {
            throw new InvalidDataException($"{File}: the hp curve has {curve.Length} levels, not {levels}");
        }

        var jobs = new Dictionary<JobCode, IReadOnlyDictionary<short, IReadOnlyDictionary<BasicAttribute, long>>>();
        foreach (XElement job in root.Elements("job")) {
            var code = (JobCode) Int(job, "code");
            if (!Enum.IsDefined(code) || code.ToString() != job.Attribute("name")?.Value) {
                throw new InvalidDataException($"{File}: job {(int) code} is not {job.Attribute("name")?.Value}");
            }
            if (job.Attribute("best") is { } best) {
                jobs.Add(code, Best(Numbers(best.Value).Select(other => jobs[(JobCode) (int) other]).ToArray(), levels));
                continue;
            }
            long[] strength = MainStat(job, "str", levels);
            long[] dexterity = MainStat(job, "dex", levels);
            long[] intelligence = MainStat(job, "int", levels);
            long[] luck = MainStat(job, "luk", levels);
            XElement hp = job.Element("hp")!;
            double factor = Number(hp, "factor");
            (int Level, double Value)[] offsets = hp.Elements("offset").Select(offset => (Int(offset, "level"), Number(offset, "value"))).ToArray();

            var rows = new Dictionary<short, IReadOnlyDictionary<BasicAttribute, long>>();
            for (int i = 0; i < levels; i++) {
                int level = i + 1;
                rows[(short) level] = new Dictionary<BasicAttribute, long> {
                    { BasicAttribute.Strength, strength[i] },
                    { BasicAttribute.Dexterity, dexterity[i] },
                    { BasicAttribute.Intelligence, intelligence[i] },
                    { BasicAttribute.Luck, luck[i] },
                    // The small term keeps a product that is whole in decimals from falling below it in binary.
                    { BasicAttribute.Health, (long) (hpBase + factor * curve[i] + Offset(offsets, level) + 1e-9) },
                    { BasicAttribute.HpRegen, (long) hpRegen[Math.Min(i, hpRegen.Length - 1)] },
                    { BasicAttribute.HpRegenInterval, Int(common, "hpRegenInterval") },
                    { BasicAttribute.Spirit, Int(common, "spirit") },
                    { BasicAttribute.SpRegen, Int(job, "spiritRegen") },
                    { BasicAttribute.SpRegenInterval, Int(job, "spiritRegenInterval") },
                    { BasicAttribute.Stamina, Int(common, "stamina") },
                    { BasicAttribute.StaminaRegen, Int(common, "staminaRegen") },
                    { BasicAttribute.StaminaRegenInterval, Int(common, "staminaRegenInterval") },
                    { BasicAttribute.AttackSpeed, Int(common, "attackSpeed") },
                    { BasicAttribute.MovementSpeed, Int(common, "movementSpeed") },
                    { BasicAttribute.Accuracy, Int(common, "accuracy") },
                    { BasicAttribute.Evasion, Int(job, "evasion") },
                    { BasicAttribute.CriticalRate, Int(job, "criticalRate") },
                    { BasicAttribute.CriticalDamage, Int(common, "criticalDamage") },
                    { BasicAttribute.CriticalEvasion, Int(common, "criticalEvasion") },
                    { BasicAttribute.Defense, level },
                    { BasicAttribute.JumpHeight, Int(common, "jumpHeight") },
                    // No base value; the Game server works attack and resistance out from the main stats (AttackStat).
                    { BasicAttribute.PerfectGuard, 0 },
                    { BasicAttribute.PhysicalAtk, 0 },
                    { BasicAttribute.MagicalAtk, 0 },
                    { BasicAttribute.PhysicalRes, 0 },
                    { BasicAttribute.MagicalRes, 0 },
                    { BasicAttribute.MinWeaponAtk, 0 },
                    { BasicAttribute.MaxWeaponAtk, 0 },
                    { BasicAttribute.Damage, 0 },
                    { BasicAttribute.Piercing, 0 },
                    { BasicAttribute.BonusAtk, 0 },
                    { BasicAttribute.PetBonusAtk, 0 },
                };
            }
            jobs.Add(code, rows);
        }
        return new UserStatTable(jobs);
    }

    // The best value any of the given jobs has at each level, so the job is in no stat weaker than one of them.
    private static Dictionary<short, IReadOnlyDictionary<BasicAttribute, long>> Best(
            IReadOnlyDictionary<short, IReadOnlyDictionary<BasicAttribute, long>>[] jobs, int levels) {
        var rows = new Dictionary<short, IReadOnlyDictionary<BasicAttribute, long>>();
        for (short level = 1; level <= levels; level++) {
            short at = level;
            rows[level] = jobs[0][level].Keys.ToDictionary(stat => stat, stat => {
                IEnumerable<long> values = jobs.Select(job => job[at][stat]);
                return IsInterval(stat) ? values.Min() : values.Max();
            });
        }
        return rows;
    }

    // A regen interval is a wait: shorter is better.
    public static bool IsInterval(BasicAttribute stat) =>
        stat is BasicAttribute.HpRegenInterval or BasicAttribute.SpRegenInterval or BasicAttribute.StaminaRegenInterval;

    // The sum runs in single precision on purpose: the recorded intelligence of the casters is one lower at levels 75, 80,
    // 85 and so on than exact fifths give, which is what adding 0.4f each level leads to.
    private static long[] MainStat(XElement job, string name, int levels) {
        var values = new long[levels];
        XElement[] rows = job.Elements(name).ToArray();
        if (rows.Length == 0) {
            throw new InvalidDataException($"{File}: job {job.Attribute("name")?.Value} has no {name}");
        }
        foreach (XElement row in rows) {
            float gain = (float) Number(row, "gain");
            float late = (float) Number(row, "late");
            float sum = (float) Number(row, "start");
            values[0] += (long) sum;
            for (int i = 1; i < levels; i++) {
                sum += i < GainLevels ? gain : late;
                values[i] += (long) sum;
            }
        }
        return values;
    }

    private static double Offset((int Level, double Value)[] offsets, int level) {
        if (offsets.Length == 0) {
            return 0;
        }
        if (level <= offsets[0].Level) {
            return offsets[0].Value;
        }
        for (int i = 1; i < offsets.Length; i++) {
            (int from, double start) = offsets[i - 1];
            (int to, double end) = offsets[i];
            if (level <= to) {
                return start + (end - start) * (level - from) / (to - from);
            }
        }
        return offsets[^1].Value;
    }

    private static double Number(XElement element, string name) => double.Parse(
        element.Attribute(name)?.Value ?? throw new InvalidDataException($"{File}: <{element.Name}> has no {name}"), CultureInfo.InvariantCulture);

    private static int Int(XElement element, string name) => checked((int) Number(element, name));

    private static double[] Numbers(string text) => text.Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries)
        .Select(part => double.Parse(part, CultureInfo.InvariantCulture)).ToArray();
}
