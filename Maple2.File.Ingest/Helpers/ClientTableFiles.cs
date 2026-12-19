using System.Xml;
using System.Xml.Linq;
using M2dXmlGenerator;
using Maple2.File.IO;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.File.Ingest.Helpers;

// How the ingest reads a table from the client's data with the client's own table readers (Ms2.Formats.Tables, a copy
// of MS2Godot's src/Ms2.Formats/Tables in third_party/Ms2.Formats.Tables): Root finds the table file, RowPick picks its
// rows as the client does (IsElementAvailable, CFeatureManager::SelectFeatureElement) at the ingest's LOCALE and feature
// levels (FeatureLocaleFilter, as Program.cs sets it: the data folder's feature tables, then the played client's).
// A reader is then ClientTables.<Table>.Read(ClientTableFiles.Root(...), ClientTableFiles.RowPick()).
public static class ClientTableFiles {
    // The client's row pick at the ingest's locale and feature levels; read the filter when the table is read, after
    // Program.cs has set it.
    public static ClientTables.RowPick RowPick() {
        return new ClientTables.RowPick(FeatureLocaleFilter.Locale, FeatureLocaleFilter.FeatureEnabled,
            feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature));
    }

    // The <ms2> root of table/<name> in the played client's data (MS2_PLAYED_CLIENT_XML; its LOCALE region's
    // table/<locale>/<name> first), else in the data pack (its region's copy first, PackTables.Locale); null when
    // neither has the file or its root is not <ms2> (the client's loaders then read no rows). Without a played client
    // (played null, the GMS2 profile) it is the data pack's file; a pack of null reads the played client's only.
    public static XElement? Root(M2dReader? played, M2dReader? pack, string name) {
        XmlDocument? document = ClientListedRows.PlayedTable(played, FeatureLocaleFilter.Locale, name)
                                ?? ClientListedRows.PlayedTable(pack, PackTables.Locale, name);
        return document == null ? null : ClientTables.RowPick.Ms2Root(document.OuterXml);
    }
}
