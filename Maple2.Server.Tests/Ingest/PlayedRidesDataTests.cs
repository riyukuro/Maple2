using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Ingest;

// Every ride the played client has (MS2_PLAYED_CLIENT_XML, riding/<id>.xml) is ingested with the fields the client reads
// from its last available row (LoadRiding, ridingtable.cpp:753), the client's default where the row leaves an
// attribute out (RideeData::Basic::Basic); a ride only the pack has stays the pack's. Every ride an ingested item or
// additional effect names, and every hide-and-seek object of the server table, is then a ride the server has.
// The expected values are read straight from the played xml. Needs MS2_DATA_FOLDER (with Xml.m2d and Server.m2d) and
// MS2_PLAYED_CLIENT_XML: the test calls Assert.Ignore without them, so CI runs none of it.
[NonParallelizable]
public class PlayedRidesDataTests {
    // The client's ride stat names (RideeData::Stat::FUN_140783e60, ridingtable.cpp:563-575: GetStatName(i) for i 0 to
    // 0x22, one value each; the played table/statstringtable.xml options) and the server attribute each one is.
    // Written out here, apart from the ingest's StatValue reader, so a wrong attribute or value is seen.
    private static readonly Dictionary<string, BasicAttribute> StatNames = new() {
        ["str"] = BasicAttribute.Strength, ["dex"] = BasicAttribute.Dexterity, ["int"] = BasicAttribute.Intelligence,
        ["luk"] = BasicAttribute.Luck, ["hp"] = BasicAttribute.Health, ["hp_rgp"] = BasicAttribute.HpRegen,
        ["hp_inv"] = BasicAttribute.HpRegenInterval, ["sp"] = BasicAttribute.Spirit, ["sp_rgp"] = BasicAttribute.SpRegen,
        ["sp_inv"] = BasicAttribute.SpRegenInterval, ["ep"] = BasicAttribute.Stamina, ["ep_rgp"] = BasicAttribute.StaminaRegen,
        ["ep_inv"] = BasicAttribute.StaminaRegenInterval, ["asp"] = BasicAttribute.AttackSpeed, ["msp"] = BasicAttribute.MovementSpeed,
        ["atp"] = BasicAttribute.Accuracy, ["evp"] = BasicAttribute.Evasion, ["cap"] = BasicAttribute.CriticalRate,
        ["cad"] = BasicAttribute.CriticalDamage, ["car"] = BasicAttribute.CriticalEvasion, ["ndd"] = BasicAttribute.Defense,
        ["abp"] = BasicAttribute.PerfectGuard, ["jmp"] = BasicAttribute.JumpHeight, ["pap"] = BasicAttribute.PhysicalAtk,
        ["map"] = BasicAttribute.MagicalAtk, ["par"] = BasicAttribute.PhysicalRes, ["mar"] = BasicAttribute.MagicalRes,
        ["wapmin"] = BasicAttribute.MinWeaponAtk, ["wapmax"] = BasicAttribute.MaxWeaponAtk, ["bap"] = BasicAttribute.BonusAtk,
        ["bap_pet"] = BasicAttribute.PetBonusAtk, ["pen"] = BasicAttribute.Piercing, ["rmsp"] = BasicAttribute.MountSpeed,
    };

