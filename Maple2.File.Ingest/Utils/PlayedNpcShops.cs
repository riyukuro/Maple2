using System.Xml;

namespace Maple2.File.Ingest.Utils;

/// <summary>
/// The shop the played client gives each of its NPCs: the shopId of the &lt;environment&gt; it keeps
/// (PlayedNpcStats.SelectEnvironment), read by CNpcData::LoadXml (commonfiles/npcdata.cpp:1453); 0 without one.
/// The data folder's pack names shops that no shop table holds for a few NPCs the played client points at a real
/// shop (KR 11001271 and 11001273, the blue and red star shops of 02010063: pack 155 and 156, client 153 and 154),
/// and their talk opened no shop. <see cref="Select"/> takes the client's shop only then.
/// </summary>
public static class PlayedNpcShops {
    /// <param name="npcFiles">The played client's npcdata files.</param>
    /// <param name="available">The environment filter (feature and locale).</param>
    /// <param name="featureLevel">The level of an enabled feature (0 when unknown or empty).</param>
    /// <param name="locale">The locale the data is ingested for.</param>
    public static Dictionary<int, int> Read(IEnumerable<XmlDocument> npcFiles, Func<XmlElement, bool> available,
            Func<string, int> featureLevel, string locale) {
        var result = new Dictionary<int, int>();
        foreach (XmlDocument document in npcFiles) {
            XmlNodeList? npcs = document.DocumentElement?.SelectNodes("npc");
            if (npcs == null) {
                continue;
            }
            foreach (XmlElement npc in npcs.OfType<XmlElement>()) {
                if (!int.TryParse(npc.GetAttribute("id"), out int id) || id == 0) {
                    continue;
                }
                XmlElement? environment = PlayedNpcStats.SelectEnvironment(npc, available, featureLevel, locale);
                if (environment == null) {
                    continue;
                }
                // a later row of the same id wins, as NpcDataTableCli::Load keeps it
                result[id] = int.TryParse(environment.GetAttribute("shopId"), out int shopId) ? shopId : 0;
            }
        }
        return result;
    }

    /// <summary>
    /// The pack's shop, unless no shop table holds it and the played client's does exist: then the client's. A pack
    /// shop that exists stays (KR 11001003: pack 282, client 305, which is a CN shop), and so does a pack 0 when the
    /// client's is missing too.
    /// </summary>
    /// <param name="packShopId">The data folder pack's shopId.</param>
    /// <param name="playedShopId">The played client's shopId, null when it lacks the NPC.</param>
    /// <param name="shopIds">The shops of the locale: shop_game_info and the beauty shops.</param>
    public static int Select(int packShopId, int? playedShopId, IReadOnlySet<int> shopIds) {
        if (playedShopId is not { } played || played == packShopId || shopIds.Contains(packShopId)) {
            return packShopId;
        }
        return shopIds.Contains(played) ? played : packShopId;
    }
}
