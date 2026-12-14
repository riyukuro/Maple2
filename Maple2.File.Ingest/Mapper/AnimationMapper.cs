using System.Runtime.CompilerServices;
using Maple2.File.Ingest.Helpers;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser;
using Maple2.File.Parser.Xml;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Mapper;

public class AnimationMapper : TypeMapper<AnimationMetadata> {
    private readonly AniKeyTextParser parser;
    private readonly M2dReader? npcModelReader;

    /// <param name="xmlReader">Xml.m2d, for anikeytext.xml.</param>
    /// <param name="npcModelReader">Resource/Model/Npc.m2d: the npc models anikeytext.xml has no row for are read from
    /// their kfm and kf files (null: anikeytext.xml only).</param>
    public AnimationMapper(M2dReader xmlReader, M2dReader? npcModelReader = null) {
        parser = new AniKeyTextParser(xmlReader);
        this.npcModelReader = npcModelReader;
    }

    protected override IEnumerable<AnimationMetadata> Map() {
        var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AnimationData data in parser.Parse()) {
            foreach (KeyFrameMotion kfm in data.kfm) {
                mapped.Add(kfm.name);
                IEnumerable<(string Name, AnimationSequenceMetadata Sequence)> sequences = kfm.seq.Select(sequence => {
                    List<AnimationKey> keys = sequence.key.Select(key => new AnimationKey(key.name, (float) key.time)).ToList();
                    return (sequence.name,
                        new AnimationSequenceMetadata(
                            Name: sequence.name,
                            Id: (short) sequence.id,
                            Time: (float) (sequence.key.FirstOrDefault(key => key.name == "end")?.time ?? 0), keys)
                        );
                });

                var lookup = new Dictionary<string, AnimationSequenceMetadata>();
                foreach ((string name, AnimationSequenceMetadata sequence) in sequences) {
                    if (!lookup.TryAdd(name, sequence)) {
                        Console.WriteLine($"Ignore Duplicate: {name} for {kfm.name}");
                    }

                }

                yield return new AnimationMetadata(kfm.name, lookup);
            }
        }

        if (npcModelReader == null) {
            yield break;
        }
        // anikeytext.xml lacks some npc models whose motions the client ships (23000400_b_blueluke, 61100150's
        // blackbean, ...): an npc of such a model had no row, so its casts found no sequence and were cancelled. The
        // client reads every model's keys from its kf files, so the rows anikeytext.xml lacks come from there.
        int added = 0;
        foreach (PackFileEntry entry in npcModelReader.Files.Where(file => file.Name.EndsWith(".kfm", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(file => file.Name, StringComparer.Ordinal)) {
            string model = Path.GetFileNameWithoutExtension(entry.Name).ToLowerInvariant();
            if (mapped.Contains(model)) {
                continue;
            }
            AnimationMetadata? row;
            try {
                row = FromModel(npcModelReader, entry.Name);
            } catch (Exception e) when (e is InvalidDataException or IOException) {
                Console.WriteLine($"Animation: skipped {entry.Name}, its pack entries could not be read ({e.GetType().Name}: {e.Message})");
                continue;
            }
            if (row == null) {
                continue;
            }
            mapped.Add(model);
            added++;
            yield return row;
        }
        Console.WriteLine($"Animation: {added} npc models anikeytext.xml lacks read from their kf files");
    }

    /// <summary>
    /// The row of the npc model at <paramref name="kfmEntry"/> of <paramref name="reader"/>, built from its kfm, kf and
    /// companion xml files as anikeytext.xml lists a model (<see cref="KfmTextKeys"/>): a sequence per kfm row by id (its id,
    /// the row's name or else the kf sequence's), its keys the kf's text keys then the xml's, its time the "end" key's.
    /// A row whose kf is missing or unreadable is left out, as the client cannot load it either. Null when the kfm is
    /// unreadable or has no loadable sequence. An unreadable kfm or kf is logged (none on the KR and NA packs).
    /// </summary>
    public static AnimationMetadata? FromModel(M2dReader reader, string kfmEntry) {
        if (Read(reader, kfmEntry) is not { } kfmBytes) {
            return null;
        }
        if (KfmTextKeys.ReadKfm(kfmBytes) is not { } kfm) {
            Console.WriteLine($"Animation: skipped unreadable kfm {kfmEntry}");
            return null;
        }
        string studio = Path.GetFileNameWithoutExtension(kfmEntry);
        var companions = new Dictionary<string, Dictionary<string, List<(string Text, float Time)>>>(StringComparer.Ordinal);
        var lookup = new Dictionary<string, AnimationSequenceMetadata>();
        foreach (KfmTextKeys.Sequence row in kfm.Sequences.OrderBy(sequence => sequence.Id)) {
            string kfEntry = KfmTextKeys.Resolve(kfmEntry, row.KfPath);
            if (Read(reader, kfEntry) is not { } kfBytes) {
                continue;
            }
            if (KfmTextKeys.ReadKf(kfBytes) is not { } kfSequences) {
                Console.WriteLine($"Animation: skipped unreadable kf {kfEntry} of {kfmEntry}");
                continue;
            }
            if (KfmTextKeys.Pick(kfSequences, row.Name) is not { } sequence) {
                continue;
            }
            string name = row.Name.Length > 0 ? row.Name : sequence.Name;

            // the companion xml beside the kf, named as the kfm
            int slash = kfEntry.LastIndexOf('/');
            string xmlEntry = (slash < 0 ? "" : kfEntry[..(slash + 1)]) + studio + ".xml";
            if (!companions.TryGetValue(xmlEntry, out Dictionary<string, List<(string Text, float Time)>>? companion)) {
                companion = Read(reader, xmlEntry) is { } xmlBytes ? KfmTextKeys.ReadCompanionXml(xmlBytes) : [];
                companions[xmlEntry] = companion;
            }

            var keys = new List<AnimationKey>();
            foreach ((string text, float time) in sequence.Keys) {
                keys.Add(new AnimationKey(text, KfmTextKeys.AsWritten(time)));
            }
            string kfName = Path.GetFileNameWithoutExtension(row.KfPath.Replace('\\', '/'));
            if (companion.TryGetValue(kfName, out List<(string Text, float Time)>? extra)) {
                foreach ((string text, float time) in extra) {
                    keys.Add(new AnimationKey(text, KfmTextKeys.AsWritten(time)));
                }
            }
            float end = keys.FirstOrDefault(key => key.Name == "end")?.Time ?? 0;
            if (!lookup.TryAdd(name, new AnimationSequenceMetadata(name, (short) row.Id, end, keys))) {
                Console.WriteLine($"Ignore Duplicate: {name} for {studio}");
            }
        }
        return lookup.Count == 0 ? null : new AnimationMetadata(studio, lookup);
    }

    // the entries of each model pack by name (GetEntry throws on a name the pack lacks, and a kfm names files that are
    // not there)
    private static readonly ConditionalWeakTable<M2dReader, Dictionary<string, PackFileEntry>> Entries = new();

    private static byte[]? Read(M2dReader reader, string entry) {
        Dictionary<string, PackFileEntry> entries = Entries.GetValue(reader, pack => pack.Files
            .GroupBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase));
        return entries.TryGetValue(entry, out PackFileEntry? file) ? reader.GetBytes(file) : null;
    }
}
