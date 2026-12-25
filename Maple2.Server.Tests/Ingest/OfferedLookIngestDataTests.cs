using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Xml;
using M2dXmlGenerator;
using Maple2.Database.Extensions;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser.Tools;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Ingest;

// Every palette, hair, makeup and hat of the data the ingest reads: what the client's dialogs offer passes LookRules and a
// value just past it does not. The offered values are read straight from the xml here (the played client's item models with
// MS2_PLAYED_CLIENT_XML, else the pack's items), not from what the ingest stored. Needs MS2_DATA_FOLDER (the data pack's
// folder, with Xml.m2d): the tests call Assert.Ignore without it, so CI runs none of them.
[NonParallelizable]
public class OfferedLookIngestDataTests {
    private const float Past = 0.01f;

    private readonly List<IDisposable> open = [];
    private Dictionary<string, int> features = null!;
    private M2dReader? played;
    private M2dReader pack = null!;
    private string locale = string.Empty;
    private FeatureTable enabled = null!;
    private ColorPaletteTable palettes = null!;
    private Dictionary<int, ItemMetadata> items = null!;
    private ItemMetadata? skinItem;

    [OneTimeSetUp]
    public void Ingest() {
        features = FeatureLocaleFilter.Features;
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        open.Add(pack = new M2dReader(Path.Combine(root!, "Xml.m2d")));
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (!string.IsNullOrEmpty(playedPath) && System.IO.File.Exists(playedPath)) {
            open.Add(played = new M2dReader(playedPath));
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out locale, out string error), Is.True, error);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        Filter.Load(pack, locale, env);
        FeatureLevels.Apply();
        if (played != null && FeatureLevels.PlayedEnabled(played, locale, env, out _) is { } playedFeatures) {
            FeatureLocaleFilter.Features = playedFeatures;
        }
        PackTables.Load(pack, locale);
        enabled = new FeatureTable(new Dictionary<string, int>(FeatureLocaleFilter.Features));
        palettes = (ColorPaletteTable) typeof(TableMapper).GetMethod("ParseColorPaletteTable", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(new TableMapper(pack, "en", played, null, locale), null)!;
        var mapper = new ItemMapper(pack, "en", false, played);
        mapper.Process();
        // As the servers read them back from the metadata db's json columns.
        items = mapper.Results.Where(item => item.Customize.Look != null).ToDictionary(item => item.Id,
            item => item with { Customize = Stored(item.Customize) });
        palettes = (ColorPaletteTable) Stored<Table>(palettes);
        skinItem = mapper.Results.FirstOrDefault(item => item.Id == LookRules.SkinItemId);
        skinItem = skinItem == null ? null : skinItem with { Customize = Stored(skinItem.Customize) };
    }

    // The skin page shows the palette of the item 10100001: each of its rows passes, and no color between the rows does.
    [Test]
    public void EverySkinColorOfThePalettePasses_AndNoOther() {
        if (locale == "NA") {
            // The NA pack has no such item: the check knows no palette and refuses nothing.
            Assert.That(skinItem, Is.Null);
            Assert.That(LookRules.IsSkinOffered(new SkinColor(new Color(1, 2, 3, 255)), default, skinItem, palettes with { ClientRows = true }, out _), Is.True);
            return;
        }
        Assert.That(skinItem, Is.Not.Null);
        int paletteId = skinItem!.Customize.Look?.ColorPalette is > 0 and int own ? own : skinItem.Customize.ColorPalette;
        Assert.That(palettes.Entries.TryGetValue(paletteId, out IReadOnlyDictionary<int, ColorPaletteTable.Entry>? rows), Is.True, $"palette {paletteId}");
        TestContext.Out.WriteLine($"{locale}: palette {paletteId}, {rows!.Count} skin colors, {rows.Values.Count(row => row.AchieveId > 0)} with a trophy, client rows {palettes.ClientRows}");
        Assert.That(rows, Is.Not.Empty);
        var worn = new SkinColor(new Color(1, 255, 1, 255));
        ColorPaletteTable client = palettes with { ClientRows = true };
        Assert.Multiple(() => {
            foreach ((int index, ColorPaletteTable.Entry entry) in rows) {
                Assert.That(LookRules.IsSkinOffered(new SkinColor(entry.Primary, entry.Secondary), worn, skinItem, client, out EquipColor row), Is.True, $"row {index}");
                Assert.That((row.PaletteId, rows[row.Index].AchieveId), Is.EqualTo((paletteId, entry.AchieveId)), $"row {index}");
                Color past = entry.Primary with { Green = (byte) (entry.Primary.Green ^ 0x40) };
                Assert.That(LookRules.IsSkinOffered(new SkinColor(past, entry.Secondary), worn, skinItem, client, out _), Is.False, $"past row {index}");
            }
        });
    }

