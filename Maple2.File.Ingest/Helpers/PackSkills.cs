using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Serialization;
using M2dXmlGenerator;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.IO.Crypto.Stream;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.Skill;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

// The skills a server pack changes or adds, found by comparing the data that is imported with the game's own: the packs
// the tool's merge left as links beside the one it wrote, or the ones the settings below name. Every one of them is
// checked before a database is touched (PackSkillRules).
// The data folder's skill files are mapped whole, so a change there needs nothing more. Of the played client's the
// mapper takes only what it is known to have other than the data folder; what a pack changed there is laid over the rows
// (Lay), so that the server casts the skill its players see.
public sealed class PackSkills {
    public const string DataOption = "MS2_DATA_FOLDER_UNCHANGED";
    public const string PlayedOption = "MS2_PLAYED_CLIENT_XML_UNCHANGED";
    private const string PackOption = "DATA_PACK";
    private const string SkillFiles = "skill/", PlayedFiles = "skilldata/";
    private const int MaxFile = 64 << 20, MaxDepth = 64, MaxProblems = 20;

    private sealed record Skill(XmlElement Element, List<(short Value, XmlElement Level)> Levels);

    private readonly Dictionary<int, (Skill? Stock, Skill? Changed)> played = [];
    private readonly List<int> both = [];
    private int dataSkills, newDataSkills;
    private bool withPlayed;

    private PackSkills() { }

    // Null when no skill of the data is another than the game's, or nothing tells so. With problems nothing may be imported.
    public static PackSkills? Read(string dataXml, string? playedXml, IReadOnlyCollection<string> replaced, string locale, string env, Func<string, string?> setting, List<string> problems, TextWriter? log = null) {
        string? stockFolder = Set(setting(DataOption)), stockPlayed = Set(setting(PlayedOption)), pack = Set(setting(PackOption));
        bool onePack = playedXml == null || PlayedClientOverlay.SameFile(playedXml, dataXml);
        string? dataStock = Stock(dataXml, stockFolder == null ? null : Path.Combine(stockFolder, Path.GetFileName(dataXml)), DataOption,
            onePack ? [SkillFiles, PlayedFiles] : [SkillFiles], pack, problems);
        string? playedStock = onePack ? null : Stock(playedXml!, stockPlayed, PlayedOption, [PlayedFiles], pack, problems);
        if (problems.Count == 0 && pack == null) {
            if (stockFolder == null) {
                WarnOfCopy(dataXml, DataOption, onePack ? [SkillFiles, PlayedFiles] : [SkillFiles], log);
            }
            if (!onePack && stockPlayed == null) {
                WarnOfCopy(playedXml!, PlayedOption, [PlayedFiles], log);
            }
        }
        if (problems.Count > 0 || (dataStock == null && playedStock == null)) {
            return null;
        }

        var found = new PackSkills { withPlayed = !onePack };
        // The readers are closed before the import opens its own: a pack opens only once on Windows.
        using M2dReader? data = dataStock == null ? null : new M2dReader(dataXml);
        using M2dReader? dataBefore = dataStock == null ? null : new M2dReader(dataStock);
        using M2dReader? client = playedStock == null ? null : new M2dReader(playedXml!);
        using M2dReader? clientBefore = playedStock == null ? null : new M2dReader(playedStock);
        List<PackFileEntry> files = data == null ? [] : Changed(data, dataXml, dataBefore!, dataStock!, SkillFiles, []);
        (M2dReader? now, M2dReader? before) = onePack ? (data, dataBefore) : (client, clientBefore);
        HashSet<string> own = replaced.ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<PackFileEntry> playedFiles = now == null ? [] : Changed(now, onePack ? dataXml : playedXml!, before!, onePack ? dataStock! : playedStock!, PlayedFiles, own);
        HashSet<string> names = now == null ? [] : now.Files.Select(file => file.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool gone = now != null && before!.Files.Any(file => IsPlayed(file.Name) && !own.Contains(file.Name) && !names.Contains(file.Name));
        if (files.Count == 0 && playedFiles.Count == 0 && !gone) {
            return null;
        }

        LoadFilter(data, dataXml, playedXml, onePack ? data : client, locale, env);
        if (files.Count > 0) {
            found.ReadData(data!, dataBefore!, files, problems);
        }
        if (playedFiles.Count > 0 || gone) {
            found.ReadPlayed(now!, before!, playedFiles, own, problems);
        }
        if (problems.Count > MaxProblems) {
            int more = problems.Count - MaxProblems;
            problems.RemoveRange(MaxProblems, more);
            problems.Add($"and {more} more");
        }
        return found.dataSkills + found.played.Count > 0 ? found : null;
    }

    private static string? Set(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsPlayed(string name) => name.StartsWith(PlayedFiles, StringComparison.OrdinalIgnoreCase);

    // The game's own file for one that is imported; null when it is the game's own, or when nothing says it is not.
    private static string? Stock(string path, string? named, string option, string[] folders, string? pack, List<string> problems) {
        if (named != null) {
            if (!System.IO.File.Exists(named)) {
                problems.Add($"{option}: there is no file at path: {named}");
                return null;
            }
            return PlayedClientOverlay.SameFile(named, path) ? null : named;
        }
        if (pack == null) {
            return null;
        }
        string[]? candidates = Beside(path);
        if (candidates == null) {
            return null;
        }
        if (candidates.Length == 1) {
            return candidates[0];
        }
        if (PackChanges(pack, folders, out string? problem)) {
            problems.Add($"{PackOption} changes skills, and nothing tells which of {path} are the game's own: " +
                         $"import the folder that the tool's merge wrote, or name the unchanged one in {option}");
        } else if (problem != null) {
            problems.Add(problem);
        }
        return null;
    }

    // The packs of this name in the folders that the files beside it are linked to; null when it is a link itself: merge
    // writes only the packs that it changed, the others are links to the game's.
    private static string[]? Beside(string path) {
        if (new FileInfo(path).LinkTarget != null) {
            return null;
        }
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return new DirectoryInfo(folder).EnumerateFileSystemInfos()
            .Where(entry => entry.LinkTarget != null)
            .Select(entry => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(entry.LinkTarget!, folder))!, Path.GetFileName(path)))
            .Where(candidate => System.IO.File.Exists(candidate) && !PlayedClientOverlay.SameFile(candidate, path))
            .Distinct().ToArray();
    }

