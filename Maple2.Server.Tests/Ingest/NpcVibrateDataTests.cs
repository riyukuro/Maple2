using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Maple2.File.Flat;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Flat.standardmodellibrary;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;
using Maple2.Tools.Extensions;
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Tests.Ingest;

// Ignicore (02000317): in its second phase the boss Pamokan casts 50100869 (level 1, a box 2000 wide and 3000 deep,
// 350 ahead, offence 95) from (150, -600, 4349), facing the drop to the second arena, and the lava cubes ahead of it
// (defence 90 and less) break, which opens the way down. The client never sends Vibrate for an npc's cast, so the
// official server sends one Vibrate per object for it: on KR the 50 objects below, on NA these and 5 more. Needs
// MS2_DATA_FOLDER (Xml.m2d and Resource/Exported.m2d), LOCALE and MS2_FEATURE_ENV as the ingest takes them:
// Assert.Ignore without the data pack.
[NonParallelizable]
public class NpcVibrateDataTests {
    private const int SkillId = 50100869;
    private static readonly Vector3 Caster = new(150, -600, 4349);
    // Where the boss faces for the cast: the AI's skill node (AI_BullArmorRed.xml, the hpLess 46 reserved block,
    // skill idx 31) has facePos -1650, -3600. The official server's NpcControl for the boss during the cast has the
    // same rotation (-30.9 degrees); its SkillUse still carries the rotation from before the turn.
    private static readonly Vector3 FacePos = new(-1650, -3600, 2150);

    // The objects the official server sent Vibrate for when the boss cast it, in a KMS run and in a GMS2 run (from
    // (150, -600, 4349), both facing the same way).
    private static readonly string[] Sent = [
        "007da99973f54483a04a5c574a61b307", "017a2f4e31a04aa2aa50c9752871ce0b", "044ba521ed6b4c23bbeabd26a45bd32f", "0fe30ff08cb940438433d3047d027a53",
        "25cb141152794d1f98ccacf8e18001ce", "27bd5357301d453794f87f93ecc7e02e", "294d9d77f82e4b3aa27ee19ef85500e1", "3c6526f8548a4540a290b27bf8ab08ae",
        "3f5d596d7a0e4d3485137ede6554938e", "452e5d9713c64ff5afe3ebb268c739ad", "471f8a64178249e98587267799d0390b", "484913a4990f48beb9a7fdc92246a6c2",
        "48e249fcdabf4d699938d7da703a06f1", "4d537266e22b4739b01bc0def8638948", "5d5becd7371c431d83ae0c1cfc4bbb2c", "6680c74611b4463788e673729aae8234",
        "68e72d6ce1d3413481f7a0691504a5ca", "6e8246a941f14d9ea32a9c8a644344b1", "72ba31e4b55d492b90611967937c561a", "72da179fa38348f79512fc53611bf6e3",
        "76712dea9d754712abf9bcebb58222fd", "80cfcc97e5cd455481945285ac18a249", "83aba69a860045cfaa10c0274d9c3b4d", "8492e3844aa34136be65fcedc12c3bc0",
        "9491f3cf317e464d980d6ef0976c4dcb", "9c2419a1f0eb4854841376ac35795cb3", "9d9befde79d947b2a1dc15d2a27986fe", "a27d1cdcaa1240f1903a4698574c7ad6",
        "af97f843b52941238ee02d3c7258088f", "b01f0ec7f384492e9ce7e4bbe455aa48", "b3b29524bc724e7591b5656fdefe2525", "b704d8e8ecef41f1979324dddf97077b",
        "b82f07043dde48b89b35b7a49aaf518b", "b88539ed74e2448ca094ba74b345a3b4", "b99c558ac53a44a298ae5cc11d22742d", "baa74f5e26c64a089d3dd89720fcfeb5",
        "bbb3e74c6b1c4595a152bf16bf0c2551", "bf0018d72f8840fcbe3b891f6389d76c", "c6743f48dd1f4be39d90565df57898ff", "c8c72c7ea44949caab30ab35a607947b",
        "cdb9b460992245b1bb81dfe8e11b834e", "cddddf84ce9a45988fb09ba97e487433", "d1f6bb4f2d6a4c0e9aa45a158ff09adf", "d624413dc2e44c558cb13802830cce5e",
        "d803ac1926d7488a82c1fb3aac84276f", "dbeaa1afb59745aab607f48ea0f6b3fc", "edd0f2a3487a472ea53aafc5a634d5c0", "f57eb80c3db14cd9bd84d66710b4e2f3",
        "f96e7bbc48ff4000885865b1391e114e", "f9c884051a5f40dfa411c3bb16a86e4d",
    ];
    // Five more the GMS2 run sent: the KMS run had already broken them about 16 seconds before, and the official
    // server sends nothing for a broken object.
    private static readonly string[] SentUnlessBroken = [
        "17e9e8868a4e4bd99ddff7bc8568214f", "72ea5509b75e43fa9dcb94baf32e118c", "92a9f78f315042e5b164be9fd37194fa",
        "a66f4d0d933a498d99b64b2bcbb4cae7", "e4e71f8a5a3a47679a9b695cc305dec8",
    ];

