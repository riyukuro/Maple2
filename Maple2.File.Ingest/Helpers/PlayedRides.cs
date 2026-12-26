using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Serialization;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser.Xml.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

/// <summary>
/// The rides of the played client, read from its riding/&lt;id&gt;.xml the way the client's LoadRiding does
/// (ridingtable.cpp:753-778): the file of a ride id is riding/&lt;id&gt;.xml, and of its &lt;riding&gt; rows under &lt;ms2&gt;
/// the last one that is available for the feature and locale (IsElementAvailable) is the ride. Every field the server
/// reads is taken from it, with the client's default where the row leaves the attribute out
/// (RideeData::Basic::Basic, ridingtable.cpp:248-258; the parser's default is 0 for every one):
/// - type (:347, FUN_140785190): "battle" and "object" are those types, anything else (or none) is default.
///   The server checks it for battle mounts (RideManager, Buff, SkillCastCheck) and hide-and-seek objects;
/// - kfm (:348), the model; the server only stores it;
/// - skillSetID (:357), the skill set a battle mount casts from (RideManager, SkillSetStack);
/// - disablePickUp (:359), whether a rider may pick up items (PickupRules);
/// - enableRideOffUI (:355), whether the ride has the get-off button (RideShare.MayRideOff);
/// - rideSummonCastTime (:361-362), in seconds; with none the client's SummonRideeDuration constant
///   (clientconstants.h:296, table/constants.xml, in ms) is the cast time (:157), 5000 ms when constants.xml has no
///   row for it (constantsblocks.cpp:880). The server only stores it;
/// - walkSpeed (:363, default 1), runSpeed, runXSpeed and swimSpeed (:364-366, default 0): the server's ride speed
///   (RideSpeed, for the distance a ride sync may move) and a pet's follow speed (PetFollow);
/// - enableSwim (:367) and fallDamageDown (:375); the server only stores them;
/// - runXConsumeEp (:374), the stamina a dash costs (RideManager);
/// - &lt;stat&gt; (FUN_140783e60, :563-600), the stats of a battle mount (RideManager, DamageCalculator, HideAndSeekField);
/// - &lt;passengers&gt; (FUN_140784010, :607-622): each available &lt;passenger&gt; is a seat by its passengerid, the
///   server's seat count (Ride). The pack keeps them in riding/passenger/&lt;id&gt;.xml instead.
/// - &lt;collision&gt; (RideeData::Collision, :396-434): width, height and depth (100 each when the row leaves the
///   attribute or the element out) and physic (false). While a player rides, its hit box is the ride's box
///   (PCBase::vfunc_26, pcbase.cpp:969-974; Ridee::vfunc_10, ridee.cpp:454-458), so the server's player hit box
///   (SkillUtils.HitShape: attack areas, npc areas and npc shots) is the ride's. physic (the hide-and-seek object's
///   physic box, ridee.cpp:1189-1199) is only stored.
/// Shadow, faceCamera, the motions and the effects are the client's alone.
/// </summary>
public static class PlayedRides {
    public class Counts {
        // The rides both have: each takes the played client's fields; a count is how many differ from the pack's.
        public int Rides;
        public int Model;
        public int Type;
        public int SkillSetId;
        public int SummonTime;
        public int RunXStamina;
        public int EnableSwim;
        public int FallDamageDown;
        public int Passengers;
        public int DisablePickUp;
        public int EnableRideOffUi;
        public int Speed;
        public int Stats;
        public int Collision;
        public int Scale;
    }

    // A played ride and its nif (:350), the prop model a hide-and-seek object ride turns its rider into
    // (ServerTableMapper.MapHideAndSeek matches it to the field's props).
    public record Ride(RideMetadata Metadata, string Nif);