    private static T Stored<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, PropertyBuilderExtensions.Options), PropertyBuilderExtensions.Options)!;

    [OneTimeTearDown]
    public void Close() {
        FeatureLocaleFilter.Features = features;
        open.ForEach(reader => reader.Dispose());
    }

    private static float[] Floats(string? text) => (text ?? string.Empty).Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)
        .Select(value => float.Parse(value, CultureInfo.InvariantCulture)).ToArray();

    private static float Number(XmlElement element, string name, float missing) => Floats(element.GetAttribute(name)) is [float value, ..] ? value : missing;

    private static Vector3 Vector(XmlElement element, string name) => Floats(element.GetAttribute(name)) is [float x, float y, float z, ..] ? new Vector3(x, y, z) : default;

    // The first named slot of every environment of the items of one kind: the item id and the slot.
    private Dictionary<int, List<(XmlElement Slot, XmlElement? Customize)>> Slots(string kind) {
        var result = new Dictionary<int, List<(XmlElement, XmlElement?)>>();
        if (played == null) {
            foreach (PackFileEntry file in pack.Files.Where(file => file.Name.StartsWith("item/1/", StringComparison.OrdinalIgnoreCase))) {
                foreach (XmlElement environment in pack.GetXmlDocument(file).DocumentElement?.SelectNodes("environment")?.OfType<XmlElement>() ?? []) {
                    Add(int.Parse(Path.GetFileNameWithoutExtension(file.Name)), environment);
                }
            }
            return result;
        }
        var models = new Dictionary<string, XmlElement>();
        foreach (PackFileEntry file in played.Files.Where(file => file.Name.StartsWith("itemmodel/", StringComparison.OrdinalIgnoreCase))) {
            foreach (XmlElement model in played.GetXmlDocument(file).DocumentElement?.SelectNodes("ItemModel")?.OfType<XmlElement>() ?? []) {
                models[model.GetAttribute("id")] = model;
            }
        }
        foreach (PackFileEntry file in played.Files.Where(file => PlayedClientItems.IsItemFile(file.Name))) {
            foreach (XmlElement item in played.GetXmlDocument(file).DocumentElement?.SelectNodes("item")?.OfType<XmlElement>() ?? []) {
                foreach (XmlElement environment in item.SelectNodes("environment")?.OfType<XmlElement>() ?? []) {
                    if (models.TryGetValue(environment["tool"]?.GetAttribute("itemPreset") ?? string.Empty, out XmlElement? model)) {
                        Add(int.Parse(item.GetAttribute("id")), model);
                    }
                }
            }
        }
        return result;

        void Add(int id, XmlElement environment) {
            if (environment.SelectNodes("slots/slot")?.OfType<XmlElement>().FirstOrDefault(slot => slot.GetAttribute("name") != string.Empty) is { } slot
                && slot.GetAttribute("name").Equals(kind, StringComparison.OrdinalIgnoreCase)) {
                (result.TryGetValue(id, out var list) ? list : result[id] = []).Add((slot, environment["customize"]));
            }
        }
    }

    // The items of one kind with a single form of it in the xml, so the values to try are the ones the item has.
    private IEnumerable<(ItemMetadata Item, XmlElement Slot, XmlElement? Customize)> Single(string kind, int least) {
        Dictionary<int, List<(XmlElement Slot, XmlElement? Customize)>> slots = Slots(kind);
        var single = slots.Where(entry => items.ContainsKey(entry.Key) && entry.Value.Select(form => form.Slot.OuterXml).Distinct().Count() == 1).ToList();
        TestContext.Out.WriteLine($"{locale}: {single.Count} {kind} items tried, {slots.Count} in the xml, {slots.Keys.Count(items.ContainsKey)} stored with their limits");
        Assert.That(slots.Keys.Count(items.ContainsKey), Is.GreaterThanOrEqualTo(least));
        Assert.That(single, Has.Count.GreaterThanOrEqualTo(least));
        return single.Select(entry => (items[entry.Key], entry.Value[0].Slot, entry.Value[0].Customize));
    }

    private static void Report(List<string> wrong) => Assert.That(wrong, Is.Empty, $"{wrong.Count}:\n" + string.Join("\n", wrong.Take(20)));

    private static bool Flag(XmlElement? customize, string own, string child, string childFlag) =>
        customize != null && (int.TryParse(customize.GetAttribute(own), out int value) && value != 0
            || int.TryParse(customize[child]?.GetAttribute(childFlag), out int old) && old != 0);

    [Test]
    public void EveryPaletteRow_IsOffered_AndNoneBesideIt() {
        var wrong = new List<string>();
        int rows = 0;
        Assert.That(palettes.ClientRows, Is.True, "the rows are the client's own");
        Assert.That(palettes.Entries.ContainsKey(LookRules.TrophyPaletteId), Is.EqualTo(enabled.IsOn(LookRules.TrophyPaletteFeature)));
        foreach (IGrouping<(int, EquipSlot), ItemMetadata> kind in items.Values.GroupBy(item => (item.Customize.Look!.ColorPalette, item.SlotNames.FirstOrDefault()))) {
            ItemMetadata item = kind.First();
            int palette = item.Customize.Look!.ColorPalette;
            foreach (int id in palettes.Entries.Keys.Where(id => id == palette || id == LookRules.TrophyPaletteId)) {
                foreach ((int index, ColorPaletteTable.Entry row) in palettes.Entries[id]) {
                    rows++;
                    var color = new EquipColor(row.Primary, row.Secondary, row.Tertiary, id, index);
                    if (!Offered(color, item)) wrong.Add($"{item.Id}: palette {id} row {index} refused");
                    if (item.SlotNames.FirstOrDefault() == EquipSlot.FA && row is { EyePrimary: { } eye, EyeTertiary: { } eye2 }
                        && !Offered(new EquipColor(eye, row.Secondary, eye2, id, index), item)) wrong.Add($"{item.Id}: palette {id} row {index} refused for the eyes");
                    foreach (EquipColor beside in (EquipColor[]) [
                        new(Next(row.Primary), row.Secondary, row.Tertiary, id, index), new(row.Primary, Next(row.Secondary), row.Tertiary, id, index),
                        new(row.Primary, row.Secondary, Next(row.Tertiary), id, index), new(row.Primary, row.Secondary, row.Tertiary, id, palettes.Entries[id].Keys.Max() + 1),
                    ]) {
                        if (Offered(beside, item)) wrong.Add($"{item.Id}: palette {id} row {index} passes as {beside}");
                    }
                }
            }
            int other = palettes.Entries.Keys.First(id => id != palette && id != item.Customize.ColorPalette && id != LookRules.TrophyPaletteId);
            (int otherIndex, ColorPaletteTable.Entry otherRow) = palettes.Entries[other].First();
            if (Offered(new EquipColor(otherRow.Primary, otherRow.Secondary, otherRow.Tertiary, other, otherIndex), item)) wrong.Add($"{item.Id}: palette {other} passes");
        }
        TestContext.Out.WriteLine($"{locale}: {rows} palette rows tried, {palettes.Entries.Count} palettes");
        Assert.That(rows, Is.GreaterThan(100));
        Report(wrong);

        bool Offered(EquipColor color, ItemMetadata item) => LookRules.IsColorOffered(color, null, item, palettes, enabled);
        static Color Next(Color color) => new((byte) (color.Blue ^ 1), color.Green, color.Red, color.Alpha);
    }

    // The two sliders of a hair, the presets of its parts, and a dragged part of a ponytail.
    // The client drops the color flag of an item without a palette (ItemModelHead::Load, itemdatastruct.cpp:944).
    [Test]
    public void AnItemWithoutAPalette_MixesNoColor() {
        ItemMetadata[] none = items.Values.Where(item => item.Customize.Look!.ColorPalette == 0).ToArray();
        TestContext.Out.WriteLine($"{locale}: {none.Length} items without a palette");
        Assert.That(none, Is.Not.Empty);
        Assert.That(none.Where(item => item.Customize.Look!.FreeColor).Select(item => item.Id), Is.Empty);
    }

    [Test]
    public void EveryHair_TakesItsSlidersAndPlaces() {
        var wrong = new List<string>();
        foreach ((ItemMetadata item, XmlElement slot, XmlElement? customize) in Single("HR", 200)) {
            XmlElement[] sliders = slot.SelectNodes("scale")!.OfType<XmlElement>().ToArray();
            float[] back = Offers(sliders.ElementAtOrDefault(0)), front = sliders.Length > 1 ? Offers(sliders[1]) : back;
            foreach (float size in back) {
                foreach (float other in front) Try(true, new HairAppearance(default, size, frontLength: other), $"{size} {other}");
            }
            Try(false, new HairAppearance(default, back.Max() + Past, frontLength: front.Max()), "back too long");
            Try(false, new HairAppearance(default, back.Max(), frontLength: Math.Max(front.Max(), back.Max()) + Past), "front too long");
            if (back.Min() > 0) Try(false, new HairAppearance(default, back.Min() - Past, frontLength: front.Max()), "back too short");
            foreach (XmlElement place in slot.SelectNodes("asset/custom")!.OfType<XmlElement>()) {
                (Vector3 position, Vector3 rotation) = (Vector(place, "position"), Vector(place, "rotation"));
                Try(true, new HairAppearance(default, back.Max(), position, rotation, front.Max(), position, rotation), $"preset {position}");
            }
            bool pony = Flag(customize, "translation", "HR", "pony");
            Try(pony, new HairAppearance(default, back.Max(), new Vector3(1.234f, -5.6f, 70), new Vector3(300, -10, 5), front.Max()), "dragged");
            Try(false, new HairAppearance(default, back.Max(), new Vector3(0, 0, LookRules.HairReach + Past), default, front.Max()), "dragged away");

            void Try(bool offered, HairAppearance look, string what) {
                if (LookRules.IsPlaceOffered(look, null, item) != offered) wrong.Add($"{item.Id}: {what} {(offered ? "refused" : "passes")}");
            }
        }
        Report(wrong);
    }

    [Test]
    public void EveryMakeup_TakesItsSliderAndPlaces() {
        var wrong = new List<string>();
        foreach ((ItemMetadata item, XmlElement slot, XmlElement? customize) in Single("FD", 150)) {
            float[] sizes = Offers(slot["scale"]);
            foreach (float size in sizes) Try(true, new DecalAppearance(default, 0, 0, size, 0), $"size {size}");
            Try(false, new DecalAppearance(default, 0, 0, sizes.Max() + Past, 0), "too large");
            foreach (XmlElement place in slot.SelectNodes("decal/custom")!.OfType<XmlElement>()) {
                Vector3 position = Vector(place, "position");
                Try(true, new DecalAppearance(default, position.X, position.Y, sizes.Max(), Vector(place, "rotation").Z), $"preset {position}");
            }
            bool movable = Flag(customize, "translation", "FD", "translation"), turnable = Flag(customize, "rotation", "FD", "rotation");
            float least = movable ? sizes.Min() * LookRules.MakeupSqueeze : sizes.Min();
            Try(true, new DecalAppearance(default, 0, 0, least, 0), "the smallest");
            if (least > Past) Try(false, new DecalAppearance(default, 0, 0, least - Past, 0), "too small");
            foreach (float edge in (float[]) [-LookRules.FaceReach, LookRules.FaceReach]) {
                Try(movable, new DecalAppearance(default, edge, -edge, sizes.Max(), 0), "dragged");
                Try(false, new DecalAppearance(default, edge + Math.Sign(edge) * Past, 0, sizes.Max(), 0), "dragged off the face");
            }
            Try(turnable, new DecalAppearance(default, 0, 0, sizes.Max(), 6.21f), "turned");

            void Try(bool offered, DecalAppearance look, string what) {
                if (LookRules.IsPlaceOffered(look, null, item) != offered) wrong.Add($"{item.Id}: {what} {(offered ? "refused" : "passes")}");
            }
        }
        Report(wrong);
    }

    // The creation window (table/defaultitems.xml): an item is made as the client makes a new one, a place of its list and a
    // value of each of its size lists whether or not the player may change them (CDecalExtraData::vfunc_4 and
    // CHairExtraData::vfunc_4, itemextradata.cpp:471 and 588), and a palette row or no color. The player then sets what the
    // item's flags let him. Each of these looks passes for every default item of every job, of both genders.
    [Test]
    public void EveryDefaultItem_IsTakenAsTheCreationWindowMakesIt() {
        Dictionary<int, List<(XmlElement Slot, XmlElement? Customize)>> hairs = Slots("HR"), makeups = Slots("FD");
        var wrong = new List<string>();
        var tried = new Dictionary<int, int>();
        var genders = new HashSet<(int Job, string Slot, Gender Gender)>();
        int looks = 0, fixedPlaces = 0;
        M2dReader reader = played ?? pack;
        XmlElement root = reader.GetXmlDocument(reader.Files.Single(file => file.Name.Equals("table/defaultitems.xml", StringComparison.OrdinalIgnoreCase))).DocumentElement!;
        foreach (XmlElement row in root.SelectNodes("key/slot/item")!.OfType<XmlElement>()) {
            if (!items.TryGetValue(int.Parse(row.GetAttribute("id")), out ItemMetadata? item)) {
                continue;
            }
            var list = (XmlElement) row.ParentNode!;
            genders.Add((int.Parse(((XmlElement) list.ParentNode!).GetAttribute("jobCode")), list.GetAttribute("name"), item.Limit.Gender));
            if (!tried.TryAdd(item.Id, looks)) {
                continue;
            }
            EquipColor[] colors = Colors(item).ToArray();
            ItemAppearance[] places = Places(item).ToArray();
            foreach (EquipColor color in colors) Try(item, places[0], color);
            foreach (ItemAppearance place in places) Try(item, place, colors[0]);
        }
        TestContext.Out.WriteLine($"{locale}: {looks} looks of {tried.Count} default items tried, {fixedPlaces} makeups whose place and size are fixed");
        Assert.That(tried, Has.Count.GreaterThan(100));
        Assert.That(fixedPlaces, Is.GreaterThan(0));
        foreach (Gender gender in (Gender[]) [Gender.Male, Gender.Female]) {
            foreach (string slot in (string[]) ["HR", "FA", "FD", "CL", "PA", "SH"]) {
                Assert.That(genders.Any(entry => entry.Slot == slot && (entry.Gender == gender || entry.Gender == Gender.All)), Is.True, $"{slot} of {gender}");
            }
        }
        Report(wrong);

        void Try(ItemMetadata item, ItemAppearance look, EquipColor color) {
            looks++;
            look.Color = color;
            if (!LookRules.IsOffered(look, null, item, palettes, enabled)) wrong.Add($"{item.Id}: {look.GetType().Name} {JsonSerializer.Serialize(look, look.GetType(), PropertyBuilderExtensions.Options)} refused");
        }

        // Every row of the item's palette; no color, in both forms it is written, for an item without one.
        IEnumerable<EquipColor> Colors(ItemMetadata item) =>
            palettes.Entries.TryGetValue(item.Customize.Look!.ColorPalette, out IReadOnlyDictionary<int, ColorPaletteTable.Entry>? rows) && rows.Count > 0
                ? rows.Select(entry => new EquipColor(entry.Value.Primary, entry.Value.Secondary, entry.Value.Tertiary, item.Customize.Look.ColorPalette, entry.Key))
                : [EquipColor.None, default];

        IEnumerable<ItemAppearance> Places(ItemMetadata item) {
            if (makeups.TryGetValue(item.Id, out var forms)) {
                foreach ((XmlElement slot, XmlElement? customize) in forms) {
                    foreach (ItemAppearance look in Makeup(slot, customize)) yield return look;
                }
            } else if (hairs.TryGetValue(item.Id, out forms)) {
                foreach ((XmlElement slot, XmlElement? customize) in forms) {
                    foreach (ItemAppearance look in Hair(slot, customize)) yield return look;
                }
            } else {
                yield return new ItemAppearance(default);
            }
        }

        IEnumerable<ItemAppearance> Makeup(XmlElement slot, XmlElement? customize) {
            bool sized = Flag(customize, "scale", "FD", "scale"), movable = Flag(customize, "translation", "FD", "translation"), turnable = Flag(customize, "rotation", "FD", "rotation");
            (Vector3 Position, Vector3 Rotation)[] places = Customs(slot, "decal/custom");
            if (!sized && !movable && !turnable) fixedPlaces++;
            foreach ((Vector3 position, Vector3 rotation) in places) {
                foreach (float size in Sizes(slot["scale"], sized)) {
                    yield return new DecalAppearance(default, position.X, position.Y, size, rotation.Z);
                    if (movable) {
                        yield return new DecalAppearance(default, -LookRules.FaceReach, LookRules.FaceReach, size, rotation.Z);
                        yield return new DecalAppearance(default, 0.123f, -0.321f, size * LookRules.MakeupSqueeze, rotation.Z);
                    }
                    if (!turnable) continue;
                    foreach (float degrees in (float[]) [0, 1, 180, 359, -90, 725]) {
                        yield return new DecalAppearance(default, position.X, position.Y, size, degrees * MathF.PI / 180f);
                    }
                }
            }
        }

        IEnumerable<ItemAppearance> Hair(XmlElement slot, XmlElement? customize) {
            bool sized = Flag(customize, "scale", "HR", "scale"), movable = Flag(customize, "translation", "HR", "pony");
            XmlElement[] sliders = slot.SelectNodes("scale")!.OfType<XmlElement>().ToArray();
            (Vector3 Position, Vector3 Rotation)[][] parts = slot.SelectNodes("asset")!.OfType<XmlElement>().Where(asset => asset.GetAttribute("pony") == "1" && asset["custom"] != null)
                .Select(asset => Customs(asset, "custom")).Take(2).ToArray();
            for (int pick = 0; pick < Math.Max(1, parts.FirstOrDefault()?.Length ?? 0); pick++) {
                (Vector3 Position, Vector3 Rotation) back = parts.Length > 0 ? parts[0][pick] : default, front = parts.Length > 1 ? parts[1][Math.Min(pick, parts[1].Length - 1)] : default;
                foreach (float size in Sizes(sliders.ElementAtOrDefault(0), sized)) {
                    foreach (float other in Sizes(sliders.ElementAtOrDefault(1), sized)) {
                        yield return new HairAppearance(default, size, back.Position, back.Rotation, other, front.Position, front.Rotation);
                    }
                    if (movable) yield return new HairAppearance(default, size, new Vector3(1.5f, -20, 33), new Vector3(170, -80, 12), size, front.Position, front.Rotation);
                }
            }
        }

        static (Vector3 Position, Vector3 Rotation)[] Customs(XmlElement parent, string path) =>
            parent.SelectNodes(path)!.OfType<XmlElement>().Select(custom => (Vector(custom, "position"), Vector(custom, "rotation"))).DefaultIfEmpty().ToArray();
    }

    // The values a new item starts with (ModelFloatList::GetRandomValue, itemdatastruct.cpp:456; 1 without a list) and, where the
    // player may set the size, the ends and the middle of the slider.
    private static float[] Sizes(XmlElement? slider, bool sized) {
        float[] values = Floats(slider?.GetAttribute("value")) is { Length: > 0 } own ? own : [1f];
        if (sized && slider != null) {
            (float min, float max) = (Number(slider, "min", 0), Number(slider, "max", 1));
            values = [.. values, min, (min + max) / 2, max];
        }
        return values.Select(value => Math.Max(value, 0f)).Distinct().ToArray();
    }

    // The presets of a hat, the ends of its three angles, its size, and the place on the hair a hat of the kind takes.
    [Test]
    public void EveryHat_TakesItsAnglesAndPlaces() {
        var wrong = new List<string>();
        foreach ((ItemMetadata item, XmlElement slot, XmlElement? customize) in Single("CP", 2000)) {
            bool attach = Flag(customize, "capAttach", "CP", "attach");
            float[] sizes = Offers(slot["scale"]);
            foreach (float size in sizes) Try(true, new CapAppearance(default, unknown: size), $"size {size}");
            Try(false, new CapAppearance(default, unknown: Math.Max(sizes.Max(), attach ? LookRules.AttachedSize : 0) + Past), "too large");
            foreach (XmlElement place in slot.SelectNodes("asset/custom")!.OfType<XmlElement>()) {
                Try(true, new CapAppearance(default, Vector(place, "position"), Vector(place, "rotation"), unknown: sizes.Max()), "preset");
            }
            Try(false, new CapAppearance(default, new Vector3(77.7f, 0, 0), unknown: sizes.Max()), "no preset");
            Vector3 min = default, max = default;
            foreach (XmlElement turn in slot.SelectNodes("asset/userrotation")!.OfType<XmlElement>()) {
                int axis = "xyz".IndexOf(turn.GetAttribute("axis"), StringComparison.OrdinalIgnoreCase);
                if (axis < 0 || turn.GetAttribute("axis") == string.Empty) continue;
                min[axis] = Math.Min(min[axis], Number(turn, "min", 0));
                max[axis] = Math.Max(max[axis], Number(turn, "max", 0));
            }
            Try(true, new CapAppearance(default, position4: min, unknown: sizes.Max()), "turned to the start");
            Try(true, new CapAppearance(default, position4: max, unknown: sizes.Max()), "turned to the end");
            for (int axis = 0; axis < 3; axis++) {
                Vector3 past = default;
                past[axis] = attach ? 360 + Past : max[axis] + Past;
                Try(false, new CapAppearance(default, position4: past, unknown: sizes.Max()), $"turned past the end of axis {axis}");
            }
            Try(attach, new CapAppearance(default, position3: new Vector3(35.1f, 14.6f, 25.3f), position4: new Vector3(25.4f, -10.9f, -18.2f), unknown: 1f), "put on the hair");
            Try(false, new CapAppearance(default, position3: new Vector3(0, LookRules.HairReach + Past, 0), unknown: sizes.Max()), "put beside the hair");

            void Try(bool offered, CapAppearance look, string what) {
                if (LookRules.IsPlaceOffered(look, null, item) != offered) wrong.Add($"{item.Id}: {what} {(offered ? "refused" : "passes")}");
            }
        }
        Report(wrong);
    }

    // The values a slider gives: its ends and the ones a new item starts with; 1 for an item without a slider.
    private static float[] Offers(XmlElement? slider) => slider == null ? [1f]
        : Floats(slider.GetAttribute("value")).Append(Number(slider, "min", 0)).Append(Number(slider, "max", 1)).Select(value => Math.Max(value, 0f)).Distinct().ToArray();
}
