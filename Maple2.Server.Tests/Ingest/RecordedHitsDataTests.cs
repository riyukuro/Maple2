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
using Maple2.File.Flat;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Manager.Items;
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
// sight refuses nothing here. The caster holds the weapons the recorded one wore, so the casts go through the server's cast
// check too; with no such row, ones that fit the skill, and the item, ride and field the cast asks for. A cast that is
// refused is counted with its reason, and opened all the same so that its hits are looked at. An exception of the handler
// fails the test.
// Needs MS2_RECORDED_HITS (a folder with kms2.tsv for a KR pack, gms2.tsv for a NA one) and what the ingest takes
// (MS2_DATA_FOLDER, LOCALE, MS2_FEATURE_ENV, MS2_PLAYED_CLIENT_XML): Assert.Ignore without them, so CI runs none of it.
// MS2_RECORDED_HITS_OUT: the folder the rows are written to.
[NonParallelizable]
public class RecordedHitsDataTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const long StartTick = 10_000_000;

    private static readonly FieldInfo Tick = typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!;
    private static readonly FieldInfo SyncTick = typeof(FieldPlayer).GetField("<StateSyncTrackingTick>k__BackingField", Any)!;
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
    private WeaponActionTable weaponActions = null!;
    private readonly Dictionary<int, bool> handItems = new(); // the recorded hand items, true for a skin
    private (int Right, int Left)? hands; // the items the recorded player holds (0: none), null when the data does not say
    private readonly Dictionary<string, int> exceptions = new();
    private int casts, castsTaken;
    private readonly Dictionary<string, int> castsRefused = new(); // by what refused them
    private readonly StringBuilder castRows = new();
    private ILogger logger = Log.Logger;
    private string set = "";
    private string recordedHits = "";

    private readonly Lines log = new();
    private SkillHandler handler = null!;
    private readonly Dictionary<int, Seen> seen = new();
    private readonly Dictionary<string, int> notes = new();
    private readonly Dictionary<string, int> wire = new(); // target packets by the form the client wrote and what the data says of the attack
    private long now;
    private int map;
    private int entry; // counts the field entries of all files
    private readonly Dictionary<int, FieldAccelerationStructure?> colliders = new(); // of the recorded maps
    private readonly StringBuilder arrowRows = new();
    // Each declared arrow: when its attack point came, its place among the linked ones, and its last packet's point.
    private readonly Dictionary<long, (long Declared, int Link, long Last, Vector3 Point)> arrows = new();
    // The arrows' packets in their order, for the lines of ArrowSteps: a declaration has no speed. Declared: when the
    // arrow's attack point came. Reach: how far from its last point the paths' reach still lets the current one be.
    // Flight and Shot: what the handler gives the check. Any other packet of the client has Uid 0, for the silences.
    private sealed record ArrowPacket(int Entry, long T, long Uid, long Declared, Vector3 Last, Vector3 Current, float Velocity, float Reach,
        SkillHitBudget.ArrowFlight? Flight, SkillHitBudget.ArrowShot Shot);
    private readonly List<ArrowPacket> arrowPackets = new();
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
            weaponActions = TableMapper.ReadWeaponAction(played?.Files.FirstOrDefault(entry => entry.Name.Equals("table/weaponaction.xml", StringComparison.OrdinalIgnoreCase)) is { } row
                ? played.GetXmlDocument(row) : reader.GetXmlDocument(reader.GetEntry("table/weaponaction.xml")));
            HashSet<int> worn = System.IO.File.ReadLines(recordedHits).Where(line => line.StartsWith("W\t"))
                .SelectMany(line => line.Split('\t').Skip(2)).SelectMany(Ids).ToHashSet();
            foreach (var item in new Maple2.File.Parser.ItemParser(reader, "en").Parse()) {
                if (worn.Contains(item.Id)) {
                    handItems[item.Id] = item.Data.property.skin;
                }
            }
            paths = TableMapper.MagicPaths(reader.GetString(reader.GetEntry("table/magicpath.xml")), client, PackTables.Locale, out _);
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    [SetUp]
    public void ReadNumbersAsWritten() {
        culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        logger = Log.Logger;
        Log.Logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(log).CreateLogger();
    }

    [TearDown]
    public void RestoreCulture() {
        CultureInfo.CurrentCulture = culture;
        Log.Logger = logger;
    }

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
        arrowRows.Clear();
        arrowPackets.Clear();
        arrowRows.Append("file\tt\tmap\tskill\tlevel\tmotion\tpoint\tvelocity\tdistance\tnoTargetMove\tlife\tdelay\ttrace\tcurve\tfixed\tbounce\tcount\tnonTarget\tray\tguide\tlink\thits\tstep\t"
            + "sinceDeclared\tsinceLast\tmoved\tgap\tlastFromCast\tlastFromOwner\tcurrentFromCast\tcurrentFromOwner\treach\twall\tgapWall\tstartWall\tsinceCast\tlast\tcurrent\tcast\towner\n");
        int hits = 0, refused = 0, refusedPaid = 0;
        (casts, castsTaken, hands) = (0, 0, null);
        castsRefused.Clear();
        exceptions.Clear();
        castRows.Clear().Append("file\tt\tskill\tlevel\tmotion\tright\tleft\treason\n");
        file = 0;
        foreach (string line in lines) {
            string[] f = line.Split('\t');
            if (f[0] == "F") {
                file = int.Parse(f[1]);
                hands = null;
                continue;
            }
            now = StartTick + long.Parse(f[1]);
            if (f[0] == "E") {
                map = int.Parse(f[2]);
                Enter(f.Length > 3 ? int.Parse(f[3]) : 900);
                entry++;
                arrows.Clear();
                typeof(FieldManager).GetField("<AccelerationStructure>k__BackingField", Any)!.SetValue(Field, Colliders(map));
                continue;
            }
            if (handler == null!) {
                continue;
            }
            Tick.SetValue(Field, now);
            if (f[0] is "C" or "M") {
                arrowPackets.Add(new ArrowPacket(entry, now, 0, now, default, default, 0, 0, null, default));
            }
            if (Follow(f)) {
                continue;
            }
            switch (f[0]) {
                case "C":
                    byte[] packet = Convert.FromHexString(f[2]);
                    if (packet[0] == 1 && packet[1] == 0) {
                        Declared(packet);
                    }
                    if (packet[0] == 1 && packet[1] == 1) {
                        Target(packet, (uid, tag) => paid.GetValueOrDefault((file, uid, tag)), $"{file}\t{f[1]}", rows, ref hits, ref refused, ref refusedPaid);
                    } else {
                        Send(packet, $"{file}\t{f[1]}");
                    }
                    test.TakeSent();
                    break;
            }
        }

        string arrowLines = ArrowSteps(out int honestCut, out int forged, out int forgedCut);
        string castLines = $"casts {casts}, taken {castsTaken}, refused {castsRefused.Values.Sum()}\n"
            + string.Concat(castsRefused.OrderByDescending(cause => cause.Value).Select(cause => $"  {cause.Value} {cause.Key}\n"));
        string summary = $"{set}: hits {hits}, refused {refused}, of them paid by the original {refusedPaid}\n{ExceptionLines()}{castLines}{arrowLines}"
            + string.Join('\n', notes.OrderByDescending(note => note.Value).Take(60).Select(note => $"  {note.Value} {note.Key}"));
        TestContext.Out.WriteLine(summary);
        if (Environment.GetEnvironmentVariable("MS2_RECORDED_HITS_OUT") is { Length: > 0 } output) {
            System.IO.File.WriteAllText(Path.Combine(output, $"recorded-hits-{set}.tsv"), rows.ToString());
            System.IO.File.WriteAllText(Path.Combine(output, $"recorded-hits-{set}.txt"), summary);
            System.IO.File.WriteAllText(Path.Combine(output, $"recorded-arrows-{set}.tsv"), arrowRows.ToString());
            System.IO.File.WriteAllText(Path.Combine(output, $"recorded-hits-{set}-casts.tsv"), castRows.ToString());
            System.IO.File.WriteAllLines(Path.Combine(output, $"recorded-hits-{set}-wire.tsv"), wire.OrderBy(entry => entry.Key).Select(entry => $"{entry.Value}\t{entry.Key}"));
        }
        Assert.That(hits, Is.GreaterThan(0));
        Assert.That(exceptions, Is.Empty, summary);
        Assert.That(casts, Is.GreaterThan(0));
        // The two in the KMS2 set are casts of 10400091, which wants the buff of 10400081 on its caster: the original server
        // had put it on 0.6 s and 11.8 s before, but this data has no buffs.
        Assert.That(castsRefused.Values.Sum(), Is.LessThanOrEqualTo(set == "kms2" ? 2 : 0), summary);
        Assert.That(honestCut, Is.EqualTo(0), summary);
        Assert.That(forgedCut, Is.GreaterThan(forged / 2), summary);
        // What is left in the GMS2 set: 11 hits for nothing on objects the recorded data never added, and 2 on targets that moved.
        Assert.That(refusedPaid, Is.LessThanOrEqualTo(set == "kms2" ? 0 : 13), summary);
        Assert.That(refused, Is.LessThanOrEqualTo(set == "kms2" ? 0 : 196), summary);
    }

    // The map's box colliders, as the ingest stores them; null when the pack has no such map. Without the trigger meshes,
    // ropes and ladders: whether the map's triggers showed them then is not known.
    private FieldAccelerationStructure? Colliders(int id) {
        if (colliders.TryGetValue(id, out FieldAccelerationStructure? known)) {
            return known;
        }
        string pack = Path.Combine(Environment.GetEnvironmentVariable("MS2_DATA_FOLDER")!, "Resource/Exported.m2d");
        if (!System.IO.File.Exists(pack) || !MapPropertyDataTests.Load().Maps.TryGetValue(id, out MapMetadata? metadata)) {
            Note($"no colliders of map {id}");
            return colliders[id] = null;
        }
        string exported = PlayedXBlocks.ExportedPath(pack, PlayedXBlocks.Path(Environment.GetEnvironmentVariable(PlayedXBlocks.Option)));
        List<IMapEntity>? entities = null;
        ExportedXBlocks.Parser(exported).ParseMap(metadata.XBlock, parsed => entities = parsed.ToList());
        if (entities == null) {
            Note($"no colliders of map {id}");
            return colliders[id] = null;
        }
        return colliders[id] = MapDataMapper.Colliders(entities.Where(entity => entity is not (IMS2Vibrate { Enabled: true } or IMS2TriggerMesh or IMS2TriggerRope or IMS2TriggerLadder)).ToList());
    }

    // The arrows an attack point packet declares.
    private void Declared(byte[] packet) {
        Vector3 place = new ByteReader(packet, 2 + 8 + 1).Read<Vector3>();
        var reader = new ByteReader(packet, 2 + 8 + 1 + 24);
        byte count = reader.ReadByte();
        reader.ReadInt();
        foreach (List<TargetRecord> tags in SkillHandler.ReadPointTags(reader, count, byte.MaxValue)!) {
            for (int i = 0; i < tags.Count; i++) {
                if (arrows.TryAdd(tags[i].Uid, (now, i, 0, default))) {
                    Vector3? target = seen.TryGetValue(tags[i].TargetId, out Seen? aimed) ? aimed.Position : null;
                    arrowPackets.Add(new ArrowPacket(entry, now, tags[i].Uid, now, default, default, 0, 0, null, new SkillHitBudget.ArrowShot(now, place, test.Session.Player.Position, target, i)));
                }
            }
        }
    }

    // The arrow steps again as a worse line or a slower PC would have brought them, each with how many the check cuts.
    // The runs were taken at the client, so their times have no link in them; packets keep their order, as TCP does.
    // The forged lines let every arrow reach the far edge of its paths' reach in the step it is told with, once with a
    // session's whole lag allowance at each field entry and once with none left; the counts are the second's.
    private string ArrowSteps(out int cut, out int forged, out int forgedCut) {
        var random = new Random(1);
        var lines = new (string Name, Func<long, long> Delay, long Frame, bool Forged)[] {
            ("as recorded", _ => 0, 0, false),
            ("200 ms", _ => 200, 0, false),
            ("500 ms", _ => 500, 0, false),
            ("0-500 ms", _ => random.Next(501), 0, false),
            ("stalls of 1.5 s every 20 s", t => Math.Max(0, 1500 - t % 20_000), 0, false),
            ("stalls of 3 s every 20 s", t => Math.Max(0, 3000 - t % 20_000), 0, false),
            ("stalls of 5 s every 30 s", t => Math.Max(0, 5000 - t % 30_000), 0, false),
            ("every packet of a second at once", t => 1000 - t % 1000, 0, false),
            ("frames of 0.1 s", _ => 0, 100, false),
            ("frames of 0.5 s", _ => 0, 500, false),
            ("frames of 0.5 s, 0-500 ms", _ => random.Next(501), 500, false),
            ("frames of 1 s, stalls of 1.5 s", t => Math.Max(0, 1500 - t % 20_000), 1000, false),
            ("frames of 2 s", _ => 0, 2000, false),
            ("0-300 ms, a stall of 0.5-4 s every 10 s", t => random.Next(301) + Math.Max(0, 500 + t / 10_000 * 700 % 3500 - t % 10_000), 0, false),
            ("forged", _ => 0, 0, true),
            ("forged, no lag allowance left", _ => 0, 0, true),
            ("forged start, no lag allowance left", _ => 0, 0, true),
        };
        var text = new StringBuilder();
        cut = forged = forgedCut = 0;
        foreach ((string name, Func<long, long> delay, long frame, bool far) in lines) {
            int steps = 0, over = 0, lost = 0, at = -1;
            long arrival = 0;
            float worst = 0;
            SkillHitBudget budget = null!;
            ArrowLag lag = null!;
            SendGap gap = null!;
            long own = 0;
            foreach (ArrowPacket packet in frame > 0 ? InFrames(frame) : arrowPackets) {
                if (packet.Entry != at) {
                    (at, arrival, budget, lag) = (packet.Entry, 0, new SkillHitBudget(), new ArrowLag());
                    gap = new SendGap();
                }
                arrival = Math.Max(arrival, packet.T + delay(packet.T));
                long since = gap.Take(arrival);
                if (packet.Flight is not { } flight) {
                    if (packet.Uid != 0) {
                        budget.Declare(packet.Uid, 0, 0, arrival, packet.Shot with { Since = since });
                    }
                    continue;
                }
                (long uid, Vector3 last, Vector3 current) = (packet.Uid, packet.Last, far ? packet.Last + Way(packet) * packet.Reach : packet.Current);
                if (name.StartsWith("forged start")) {
                    // An arrow of its own for each packet, told at the edge of its reach as soon as it is fired.
                    if (flight.Cast is not { } cast) {
                        continue;
                    }
                    uid = --own;
                    budget.Declare(uid, 0, 0, arrival, new SkillHitBudget.ArrowShot(since, cast, cast));
                    last = current = cast + Way(packet) * packet.Reach;
                    flight = flight with { Owner = cast };
                }
                SkillHitBudget.ArrowStep taken = budget.TakeStep(uid, last, current, arrival, flight, name.EndsWith("left") ? null : lag);
                steps++;
                over += taken.Over > 0 ? 1 : 0;
                lost += taken.Lost ? 1 : 0;
                worst = Math.Max(worst, taken.Over);
            }
            text.AppendLine($"  arrow steps, {name}: {steps}, cut {over}, of them lost {lost}, by {worst:0} at most");
            if (far) {
                (forged, forgedCut) = (steps, over);
            } else {
                cut += over;
            }
        }
        return text.ToString();
    }

    private static Vector3 Way(ArrowPacket packet) {
        Vector3 way = packet.Current - packet.Last;
        return way.LengthSquared() > 0 ? Vector3.Normalize(way) : Vector3.UnitX;
    }

    // The packets of a PC whose frames take this long: all of a frame go out at its end, an arrow flies from its attack's own
    // time in the frame (stateskill.cpp starts it at the attack's tick), and what it hit in one frame was hit on one step.
    private List<ArrowPacket> InFrames(long frame) {
        long End(long t) => (t + frame - 1) / frame * frame;
        var framed = new List<ArrowPacket>();
        var steps = new Dictionary<(int, long, long), int>();
        foreach (ArrowPacket packet in arrowPackets) {
            long end = End(packet.T);
            if (packet.Flight == null) {
                framed.Add(packet with { T = end });
                continue;
            }
            Vector3 At(Vector3 point, long time) => point + Way(packet) * (packet.Velocity * (time - packet.T) / 1000);
            if (steps.TryAdd((packet.Entry, packet.Uid, end), framed.Count)) {
                framed.Add(packet with { T = end, Last = At(packet.Last, Math.Min(packet.T, Math.Max(end - frame, packet.Declared))), Current = At(packet.Current, end) });
            } else {
                int first = steps[(packet.Entry, packet.Uid, end)];
                framed[first] = framed[first] with { Current = At(packet.Current, end) };
            }
        }
        return framed.OrderBy(packet => packet.Entry).ThenBy(packet => packet.T).ToList();
    }

    // One row for an arrow's target packet: how far and how fast it moved, and the walls on its way.
    private void ArrowRow(string at, SkillRecord record, byte point, long tag, Vector3 last, Vector3 current, int hits) {
        SkillMetadataAttack attack = record.Attack;
        paths.Entries.TryGetValue(attack.MagicPathId, out IReadOnlyList<MagicPath>? moves);
        bool known = arrows.TryGetValue(tag, out (long Declared, int Link, long Last, Vector3 Point) arrow);
        Vector3 owner = test.Session.Player.Position;
        string Wall(Vector3 from, Vector3 to) {
            FieldBoxColliderEntity? box = SkillHitRules.StepBlocker(from, to, SkillHitRules.StepBoxes(Field.AccelerationStructure, from, to));
            return box == null ? "-" : $"{(box.IsWhiteBox ? "whitebox" : "cube")} {box.CollisionGroup} {box.Bounds.Min}-{box.Bounds.Max}";
        }
        bool again = known && arrow.Last != 0;
        arrowRows.Append($"{at}\t{map}\t{record.SkillId}\t{record.Level}\t{record.MotionPoint}\t{point}\t{SkillHitRules.Velocity(moves)}\t{moves?.Max(path => path.Distance)}\t{moves?.Max(path => path.NonTargetMoveDistance)}\t{moves?.Max(path => path.LifeTime)}\t{moves?.Max(path => path.DelayTime + path.SpawnTime)}\t")
            .Append($"{moves?.Max(path => path.TraceTargetDuration)}\t{moves?.Any(path => path.ControlValue0 != Vector3.Zero || path.ControlValue1 != Vector3.Zero)}\t{moves?.Any(path => path.FireFixed != Vector3.Zero)}\t{attack.Arrow.BounceType}\t{attack.Arrow.BounceCount}\t{(int) attack.Arrow.NonTarget}\t{attack.Arrow.RayPhysXTest}\t{record.MagicGuide != null}\t")
            .Append($"{(known ? arrow.Link : -1)}\t{hits}\t{Vector3.Distance(last, current):0.#}\t{(known ? now - arrow.Declared : -1)}\t{(again ? now - arrow.Last : -1)}\t{(again ? Vector3.Distance(arrow.Point, current) : -1):0.#}\t{(again ? Vector3.Distance(arrow.Point, last) : -1):0.#}\t")
            .Append($"{Vector3.Distance(last, record.CastPosition):0.#}\t{Vector3.Distance(last, owner):0.#}\t{Vector3.Distance(current, record.CastPosition):0.#}\t{Vector3.Distance(current, owner):0.#}\t{SkillHitRules.ArrowReach(attack.Arrow, moves)}\t")
            .Append($"{Wall(last, current)}\t{(again ? Wall(arrow.Point, last) : "-")}\t{(again ? "-" : Wall(record.CastPosition + new Vector3(0, 0, last.Z - record.CastPosition.Z), last))}\t{now - record.Hits.WindowTick}\t{last}\t{current}\t{record.CastPosition}\t{owner}\n");
        if (known) {
            arrows[tag] = arrow with { Last = now, Point = current };
            arrowPackets.Add(new ArrowPacket(entry, now, tag, arrow.Declared, last, current, SkillHitRules.Velocity(moves),
                (SkillHitRules.ArrowReach(attack.Arrow, moves) ?? 0) + SkillHitRules.TargetMargin + Vector3.Distance(last, record.CastPosition),
                SkillHandler.Flight(test.Session, record, moves, tag), default));
        }
    }

    // Where the recorded data puts the player and the npcs; false for a line of another kind.
    private bool Follow(string[] f) {
        switch (f[0]) {
            case "M":
                test.Session.Player.Position = At(f, 2);
                test.Session.Player.Rotation = new Vector3(0, 0, float.Parse(f[5]));
                SyncTick.SetValue(test.Session.Player, now);
                return true;
            case "W":
                hands = (Gear(f[2]), Gear(f[3]));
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
                map = int.Parse(f[2]);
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

    // A new field with the recorded object id and what the recorded map's data says of it; no PvP, as the other players and
    // the party are not in the data.
    private void Enter(int self) {
        Start();
        MapMetadata field = TestGameSession.Map(2000001);
        test.EnterMap(field with { Property = MapPropertyDataTests.Load().Maps.TryGetValue(map, out MapMetadata? recorded) ? recorded.Property with { PkMode = false } : field.Property, Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true) });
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
        test.SetTable(weaponActions);
        FieldPlayer player = test.Session.Player;
        typeof(Actor<Player>).GetField("Logger", Any)!.SetValue(player, Log.ForContext<Player>());
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(player, new RegenClock());
        // A few recorded hits land on the player: one that cannot be evaded takes health, names its dealer and tells the world.
        typeof(Actor<Player>).GetField("DamageDealers", Any)!.SetValue(player, new ConcurrentDictionary<int, DamageRecordTarget>());
        typeof(FieldPlayer).GetField("healthSync", Any)!.SetValue(player, new HealthSyncClock());
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(player, self == 0 ? 900 : self);
        foreach (BasicAttribute attribute in new[] { BasicAttribute.Health, BasicAttribute.Spirit, BasicAttribute.Stamina }) {
            player.Stats.Values[attribute].AddTotal(1_000_000_000);
            player.Stats.Values[attribute].Current = player.Stats.Values[attribute].Total;
        }
        foreach (string name in new[] { "StepLog", "WallLog", "RegionLog", "SightLog", "PointLog" }) {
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

    private static IEnumerable<int> Ids(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse);

    // The weapon of a hand's recorded items: the skin worn over it holds no weapon action (PC::UpdateWeaponAction).
    private int Gear(string list) => Ids(list).FirstOrDefault(id => !handItems[id]);

    // Puts the recorded player's items in the hands, else ones that fit the skill's first weapon row.
    private void Wear(int skillId, short level) {
        (int Right, int Left) held = hands ?? (0, 0);
        if (hands == null && skills.TryGetValue((skillId, level), out SkillMetadata? skill) && skill.Data.Condition.Weapon is { Length: > 0 } weapons) {
            held = ((int) weapons[0].RightHand.Type * 100_000 + 10_000_000, (int) weapons[0].LeftHand.Type * 100_000 + 10_000_000);
            Note("cast with a weapon made up");
        }
        foreach ((EquipSlot slot, int id) in new[] { (EquipSlot.RH, held.Right), (EquipSlot.LH, held.Left) }) {
            if (id is 0 or 10_000_000) {
                test.Session.Item.Equips.Gear.TryRemove(slot, out _);
            } else if (!test.Session.Item.Equips.Gear.TryGetValue(slot, out Item? worn) || worn.Id != id) {
                test.Session.Item.Equips.Gear[slot] = new Item(TestGameSession.Metadata(id, slot), initialize: false) { Uid = 10L * id + (int) slot };
            }
        }
    }

    // What else a cast's check reads and the recorded data does not give: the item of an item skill in the bag, a battle
    // ride for the skills cast from one alone, pools a potion can fill. The casts' timing is left out, as the data has no
    // attack speed and no cooldown the original server ended: RecordedCastsDataTests replays the same clients' casts with both.
    private void Equip(int skillId, short level, long itemUid) {
        skills.TryGetValue((skillId, level), out SkillMetadata? skill);
        if (itemUid > 0) {
            var bag = (Dictionary<InventoryType, ItemCollection>) typeof(InventoryManager).GetField("tabs", Any)!.GetValue(test.Session.Item.Inventory)!;
            var item = new Item(TestGameSession.Metadata(20_000_000) with { Skill = new ItemMetadataSkill(skillId, level, 0, 0) }, amount: 100, initialize: false) { Uid = itemUid };
            if (test.Session.Item.Inventory.Get(itemUid) is { } held) {
                bag[held.Inventory].Remove(itemUid, out _);
            }
            bag[item.Inventory].Add(item);
        }
        test.Session.Ride.Ride = null;
        if (skill != null && (skill.Data.Condition.OnlyOnBattleMount || skill.Property.RideSkillSets is { Length: > 0 })) {
            var ride = new RideMetadata(1, "", new RideMetadataBasic(RideOnType.Battle, skill.Property.RideSkillSets?.FirstOrDefault() ?? 0, 0, 0, false, 0, 0),
                new RideMetadataSpeed(1, 1, 1, 1), new Dictionary<BasicAttribute, long>());
            test.Session.Ride.Ride = new Ride(test.Session.Player.ObjectId, ride, new RideOnActionBattle(ride.Id, 1, 0, 1));
            Note("cast from a ride made up");
        }
        foreach (BasicAttribute attribute in new[] { BasicAttribute.Health, BasicAttribute.Spirit, BasicAttribute.Stamina }) {
            test.Session.Player.Stats.Values[attribute].Current = test.Session.Player.Stats.Values[attribute].Total / 2;
        }
        test.Session.Config.ResetSkillCooldowns();
        typeof(ConfigManager).GetField("lastMotion", Any)!.SetValue(test.Session.Config, null);
        typeof(ConfigManager).GetField(nameof(ConfigManager.CastRefusedLog), Any)!.SetValue(test.Session.Config, new LogGate());
    }

    // A GMS2 client's use packet has no cooldown key before its last flag, which the server reads from a KMS2 one's.
    private static byte[] WithCooldownKey(byte[] packet) =>
        packet.Length == UseLength - 8 ? [.. packet[..CooldownKeyAt], .. new byte[8], .. packet[CooldownKeyAt..]] : packet;

    private const int TailAt = 1 + 8 + 4 + 4 + 2 + 1 + 3 * 12 + 4;
    private const int CooldownKeyAt = TailAt + 4 + 1 + 8;
    private const int UseLength = CooldownKeyAt + 8 + 1;

    // A Skill packet that is no target packet. A use carries the server's tick; when the cast's own check refuses it, the
    // reason is counted and the cast is opened as the handler opens a taken one, so its hits are still looked at.
    private void Send(byte[] packet, string at) {
        if (packet[0] == 0) {
            packet = WithCooldownKey(packet);
            BitConverter.TryWriteBytes(packet.AsSpan(9), (int) now);
            (int cast, short castLevel) = (BitConverter.ToInt32(packet, 13), BitConverter.ToInt16(packet, 17));
            Wear(cast, castLevel);
            Equip(cast, castLevel, SkillUseTail.Read(new ByteReader(packet, TailAt)).ItemUid);
            test.TakeSent();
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
        casts++;
        if (!test.TakeSentOps().Contains(SendOp.SkillUseFailed) && test.Session.Player.ActiveSkills.Get(uid) != null) {
            castsTaken++;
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
        string cause = log.Events.LastOrDefault()?.MessageTemplate.Text ?? "no line";
        castsRefused[cause] = castsRefused.GetValueOrDefault(cause) + 1;
        castRows.Append($"{at}\t{id}\t{level}\t{motion}\t{hands?.Right}\t{hands?.Left}\t{log.Events.LastOrDefault()?.RenderMessage() ?? cause}\n");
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
            string what = $"exception, packet {packet[0]}: {inner.GetType().Name} {at[..Math.Min(110, at.Length)]}";
            exceptions[what] = exceptions.GetValueOrDefault(what) + 1;
        }
    }

    private string ExceptionLines() => string.Concat(exceptions.OrderByDescending(what => what.Value).Select(what => $"{what.Value} {what.Key}\n"));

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
        if (record != null && record.TrySetAttackPoint(point) && record.Attack.AttackMethodType == 1) {
            ArrowRow(at, record, point, tag, impact, owner, count);
        }
        foreach (string name in new[] { nameof(ConfigManager.HitLog), nameof(ConfigManager.StepLog), nameof(ConfigManager.WallLog) }) {
            typeof(ConfigManager).GetField(name, Any)!.SetValue(test.Session.Config, new LogGate());
        }
        log.Events.Clear();
        Handle(packet);

        string reason = "";
        foreach (LogEvent line in log.Events) {
            string text = line.MessageTemplate.Text;
            if (text.StartsWith("Target packet hits skipped")) {
                reason = line.Properties["Reason"].ToString();
            } else if (text.StartsWith("Arrow check")) {
                reason = line.Properties["Check"].ToString();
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