    private static readonly Regex RideFile = new(@"^riding/(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly XmlSerializer StatSerializer = new(typeof(StatValue), new XmlRootAttribute("stat") { Namespace = "" });

    // Every played ride by id (each id once, its last available row); empty without a played client.
    public static Dictionary<int, Ride> Read(M2dReader? playedReader) {
        var result = new Dictionary<int, Ride>();
        if (playedReader == null) {
            return result;
        }
        float summonDefault = SummonRideeDuration(playedReader);
        foreach (PackFileEntry file in playedReader.Files) {
            Match match = RideFile.Match(file.Name);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int id)) {
                continue;
            }
            XmlElement? row = Last(playedReader.GetXmlDocument(file));
            if (row != null) {
                result[id] = Read(id, row, summonDefault);
            }
        }
        return result;
    }

    // The last <riding> under <ms2> that is available, as LoadRiding keeps it; null when none is.
    public static XmlElement? Last(XmlDocument document) {
        XmlElement? last = null;
        foreach (XmlNode node in document.SelectNodes("ms2/riding")!) {
            if (node is XmlElement row && ClientListedRows.Available(row)) {
                last = row;
            }
        }
        return last;
    }

    // One played <riding> row as the client reads it. summonDefault is the SummonRideeDuration constant in seconds.
    public static Ride Read(int id, XmlElement riding, float summonDefault) {
        XmlElement? basic = riding.SelectSingleNode("basic") as XmlElement;
        string Text(string name) => basic?.GetAttribute(name) ?? string.Empty;
        float Float(string name, float fallback) => float.TryParse(Text(name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : fallback;
        int Int(string name) => int.TryParse(Text(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0;

        RideOnType type = Text("type") switch {
            "battle" => RideOnType.Battle,
            "object" => RideOnType.Object,
            _ => RideOnType.Default,
        };
        float summonTime = Float("rideSummonCastTime", summonDefault);

        var seats = new HashSet<int>();
        if (riding.SelectSingleNode("passengers") is XmlElement passengers) {
            foreach (XmlNode node in passengers.SelectNodes("passenger")!) {
                if (node is XmlElement seat && ClientListedRows.Available(seat)) {
                    seats.Add(int.TryParse(seat.GetAttribute("passengerid"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int seatId) ? seatId : -1);
                }
            }
        }

        XmlElement? box = riding.SelectSingleNode("collision") as XmlElement;
        float Box(string name) => float.TryParse(box?.GetAttribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : 100f;
        bool physic = box?.GetAttribute("physic") is { Length: > 0 } physicText
            && (bool.TryParse(physicText, out bool flag) ? flag : int.TryParse(physicText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) && number != 0);
        var collision = new RideMetadataCollision(Width: Box("width"), Height: Box("height"), Depth: Box("depth"), Physic: physic,
            Scale: Scale(riding));

        IReadOnlyDictionary<BasicAttribute, long> stats = new Dictionary<BasicAttribute, long>();
        if (riding.SelectSingleNode("stat") is XmlElement stat) {
            using var reader = new XmlNodeReader(stat);
            if (StatSerializer.Deserialize(reader) is StatValue value) {
                stats = value.ToDictionary();
            }
        }

        var metadata = new RideMetadata(Id: id, Model: Text("kfm"),
            Basic: new RideMetadataBasic(
                Type: type,
                SkillSetId: Int("skillSetID"),
                SummonTime: summonTime,
                RunXStamina: Int("runXConsumeEp"),
                EnableSwim: Int("enableSwim") != 0,
                FallDamageDown: Int("fallDamageDown"),
                Passengers: seats.Count,
                DisablePickUp: Int("disablePickUp") != 0,
                EnableRideOffUi: RideOffUi(riding)),
            Speed: new RideMetadataSpeed(
                WalkSpeed: Float("walkSpeed", 1f),
                RunSpeed: Float("runSpeed", 0),
                RunXSpeed: Float("runXSpeed", 0),
                SwimSpeed: Float("swimSpeed", 0)),
            Stats: stats,
            Collision: collision);
        return new Ride(metadata, Text("nif"));
    }

    // The ride both have: the played client's fields, each one that differs from the pack's counted. passengerFiles:
    // the global client keeps the seats in riding/passenger/<id>.xml and not in the ride's own file, so the seats
    // stay as the pack's parser counted them there.
    public static RideMetadata Merge(RideMetadata pack, Ride played, Counts counts, bool passengerFiles = false) {
        RideMetadata ride = played.Metadata;
        if (passengerFiles) {
            ride = ride with { Basic = ride.Basic with { Passengers = pack.Basic.Passengers } };
        }
        counts.Rides++;
        if (pack.Model != ride.Model) counts.Model++;
        if (pack.Basic.Type != ride.Basic.Type) counts.Type++;
        if (pack.Basic.SkillSetId != ride.Basic.SkillSetId) counts.SkillSetId++;
        if (pack.Basic.SummonTime != ride.Basic.SummonTime) counts.SummonTime++;
        if (pack.Basic.RunXStamina != ride.Basic.RunXStamina) counts.RunXStamina++;
        if (pack.Basic.EnableSwim != ride.Basic.EnableSwim) counts.EnableSwim++;
        if (pack.Basic.FallDamageDown != ride.Basic.FallDamageDown) counts.FallDamageDown++;
        if (pack.Basic.Passengers != ride.Basic.Passengers) counts.Passengers++;
        if (pack.Basic.DisablePickUp != ride.Basic.DisablePickUp) counts.DisablePickUp++;
        if (pack.Basic.EnableRideOffUi != ride.Basic.EnableRideOffUi) counts.EnableRideOffUi++;
        if (pack.Speed != ride.Speed) counts.Speed++;
        if (!SameStats(pack.Stats, ride.Stats)) counts.Stats++;
        if (pack.Collision is { } packBox && ride.Collision is { } box ? packBox with { Scale = 1f } != box with { Scale = 1f }
                : pack.Collision != ride.Collision) counts.Collision++;
        if ((pack.Collision?.Scale ?? 1f) != (ride.Collision?.Scale ?? 1f)) counts.Scale++;
        return ride;
    }

    // A <riding> row's <basic scale>, 1 where the row leaves it out (ridingtable.cpp:248, :351).
    public static float Scale(XmlElement riding) =>
        float.TryParse((riding.SelectSingleNode("basic") as XmlElement)?.GetAttribute("scale"), NumberStyles.Float, CultureInfo.InvariantCulture,
            out float scale) ? scale : 1f;

    // A <riding> row's <basic enableRideOffUI>, false where the row leaves it out (ridingtable.cpp:249, :355). The
    // client reads it with TinyXML's QueryBoolAttribute (XmlGetBool); the rows say "true" and "false".
    public static bool RideOffUi(XmlElement riding) =>
        (riding.SelectSingleNode("basic") as XmlElement)?.GetAttribute("enableRideOffUI").ToLowerInvariant() is "true" or "yes" or "1";

    // Each ride's <basic scale> and enableRideOffUI of a pack's riding/<id>.xml by id, from its last available row (the
    // last row when none is). The pack's parser does not read the attributes; every row of a ride names the same scale.
    public static Dictionary<int, (float Scale, bool RideOffUi)> Unparsed(M2dReader reader) {
        var result = new Dictionary<int, (float Scale, bool RideOffUi)>();
        foreach (PackFileEntry file in reader.Files) {
            Match match = RideFile.Match(file.Name);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int id)) {
                continue;
            }
            XmlDocument document = reader.GetXmlDocument(file);
            XmlElement? row = Last(document) ?? document.SelectNodes("ms2/riding")!.OfType<XmlElement>().LastOrDefault();
            if (row != null) {
                result[id] = (Scale(row), RideOffUi(row));
            }
        }
        return result;
    }

    public static bool SameStats(IReadOnlyDictionary<BasicAttribute, long> a, IReadOnlyDictionary<BasicAttribute, long> b) =>
        a.Count == b.Count && a.All(entry => b.TryGetValue(entry.Key, out long value) && value == entry.Value);

    // The client's built-in SummonRideeDuration, in ms (constantsblocks.cpp:880), when constants.xml has no row for it.
    public const float SummonRideeDurationDefault = 5000f;

    // The played client's SummonRideeDuration (table/constants.xml, the last available row), in seconds.
    public static float SummonRideeDuration(M2dReader playedReader) {
        PackFileEntry? entry = playedReader.Files.FirstOrDefault(file => file.Name == "table/constants.xml");
        return SummonRideeDuration(entry == null ? null : playedReader.GetXmlDocument(entry));
    }

    // SummonRideeDuration of a constants.xml document (null: none), in seconds; the built-in 5 s without a row.
    public static float SummonRideeDuration(XmlDocument? constants) {
        float ms = SummonRideeDurationDefault;
        if (constants != null) {
            foreach (XmlNode node in constants.SelectNodes("ms2/v")!) {
                if (node is XmlElement row && row.GetAttribute("key") == "SummonRideeDuration" && ClientListedRows.Available(row)
                        && float.TryParse(row.GetAttribute("value"), NumberStyles.Float, CultureInfo.InvariantCulture, out float value)) {
                    ms = value;
                }
            }
        }
        return ms / 1000f;
    }
}
