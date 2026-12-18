using System.Globalization;
using System.Xml;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

// The season rank rewards of the played client's table/dungeonrankreward.xml. The room window shows a room's
// seasonRankRewardID items from the client's own table (UIDungeonRoomSeasonRankReward::Refresh,
// client/ms2/uidungeonroomdialog.cpp:426, DungeonRoomTable::GetRankReward), and the server mails the items of its
// row (DungeonManager), so the row the client loads is the one to give. DungeonRoomTable::LoadRankRewards
// (commonfiles/dungeonroom.cpp:1127) reads the rows FUN_14028faa0 (commonutil.cpp:1747) keeps: the available ones
// (feature and locale), and of rows with one rewardID the one SelectFeatureElement picks. DungeonRankRewardBase::Load
// (dungeonroom.cpp:293) drops a row with a rank outside 1 to 5; a later <v> of a rank replaces an earlier one.
public static class DungeonRankRewards {
    public const string Table = "table/dungeonrankreward.xml";

    public static Dictionary<int, DungeonRankRewardTable.Entry> Read(XmlDocument document, Func<XmlElement, bool> available,
            Func<XmlElement, XmlElement, XmlElement> select) {
        var results = new Dictionary<int, DungeonRankRewardTable.Entry>();
        if (document.DocumentElement == null) {
            return results;
        }
        var rows = new Dictionary<string, XmlElement>();
        var order = new List<string>();
        foreach (XmlNode node in document.DocumentElement.ChildNodes) {
            if (node is not XmlElement { Name: "DungeonRankReward" } row || !available(row)) {
                continue;
            }
            string key = row.GetAttribute("rewardID");
            if (rows.TryGetValue(key, out XmlElement? kept)) {
                rows[key] = select(kept, row);
            } else {
                rows[key] = row;
                order.Add(key);
            }
        }
        foreach (string key in order) {
            if (!int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id == 0) {
                continue;
            }
            var items = new SortedDictionary<int, DungeonRankRewardTable.Entry.Item>();
            bool valid = true;
            foreach (XmlNode child in rows[key].ChildNodes) {
                if (child is not XmlElement { Name: "v" } v) {
                    continue;
                }
                int rank = Number(v.GetAttribute("rank"));
                if (rank is <= 0 or > 5) {
                    valid = false;
                    break;
                }
                items[rank] = new DungeonRankRewardTable.Entry.Item(Rank: rank, ItemId: Number(v.GetAttribute("itemID")),
                    SystemMailId: Number(v.GetAttribute("systemMailID")));
            }
            if (valid) {
                results[id] = new DungeonRankRewardTable.Entry(Id: id, Items: items.Values.ToArray());
            }
        }
        return results;
    }

    private static int Number(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : 0;
}
