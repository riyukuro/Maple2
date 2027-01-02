using System.Text;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Utils;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest;

// What every table depends on beside the packs' files: the program, the client, the settings, which files there are, and
// what is read before the first table (the features). When one of them is another one, all tables are read again.
public static class ImportSettings {
    // Options whose value decides over rows.
    public static readonly string[] ByValue = [
        FeatureLevels.EnvOption, ServerDropTable.Option, RebuiltTables.Option, AttendGiftReplay.Option, EventReplay.Option,
        XBlockErrors.Option, "MS2_SURVIVAL_CLIENT",
    ];
    // Options that name a place: the files there are compared, so only whether the option is set counts.
    public static readonly string[] ByPresence = [
        "MS2_PLAYED_CLIENT_XML", PlayedXBlocks.Option, PlayedClientOverlay.Option, ServerDataSet.Option, ServerOverlay.Option,
    ];
    // Where the packs are; no row depends on it. What the skills of a server pack change is compared itself (ImportFacts.PackSkills).
    public static readonly string[] NotCompared = ["MS2_DATA_FOLDER", UnchangedPack.DataOption, UnchangedPack.PlayedOption];

    public static IEnumerable<(string Name, uint Value)> Of(PackReads reads, string language, string locale, uint clientVersion) {
        yield return ("program", Program.Value);
        yield return ("language", PackReads.Crc(language));
        yield return ("locale", PackReads.Crc(locale));
        yield return ("client-version", clientVersion);
        yield return ("time-zone", Offsets(TimeZoneInfo.Local));
        foreach (string option in ByValue) {
            yield return (option, PackReads.Crc(Environment.GetEnvironmentVariable(option) ?? string.Empty));
        }
        foreach (string option in ByPresence) {
            yield return (option, string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(option)) ? 0u : 1u);
        }
        yield return ("overlay-added", PackReads.Crc(string.Join('\n', PackTables.PlayedOverlayNames.Order(StringComparer.Ordinal))));
        foreach ((string label, uint names) in reads.Packs) {
            yield return ($"names-{label}", names);
        }
        foreach (string bucket in reads.Loose.Buckets) {
            yield return (bucket, reads.Digest(bucket) ?? 0);
        }
    }

    // The packs write dates without a zone (an item's end, a sale, an event), and the import takes them as this machine's
    // local time (DateTimeExtensions.ToEpochSeconds). In a container that is often UTC, on the machine around it not. The
    // offsets are compared and not the name, which one zone has several of.
    public static uint Offsets(TimeZoneInfo zone) {
        var all = new StringBuilder();
        for (var day = new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Unspecified); day.Year < 2040; day = day.AddDays(1)) {
            all.Append((int) zone.GetUtcOffset(day).TotalMinutes).Append(' ');
        }
        return PackReads.Crc(all.ToString());
    }

    // The program's own files: another version may read the same packs in another way.
    private static readonly Lazy<uint> Program = new(() => {
        var all = new StringBuilder(Environment.Version.ToString());
        foreach (string file in Directory.GetFiles(AppContext.BaseDirectory, "*.dll").Append(ServerDataSet.ManifestPath).Where(System.IO.File.Exists).Order(StringComparer.Ordinal)) {
            all.Append('\n').Append(System.IO.Path.GetFileName(file)).Append(' ').Append(PackReads.Crc(System.IO.File.ReadAllBytes(file)));
        }
        return PackReads.Crc(all.ToString());
    });
}
