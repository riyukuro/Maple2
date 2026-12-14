using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Maple2.Tools.Collision;

namespace Maple2.Server.Tests.Ingest;

// Every trigger skill block of the data pack (MS2TriggerSkill, the traps a trigger turns on: springs, vents, fire
// jets) whose attacks have a box or cylinder area, placed as the field places it (FieldManager.AddSkill, FieldSkill:
// the block's position, no direction). A player stands on the edge and on the corners of the block's cube (a cube is
// 150 wide) and just beyond its reach, and the area's targets (SkillUtils.Filter) hold the player exactly when the
// player's hit box touches the area. The client tests each target's own box, box against box (CBaseCollision::Detect),
// and a player's box is 70 by 70 and 150 high (PC::SetDefaultBoundingBox); a player standing on the edge of a spring's
// cube was out of reach before (GitHub issue #160). Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d and
// Resource/Exported.m2d), LOCALE and MS2_FEATURE_ENV as the ingest takes them: Assert.Ignore without the data pack.
[NonParallelizable]
public class TrapEdgeDataTests {
    private const float HalfBox = NpcProjectileRules.PlayerWidth / 2;
    // A point on the edge of the block's cube, just inside it.
    private const float Edge = 74;

    private sealed record Row(string XBlock, int SkillId, short Level, Vector3 Position, int Motion, int Attack, SkillMetadataAttack Value) {
        public SkillMetadataRange Range => Value.Range;

        // The area as FieldSkill places a trigger skill block's attack: at the block's position, with no direction.
        public Prism Area => Value.GetRegionPrism(Position, 0);
    }

    private static List<Row> Rows(out int blocks, out int unknown) {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        IReadOnlyDictionary<string, MapXBlockCensus.Map>? maps = MapXBlockCensus.Maps();
        if (maps == null) {
            Assert.Ignore("MS2_DATA_FOLDER has no Resource/Exported.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<int, StoredSkillMetadata> skills;
        using (var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"))) {
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            skills = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), null, language => new SkillMapper(reader, language, null))
                .ToDictionary(skill => skill.Id);
        }

        var rows = new List<Row>();
        blocks = 0;
        unknown = 0;
        foreach ((string xblock, MapXBlockCensus.Map map) in maps!.OrderBy(pair => pair.Key, StringComparer.Ordinal)) {
            foreach (MapXBlockCensus.TriggerSkill block in map.Skills) {
                blocks++;
                if (!skills.TryGetValue(block.SkillId, out StoredSkillMetadata? skill) || !skill.Levels.TryGetValue(block.Level, out SkillMetadataLevel? level)) {
                    unknown++;
                    continue;
                }
                for (int m = 0; m < level.Motions.Length; m++) {
                    for (int a = 0; a < level.Motions[m].Attacks.Length; a++) {
                        SkillMetadataAttack attack = level.Motions[m].Attacks[a];
                        if (attack.Range.Type is SkillRegion.Box or SkillRegion.Cylinder) {
                            rows.Add(new Row(xblock, block.SkillId, block.Level, block.Position, m, a, attack));
                        }
                    }
                }
            }
        }
        return rows;
    }

