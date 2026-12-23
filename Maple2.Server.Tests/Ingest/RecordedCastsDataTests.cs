using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Ingest;

// The casts recorded clients sent the original server, through this server's timing checks (ConfigManager.CastTimingRefusal,
// SyncTimingRefusal, SkillHitBudget.TakePoint): every Skill packet of a file in its order and at its time, with the real
// skills, effects and motion keys of the data pack, the player's recorded attack speed and buffs. All of them are honest
// play, so a check that refuses one is wrong. The same casts are then sent over bad lines: held up by a fixed time, by a
// time that changes, and by stalls after which all that was held arrives at once.
// Not covered: the cooldown reduction of worn items (the original's packets name no such stat), item skills (their
// cooldown is another check) and what a slow line does to the client's own cooldowns.
// Needs MS2_RECORDED_CASTS (a folder with kms2.tsv for a KR pack, gms2.tsv for a NA one) and what the ingest takes
// (MS2_DATA_FOLDER, LOCALE, MS2_FEATURE_ENV, MS2_PLAYED_CLIENT_XML): Assert.Ignore without them, so CI runs none of it.
// MS2_RECORDED_CASTS_OUT: the folder the rows are written to.
[NonParallelizable]
public class RecordedCastsDataTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const long StartTick = 10_000_000;

    private sealed class Cast {
        public required SkillMetadata Skill;
        public required byte Motion;
        public required bool Refused; // by the original server
        public readonly SkillHitBudget Hits = new();
        public SkillMetadataMotionProperty MotionProperty => Skill.Data.Motions[Math.Min(Motion, Skill.Data.Motions.Length - 1)].MotionProperty;
    }

    private readonly Dictionary<(int, short), SkillMetadata> skills = new();
    private Dictionary<int, StoredSkillMetadata> stored = null!;
    private Dictionary<(int, short), AdditionalEffectMetadata> effects = null!;
    private Dictionary<string, AnimationMetadata> rigs = null!;
    private string set = "";
    private string[][] lines = null!;
    private CultureInfo culture = CultureInfo.InvariantCulture;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? folder = Environment.GetEnvironmentVariable("MS2_RECORDED_CASTS");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || string.IsNullOrEmpty(folder)) {
            Assert.Ignore("MS2_DATA_FOLDER or MS2_RECORDED_CASTS is not set");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        set = locale == "KR" ? "kms2" : "gms2";
        string recorded = Path.Combine(folder!, set + ".tsv");
        if (!System.IO.File.Exists(recorded)) {
            Assert.Ignore("no recorded casts for " + locale);
        }
        lines = System.IO.File.ReadLines(recorded).Select(line => line.Split('\t')).ToArray();

        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            string pack = Path.Combine(root!, "Xml.m2d");
            using var reader = new M2dReader(pack);
            using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (played != null && FeatureLevels.PlayedEnabled(played, locale, env, out int _) is { } enabled) {
                FeatureLocaleFilter.Features = enabled;
            }
            string? playedFile = played == null ? null : playedPath;
            stored = MappedRows.Get("en", pack, playedFile, language => new SkillMapper(reader, language, played)).ToDictionary(skill => skill.Id);
            effects = MappedRows.Get("en", pack, playedFile, _ => new AdditionalEffectMapper(reader, played))
                .GroupBy(effect => (effect.Id, effect.Level)).ToDictionary(group => group.Key, group => group.Last());
            rigs = MappedRows.Get("en", pack, null, _ => new AnimationMapper(reader)).Where(rig => rig.Model is "male" or "female").ToDictionary(rig => rig.Model);
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    [SetUp]
    public void ReadNumbersAsWritten() {
        culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    }

    [TearDown]
    public void RestoreCulture() => CultureInfo.CurrentCulture = culture;

    // The time a line of play waits on its way to the server, by the time it was sent.
    private static Func<long, long> Line(string name) {
        var random = new Random(1482);
        return name switch {
            "none" => _ => 0,
            "200 ms" => _ => 200,
            "500 ms" => _ => 500,
            "0 to 500 ms" => _ => random.Next(0, 501),
            // Every 20 s nothing gets through for the time named.
            "stalls of 1.5 s" => t => Math.Max(0, 1500 - t % 20_000),
            "stalls of 3 s" => t => Math.Max(0, 3000 - t % 20_000),
            "stalls of 5 s" => t => Math.Max(0, 5000 - t % 30_000),
            _ => throw new ArgumentOutOfRangeException(name),
        };
    }

    [TestCase("none")]
    [TestCase("200 ms")]
    [TestCase("500 ms")]
    [TestCase("0 to 500 ms")]
    [TestCase("stalls of 1.5 s")]
    [TestCase("stalls of 3 s")]
    [TestCase("stalls of 5 s")]
    public void HonestPlayIsNotRefused(string line) {
        Func<long, long> delay = Line(line);
        var refusals = new Dictionary<string, int>();
        var notes = new Dictionary<string, int>();
        var rows = new StringBuilder("file\tt\tkind\tskill\tlevel\tmotion\treason\tsinceLast\tticksSinceLast\tcooldown\tshown\tattackSpeed\n");
        void Note(string text, int n = 1) => notes[text] = notes.GetValueOrDefault(text) + n;

        var refusedByOriginal = new HashSet<(int, long)>();
        int file = 0;
        foreach (string[] f in lines) {
            if (f[0] == "F") file = int.Parse(f[1]);
            if (f[0] == "R") refusedByOriginal.Add((file, long.Parse(f[2])));
        }

        ConfigManager config = null!;
        FieldPlayer player = null!;
        var held = new Dictionary<long, Cast>();
        var buffs = new Dictionary<int, Buff>();
        var last = new Dictionary<int, (long Now, int Tick)>();
        long arrived = 0, attackSpeed = 100;
        int casts = 0, syncs = 0, points = 0, serverLead = 0;
        bool started = false;

        foreach (string[] f in lines) {
            if (f[0] == "F") {
                file = int.Parse(f[1]);
                Start();
                test.EnterMap(TestGameSession.Map(2000001));
                QuestConditionWiringTests.SetSkills(test);
                config = test.Session.Config;
                player = test.Session.Player;
                SetRig(player, "male");
                held.Clear();
                buffs.Clear();
                last.Clear();
                (arrived, attackSpeed, started) = (StartTick, 100, false);
                SetBuffs(player, buffs);
                SetSpeed(player, attackSpeed, StartTick);
                continue;
            }
            long sent = long.Parse(f[1]);
            // The packets of one connection arrive in their order.
            long now = f[0] is "C" ? Math.Max(arrived, StartTick + sent + delay(sent)) : Math.Max(arrived, StartTick + sent);
            arrived = now;
            FieldTick.SetValue(test.Session.Field, now);
            switch (f[0]) {
                case "E":
                    if (f[4] != "-1") SetRig(player, f[4] == "0" ? "male" : "female");
                    break;
                case "T":
                    // The server's first answer sets the client's ticks (ClockRate.Start).
                    if (!started) {
                        config.CastClock.Start(int.Parse(f[3]), now);
                        serverLead = unchecked(int.Parse(f[3]) - (int) now);
                        started = true;
                    }
                    break;
                case "A":
                    attackSpeed = long.Parse(f[3]);
                    SetSpeed(player, attackSpeed, now);
                    break;
                case "B":
                    ApplyBuff(player, buffs, f);
                    SetBuffs(player, buffs);
                    break;
                case "D": {
                    // A cooldown the original server ended or moved: the last cast no longer holds the next one.
                    int id = (int) (long.Parse(f[2]) & 0xffffffff), group = (int) (long.Parse(f[2]) >> 32), end = int.Parse(f[3]);
                    if (end == 0 || unchecked(end - (int) now - serverLead) <= 0) {
                        Forget(config, id, group);
                        Note("cooldown ended by the original server");
                    }
                    break;
                }
                case "W":
                    config.ResetSkillCooldowns();
                    break;
                case "C": {
                    var packet = new ByteReader(Convert.FromHexString(f[2]));
                    switch (packet.ReadByte()) {
                        case 0: {
                            long uid = packet.ReadLong();
                            int tick = packet.ReadInt(), id = packet.ReadInt();
                            short level = packet.ReadShort();
                            byte motion = packet.ReadByte();
                            if (Skill(id, level) is not { } skill) {
                                Note($"skill not in the data: {id} {level}");
                                break;
                            }
                            casts++;
                            held.TryGetValue(uid, out Cast? before);
                            bool later = SkillCastRules.LaterMotion(motion, id, before?.Skill.Id, before?.Motion ?? 0);
                            bool item = SkillCastRules.ConsumesItem(skill.Data.Consume.UseItem, skill.Property.MainType, false, skill.Data.Consume.TakesItem);
                            var cast = new Cast { Skill = skill, Motion = motion, Refused = refusedByOriginal.Contains((file, uid)) };
                            if (cast.Refused) {
                                Note("cast refused by the original server");
                                break;
                            }
                            if (config.CastTimingRefusal(skill, !item && !later, tick, now, out bool fast) is { } early) {
                                Refuse("cast", early, id, level, motion, tick);
                            }
                            if (fast) Note("fast clock");
                            cast.Hits.Open(now);
                            held[uid] = cast;
                            if (!later) {
                                config.SaveSkillCooldown(skill, now, tick);
                                config.SaveCastTime(skill, skill.Data.Motions[Math.Min(motion, skill.Data.Motions.Length - 1)].MotionProperty, tick, now);
                            } else if (skill.Data.Condition.CooldownTime > 0) {
                                Note($"later motion of a skill with a cooldown: {id}");
                            }
                            config.SaveCastMotion(cast.MotionProperty, id, tick, now);
                            last[id] = (now, tick);
                            break;
                        }
                        case 1 when packet.ReadByte() == 0: {
                            if (!held.TryGetValue(packet.ReadLong(), out Cast? cast)) break;
                            points++;
                            byte point = packet.ReadByte();
                            packet.Skip(24);
                            byte count = packet.ReadByte();
                            int iteration = packet.ReadInt();
                            SkillMetadataAttack[] attacks = cast.Skill.Data.Motions[Math.Min(cast.Motion, cast.Skill.Data.Motions.Length - 1)].Attacks;
                            if (point >= attacks.Length) {
                                Note($"no attack {point} in {cast.Skill.Id} {cast.Skill.Level}");
                                break;
                            }
                            bool taken = cast.Hits.TakePoint(point, iteration, cast.Skill.Property.ContinueSkill, count, now,
                                SkillHitRules.MaxAttacks(attacks[point].TargetCount, attacks[point].Arrow.NonTarget == SkillTargetType.Owner),
                                config.HeldInterval(cast.MotionProperty, 0), config.Lag, true);
                            if (!taken) {
                                Refuse("point", count > SkillHitRules.MaxAttacks(attacks[point].TargetCount, attacks[point].Arrow.NonTarget == SkillTargetType.Owner)
                                    ? "count" : cast.Hits.TooLate(now) ? "late" : iteration == 0 ? "again" : "iteration", cast.Skill.Id, cast.Skill.Level, cast.Motion, 0);
                            }
                            break;
                        }
                        case 3: {
                            if (!held.TryGetValue(packet.ReadLong(), out Cast? cast)) break;
                            syncs++;
                            int tick = packet.ReadInt();
                            bool unknown = config.LoopUnknown(cast.MotionProperty);
                            long interval = unknown ? 0 : config.HeldInterval(cast.MotionProperty, 0);
                            // Taken or not, as the handler does: a charged skill's first point comes after its loops.
                            cast.Hits.CountLoop(now, interval, cast.MotionProperty.LoopCount);
                            if (!SkillCastRules.SyncLoops(interval, cast.Skill.Property.ContinueSkill, unknown)) {
                                Refuse("sync", "no loop", cast.Skill.Id, cast.Skill.Level, cast.Motion, tick);
                                break;
                            }
                            if (config.SyncTimingRefusal(cast.Skill, !cast.Skill.Data.Consume.UseItem, tick, now, cast.Hits.SyncEarlyBy(now, interval)) is { } early) {
                                Refuse("sync", early, cast.Skill.Id, cast.Skill.Level, cast.Motion, tick);
                            } else {
                                cast.Hits.Sync(now, true, interval, earlyDrawn: true);
                                config.TakeSyncRechargeUse(cast.Skill, tick, now);
                            }
                            break;
                        }
                        case 4:
                            if (held.TryGetValue(packet.ReadLong(), out Cast? stopped)) config.ClearCastMotion(stopped.Skill.Id);
                            break;
                    }
                    test.TakeSent();
                    break;
                }
            }

            void Refuse(string kind, string reason, int id, short level, byte motion, int tick) {
                string key = $"{kind} {reason.Split(':')[0]}";
                refusals[key] = refusals.GetValueOrDefault(key) + 1;
                SkillMetadata skill = Skill(id, level)!;
                (long Now, int Tick)? before = last.TryGetValue(id, out (long, int) seen) ? seen : null;
                rows.Append($"{file}\t{f[1]}\t{kind}\t{id}\t{level}\t{motion}\t{reason}\t{now - before?.Now}\t{(tick == 0 ? null : unchecked(tick - before?.Tick))}\t")
                    .Append($"{skill.Data.Condition.CooldownTime}\t{skill.Data.Condition.CooldownShownInUi}\t{attackSpeed}\n");
            }
        }

        string summary = $"{set}, {line}: casts {casts}, points {points}, syncs {syncs}; refused: "
            + (refusals.Count == 0 ? "none" : string.Join(", ", refusals.OrderByDescending(entry => entry.Value).Select(entry => $"{entry.Key} {entry.Value}")))
            + "\n" + string.Join('\n', notes.OrderByDescending(note => note.Value).Take(30).Select(note => $"  {note.Value} {note.Key}"));
        TestContext.Out.WriteLine(summary);
        if (Environment.GetEnvironmentVariable("MS2_RECORDED_CASTS_OUT") is { Length: > 0 } output) {
            string name = $"recorded-casts-{set}-{line.Replace(' ', '-')}";
            System.IO.File.WriteAllText(Path.Combine(output, name + ".tsv"), rows.ToString());
            System.IO.File.WriteAllText(Path.Combine(output, name + ".txt"), summary);
        }
        Assert.That(casts, Is.GreaterThan(0));
        // A recharge use is counted from the arrival of the ones before, so after a stall longer than the lag budget one
        // may come early (GMS2: one cast). No cast is refused on its cooldown or in the last motion on any line.
        Assert.That(refusals.Where(entry => entry.Key.StartsWith("cast ") && !(entry.Key == "cast recharge" && line == "stalls of 5 s")), Is.Empty, summary);
    }

    // The same casts against the stuns the original server put on the player (PlayerControlRules.Refuses): from when to
    // when each ran by its ticks (or until it took it off), and the state the client last reported before the cast.
    [TestCase("none")]
    [TestCase("500 ms")]
    [TestCase("stalls of 1.5 s")]
    [TestCase("stalls of 3 s")]
    public void NoHonestCastIsRefusedForAStun(string line) {
        Func<long, long> delay = Line(line);
        int stuns = 0, casts = 0, during = 0, refused = 0, reported = 0;
        var gates = new Dictionary<string, int>();
        var rows = new StringBuilder();
        foreach (string[][] file in Files()) {
            string[]? first = file.FirstOrDefault(f => f[0] == "T");
            if (first == null) {
                continue;
            }
            int lead = unchecked(int.Parse(first[3]) - (int) long.Parse(first[1]));
            var held = new Dictionary<int, int>();
            var ran = new List<(int Id, int Stun, long Start, long End)>();
            foreach (string[] f in file.Where(f => f[0] == "B")) {
                int key = int.Parse(f[3]);
                long t = long.Parse(f[1]);
                if (held.Remove(key, out int index)) {
                    ran[index] = ran[index] with { End = Math.Min(ran[index].End, t) };
                }
                if (f[2] == "1" || f[8] == "0" || !effects.TryGetValue((int.Parse(f[5]), short.Parse(f[6])), out AdditionalEffectMetadata? effect) || effect.Property.Stun == 0) {
                    continue;
                }
                int start = unchecked((int) long.Parse(f[9])), end = unchecked((int) long.Parse(f[10]));
                held[key] = ran.Count;
                ran.Add((effect.Id, effect.Property.Stun, unchecked(start - lead), end > start ? unchecked(end - lead) : long.MaxValue));
            }
            stuns += ran.Count;
            long arrived = 0;
            int state = 0;
            var clock = new ClockRate(ClockRate.CastBoundMs, ClockRate.CastBackMs);
            clock.Start(int.Parse(first[3]), long.Parse(first[1]));
            foreach (string[] f in file) {
                if (f[0] == "M") {
                    state = int.Parse(f[4]);
                    if (state == (int) ActorState.Stun) reported++;
                }
                if (f[0] != "C" || !f[2].StartsWith("00")) {
                    continue;
                }
                casts++;
                long t = long.Parse(f[1]);
                long now = arrived = Math.Max(arrived, t + delay(t));
                byte[] sent = Convert.FromHexString(f[2]);
                int castTick = BitConverter.ToInt32(sent, 9);
                long heldUp = clock.HeldUp(castTick, now, SkillCastRules.HeldUpMs);
                clock.Add(castTick, now);
                SkillMetadata? skill = Skill(BitConverter.ToInt32(sent, 13), BitConverter.ToInt16(sent, 17));
                // Why the client-only gates stay a log (SkillGateWatch): counted, not asserted.
                foreach (string gate in skill == null ? [] : SkillGateWatch.Gates((ActorState) state, skill)) {
                    gates[gate] = gates.GetValueOrDefault(gate) + 1;
                }
                if (!ran.Any(stun => stun.Start <= now && stun.End > now)) {
                    continue;
                }
                during++;
                (int Id, int Stun, long Start, long End)[] on = ran.Where(stun => stun.Start <= now && stun.End > now).ToArray();
                long firstStart = on.Min(stun => stun.Start);
                bool lostBefore = ran.Any(stun => stun.End <= now && firstStart - stun.End <= PlayerControlRules.StunHeardMs);
                // A skill the data does not hold counts as one a stun stops.
                bool stops = skill == null || PlayerControlRules.StunStops(skill);
                PlayerControlRules.Held control = default;
                bool refuses = false;
                foreach ((int id, int stun, long start, long end) in on) {
                    control = new PlayerControlRules.Held(id, stun, 0, 0, 0, start, end);
                    refuses = PlayerControlRules.Refuses(control, stops, state == (int) ActorState.Stun && start == firstStart && !lostBefore, now, heldUp);
                    if (refuses) break;
                }
                if (refuses) refused++;
                rows.Append($"{(refuses ? "refused" : "taken")}\t{t}\t{f[2][..Math.Min(40, f[2].Length)]}\tstun {control.StunId} {control.Stun} held {now - control.StunTick} left {control.StunEndTick - now} state {state}\n");
            }
        }
        string summary = $"{set}, {line}: {stuns} stuns, {reported} syncs in the stun state, {casts} casts, {during} while a stun ran, {refused} refused; client-only gates met: "
            + (gates.Count == 0 ? "none" : string.Join(", ", gates.Select(gate => $"{gate.Key} {gate.Value}"))) + "\n";
        TestContext.Out.WriteLine(summary + rows);
        if (Environment.GetEnvironmentVariable("MS2_RECORDED_CASTS_OUT") is { Length: > 0 } output) {
            System.IO.File.WriteAllText(Path.Combine(output, $"recorded-stuns-{set}-{line.Replace(' ', '-')}.txt"), summary + rows);
        }
        Assert.That(refused, Is.Zero, summary + rows);
    }

    private IEnumerable<string[][]> Files() {
        var file = new List<string[]>();
        foreach (string[] f in lines) {
            if (f[0] == "F" && file.Count > 0) {
                yield return file.ToArray();
                file.Clear();
            }
            file.Add(f);
        }
        yield return file.ToArray();
    }

    private SkillMetadata? Skill(int id, short level) {
        if (skills.TryGetValue((id, level), out SkillMetadata? known)) {
            return known;
        }
        if (!stored.TryGetValue(id, out StoredSkillMetadata? skill) || !skill.Levels.TryGetValue(level, out SkillMetadataLevel? data)) {
            return null;
        }
        return skills[(id, level)] = new SkillMetadata(skill.Id, level, skill.Name, skill.Property, skill.State, data);
    }

    private void SetRig(FieldPlayer player, string model) =>
        typeof(AnimationManager).GetField(nameof(AnimationManager.RigMetadata), Any)!.SetValue(player.Animation, rigs[model]);

    private static void SetSpeed(FieldPlayer player, long total, long now) {
        Stat speed = player.Stats.Values[BasicAttribute.AttackSpeed];
        speed.AddTotal(total - speed.Total);
        ((RecentHighest) typeof(StatsManager).GetField("attackSpeed", Any)!.GetValue(player.Stats)!).Set(total, now);
    }

    private static void Forget(ConfigManager config, int skillId, int group) {
        var casts = (Dictionary<int, SkillCastRules.LastCast>) typeof(ConfigManager).GetField("lastCasts", Any)!.GetValue(config)!;
        foreach (int id in casts.Where(cast => cast.Key == skillId || group != 0 && cast.Value.GroupId == group).Select(cast => cast.Key).ToList()) {
            config.SetSkillCooldown(id);
        }
    }

    // The recorded buffs stand in the player's list as they are: nothing they do runs.
    private void ApplyBuff(FieldPlayer player, Dictionary<int, Buff> buffs, string[] f) {
        int mode = int.Parse(f[2]), key = int.Parse(f[3]);
        if (mode == 1) {
            if (buffs.Remove(key, out Buff? lost)) {
                NoteLost.Invoke(player.Buffs, [lost, lost.Enabled]);
            }
            return;
        }
        if (f[5] == "0" || !effects.TryGetValue((int.Parse(f[5]), short.Parse(f[6])), out AdditionalEffectMetadata? effect)) {
            return;
        }
        Buff buff = DisabledBuffTests.Held(effect, f[8] != "0", Math.Max(1, int.Parse(f[7])));
        typeof(Buff).GetProperty(nameof(Buff.Caster), Any)!.SetValue(buff, player);
        buffs[key] = buff;
    }

    private static readonly FieldInfo FieldTick = typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!;
    private static readonly MethodInfo NoteLost = typeof(BuffManager).GetMethod("NoteLost", Any)!;
    private static readonly FieldInfo Held = typeof(BuffManager).GetField("buffs", Any)!;

    private static void SetBuffs(FieldPlayer player, Dictionary<int, Buff> buffs) {
        var lists = (System.Collections.Concurrent.ConcurrentDictionary<int, List<Buff>>) Held.GetValue(player.Buffs)!;
        lists.Clear();
        foreach (IGrouping<int, Buff> group in buffs.Values.GroupBy(buff => buff.Id)) {
            lists[group.Key] = group.ToList();
        }
        typeof(BuffManager).GetMethod("InvalidateSums", Any)!.Invoke(player.Buffs, null);
        // The cooldown reduction buffs give as a stat (SpecialAttribute.ReduceCooldown).
        float rate = buffs.Values.Where(buff => buff.Enabled).Sum(buff => buff.Metadata.Status.SpecialRates.GetValueOrDefault(SpecialAttribute.ReduceCooldown) * buff.Stacks);
        Stat reduce = player.Stats.Values[SpecialAttribute.ReduceCooldown];
        reduce.AddTotal((long) (rate * 1000) - reduce.Total); // in thousandths (Stat.Multiplier)
    }
}