    // Links alone do not make a folder one that merge wrote: somebody may keep the packs of two versions that way. So
    // without the pack nothing is compared, but it is said.
    private static void WarnOfCopy(string path, string option, string[] folders, TextWriter? log) {
        if (log == null || Beside(path) is not [string other]) {
            return;
        }
        using var now = new M2dReader(path);
        using var before = new M2dReader(other);
        int files = folders.Sum(folder => Changed(now, path, before, other, folder, []).Count);
        if (files > 0) {
            log.WriteLine($"{path} has {files} skill files that {other} has not, or not the same. If a server pack was merged into it, its skills are " +
                          $"neither checked nor all taken over: set {PackOption}, or name the folder or file without the pack in {option}, and import again.");
        }
    }

    // Whether the built pack changes a file of one of the folders.
    private static bool PackChanges(string pack, string[] folders, out string? problem) {
        problem = null;
        string list = Path.Combine(pack, "list.json");
        try {
            using JsonDocument document = JsonDocument.Parse(System.IO.File.ReadAllText(list));
            foreach (JsonElement file in document.RootElement.GetProperty("files").EnumerateArray()) {
                if (!file.TryGetProperty("rows", out JsonElement isRows) || isRows.ValueKind != JsonValueKind.True) {
                    continue;
                }
                string hash = file.GetProperty("sha256").GetString() ?? string.Empty;
                if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigitLower)) {
                    throw new FormatException($"file {hash} has no hash in small letters");
                }
                using JsonDocument rows = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(pack, "files", hash)));
                if (rows.RootElement.GetProperty("changes").EnumerateArray().Any(change => change.GetProperty("file").GetString() is { } name
                        && folders.Any(folder => name.StartsWith(folder, StringComparison.OrdinalIgnoreCase)))) {
                    return true;
                }
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException or KeyNotFoundException) {
            problem = $"{PackOption}: {list} is no list of a built pack: {ex.Message}";
        }
        return false;
    }

    // The files of a folder that are new or say something else than the game's. Those the pack did not touch are stored the same.
    private static List<PackFileEntry> Changed(M2dReader now, string nowPath, M2dReader before, string beforePath, string folder, HashSet<string> leftOut) {
        using var nowFile = System.IO.File.OpenHandle(nowPath, share: FileShare.ReadWrite);
        using var beforeFile = System.IO.File.OpenHandle(beforePath, share: FileShare.ReadWrite);
        Dictionary<string, PackFileEntry> stock = before.Files.Where(file => file.Name.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
            .GroupBy(file => file.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(same => same.Key, same => same.Last(), StringComparer.OrdinalIgnoreCase);
        return now.Files.Where(file => file.Name.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && !leftOut.Contains(file.Name))
            .Where(file => !stock.TryGetValue(file.Name, out PackFileEntry? old) || (!SameStored(nowFile, file.FileHeader, beforeFile, old.FileHeader)
                && !now.GetBytes(file).AsSpan().SequenceEqual(before.GetBytes(old))))
            .ToList();
    }

    private static bool SameStored(Microsoft.Win32.SafeHandles.SafeFileHandle a, IPackFileHeader left, Microsoft.Win32.SafeHandles.SafeFileHandle b, IPackFileHeader right) {
        if (left.EncodedFileSize != right.EncodedFileSize || left.FileSize != right.FileSize || left.BufferFlag != right.BufferFlag) {
            return false;
        }
        return Stored(a, left).AsSpan().SequenceEqual(Stored(b, right));
    }

    private static byte[] Stored(Microsoft.Win32.SafeHandles.SafeFileHandle pack, IPackFileHeader header) {
        var bytes = new byte[header.EncodedFileSize];
        for (int read = 0; read < bytes.Length;) {
            int count = RandomAccess.Read(pack, bytes.AsSpan(read), (long) header.Offset + read);
            if (count == 0) {
                throw new EndOfStreamException("The pack ends inside one of its files");
            }
            read += count;
        }
        return bytes;
    }

    // The features and the locale that decide which levels are read, as the import itself sets them.
    private static void LoadFilter(M2dReader? data, string dataXml, string? playedXml, M2dReader? client, string locale, string env) {
        M2dReader dataReader = data ?? new M2dReader(dataXml);
        M2dReader? playedReader = playedXml == null ? null : client ?? new M2dReader(playedXml);
        try {
            Filter.Load(dataReader, locale, env);
            FeatureLevels.Apply();
            if (playedReader != null && FeatureLevels.PlayedEnabled(playedReader, locale, env, out int level) is { } features && level != 0) {
                FeatureLocaleFilter.Features = features;
            }
        } finally {
            if (data == null) {
                dataReader.Dispose();
            }
            if (client == null) {
                playedReader?.Dispose();
            }
        }
    }

    private void ReadData(M2dReader now, M2dReader before, List<PackFileEntry> files, List<string> problems) {
        var rules = new PackSkillRules();
        var stockFiles = new Dictionary<string, PackFileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (PackFileEntry file in before.Files.Where(file => file.Name.StartsWith(SkillFiles, StringComparison.OrdinalIgnoreCase))) {
            stockFiles[file.Name] = file;
            rules.Learn(before.GetXmlDocument(file).DocumentElement!);
        }
        var serializer = new XmlSerializer(typeof(SkillData));
        foreach (PackFileEntry file in files) {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(file.Name), NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id == 0) {
                problems.Add($"{file.Name}: the file's name is no skill id");
                continue;
            }
            string where = $"{file.Name}: skill {id}: ";
            if (!TryLoad(now, file, out XmlDocument? document, out string? unreadable)) {
                problems.Add(where + unreadable);
                continue;
            }
            XmlElement? stock = stockFiles.TryGetValue(file.Name, out PackFileEntry? old) ? before.GetXmlDocument(old).DocumentElement : null;
            List<string> reasons = rules.Problems(document.DocumentElement!, [], stock).ToList();
            if (reasons.Count == 0 && Typed(serializer, document, stock) is { } reason) {
                reasons.Add(reason);
            }
            problems.AddRange(reasons.Select(text => where + text));
            dataSkills++;
            if (stock == null) {
                newDataSkills++;
            }
            both.Add(id);
        }
    }

    // What the mapper would stop at, or leave out without a word.
    private static string? Typed(XmlSerializer serializer, XmlDocument document, XmlElement? stock) {
        SkillData? data;
        try {
            using var reader = new XmlNodeReader(document);
            data = (SkillData?) serializer.Deserialize(reader);
        } catch (InvalidOperationException ex) {
            return ex.InnerException?.Message ?? ex.Message;
        }
        if (document.DocumentElement!["basic"] == null && stock?["basic"] != null) {
            return "its <basic> is gone";
        }
        if (data?.FeatureLocale() is not { } taken) {
            return stock == null ? "its feature or locale is not this server's, so it would be left out" : null;
        }
        if (taken.level.Count == 0) {
            return "it has no level for this server's features and locale";
        }
        return taken.level.GroupBy(level => level.value).FirstOrDefault(same => same.Count() > 1) is { } twice ? $"level {twice.Key}: there twice" : null;
    }

    private void ReadPlayed(M2dReader now, M2dReader before, List<PackFileEntry> files, HashSet<string> leftOut, List<string> problems) {
        // A file that is the same in both is read once.
        HashSet<string> other = files.Select(file => file.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var same = new Dictionary<string, XmlDocument>(StringComparer.OrdinalIgnoreCase);
        var rules = new PackSkillRules();
        var stockFiles = new List<XmlDocument>();
        foreach (PackFileEntry file in before.Files.Where(file => IsPlayed(file.Name))) {
            XmlDocument document = before.GetXmlDocument(file);
            rules.Learn(document.DocumentElement!);
            if (leftOut.Contains(file.Name)) {
                continue; // a file of the overlay folders stands in its place, and that is no change of the pack
            }
            stockFiles.Add(document);
            if (!other.Contains(file.Name)) {
                same[file.Name] = document;
            }
        }
        var nowFiles = new List<XmlDocument>();
        var names = new Dictionary<XmlDocument, string>();
        foreach (PackFileEntry file in now.Files.Where(file => IsPlayed(file.Name) && !leftOut.Contains(file.Name))) {
            if (!same.TryGetValue(file.Name, out XmlDocument? document)) {
                if (!TryLoad(now, file, out document, out string? unreadable)) {
                    problems.Add($"{file.Name}: {unreadable}");
                    continue;
                }
                names[document] = file.Name;
                foreach (XmlElement skill in document.DocumentElement!.ChildNodes.OfType<XmlElement>().Where(child => child.Name == "skill")) {
                    if (!int.TryParse(skill.GetAttribute("id"), NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id == 0) {
                        problems.Add($"{file.Name}: skill '{skill.GetAttribute("id")}': this is no skill id");
                    }
                }
            }
            nowFiles.Add(document);
        }

        Dictionary<int, (XmlElement Skill, List<(short Value, XmlElement Level)> Levels)> stock = Select(stockFiles), changed = Select(nowFiles);
        foreach (int id in stock.Keys.Union(changed.Keys).Order()) {
            Skill? old = stock.TryGetValue(id, out var oldSkill) ? new Skill(oldSkill.Skill, oldSkill.Levels) : null;
            Skill? own = changed.TryGetValue(id, out var ownSkill) ? new Skill(ownSkill.Skill, ownSkill.Levels) : null;
            if (old != null && own != null && (old.Element == own.Element || old.Element.OuterXml == own.Element.OuterXml)) {
                continue;
            }
            played.Add(id, (old, own));
            if (own == null) {
                continue;
            }
            string where = $"{names.GetValueOrDefault(own.Element.OwnerDocument, PlayedFiles)}: skill {id}: ";
            List<string> reasons = rules.Problems(own.Element, ["skill"], old?.Element).ToList();
            if (reasons.Count == 0) {
                if (own.Levels.Count == 0 && old is not { Levels.Count: 0 }) {
                    reasons.Add("it has no level for this server's features and locale");
                } else if (own.Levels.FirstOrDefault(level => level.Value < 1) is { Level: not null } none) {
                    reasons.Add($"level '{none.Level.GetAttribute("value")}': this is no level");
                }
            }
            problems.AddRange(reasons.Select(text => where + text));
        }
    }

    private static Dictionary<int, (XmlElement Skill, List<(short Value, XmlElement Level)> Levels)> Select(List<XmlDocument> files) =>
        PlayedClientSkills.SelectSkills(files, ClientListedRows.Available, (a, b) => PlayedNpcStats.SelectFeatureElement(a, b,
            feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale));

    private static bool TryLoad(M2dReader reader, PackFileEntry file, [NotNullWhen(true)] out XmlDocument? document, [NotNullWhen(false)] out string? problem) {
        document = null;
        problem = null;
        if (file.FileHeader.FileSize > MaxFile) {
            problem = $"more than {MaxFile} bytes";
            return false;
        }
        try {
            // No entity of the file is followed, and its depth is known before a tree is made of it.
            byte[] bytes = reader.GetBytes(file);
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using (var depth = XmlReader.Create(new MemoryStream(bytes), settings)) {
                while (depth.Read()) {
                    if (depth.Depth > MaxDepth) {
                        problem = $"elements in more than {MaxDepth} others";
                        return false;
                    }
                }
            }
            var loaded = new XmlDocument { XmlResolver = null };
            using var content = XmlReader.Create(new MemoryStream(bytes), settings);
            loaded.Load(content);
            if (loaded.DocumentElement?.Name != "ms2") {
                problem = "its first element is not <ms2>";
                return false;
            }
            document = loaded;
            return true;
        } catch (XmlException ex) {
            problem = $"no XML: {ex.Message}";
            return false;
        }
    }

    // All that Lay goes by.
    public IEnumerable<string> Laid() => played.OrderBy(entry => entry.Key)
        .Select(entry => $"{entry.Key}\n{entry.Value.Stock?.Element.OuterXml}\n{entry.Value.Changed?.Element.OuterXml}");

    // Lays the played client's changes of a skill over its row; false when the pack took the skill out.
    public bool Lay(int id, ref SkillMetadataProperty property, ref SkillMetadataState state, Dictionary<short, SkillMetadataLevel> levels) {
        if (!played.TryGetValue(id, out (Skill? Stock, Skill? Changed) skill) || skill.Stock is not { } stock) {
            return true; // a new one is mapped like every skill that only the played client has
        }
        if (skill.Changed is not { } changed) {
            return false;
        }
        property = PackSkillOverlay.Lay(property, PlayedClientSkills.BuildProperty(stock.Element, 0), PlayedClientSkills.BuildProperty(changed.Element, 0));
        state = PackSkillOverlay.Lay(state, PlayedClientSkills.BuildState(id, stock.Element), PlayedClientSkills.BuildState(id, changed.Element));
        foreach ((short value, XmlElement level) in stock.Levels) {
            if (changed.Levels.Find(other => other.Value == value).Level is not { } own) {
                levels.Remove(value);
            } else if (levels.TryGetValue(value, out SkillMetadataLevel? row)) {
                levels[value] = PackSkillOverlay.Lay(row, Build(stock.Element, level, value), Build(changed.Element, own, value));
            }
        }
        if (levels.Count == 0) {
            return false;
        }
        property = property with { MaxLevel = levels.Keys.Max() };
        return true;
    }

    // With the two parts that the client has on the whole skill and the rows on each level.
    public static SkillMetadataLevel Build(XmlElement skill, XmlElement level, short value) => PlayedClientSkills.BuildLevel(skill, level) with {
        Change = Change(skill["basic"]?["changeSkill"], value),
        AutoTargeting = skill["basic"]?["autoTargeting"] is { } aim ? new SkillMetadataAutoTargeting(
            MaxDegree: Real(aim, "autoTargetingMaxDegree"),
            MaxDistance: Real(aim, "autoTargetingMaxDistance"),
            MaxHeight: Real(aim, "autoTargetingMaxHeight"),
            UseMove: Real(aim, "autoTargetUseMove") != 0) : null,
    };

    private static SkillMetadataChange? Change(XmlElement? change, short level) {
        int[] skills = Numbers(change, "changeSkillID"), effects = Numbers(change, "changeSkillCheckEffectID");
        int[] effectLevels = Numbers(change, "changeSkillCheckEffectLevel"), overlaps = Numbers(change, "changeSkillCheckEffectOverlapCount");
        return skills.Length == 0 ? null : new SkillMetadataChange(
            Origin: new SkillMetadataChange.Skill(0, 0),
            Effects: effects.Select((effect, i) => new SkillMetadataChange.Effect(effect, (short) effectLevels.ElementAtOrDefault(i), overlaps.ElementAtOrDefault(i))).ToArray(),
            Skills: skills.Select(id => new SkillMetadataChange.Skill(id, level)).ToArray());
    }

    private static float Real(XmlElement element, string name) =>
        float.TryParse(element.GetAttribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : 0;

    private static int[] Numbers(XmlElement? element, string name) => (element?.GetAttribute(name) ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(text => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0).ToArray();

    // What the import says of them.
    public override string ToString() {
        int added = played.Values.Count(skill => skill.Stock == null), gone = played.Values.Count(skill => skill.Changed == null);
        string text = $"Skills that differ from the game's own: {dataSkills} in the data folder ({newDataSkills} new)";
        if (played.Count > 0) {
            text += $", {played.Count} in the played client ({added} new, {gone} taken out)";
        }
        int[] half = both.Where(id => !played.ContainsKey(id)).ToArray();
        return half.Length == 0 || !withPlayed && played.Count == 0 ? text : text + $"; of skill {string.Join(", ", half.Take(10))}{(half.Length > 10 ? " ..." : string.Empty)} " +
            "only the data folder's file is changed: what the played client has of its own goes first";
    }
}
