using System;
using System.Collections.Concurrent;
using System.IO;
using Maple2.File.IO;
using Maple2.File.Parser.Flat;
using Maple2.File.Parser.MapXBlock;

namespace Maple2.Server.Tests.Ingest;

// One xblock parser per Exported.m2d for the whole test run. Building one reads and parses every flat/ file into a
// type index (tens of seconds, more under load), and the xblock data tests each built their own from the same file.
// The parser keeps no state between parses (the ingest shares one between its map passes too); its reader stays
// open for the test run. The type index cannot be shared on its own: a parser adds properties to it when built.
internal static class ExportedXBlocks {
    private static readonly ConcurrentDictionary<string, Lazy<XBlockParser>> Parsers = new();

    public static XBlockParser Parser(string exportedPath) =>
        Parsers.GetOrAdd(Path.GetFullPath(exportedPath), path => new Lazy<XBlockParser>(() => {
            var reader = new M2dReader(path);
            return new XBlockParser(reader, new FlatTypeIndex(reader));
        })).Value;
}
