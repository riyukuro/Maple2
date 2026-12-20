using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Ingest;

// Every ingested function cube, taken to the state its use gives it and ticked past any time: only a gathering cube
// (farm, breeding) and a cube with an AutoStateChange pair change on their own, and they change as the data says.
// A door, a seat or a bank cube stays where its use put it. Needs MS2_DATA_FOLDER (the data pack's folder, with
// Xml.m2d); with MS2_PLAYED_CLIENT_XML the played client's cubes are read as well. Ignored without the pack.
[NonParallelizable]
public class FunctionCubeTickDataTests {
    [Test]
    public void EveryCube_ChangesOnItsOwnOnlyAlongItsData() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        using var xml = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        M2dReader? played = !string.IsNullOrEmpty(playedPath) && System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
            Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
            Filter.Load(xml, locale, env);
            FeatureLevels.Apply();
            if (played != null && FeatureLevels.PlayedEnabled(played, locale, env, out int _) is { } enabled) {
                FeatureLocaleFilter.Features = enabled;
            }
            PackTables.Load(xml, locale);
            var mapper = new FunctionCubeMapper(xml, played);
            mapper.Process();
            List<FunctionCubeMetadata> cubes = mapper.Results.ToList();

            var test = new TestGameSession();
            test.Start();
            test.TakeSent();

            var wrong = new List<string>();
            int before = 0, after = 0, gather = 0, paired = 0;
            foreach (FunctionCubeMetadata cube in cubes) {
                // The state a use gives it (the handler's taken state), on a cube in its default state.
                bool gathers = cube.ControlType is InteractCubeControlType.Farming or InteractCubeControlType.Breeding;
                // A gathering cube's use (FieldFunctionInteract.Use) always takes it to InUse; the others go by the use rule.
                InteractCubeState taken = gathers ? InteractCubeState.InUse : FunctionCubeUseRule.TakenState(cube.ControlType, cube.DefaultState);
                // A use must never find its cube already in the state it takes it to (the handler refuses a held one).
                if (!gathers && taken == cube.DefaultState) {
                    wrong.Add($"{cube.Id} ({cube.ControlType}): default state {cube.DefaultState} equals its taken state");
                }
                bool hasPair = cube.AutoStateChange.Length == 2;
                gather += gathers ? 1 : 0;
                paired += !gathers && hasPair ? 1 : 0;

                // The tick before the fix: any cube but a notice or bank one, in a state other than 0 or 2, went to 2.
                InteractCubeState oldTaken = cube.ControlType == InteractCubeControlType.FunctionUI ? InteractCubeState.Available : InteractCubeState.InUse;
                bool oldChange = cube.ControlType is not (InteractCubeControlType.Notice or InteractCubeControlType.FunctionUI)
                                 && oldTaken is not (InteractCubeState.Available or InteractCubeState.None);
                before += oldChange ? 1 : 0;

                var interact = new InteractCube(new Vector3B(1, 2, 3), cube) { State = taken };
                var field = new FieldFunctionInteract(test.Session.Field!, 77, interact, 9001);
                field.StateSet();
                field.Update(long.MaxValue);
                test.TakeSent();
                bool changed = interact.State != taken;
                after += changed ? 1 : 0;

                InteractCubeState expected = taken;
                if (cube.ControlType is InteractCubeControlType.Notice or InteractCubeControlType.FunctionUI) {
                    expected = taken;
                } else if (gathers) {
                    expected = taken is InteractCubeState.Available or InteractCubeState.None ? taken : InteractCubeState.Available;
                } else if (hasPair && (int) taken == cube.AutoStateChange[0]) {
                    expected = (InteractCubeState) cube.AutoStateChange[1];
                }
                if (interact.State != expected) {
                    wrong.Add($"{cube.Id} ({cube.ControlType}, pair [{string.Join(",", cube.AutoStateChange)}]): {taken} -> {interact.State}, expected {expected}");
                }
                if (!gathers && !hasPair && changed) {
                    wrong.Add($"{cube.Id} ({cube.ControlType}) has no pair and changed on its own");
                }
            }
            TestContext.Progress.WriteLine($"{locale}: {cubes.Count} function cubes ({gather} gathering, {paired} other with a pair); "
                                           + $"changed on their own after a use: {before} before the fix, {after} after");
            Assert.Multiple(() => {
                Assert.That(cubes, Is.Not.Empty);
                Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(40)));
            });
        } finally {
            FeatureLocaleFilter.Features = features;
            played?.Dispose();
        }
    }
}