    private static List<FieldVibrateEntity> Vibrates(string root, string xblock) {
        IMapEntity[]? map = null;
        ExportedXBlocks.Parser(Path.Combine(root, "Resource/Exported.m2d")).ParseMap(xblock, parsed => map = parsed.ToArray());
        Assert.That(map, Is.Not.Null.And.Not.Empty, xblock);
        var vibrates = new List<FieldVibrateEntity>();
        var transform = new Transform();
        foreach (IMapEntity entity in map!) {
            if (entity is not IPlaceable placeable) {
                continue;
            }
            if (MapColliders.Create(entity, placeable, MapColliders.EntityTransform(placeable, transform), vibrates.Count) is FieldVibrateEntity vibrate) {
                vibrates.Add(vibrate);
            }
        }
        return vibrates;
    }

    private static SkillMetadataAttack Attack(string root) {
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        using var reader = new M2dReader(Path.Combine(root, "Xml.m2d"));
        Filter.Load(reader, locale, env);
        FeatureLevels.Apply();
        StoredSkillMetadata skill = MappedRows.Get("en", Path.Combine(root, "Xml.m2d"), null, language => new SkillMapper(reader, language, null))
            .Single(row => row.Id == SkillId);
        return skill.Levels[1].Motions[0].Attacks[0];
    }

    [Test]
    public void PamokanBreaksTheObjectsTheOfficialServerSends() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Resource/Exported.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Resource/Exported.m2d");
        }
        SkillMetadataAttack attack = Attack(root!);
        Assert.That(attack.BrokenOffence, Is.EqualTo(95));
        List<FieldVibrateEntity> vibrates = Vibrates(root!, "02000317_bf");

        Prism area = attack.GetPrism(Caster, Caster.Angle2D(FacePos));
        HashSet<string> sent = VibrateRules.Met(vibrates.ToArray(), Caster, area, attack.Range, _ => false).Select(v => v.Id.Id).ToHashSet();
        HashSet<string> official = Sent.Concat(SentUnlessBroken).ToHashSet();
        foreach (FieldVibrateEntity v in vibrates) {
            string tag = sent.Contains(v.Id.Id) ? (official.Contains(v.Id.Id) ? "both" : "OURS") : (official.Contains(v.Id.Id) ? "OFFICIAL" : "");
            if (tag != "" && Vector3.Distance(v.Position, Caster) < 4000) {
                TestContext.Out.WriteLine($"{tag}\t{v.Id.Id}\t{v.Position}\t{v.Rotation}\t{v.ShapeDimensions}\tdef={v.BreakDefense}\tbreakTick={v.BreakTick}");
            }
        }
        Assert.That(sent, Is.EquivalentTo(official));
        Assert.That(vibrates.Where(v => sent.Contains(v.Id.Id)).All(v => v.BreakDefense < attack.BrokenOffence), Is.True, "every one breaks");
    }
}
