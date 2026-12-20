using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// Every ride the played client has (MS2_PLAYED_CLIENT_XML, riding/<id>.xml) is ingested with the fields the client reads
// from its last available row (LoadRiding, ridingtable.cpp:753), the client's default where the row leaves an
// attribute out (RideeData::Basic::Basic); a ride only the pack has stays the pack's. Every ride an ingested item or
// additional effect names, and every hide-and-seek object of the server table, is then a ride the server has.
// The expected values are read straight from the played xml. Needs MS2_DATA_FOLDER (with Xml.m2d and Server.m2d) and
// MS2_PLAYED_CLIENT_XML: the test calls Assert.Ignore without them, so CI runs none of it.
[NonParallelizable]
public class PlayedRidesDataTests {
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

            // SummonRideeDuration (ms), the cast time of a ride whose row names none.
            float summonDefault = 0;
            bool summonKnown = false;
            PackFileEntry constants = played.Files.First(file => file.Name == "table/constants.xml");
            foreach (XmlElement row in played.GetXmlDocument(constants).SelectNodes("ms2/v")!.OfType<XmlElement>()) {
                if (row.GetAttribute("key") == "SummonRideeDuration" && Available(row)) {
                    summonDefault = float.Parse(row.GetAttribute("value"), CultureInfo.InvariantCulture) / 1000f;
                    summonKnown = true;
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
                float summon = Attr("rideSummonCastTime") != "" ? F("rideSummonCastTime", 0)
                    : summonKnown ? summonDefault : packRides.TryGetValue(id, out RideMetadata? pack) ? pack.Basic.SummonTime : 0;
                int seats = row.SelectSingleNode("passengers")?.SelectNodes("passenger")!.OfType<XmlElement>().Where(Available)
                    .Select(seat => seat.GetAttribute("passengerid")).Distinct().Count() ?? 0;
                var stat = (XmlElement?) row.SelectSingleNode("stat");
                int stats = stat?.Attributes.OfType<XmlAttribute>().Count(attribute => attribute.Value != "0" && attribute.Value != "") ?? 0;
                long health = stat?.GetAttribute("hp") is { Length: > 0 } hp ? long.Parse(hp, CultureInfo.InvariantCulture) : 0;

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
                Check("passengers", seats, ride.Basic.Passengers);
                Check("stats", stats, ride.Stats.Count);
                Check("hp", health, ride.Stats.GetValueOrDefault(BasicAttribute.Health));
            }
            foreach ((int id, RideMetadata pack) in packRides.Where(entry => !rows.ContainsKey(entry.Key))) {
                if (!rides.TryGetValue(id, out RideMetadata? ride) || ride.Model != pack.Model || ride.Basic != pack.Basic || ride.Speed != pack.Speed) {
                    failures.Add($"{id}: the pack's ride (the played client has none) is not kept as it is");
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
                + $"{objects} hide-and-seek object entries, {playedNifs} ride nifs from the played client");
            Assert.That(failures, Is.Empty, string.Join("\n", failures.Take(40)));
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }
}
