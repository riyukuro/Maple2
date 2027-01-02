using Maple2.File.IO;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Parser;
using Maple2.File.Parser.Xml.Object;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Nurturing = Maple2.File.Parser.Xml.Object.Nurturing;

namespace Maple2.File.Ingest.Mapper;

public class FunctionCubeMapper : TypeMapper<FunctionCubeMetadata> {
    private readonly FunctionCubeParser parser;
    private readonly FunctionCubeParser? playedParser;

    private readonly HashSet<int> effectIds = [];
    private readonly HashSet<int> playedEffectIds = [];

    public FunctionCubeMapper(M2dReader xmlReader, M2dReader? playedReader = null) {
        parser = new FunctionCubeParser(xmlReader);
        playedParser = playedReader == null ? null : new FunctionCubeParser(playedReader);
        if (playedReader != null) {
            PackReads.NoteNames(xmlReader, "additionaleffect");
            PackReads.NoteNames(playedReader, "additionaleffect");
            effectIds.UnionWith(EffectIds(xmlReader.Files.Select(file => file.Name)));
            playedEffectIds.UnionWith(EffectIds(playedReader.Files.Select(file => file.Name)));
            effectIds.UnionWith(playedEffectIds);
        }
    }

    // The additional effects either pack has a file for (additionaleffect/<id>.xml).
    public static IEnumerable<int> EffectIds(IEnumerable<string> names) {
        foreach (string name in names) {
            if (name.StartsWith("additionaleffect/", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(name.AsSpan("additionaleffect/".Length, name.Length - "additionaleffect/".Length - ".xml".Length), out int id)) {
                yield return id;
            }
        }
    }

    protected override IEnumerable<FunctionCubeMetadata> Map() {
        IEnumerable<FunctionCubeMetadata> pack = parser.Parse().Select(cube => Cube(cube.Id, cube.Data));
        if (playedParser == null) {
            // No played client (the GMS2 profile): the data pack's cubes alone.
            foreach (FunctionCubeMetadata cube in pack) {
                yield return cube;
            }
            yield break;
        }
        List<FunctionCubeMetadata> played = playedParser.Parse().Select(cube => Cube(cube.Id, cube.Data)).ToList();
        var counts = new PlayedCubeCounts();
        foreach (FunctionCubeMetadata cube in PlayedCubesWin(pack, played, effectIds.Contains, counts, playedEffectIds.Contains)) {
            yield return cube;
        }
        Console.WriteLine($"function cubes: {played.Count} in the played client's object data, {counts.Added} of them only there (added: {string.Join(",", counts.AddedIds)}), "
                          + $"{counts.PackOnly} only in the pack (kept); of {counts.Both} in both, {counts.Same} same, "
                          + $"fields taken from the played client: {(counts.Fields.Count == 0 ? "none" : string.Join(", ", counts.Fields.OrderBy(field => field.Key).Select(field => $"{field.Key} {field.Value}")))}; "
                          + $"first effects kept from the pack, the client's id has no effect data: {counts.PackEffectKept.Count} ({string.Join(",", counts.PackEffectKept)}), "
                          + $"of them with an effect the played client has no file for (the server applies it, the client may show no icon): "
                          + $"{counts.KeptNotInPlayed.Count} ({string.Join(",", counts.KeptNotInPlayed)}); "
                          + $"ids read twice from the played client (the last row taken): {counts.Duplicates}");
    }

    public sealed class PlayedCubeCounts {
        public int Both, Same, Added, PackOnly, Duplicates;
        public readonly List<int> AddedIds = [];
        public readonly List<string> PackEffectKept = [];
        public readonly List<string> KeptNotInPlayed = [];
        public readonly SortedDictionary<string, int> Fields = new(StringComparer.Ordinal);
    }

    // With a played client, its object data is the cube's: the client reads object/<id>.xml (GetObjectData,
    // objectdata.cpp:95-300), so for a cube both have the played row wins, field by field as the client reads it (KR:
    // firstAdditionalEffectID of 18 trophy switches, objectdata.cpp:286-294), and a cube only the played client has is
    // added (KR: the lighting switches 50201169-50201174). A cube only the pack has is kept: placed furniture and items
    // name cubes by id, and no KR cube is pack-only.
    // Chosen here: the client's firstAdditionalEffectID is taken only when an effect of that id has data. The 18 KR
    // trophy switches name 79xxxxxx ids no pack has a file for (50710002: 79010002), where the pack's id is a real buff
    // (90000143, +2 to all four stats for an hour); the server's GiveFirstEffect gives nothing for an id it has no
    // effect for, so taking the client's id would only take the buff away. Such a cube keeps the pack's effect.
    // playedHasEffect names the effects the played client itself has a file for: a kept pack effect it lacks (KR:
    // 50770010's 90000740, which only the pack has) is applied by the server but may show no buff icon, so the log
    // names it. An id the played client has twice is taken from its last row (counted in the log).
    public static IEnumerable<FunctionCubeMetadata> PlayedCubesWin(IEnumerable<FunctionCubeMetadata> pack, IReadOnlyList<FunctionCubeMetadata> played,
            Func<int, bool> hasEffect, PlayedCubeCounts counts, Func<int, bool>? playedHasEffect = null) {
        var playedById = new Dictionary<int, FunctionCubeMetadata>();
        foreach (FunctionCubeMetadata cube in played) {
            if (playedById.ContainsKey(cube.Id)) {
                counts.Duplicates++;
            }
            playedById[cube.Id] = cube;
        }
        var seen = new HashSet<int>();
        foreach (FunctionCubeMetadata packCube in pack) {
            seen.Add(packCube.Id);
            if (!playedById.TryGetValue(packCube.Id, out FunctionCubeMetadata? playedCube)) {
                counts.PackOnly++;
                yield return packCube;
                continue;
            }
            counts.Both++;
            if (playedCube.FirstEffect is { } playedEffect && !hasEffect(playedEffect.Id) && packCube.FirstEffect is { } packEffect && hasEffect(packEffect.Id)) {
                counts.PackEffectKept.Add($"{packCube.Id}:{packEffect.Id}");
                if (playedHasEffect != null && !playedHasEffect(packEffect.Id)) {
                    counts.KeptNotInPlayed.Add($"{packCube.Id}:{packEffect.Id}");
                }
                playedCube = playedCube with { FirstEffect = packEffect };
            }
            bool same = true;
            foreach (System.Reflection.PropertyInfo property in typeof(FunctionCubeMetadata).GetProperties()) {
                if (Json(property.GetValue(packCube)) != Json(property.GetValue(playedCube))) {
                    counts.Fields[property.Name] = counts.Fields.GetValueOrDefault(property.Name) + 1;
                    same = false;
                }
            }
            counts.Same += same ? 1 : 0;
            yield return playedCube;
        }
        foreach (FunctionCubeMetadata playedCube in played) {
            if (seen.Add(playedCube.Id)) {
                counts.Added++;
                counts.AddedIds.Add(playedCube.Id);
                yield return playedById[playedCube.Id];
            }
        }
    }

    private static string Json(object? value) => System.Text.Json.JsonSerializer.Serialize(value);

    private static FunctionCubeMetadata Cube(int id, FunctionCubeRoot functionCubeRoot) {
        FunctionCube functionCube = functionCubeRoot.FunctionCube;

        ConfigurableCube? configurableCube = functionCubeRoot.ConfigurableCube;
        InteractCubeControlType controlType = Enum.TryParse(functionCube.ControlType, out InteractCubeControlType parsed) ? parsed : InteractCubeControlType.None;
        return new FunctionCubeMetadata(
            Id: id,
            RecipeId: functionCube.receipeID,
            ConfigurableCubeType: configurableCube is not null ? (ConfigurableCubeType) configurableCube.id : ConfigurableCubeType.None,
            DefaultState: (InteractCubeState) functionCube.DefaultState,
            ControlType: controlType,
            AutoStateChange: functionCube.AutoStateChange,
            AutoStateChangeTime: functionCube.AutoStateChangeTime,
            Nurturing: ParseNurturing(controlType, functionCube.nurturing)
        ) {
            // Every cube parses with an empty doll node; only the mannequins open the doll window.
            FittingDoll = functionCube.UseUiFunction.ToString() == "FittingDoll" && functionCube.fittingdoll is { } doll
                ? new FunctionCubeMetadata.FittingDollData((Gender) (int) doll.fittingdollGender, doll.fittingdollType)
                : null,
            TriggerTool = functionCube.ControlType == "FunctionUI" && functionCube.UseUiFunction.ToString() == "TriggerTool",
            Summon = functionCube.ControlType == "FunctionUI" && functionCube.UseUiFunction.ToString() == "Summon",
            FirstEffect = ParseFirstEffect(functionCube.firstAdditionalEffect),
        };
    }

    // Every object parses with a firstAdditionalEffect node; only an id other than 0 is a buff (29 KR switches).
    public static FunctionCubeMetadata.FirstEffectData? ParseFirstEffect(FirstAdditionalEffect? effect) {
        if (effect is null || effect.firstAdditionalEffectID <= 0) {
            return null;
        }
        return new FunctionCubeMetadata.FirstEffectData(effect.firstAdditionalEffectID, effect.firstAdditionalEffectLevel,
            effect.firstAdditionalTarget, effect.firstAdditionalRange);
    }

    // Client: ObjectData (commonfiles/objectdata.cpp:321-378) reads the nurturing node of any object; the cube is a
    // pet when its ControlType is Nurturing (0xd, IsNurturingControlType). rewardItem and rewardItemByFeeding are
    // taken only as a list of exactly 3 (id, rarity, amount) and stay item 0 otherwise: 50400283, 50800001/2/3/5/6
    // have no rewardItemByFeeding and are still pets. Every object parses with an empty node, so a cube of another
    // control type, or one without growth stages, has no nurturing.
    public static FunctionCubeMetadata.NurturingData? ParseNurturing(InteractCubeControlType controlType, Nurturing? functionCubeNurturing) {
        if (controlType != InteractCubeControlType.Nurturing || functionCubeNurturing is null) {
            return null;
        }
        FunctionCubeMetadata.NurturingData.Growth[] growth = ParseRequiredGrowth(functionCubeNurturing);
        if (growth.Length == 0) {
            return null;
        }
        return new FunctionCubeMetadata.NurturingData(
            Feed: ParseReward(functionCubeNurturing.rewardItem),
            RewardFeed: ParseReward(functionCubeNurturing.rewardItemByFeeding),
            RequiredGrowth: growth,
            QuestTag: functionCubeNurturing.nurturingQuestTag ?? string.Empty
        ) {
            PetNpcIds = functionCubeNurturing.pluralNpcID ?? [],
        };

        static RewardItem ParseReward(int[]? values) {
            return values is { Length: 3 } ? new RewardItem(itemId: values[0], rarity: (short) values[1], amount: values[2]) : new RewardItem(0, 0, 0);
        }

        // A stage needs its growth and its 3 reward values (requiredGrowth and rewardItemByGrowth, read by stage).
        static FunctionCubeMetadata.NurturingData.Growth[] ParseRequiredGrowth(Nurturing nurturing) {
            int[] required = nurturing.requiredGrowth ?? [];
            int[] rewards = nurturing.rewardItemByGrowth ?? [];
            List<FunctionCubeMetadata.NurturingData.Growth> result = [];
            for (int i = 0; i + 2 < rewards.Length && i / 3 < required.Length; i += 3) {
                result.Add(new FunctionCubeMetadata.NurturingData.Growth(
                    Exp: required[i / 3],
                    Stage: (short) (i / 3 + 1),
                    Reward: new RewardItem(
                        itemId: rewards[i],
                        rarity: (short) rewards[i + 1],
                        amount: rewards[i + 2]
                    )
                ));
            }
            return result.ToArray();
        }
    }
}