    [Test]
    public void EveryPlayedRide_HasTheClientsFields() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || !System.IO.File.Exists(Path.Combine(root, "Server.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d and Server.m2d");
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath)) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to the played client's Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var xml = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using var server = new M2dReader(Path.Combine(root!, "Server.m2d"));
            using var played = new M2dReader(playedPath!);
            // The filter the ingest sets (Program.cs): the pack's feature table, then the played client's.
            Maple2.File.Parser.Tools.Filter.Load(xml, locale, env);
            FeatureLevels.Apply();
            Dictionary<string, int>? playedFeatures = FeatureLevels.PlayedEnabled(played, locale, env, out int level);
            Assert.That(playedFeatures != null && level > 0, Is.True, $"the played client has no {env} level for {locale}");
            FeatureLocaleFilter.Features = playedFeatures!;
            PackTables.Load(xml, locale);
            bool Available(XmlElement node) =>
                FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));

            // SummonRideeDuration (ms), the cast time of a ride whose row names none; the client's own 5000 ms without
            // a row (constantsblocks.cpp:880).
            float summonDefault = 5f;
            PackFileEntry constants = played.Files.First(file => file.Name == "table/constants.xml");
            foreach (XmlElement row in played.GetXmlDocument(constants).SelectNodes("ms2/v")!.OfType<XmlElement>()) {
                if (row.GetAttribute("key") == "SummonRideeDuration" && Available(row)) {
                    summonDefault = float.Parse(row.GetAttribute("value"), CultureInfo.InvariantCulture) / 1000f;
                }
            }

            var rows = new Dictionary<int, XmlElement>();
            var fileName = new Regex(@"^riding/(\d+)\.xml$", RegexOptions.IgnoreCase);
            foreach (PackFileEntry file in played.Files) {
                Match match = fileName.Match(file.Name);
                if (!match.Success) continue;
                XmlElement? last = played.GetXmlDocument(file).SelectNodes("ms2/riding")!.OfType<XmlElement>().LastOrDefault(Available);
                if (last != null) rows[int.Parse(match.Groups[1].Value)] = last;
            }
            Assert.That(rows, Is.Not.Empty, "the played client has no riding/<id>.xml");

            var mapper = new RideMapper(xml, played);
            mapper.Process();
            var rides = new Dictionary<int, RideMetadata>();
            foreach (RideMetadata ride in mapper.Results) {
                Assert.That(rides.TryAdd(ride.Id, ride), Is.True, $"ride {ride.Id} is ingested twice");
            }
            var packMapper = new RideMapper(xml);
            packMapper.Process();
            Dictionary<int, RideMetadata> packRides = packMapper.Results.GroupBy(ride => ride.Id).ToDictionary(group => group.Key, group => group.First());

            var failures = new List<string>();
            var unread = new HashSet<string>();
            int statValues = 0, widerThanPc = 0, scaled = 0, notSquare = 0;
            foreach ((int id, XmlElement row) in rows.OrderBy(entry => entry.Key)) {
                if (!rides.TryGetValue(id, out RideMetadata? ride)) {
                    failures.Add($"{id}: not ingested");
                    continue;
                }
                var basic = (XmlElement?) row.SelectSingleNode("basic");
                string Attr(string name) => basic?.GetAttribute(name) ?? "";
                float F(string name, float fallback) => Attr(name) == "" ? fallback : float.Parse(Attr(name), CultureInfo.InvariantCulture);
                int I(string name) => Attr(name) == "" ? 0 : int.Parse(Attr(name), CultureInfo.InvariantCulture);
                RideOnType type = Attr("type") == "battle" ? RideOnType.Battle : Attr("type") == "object" ? RideOnType.Object : RideOnType.Default;
                float summon = F("rideSummonCastTime", summonDefault);
                int seats = row.SelectSingleNode("passengers")?.SelectNodes("passenger")!.OfType<XmlElement>().Where(Available)
                    .Select(seat => seat.GetAttribute("passengerid")).Distinct().Count() ?? 0;
                // Every stat value by its client name, the ones the client does not read left out; the stats hold the
                // non-zero ones (a ride stat has one value per stat, no rate).
                var stats = new Dictionary<BasicAttribute, long>();
                if (row.SelectSingleNode("stat") is XmlElement stat) {
                    foreach (XmlAttribute attribute in stat.Attributes) {
                        if (!StatNames.TryGetValue(attribute.Name, out BasicAttribute statAttribute)) {
                            unread.Add(attribute.Name);
                            continue;
                        }
                        long value = long.Parse(attribute.Value, CultureInfo.InvariantCulture);
                        if (value != 0) stats[statAttribute] = value;
                    }
                }
                statValues += stats.Count;
                // RideeData::Collision: 100 for each of width, height and depth the row leaves out, physic false.
                var box = (XmlElement?) row.SelectSingleNode("collision");
                float Box(string name) => box?.GetAttribute(name) is { Length: > 0 } text ? float.Parse(text, CultureInfo.InvariantCulture) : 100f;
                string physicText = box?.GetAttribute("physic") ?? "";
                // The box is posed at the ride's <basic scale>, 1 where the row leaves it out (ridingtable.cpp:248, :351).
                float scale = F("scale", 1f);
                if (scale != 1f) scaled++;
                if (Box("width") != Box("depth")) notSquare++;
                var collision = new RideMetadataCollision(Box("width"), Box("height"), Box("depth"), physicText == "true" || physicText == "1", scale);
                if (collision.Width > NpcProjectileRules.PlayerWidth || collision.Depth > NpcProjectileRules.PlayerWidth) widerThanPc++;

                void Check(string field, object expected, object actual) {
                    if (!Equals(expected, actual)) failures.Add($"{id} {field}: expected {expected}, ingested {actual}");
                }
                Check("type", type, ride.Basic.Type);
                Check("kfm", Attr("kfm"), ride.Model);
                Check("skillSetID", I("skillSetID"), ride.Basic.SkillSetId);
                Check("rideSummonCastTime", summon, ride.Basic.SummonTime);
                Check("walkSpeed", F("walkSpeed", 1f), ride.Speed.WalkSpeed);
                Check("runSpeed", F("runSpeed", 0), ride.Speed.RunSpeed);
                Check("runXSpeed", F("runXSpeed", 0), ride.Speed.RunXSpeed);
                Check("swimSpeed", F("swimSpeed", 0), ride.Speed.SwimSpeed);
                Check("enableSwim", I("enableSwim") != 0, ride.Basic.EnableSwim);
                Check("runXConsumeEp", (long) I("runXConsumeEp"), ride.Basic.RunXStamina);
                Check("fallDamageDown", I("fallDamageDown"), ride.Basic.FallDamageDown);
                Check("disablePickUp", I("disablePickUp") != 0, ride.Basic.DisablePickUp);
                Check("enableRideOffUI", Attr("enableRideOffUI") == "true", ride.Basic.EnableRideOffUi == true);
                Check("passengers", seats, ride.Basic.Passengers);
                Check("stat count", stats.Count, ride.Stats.Count);
                foreach (BasicAttribute attribute in stats.Keys.Union(ride.Stats.Keys).Order()) {
                    Check($"stat {attribute}", stats.GetValueOrDefault(attribute), ride.Stats.GetValueOrDefault(attribute));
                }
                Check("collision", collision, ride.Collision);
            }
            foreach ((int id, RideMetadata pack) in packRides.Where(entry => !rows.ContainsKey(entry.Key))) {
                if (!rides.TryGetValue(id, out RideMetadata? ride) || ride.Model != pack.Model || ride.Basic != pack.Basic || ride.Speed != pack.Speed
                        || ride.Collision != pack.Collision || !PlayedRides.SameStats(ride.Stats, pack.Stats)) {
                    failures.Add($"{id}: the pack's ride (the played client has none) is not kept as it is");
                }
            }
            // The pack path reads each ride's <basic scale> from its file (the pack's parser has no field for it).
            int packScaled = 0;
            foreach (PackFileEntry file in xml.Files) {
                Match match = fileName.Match(file.Name);
                if (!match.Success || !packRides.TryGetValue(int.Parse(match.Groups[1].Value), out RideMetadata? pack)) continue;
                float[] scales = xml.GetXmlDocument(file).SelectNodes("ms2/riding")!.OfType<XmlElement>()
                    .Select(PlayedRides.Scale).Distinct().ToArray();
                if (scales.Length != 1) continue;
                if (scales[0] != 1f) packScaled++;
                if (pack.Collision?.Scale != scales[0]) {
                    failures.Add($"pack ride {pack.Id}: scale {pack.Collision?.Scale}, the file {scales[0]}");
                }
            }

            // The rides that ingested items and additional effects name, and the hide-and-seek objects.
            var items = new ItemMapper(xml, "en", false, played, serverReader: server);
            items.Process();
            foreach (ItemMetadata item in items.Results.Where(item => item.Property.Ride != 0 && !rides.ContainsKey(item.Property.Ride))) {
                failures.Add($"item {item.Id}: ride {item.Property.Ride} not ingested");
            }
            var effects = new AdditionalEffectMapper(xml, played);
            effects.Process();
            foreach (int ride in effects.Results.Select(effect => effect.Property.RideId).Where(ride => ride != 0 && !rides.ContainsKey(ride)).Distinct()) {
                failures.Add($"additional effect ride {ride} not ingested");
            }
            PackFileEntry? hideAndSeek = server.Files.FirstOrDefault(file => file.Name.Equals("table/Server/hideAndSeek.xml", StringComparison.OrdinalIgnoreCase));
            int objects = 0;
            Dictionary<int, string> nifs = ServerTableMapper.RideNifs(xml, played, out int playedNifs);
            if (hideAndSeek != null) {
                foreach (XmlElement field in server.GetXmlDocument(hideAndSeek).SelectNodes("ms2/field")!.OfType<XmlElement>().Where(Available)) {
                    foreach (string id in field.GetAttribute("ridingObject").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                        objects++;
                        if (!rides.TryGetValue(int.Parse(id), out RideMetadata? ride) || ride.Basic.Type != RideOnType.Object) {
                            failures.Add($"hide-and-seek map {field.GetAttribute("mapCode")}: object ride {id} not ingested as an object");
                        }
                        // The nif the server matches to the field's props is the played row's.
                        string expectedNif = rows.TryGetValue(int.Parse(id), out XmlElement? objectRow)
                            ? ((XmlElement?) objectRow.SelectSingleNode("basic"))?.GetAttribute("nif") ?? "" : "";
                        if (expectedNif == "" || nifs.GetValueOrDefault(int.Parse(id)) != expectedNif) {
                            failures.Add($"hide-and-seek map {field.GetAttribute("mapCode")}: object ride {id} has nif {nifs.GetValueOrDefault(int.Parse(id))}, the played row {expectedNif}");
                        }
                    }
                }
            }
            TestContext.Out.WriteLine($"rides checked: {rows.Count} played, {packRides.Count} pack, {items.Results.Count(item => item.Property.Ride != 0)} items name a ride, "
                + $"{objects} hide-and-seek object entries, {playedNifs} ride nifs from the played client, {statValues} stat values, "
                + $"{widerThanPc} ride boxes wider than the PC box, {notSquare} not square, {scaled} scaled rides ({packScaled} in the pack), stat names the client does not read: {string.Join(", ", unread.Order())}");
            // A scaled, non-square played ride: 21000052 is 140 wide, 190 deep and 130 high, posed at scale 1.5.
            Assert.That(rides.GetValueOrDefault(21000052)?.Collision, Is.EqualTo(new RideMetadataCollision(140f, 130f, 190f, false, 1.5f)), "21000052");
            Assert.That(failures, Is.Empty, string.Join("\n", failures.Take(40)));
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }
}
