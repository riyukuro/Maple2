using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.Ingest;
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
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Maple2.Tools.Collision;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Ingest;

// The hits recorded clients sent the original server, through the server's own skill handler: every Skill packet of a
// recorded client in its order, with the real skills, magic paths and npcs (body, kind) of the data pack, the player where its
// last position sync put it and each npc where the original server last had it. A hit the original took and this server
// refuses is written with its reason and the numbers that tell the cause. The field has no map collision, so a line of
// sight refuses nothing here.
// Needs MS2_RECORDED_HITS (a folder with kms2.tsv for a KR pack, gms2.tsv for a NA one) and what the ingest takes
// (MS2_DATA_FOLDER, LOCALE, MS2_FEATURE_ENV, MS2_PLAYED_CLIENT_XML): Assert.Ignore without them, so CI runs none of it.
// MS2_RECORDED_HITS_OUT: the folder the rows are written to.
[NonParallelizable]
public class RecordedHitsDataTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const long StartTick = 10_000_000;

    private static readonly FieldInfo Tick = typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!;
    private static readonly FieldInfo SyncTick = typeof(FieldPlayer).GetField("<StateSyncTrackingTick>k__BackingField", Any)!;
    private static readonly FieldInfo HitLog = typeof(ConfigManager).GetField(nameof(ConfigManager.HitLog), Any)!;
    private static readonly FieldInfo NpcObjectId = typeof(Actor<Npc>).GetField("<ObjectId>k__BackingField", Any)!;

    private sealed class Lines : ILogEventSink {
        public readonly List<LogEvent> Events = [];
        public void Emit(LogEvent line) => Events.Add(line);
    }

    private sealed class Seen {
        public required FieldNpc Npc;
        public required int NpcId;
        public required int Pet;
        public Vector3 Position;
        public int State;
        public long Told; // when the recorded data last gave its place
    }

    private readonly Dictionary<(int, short), SkillMetadata> skills = new();
    private Dictionary<int, StoredSkillMetadata> stored = null!;
    private Dictionary<int, NpcMetadata> npcs = null!;
    private MagicPathTable paths = null!;
    private string set = "";
    private string recordedHits = "";

    private readonly Lines log = new();
    private SkillHandler handler = null!;
    private readonly Dictionary<int, Seen> seen = new();
    private readonly Dictionary<string, int> notes = new();
    private readonly Dictionary<string, int> wire = new(); // target packets by the form the client wrote and what the data says of the attack
    private long now;
    private CultureInfo culture = CultureInfo.InvariantCulture;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? folder = Environment.GetEnvironmentVariable("MS2_RECORDED_HITS");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || string.IsNullOrEmpty(folder)) {
            Assert.Ignore("MS2_DATA_FOLDER or MS2_RECORDED_HITS is not set");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        set = locale == "KR" ? "kms2" : "gms2";
        recordedHits = Path.Combine(folder!, set + ".tsv");
        if (!System.IO.File.Exists(recordedHits)) {
            Assert.Ignore("no recorded hits for " + locale);
        }

        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (played != null && FeatureLevels.PlayedEnabled(played, locale, env, out int _) is { } enabled) {
                FeatureLocaleFilter.Features = enabled;
            }
            string? playedFile = played == null ? null : playedPath;
            stored = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), playedFile, language => new SkillMapper(reader, language, played))
                .ToDictionary(skill => skill.Id);
            npcs = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), playedFile, language => new NpcMapper(reader, language, played))
                .ToDictionary(npc => npc.Id);
            XmlDocument? client = ClientListedRows.PlayedTableForLocale(played, "magicpath.xml", Sanitizer.SanitizeMagicPath);
            paths = TableMapper.MagicPaths(reader.GetString(reader.GetEntry("table/magicpath.xml")), client, PackTables.Locale, out _);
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

    [Test]
    public void TheServerTakesTheHitsTheOriginalTook() {
        notes.Clear();
        handler = null!;
        string[] lines = System.IO.File.ReadAllLines(recordedHits);
        // What the original server paid of each target packet, by cast and tag.
        var paid = new Dictionary<(int, long, long), Dictionary<int, long>>();
        int file = 0;
        foreach (string line in lines) {
            string[] f = line.Split('\t');
            if (f[0] == "F") {
                file = int.Parse(f[1]);
            } else if (f[0] == "D") {
                var key = (file, long.Parse(f[3]), long.Parse(f[2])); // the attack's uid is written before the cast's
                if (!paid.TryGetValue(key, out Dictionary<int, long>? amounts)) {
                    paid[key] = amounts = new Dictionary<int, long>();
                }
                foreach (string hit in f[5].Split(',', StringSplitOptions.RemoveEmptyEntries)) {
                    string[] part = hit.Split(':');
                    amounts[int.Parse(part[0])] = amounts.GetValueOrDefault(int.Parse(part[0])) + long.Parse(part[1]);
                }
            } else if (f[0] == "C" && f[2].StartsWith("00")) {
                var use = new ByteReader(Convert.FromHexString(f[2]), 13);
                LoadSkill(use.ReadInt(), use.ReadShort());
            }
        }

        var rows = new StringBuilder("file\tt\tskill\tlevel\tmotion\tpoint\tkind\tnpc\tobject\tordinal\tcount\treason\tpaid\tsinceCast\tcastFacing\tfacing\tplayerFacing\t"
            + "forward\tside\tup\townerOff\tradius\theight\tbox\tnpcFacing\trange\tstate\tpet\tpathId\n");
        wire.Clear();
        int hits = 0, refused = 0, refusedPaid = 0;
        file = 0;
        foreach (string line in lines) {
            string[] f = line.Split('\t');
            if (f[0] == "F") {
                file = int.Parse(f[1]);
                continue;
            }
            now = StartTick + long.Parse(f[1]);
            if (f[0] == "E") {
                Enter(f.Length > 3 ? int.Parse(f[3]) : 900);
                continue;
            }
            if (handler == null!) {
                continue;
            }
            Tick.SetValue(Field, now);
            if (Follow(f)) {
                continue;
            }
            switch (f[0]) {
                case "C":
                    byte[] packet = Convert.FromHexString(f[2]);
                    if (packet[0] == 1 && packet[1] == 1) {
                        Target(packet, (uid, tag) => paid.GetValueOrDefault((file, uid, tag)), $"{file}\t{f[1]}", rows, ref hits, ref refused, ref refusedPaid);
                    } else {
                        Send(packet);
                    }
                    test.TakeSent();
                    break;
            }
        }

        string summary = $"{set}: hits {hits}, refused {refused}, of them paid by the original {refusedPaid}\n"
            + string.Join('\n', notes.OrderByDescending(note => note.Value).Take(60).Select(note => $"  {note.Value} {note.Key}"));
        TestContext.Out.WriteLine(summary);
        if (Environment.GetEnvironmentVariable("MS2_RECORDED_HITS_OUT") is { Length: > 0 } output) {
            System.IO.File.WriteAllText(Path.Combine(output, $"recorded-hits-{set}.tsv"), rows.ToString());
            System.IO.File.WriteAllText(Path.Combine(output, $"recorded-hits-{set}.txt"), summary);
            System.IO.File.WriteAllLines(Path.Combine(output, $"recorded-hits-{set}-wire.tsv"), wire.OrderBy(entry => entry.Key).Select(entry => $"{entry.Value}\t{entry.Key}"));
        }
        Assert.That(hits, Is.GreaterThan(0));
        // What is left in the GMS2 set: 11 hits for nothing on objects the recorded data never added, and 2 on targets that moved.
        Assert.That(refusedPaid, Is.LessThanOrEqualTo(set == "kms2" ? 0 : 13), summary);
        Assert.That(refused, Is.LessThanOrEqualTo(set == "kms2" ? 0 : 196), summary);
    }

    // Where the recorded data puts the player and the npcs; false for a line of another kind.
    private bool Follow(string[] f) {
        switch (f[0]) {
            case "M":
                test.Session.Player.Position = At(f, 2);
                test.Session.Player.Rotation = new Vector3(0, 0, float.Parse(f[5]));
                SyncTick.SetValue(test.Session.Player, now);
                return true;
            case "N":
                Add(int.Parse(f[2]), int.Parse(f[3]), At(f, 4), float.Parse(f[7]), int.Parse(f[8]));
                return true;
            case "P":
                if (seen.TryGetValue(int.Parse(f[2]), out Seen? moved)) {
                    moved.Npc.Position = moved.Position = At(f, 3);
                    moved.State = int.Parse(f[6]);
                    moved.Npc.Rotation = new Vector3(0, 0, float.Parse(f[7]));
                    moved.Npc.TrackPlace(now);
                    moved.Told = now;
                }
                return true;
            case "K":
                if (seen.TryGetValue(int.Parse(f[2]), out Seen? dead)) {
                    SetDead(dead.Npc);
                }
                return true;
            case "X":
                Field.Mobs.Remove(int.Parse(f[2]), out _);
                seen.Remove(int.Parse(f[2]));
                return true;
            default:
                return false;
        }
    }

    private void LoadSkill(int id, short level) {
        if (stored.TryGetValue(id, out StoredSkillMetadata? skill) && skill.Levels.TryGetValue(level, out SkillMetadataLevel? data)) {
            skills[(id, level)] = new SkillMetadata(skill.Id, level, skill.Name, skill.Property, skill.State, data);
        }
    }

    // The areas the server searches itself: each region a recorded player's skill placed, with the npcs the original
    // server's region damage named, and whether this server's search (FieldSkill.Fire) finds them there. An npc stands
    // where the original server last had it; it may have walked on since, so the place it had next counts too.
    [Test]
    public void TheServersRegionsReachTheNpcsTheOriginalsReached() {
        notes.Clear();
        handler = null!;
        string[][] lines = System.IO.File.ReadLines(recordedHits).Select(line => line.Split('\t')).ToArray();
        var next = new Dictionary<int, Dictionary<int, string[]>>(); // by the line of a region's damage: where each npc is told next
        var later = new Dictionary<int, string[]>();
        for (int i = lines.Length - 1; i >= 0; i--) {
            string[] f = lines[i];
            switch (f[0]) {
                case "F" or "E":
                    later.Clear();
                    break;
                case "P":
                    later[int.Parse(f[2])] = f;
                    break;
                case "R" when f[6] != "":
                    next[i] = f[6].Split(';').Select(hit => int.Parse(hit.Split(':')[0])).Distinct().Where(later.ContainsKey).ToDictionary(id => id, id => later[id]);
                    break;
                case "G":
                    LoadSkill(int.Parse(f[4]), short.Parse(f[5]));
                    break;
            }
        }

        var rows = new StringBuilder("file\tt\tskill\tlevel\tpoint\tmotions\tnpc\tobject\tamount\treason\tlast\tnext\tturned\tyaw0\tcapsule\tforward\tside\tup\tyaw\tage\tpoints\tbox\tscale\tnpcFacing\tstate\trange\tbounce\tnamed\n");
        var regions = new Dictionary<int, (int Skill, short Level, float Yaw, Vector3[] Points)>();
        int file = 0, hits = 0, missed = 0, missedPaid = 0, wrong = 0, searches = 0, extra = 0, extraCapsule = 0;
        for (int i = 0; i < lines.Length; i++) {
            string[] f = lines[i];
            if (f[0] == "F") {
                file = int.Parse(f[1]);
                regions.Clear();
                continue;
            }
            now = StartTick + long.Parse(f[1]);
            if (f[0] == "E") {
                Enter(f.Length > 3 ? int.Parse(f[3]) : 900);
                continue;
            }
            if (handler == null!) {
                continue;
            }
            Tick.SetValue(Field, now);
            if (Follow(f)) {
                continue;
            }
            if (f[0] == "G") {
                regions[int.Parse(f[2])] = (int.Parse(f[4]), short.Parse(f[5]), float.Parse(f[6]),
                    f[7].Split(';', StringSplitOptions.RemoveEmptyEntries).Select(point => At(point.Split(','), 0)).ToArray());
                continue;
            }
            if (f[0] != "R" || !regions.TryGetValue(int.Parse(f[4]), out (int Skill, short Level, float Yaw, Vector3[] Points) region)) {
                continue;
            }
            if (!skills.TryGetValue((region.Skill, region.Level), out SkillMetadata? skill)) {
                Note($"region skill not in the data: {region.Skill} {region.Level}");
                continue;
            }
            int point = int.Parse(f[5]);
            SkillMetadataAttack? attack = skill.Data.Motions.FirstOrDefault(motion => motion.Attacks.Length > point)?.Attacks[point];
            if (attack == null) {
                Note($"no attack {point}: {region.Skill} {region.Level}");
                continue;
            }

            FieldPlayer player = test.Session.Player;
            Prism[] prisms = region.Points.Select(at => attack.GetRegionPrism(at, region.Yaw)).ToArray();
            Prism[] turned = region.Points.Select(at => attack.Range.GetPrism(at, region.Yaw, attack.Range.ApplyTarget)).ToArray();
            Prism[] north = region.Points.Select(at => attack.GetRegionPrism(at, 0)).ToArray();
            string[] named = f[6].Split(';', StringSplitOptions.RemoveEmptyEntries);
            HashSet<int> ids = named.Select(hit => int.Parse(hit.Split(':')[0])).ToHashSet();
            HashSet<int> found = Field.GetTargets(player, prisms, attack.Range, int.MaxValue).Select(actor => actor.ObjectId).ToHashSet();
            searches++;
            if (ids.Count < attack.TargetCount && !BounceChain.PicksAround(attack.Arrow.BounceType)) {
                extra += found.Count(id => id != player.ObjectId && !ids.Contains(id));
                extraCapsule += seen.Count(entry => !ids.Contains(entry.Key) && !entry.Value.Npc.IsDead && Field.Mobs.ContainsKey(entry.Key)
                    && prisms.Any(prism => prism.Intersects(entry.Value.Npc.Shape)));
            }
            foreach (string hit in named) {
                string[] part = hit.Split(':');
                int id = int.Parse(part[0]);
                if (id == player.ObjectId) {
                    continue;
                }
                hits++;
                if (!seen.TryGetValue(id, out Seen? target)) {
                    missed++;
                    rows.Append($"{file}\t{f[1]}\t{region.Skill}\t{region.Level}\t{point}\t{skill.Data.Motions.Length}\t\t{id}\t{part[2]}\tNoActor\n");
                    continue;
                }
                FieldNpc npc = target.Npc;
                bool last = prisms.Any(prism => prism.Intersects(npc.HitShape)), then = false;
                bool capsule = prisms.Any(prism => prism.Intersects(npc.Shape));
                bool ahead = turned.Any(prism => prism.Intersects(npc.HitShape)), noYaw = north.Any(prism => prism.Intersects(npc.HitShape));
                (Vector3 place, Vector3 facing) = (npc.Position, npc.Rotation);
                if (!last && next[i].TryGetValue(id, out string[]? told)) {
                    npc.Position = At(told, 3);
                    npc.Rotation = new Vector3(0, 0, float.Parse(told[7]));
                    then = prisms.Any(prism => prism.Intersects(npc.HitShape));
                    (npc.Position, npc.Rotation) = (place, facing);
                }
                if (found.Contains(id)) {
                    continue;
                }
                missed++;
                if (part[2] != "0") {
                    missedPaid++;
                }
                Vector3 nearest = region.Points.MinBy(at => Vector3.DistanceSquared(at, place));
                float turn = region.Yaw * MathF.PI / 180;
                Vector3 off = place - nearest;
                SkillMetadataRange range = attack.Range;
                // The recorded buffs are not replayed, so a range that wants one on its target (KMS2 10400152) finds none.
                string reason = last ? npc.IsDead ? "Dead" : range.Select is { BuffId: not 0 } ? "Buff" : "Kind" : then ? "Moved" : "Outside";
                if (reason is not ("Moved" or "Buff")) {
                    wrong++;
                }
                rows.Append($"{file}\t{f[1]}\t{region.Skill}\t{region.Level}\t{point}\t{skill.Data.Motions.Length}\t{target.NpcId}\t{id}\t{part[2]}\t{reason}\t{last}\t{then}\t{ahead}\t{noYaw}\t{capsule}\t")
                    .Append($"{off.X * MathF.Sin(turn) - off.Y * MathF.Cos(turn):0}\t{off.X * MathF.Cos(turn) + off.Y * MathF.Sin(turn):0}\t{off.Z:0}\t{region.Yaw:0.#}\t{now - target.Told}\t{region.Points.Length}\t")
                    .Append($"{npc.Value.Metadata.Property.Collision?.Dimensions}\t{npc.Value.Metadata.Model.Scale}\t{facing.Z:0.#}\t{target.State}\t")
                    .Append($"{range.Type} d{range.Distance} w{range.Width}/{range.EndWidth} h{range.Height} a{range.RangeAdd} o{range.RangeOffset} z{range.RotateZDegree} t{range.ApplyTarget} n{attack.TargetCount}\t{attack.Arrow.BounceType}\t{named.Length}\n");
            }
        }

        string summary = $"{set}: region hits {hits} in {searches} searches, not found {missed}, of them with an amount {missedPaid}; npcs found the original did not name: {extra}, on their capsules {extraCapsule}\n"
            + string.Join('\n', notes.OrderByDescending(note => note.Value).Take(40).Select(note => $"  {note.Value} {note.Key}"));
        TestContext.Out.WriteLine(summary);
        if (Environment.GetEnvironmentVariable("MS2_RECORDED_HITS_OUT") is { Length: > 0 } output) {
            System.IO.File.WriteAllText(Path.Combine(output, $"recorded-regions-{set}.tsv"), rows.ToString());
            System.IO.File.WriteAllText(Path.Combine(output, $"recorded-regions-{set}.txt"), summary);
        }
        Assert.That(hits, Is.GreaterThan(0));
        // What is left in the GMS2 set: 76 hits on two dummies in the first 3 ms they stood there (their box is 1000 under
        // the ground and no region hits them later), and npcs on the move or within a unit of the area's edge.
        Assert.That(wrong, Is.LessThanOrEqualTo(set == "kms2" ? 0 : 130), summary);
        Assert.That(missed, Is.LessThanOrEqualTo(set == "kms2" ? 4 : 639), summary);
    }

    private static Vector3 At(string[] f, int i) => new(float.Parse(f[i]), float.Parse(f[i + 1]), float.Parse(f[i + 2]));

    private void Note(string text) => notes[text] = notes.GetValueOrDefault(text) + 1;

    private static void SetDead(FieldNpc npc) {
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.IsDead), Any)!.SetValue(npc, true);
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.IsCorpse), Any)!.SetValue(npc, true);
    }

    // A new field with the recorded object id.
    private void Enter(int self) {
        Start();
        test.EnterMap(TestGameSession.Map(2000001) with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true) });
        void SetField(string name, object value) => typeof(FieldManager).GetField(name, Any)!.SetValue(Field, value);
        SetField("<Navigation>k__BackingField", TriggerHallGameTests.FlatNavigation());
        SetField("<Mobs>k__BackingField", new ConcurrentDictionary<int, FieldNpc>());
        SetField("<Npcs>k__BackingField", new ConcurrentDictionary<int, FieldNpc>());
        SetField("<Pets>k__BackingField", new ConcurrentDictionary<int, FieldPet>());
        SetField("fieldBreakables", new ConcurrentDictionary<string, FieldBreakable>());
        SetField("<FieldInstance>k__BackingField", new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        SetField("<NpcMetadata>k__BackingField", QuestConditionWiringTests.NpcTable());
        QuestConditionWiringTests.SetSkills(test, skills.Values.ToArray());
        test.SetTable(paths);
        FieldPlayer player = test.Session.Player;
        typeof(Actor<Player>).GetField("Logger", Any)!.SetValue(player, Log.ForContext<Player>());
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(player, self == 0 ? 900 : self);
        foreach (BasicAttribute attribute in new[] { BasicAttribute.Health, BasicAttribute.Spirit, BasicAttribute.Stamina }) {
            player.Stats.Values[attribute].AddTotal(1_000_000_000);
            player.Stats.Values[attribute].Current = player.Stats.Values[attribute].Total;
        }
        foreach (string name in new[] { "StepLog", "RegionLog", "SightLog", "PointLog" }) {
            typeof(ConfigManager).GetField(name, Any)!.SetValue(test.Session.Config, new LogGate());
        }
        handler = new SkillHandler { SkillMetadata = Field.SkillMetadata, TableMetadata = null! };
        for (Type? type = typeof(SkillHandler); type != null; type = type.BaseType) {
            type.GetField("Logger", Any | BindingFlags.DeclaredOnly)?.SetValue(handler,
                new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(log).CreateLogger());
        }
        seen.Clear();
        test.TakeSent();
    }

    private void Add(int objectId, int npcId, Vector3 position, float yaw, int pet) {
        if (!npcs.TryGetValue(npcId, out NpcMetadata? metadata)) {
            Note($"npc {npcId} not in the data");
            return;
        }
        FieldNpc? npc = Field.SpawnNpc(metadata with { Model = metadata.Model with { Name = "test_model" } }, new Vector3(0, -100, 0), new Vector3(0, 0, yaw), disableAi: true);
        if (npc == null) {
            Note($"npc {npcId} not spawned");
            return;
        }
        ConcurrentDictionary<int, FieldNpc> pool = Field.Mobs.TryRemove(npc.ObjectId, out _) ? Field.Mobs : Field.Npcs;
        Field.Npcs.TryRemove(npc.ObjectId, out _);
        NpcObjectId.SetValue(npc, objectId);
        pool[objectId] = npc;
        npc.Position = position;
        npc.Stats.Values[BasicAttribute.Health].AddTotal(1_000_000_000_000_000);
        npc.Stats.Values[BasicAttribute.Health].Current = npc.Stats.Values[BasicAttribute.Health].Total;
        seen[objectId] = new Seen { Npc = npc, NpcId = npcId, Pet = pet, Position = position, Told = now };
    }

    // A Skill packet that is no target packet. A use carries the server's tick; when the cast's own check refuses it (gear,
    // level, costs), which is not looked at here, the cast is opened as the handler opens a taken one.
    private void Send(byte[] packet) {
        if (packet[0] == 0) {
            BitConverter.TryWriteBytes(packet.AsSpan(9), (int) now);
        }
        log.Events.Clear();
        Handle(packet);
        if (packet[0] != 0) {
            foreach (LogEvent line in log.Events) {
                Note($"packet {packet[0]} {(packet[0] == 1 ? packet[1] : 0)}: {line.MessageTemplate.Text[..Math.Min(70, line.MessageTemplate.Text.Length)]}");
            }
            return;
        }
        var reader = new ByteReader(packet, 1);
        long uid = reader.ReadLong();
        if (test.Session.Player.ActiveSkills.Get(uid) != null) {
            Note("cast taken");
            return;
        }
        int tick = reader.ReadInt(), id = reader.ReadInt();
        short level = reader.ReadShort();
        byte motion = reader.ReadByte();
        Vector3 position = reader.Read<Vector3>(), direction = reader.Read<Vector3>(), rotation = reader.Read<Vector3>();
        SkillRecord? record = test.Session.Player.CastSkill(id, level, uid, tick, position, direction, rotation, reader.ReadFloat(), motion);
        if (record == null) {
            Note($"cast of a skill not in the data: {id} {level}");
            return;
        }
        Note("cast opened by the test");
        record.SentPosition = record.Position;
        if (SkillHitRules.CastTooFar(record.Position, test.Session.Player.Position, test.Session.Player.SinceStateSync)) {
            Note("cast position too far");
            record.Position = test.Session.Player.Position;
        }
        record.CastPosition = record.Position;
        record.Hits.Open(now);
        record.Hits.FlightMs = SkillHitRules.CastFlightMs(record.Metadata, paths.Entries);
        test.Session.Player.ActiveSkills.Add(record, now, SkillHitRules.CastKeepMs(record.Metadata, paths.Entries));
    }

    private void Handle(byte[] packet) {
        try {
            handler.Handle(test.Session, new ByteReader(packet, 0));
        } catch (Exception e) {
            Exception inner = e.InnerException ?? e;
            string at = inner.StackTrace?.Split('\n').FirstOrDefault(line => line.Contains("Maple2.Server.Game"))?.Trim() ?? "";
            Note($"exception {packet[0]}: {inner.GetType().Name} {at[..Math.Min(110, at.Length)]}");
        }
    }

    private void Target(byte[] packet, Func<long, long, Dictionary<int, long>?> paidOf, string at, StringBuilder rows, ref int hits, ref int refused, ref int refusedPaid) {
        var reader = new ByteReader(packet, 2);
        long uid = reader.ReadLong(), tag = reader.ReadLong();
        Vector3 impact = reader.Read<Vector3>(), owner = reader.Read<Vector3>(), direction = reader.Read<Vector3>();
        byte point = reader.ReadByte(), count = reader.ReadByte();
        reader.ReadInt();
        var named = new List<(int Id, byte Ordinal)>();
        for (int i = 0; i < count; i++) {
            named.Add((reader.ReadInt(), reader.ReadByte()));
        }
        foreach ((int id, _) in named) {
            if (seen.TryGetValue(id, out Seen? target)) {
                target.Npc.Position = target.Position; // a push of the server's own hit before is not a recorded one
            }
        }
        SkillRecord? record = test.Session.Player.ActiveSkills.Find(uid, now);
        record?.Targets.Clear();
        HitLog.SetValue(test.Session.Config, new LogGate());
        log.Events.Clear();
        Handle(packet);

        string reason = "";
        foreach (LogEvent line in log.Events) {
            string text = line.MessageTemplate.Text;
            if (text.StartsWith("Target packet hits skipped")) {
                reason = line.Properties["Reason"].ToString();
            } else if (text.StartsWith("Target packet dropped") && record != null) {
                paths.Entries.TryGetValue(record.Attack.MagicPathId, out IReadOnlyList<MagicPath>? own);
                reason = record.Hits.MagicTooLate(now) ? "PacketLate"
                    : SkillHitRules.ImpactRefused(impact, record.CastPosition, test.Session.Player.Position, record.Attack, own) ? "PacketImpact" : "PacketTag";
            } else if (text.StartsWith("Invalid Attack-Target")) {
                reason = "NoCast";
            } else if (text.StartsWith("Attack target dropped")) {
                reason = "Cancelled";
            } else if (text.StartsWith("Invalid AttackPoint")) {
                reason = "NoAttackPoint";
            }
        }

        if (record != null && count > 0) {
            // The client's arrow writer sends the axis it flies along, its region writer (0, 0, facing).
            string form = direction.X != 0 || direction.Y != 0 ? "arrow" : "region";
            SkillMetadataAttack attack = record.Attack;
            paths.Entries.TryGetValue(attack.MagicPathId, out IReadOnlyList<MagicPath>? moves);
            string key = $"{form}\tm{attack.AttackMethodType}\t{(attack.MagicPathId != 0 ? "path" : "-")}\tn{(int) attack.Arrow.NonTarget}\t{attack.Arrow.BounceType}{attack.Arrow.BounceCount}\tc{attack.Arrow.Collision}\tv{SkillHitRules.Velocity(moves)}\tcube{(attack.CubeMagicPathId != 0 ? 1 : 0)}\t{record.SkillId}/{record.MotionPoint}/{point}";
            wire[key] = wire.GetValueOrDefault(key) + 1;
        }
        Dictionary<int, long>? amounts = paidOf(uid, tag);
        Vector3 player = test.Session.Player.Position;
        foreach ((int id, byte ordinal) in named) {
            hits++;
            if (record != null && record.Targets.ContainsKey(id)) {
                continue;
            }
            refused++;
            bool wasPaid = amounts != null && amounts.ContainsKey(id);
            if (wasPaid) {
                refusedPaid++;
            }
            seen.TryGetValue(id, out Seen? target);
            string own = reason == "" ? "None" : reason;
            string kind = record == null ? "?" : record.Attack.AttackMethodType == 1 ? "arrow" : "region";
            SkillMetadataRange? range = record?.Attack.Range;
            // The target seen from where the packet's search stood: ahead, to the side and up of it.
            float turn = direction.Z * MathF.PI / 180;
            Vector3 centre = kind == "arrow" ? owner : SkillHitRules.RegionCentre(owner, player);
            Vector3 off = (target?.Position ?? centre) - centre;
            float forward = off.X * MathF.Sin(turn) - off.Y * MathF.Cos(turn), side = off.X * MathF.Cos(turn) + off.Y * MathF.Sin(turn);
            NpcMetadataCapsule? body = target?.Npc.Value.Metadata.Property.Capsule;
            string size = range == null ? "" : $"{range.Type} d{range.Distance} w{range.Width}/{range.EndWidth} h{range.Height} a{range.RangeAdd} o{range.RangeOffset} z{range.RotateZDegree} t{range.ApplyTarget} n{record!.Attack.TargetCount}";
            rows.Append($"{at}\t{record?.SkillId}\t{record?.Level}\t{record?.MotionPoint}\t{point}\t{kind}\t{target?.NpcId}\t{id}\t{ordinal}\t{count}\t{own}\t")
                .Append(wasPaid ? amounts![id] : -1)
                .Append($"\t{now - record?.ServerTick}\t{record?.Rotation.Z:0.#}\t{direction.Z:0.#}\t{test.Session.Player.Rotation.Z:0.#}\t{forward:0}\t{side:0}\t{off.Z:0}\t{Vector3.Distance(owner, player):0}\t")
                .Append($"{body?.Radius}\t{body?.Height}\t{target?.Npc.Value.Metadata.Property.Collision?.Dimensions}\t{target?.Npc.Rotation.Z:0.#}\t{size}\t{target?.State}{(target?.Npc.IsDead == true ? " dead" : "")}\t{target?.Pet}\t{record?.Attack.MagicPathId}\n");
        }
    }
}