    private static FieldPlayer Player() {
        var test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000023));
        return test.Session.Player;
    }

    // Whether the player's box at the point touches the area, worked out here on its own: a box area as the rectangle
    // its corners span (only one turned by a multiple of 90 degrees is taken), a cylinder by the nearest point of the
    // player's box to its center; and the heights overlap.
    private static bool? Touches(Prism area, Vector3 point) {
        bool heights = area.Height.Min <= point.Z + NpcProjectileRules.PlayerHeight && area.Height.Max >= point.Z;
        if (area.Polygon is Circle circle) {
            float nx = Math.Clamp(circle.Origin.X, point.X - HalfBox, point.X + HalfBox);
            float ny = Math.Clamp(circle.Origin.Y, point.Y - HalfBox, point.Y + HalfBox);
            return heights && Vector2.Distance(new Vector2(nx, ny), circle.Origin) <= circle.Radius + 0.01f;
        }
        Vector2[] corners = ((Polygon) area.Polygon).Points;
        float minX = corners.Min(c => c.X), maxX = corners.Max(c => c.X), minY = corners.Min(c => c.Y), maxY = corners.Max(c => c.Y);
        if (corners.Any(c => !Near(c.X, minX) && !Near(c.X, maxX) || !Near(c.Y, minY) && !Near(c.Y, maxY))) {
            return null;
        }
        return heights && minX <= point.X + HalfBox + 0.01f && maxX >= point.X - HalfBox - 0.01f
               && minY <= point.Y + HalfBox + 0.01f && maxY >= point.Y - HalfBox - 0.01f;
    }

    private static bool Near(float a, float b) => MathF.Abs(a - b) < 0.05f;

    // The points a player is put at: the block's center, the middle of each edge of its cube and each corner, all on
    // the cube's top (the block's height); and a point just beyond the area's reach on each side.
    private static IEnumerable<(string Name, Vector3 Point)> Points(Prism area, Vector3 position) {
        foreach (float dx in new[] { -Edge, 0, Edge }) {
            foreach (float dy in new[] { -Edge, 0, Edge }) {
                yield return ($"cube ({dx}, {dy})", position + new Vector3(dx, dy, 0));
            }
        }
        Vector2[] corners = area.Polygon is Circle circle
            ? [circle.Origin - new Vector2(circle.Radius), circle.Origin + new Vector2(circle.Radius)]
            : ((Polygon) area.Polygon).Points;
        float minX = corners.Min(c => c.X), maxX = corners.Max(c => c.X), minY = corners.Min(c => c.Y), maxY = corners.Max(c => c.Y);
        float beyond = HalfBox + 1;
        yield return ("beyond -x", new Vector3(minX - beyond, (minY + maxY) / 2, position.Z));
        yield return ("beyond +x", new Vector3(maxX + beyond, (minY + maxY) / 2, position.Z));
        yield return ("beyond -y", new Vector3((minX + maxX) / 2, minY - beyond, position.Z));
        yield return ("beyond +y", new Vector3((minX + maxX) / 2, maxY + beyond, position.Z));
    }

    [Test]
    public void EveryTrapHitsAPlayerWhoseBoxItTouches() {
        List<Row> rows = Rows(out int blocks, out int unknown);
        FieldPlayer player = Player();
        var failures = new List<string>();
        int checks = 0, skipped = 0, edgeHits = 0;
        foreach (Row row in rows) {
            Prism area = row.Area;
            foreach ((string name, Vector3 point) in Points(area, row.Position)) {
                bool? expected = Touches(area, point);
                if (expected == null) {
                    skipped++;
                    continue;
                }
                checks++;
                player.Position = point;
                bool hit = new[] { area }.Filter(new[] { player }, 1).Any();
                if (hit && name.StartsWith("cube") && name != "cube (0, 0)") {
                    edgeHits++;
                }
                if (hit != expected) {
                    failures.Add($"{row.XBlock} skill {row.SkillId} level {row.Level} motion {row.Motion} attack {row.Attack} {row.Range.Type} at {row.Position}, "
                                 + $"player {name}: {(hit ? "hit" : "missed")}, box {(expected.Value ? "touches" : "does not touch")} the area");
                }
            }
        }
        TestContext.Out.WriteLine($"{blocks} trigger skill blocks ({unknown} with no stored skill level), {rows.Count} box or cylinder attacks, "
                                  + $"{checks} points checked, {skipped} on turned boxes not checked, {edgeHits} edge or corner hits, {failures.Count} failures");
        foreach (string failure in failures.Take(40)) {
            TestContext.Out.WriteLine(failure);
        }
        Assert.Multiple(() => {
            Assert.That(rows, Is.Not.Empty, "the pack has trigger skill blocks with box or cylinder attacks");
            Assert.That(failures, Is.Empty, $"{failures.Count} points where a trap's targets and the player's box disagree");
        });
    }

    // The springs of the Twinkling Path (map 02000331, skill 70000064): a box 100 wide reaching 50 on each side of the
    // block. A player on the edge or a corner of the spring's cube is thrown; before, only one within 60 of the block's
    // center was.
    [Test]
    public void TheTwinklingPathSpringsThrowAPlayerOnTheEdgeOfTheirCube() {
        List<Row> springs = Rows(out int _, out int _).Where(row => row.SkillId == 70000064).ToList();
        if (springs.Count == 0) {
            Assert.Ignore("the pack has no trigger skill block of skill 70000064");
        }
        FieldPlayer player = Player();
        var misses = new List<string>();
        foreach (Row row in springs) {
            Prism area = row.Area;
            foreach (float dx in new[] { -Edge, 0, Edge }) {
                foreach (float dy in new[] { -Edge, 0, Edge }) {
                    player.Position = row.Position + new Vector3(dx, dy, 0);
                    if (!new[] { area }.Filter(new[] { player }, 1).Any()) {
                        misses.Add($"{row.XBlock} at {row.Position}: player at ({dx}, {dy})");
                    }
                }
            }
        }
        TestContext.Out.WriteLine($"{springs.Count} spring attacks, {misses.Count} misses");
        Assert.That(misses, Is.Empty);
    }
}
