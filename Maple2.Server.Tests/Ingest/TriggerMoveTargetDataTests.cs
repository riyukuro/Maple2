using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Trigger;
using Maple2.Server.Tests.Game;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Ingest;

// Every move_user and move_random_user of the data pack's trigger scripts whose target map the pack does not have (the
// scripts of a block no map uses never run and are left out). Each
// is run as written: nobody moves, no packet goes out (the player used to get "An unknown error has occurred while
// moving the server. Code=255") and the log names the map. Needs MS2_DATA_FOLDER, LOCALE and MS2_FEATURE_ENV as the
// ingest takes them, and MS2_PLAYED_CLIENT_XML when the ingest uses one: Assert.Ignore without the data pack.
[NonParallelizable]
public class TriggerMoveTargetDataTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class Sink : ILogEventSink {
        public readonly List<LogEvent> Events = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    // The scripts and the map each names that the pack lacks; a changed data set shows here.
    private static readonly string[] Kr = ["52000181_qd 520001781", "52020032_qd 52020016", "52020035_qd 2020012"];
    private static readonly string[] Na = ["52000039_qd 52000045", "52000181_qd 520001781"];

    private static int BoxOf(string xml) {
        var document = new XmlDocument();
        document.LoadXml(xml);
        return int.TryParse(document.DocumentElement!.GetAttribute("box_id"), out int id) ? id : 0;
    }

    [Test]
    public void EveryMoveToAMapThePackLacks_IsSkipped() {
        Dictionary<int, MapMetadata> maps = MapPropertyDataTests.Load().Maps;
        string pack = System.IO.Path.Combine(Environment.GetEnvironmentVariable("MS2_DATA_FOLDER")!, "Xml.m2d");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        using var reader = new M2dReader(pack);
        using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
        var mapper = new TriggerMapper(reader, played);
        mapper.Process();

        HashSet<string> blocks = maps.Values.Select(map => map.XBlock).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int moves = 0;
        var missing = new List<(string Block, int MapId, string Xml)>();
        foreach (TriggerMetadata script in mapper.Results.Where(script => blocks.Contains(script.MapXBlock))) {
            var document = new XmlDocument();
            document.LoadXml(script.Xml);
            foreach (XmlElement action in document.SelectNodes("//action[@name='move_user' or @name='move_random_user']")!.OfType<XmlElement>()) {
                moves++;
                // 0 is the return map.
                if (int.TryParse(action.GetAttribute("map_id"), out int id) && id != 0 && !maps.ContainsKey(id)) {
                    missing.Add((script.MapXBlock, id, action.OuterXml));
                }
            }
        }

        // The player stands in every box the moves name.
        Start(missing.Select(move => BoxOf(move.Xml)).Where(id => id != 0).Distinct()
            .Select(id => (Ms2Trigger) new Ms2TriggerBox(Vector3.Zero, new Vector3(300, 300, 300), id, true)).ToArray());
        test.Session.Player.Position = Vector3.Zero;
        test.TakeSent();
        var log = new Sink();
        typeof(TriggerContext).GetField("logger", Any)!.SetValue(context, new LoggerConfiguration().WriteTo.Sink(log).CreateLogger());
        Assert.Multiple(() => {
            Assert.That(moves, Is.GreaterThan(500));
            Assert.That(missing.Select(move => $"{move.Block} {move.MapId}").Order(StringComparer.Ordinal),
                Is.EqualTo(Maple2.Tools.Locale.TryRead(out string locale, out _) && locale == "NA" ? Na : Kr));
            foreach ((string block, int id, string xml) in missing) {
                log.Events.Clear();
                Action(xml);
                int packets = test.TakeSent().Count;
                TestContext.Out.WriteLine($"{block}: {xml}: {packets} packets, {log.Events.Count} log lines");
                Assert.That(packets, Is.Zero, $"{block}: {xml}");
                Assert.That(log.Events.Where(line => line.Level == LogEventLevel.Warning).Select(line => line.RenderMessage()),
                    Has.Exactly(1).Contains(id.ToString()), $"{block}: {xml}");
            }
        });
    }
}
