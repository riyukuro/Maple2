using System.Xml.Linq;

namespace Ms2.Formats.Tables;

/// <summary>
/// table/gacha_info.xml as ItemGachaBoxTable::Load (0x14059dea0, itemgachaboxtable.cpp:82) reads it: the &lt;randomBox&gt;
/// rows <see cref="RowPick.Collect"/> keeps, one per randomBoxID (FUN_14028faa0), each attribute by XmlGetAttr over the
/// GachaBoxData defaults (0x14059dcd0: all 0 but coinItemAmount 1). The client keeps them in a map by id.
/// </summary>
public static class GachaBoxTable
{
    public sealed class Box
    {
        public uint RandomBoxId;
        public uint RandomBoxGroup;
        /// <summary>randomBoxSeasonKR, JP, NA, CN (m_nSeason[0..3]).</summary>
        public uint[] Season = new uint[4];
        /// <summary>saleEndDate as written (a CMsTime the client parses; none = 0).</summary>
        public string SaleEndDate;
        public uint Ui;
        public uint IndividualDropBoxId;
        public uint ShopId;
        public uint CoinItemId;
        public uint CoinItemAmount = 1;
        public bool SeasonNumberOnIcon;
        public uint PaymentIconTag;
    }

    /// <summary>The boxes by randomBoxID (the client's std::map order); empty when <paramref name="root"/> is null.</summary>
    public static SortedDictionary<int, Box> Read(XElement root, RowPick pick)
    {
        var map = new SortedDictionary<int, Box>();
        if (root == null) return map;
        foreach (var e in pick.Collect(root, "randomBox", "randomBoxID"))
        {
            var b = new Box();
            TableAttr.UInt(e, "randomBoxID", ref b.RandomBoxId);
            TableAttr.UInt(e, "randomBoxGroup", ref b.RandomBoxGroup);
            TableAttr.UInt(e, "randomBoxSeasonKR", ref b.Season[0]);
            TableAttr.UInt(e, "randomBoxSeasonJP", ref b.Season[1]);
            TableAttr.UInt(e, "randomBoxSeasonNA", ref b.Season[2]);
            TableAttr.UInt(e, "randomBoxSeasonCN", ref b.Season[3]);
            b.SaleEndDate = TableAttr.Str(e, "saleEndDate");
            TableAttr.UInt(e, "ui", ref b.Ui);
            TableAttr.UInt(e, "individualDropBoxID", ref b.IndividualDropBoxId);
            TableAttr.UInt(e, "shopID", ref b.ShopId);
            TableAttr.UInt(e, "coinItemID", ref b.CoinItemId);
            TableAttr.UInt(e, "coinItemAmount", ref b.CoinItemAmount);
            TableAttr.Bool(e, "seasonNumberOnIcon", ref b.SeasonNumberOnIcon);
            TableAttr.UInt(e, "paymentIconTag", ref b.PaymentIconTag);
            map[unchecked((int)b.RandomBoxId)] = b;
        }
        return map;
    }
}
