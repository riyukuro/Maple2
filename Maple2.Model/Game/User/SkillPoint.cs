using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Model.Game;

public class SkillPoint : IByteSerializable {
    public const short RANKS = 2;
    public readonly IDictionary<SkillPointSource, PointRank> Points;

    public int TotalPoints => Points.Values.Sum(pointRank => pointRank.TotalPoints);

    public PointRank this[SkillPointSource type] {
        get => Points[type];
        set => Points[type] = value;
    }


    public SkillPoint() {
        Points = new Dictionary<SkillPointSource, PointRank>();
        foreach (SkillPointSource source in System.Enum.GetValues<SkillPointSource>()) {
            Points[source] = new PointRank();
            foreach (short rank in Enumerable.Range(0, RANKS)) {
                Points[source][rank] = 0;
            }
        }
    }

    public void WriteTo(IByteWriter writer) {
        writer.WriteInt(TotalPoints);
        writer.WriteInt(Points.Count);
        foreach ((SkillPointSource source, PointRank point) in Points) {
            writer.WriteInt((int) source);
            writer.WriteClass<PointRank>(point);
        }
        if (!ClientVersion.IsGms2) {
            writer.WriteInt(); // points every rank gets on top; the global client has none
        }
    }

    public class PointRank : IByteSerializable {
        public IDictionary<short, int> Ranks;

        public int this[short rank] {
            get => Ranks[rank];
            set => Ranks[rank] = value;
        }

        public int TotalPoints => Ranks.Values.Sum();

        public PointRank() {
            Ranks = new Dictionary<short, int>();
        }

        public void WriteTo(IByteWriter writer) {
            writer.WriteInt(Ranks.Count);
            foreach ((short rank, int points) in Ranks) {
                // Ranks are stored 0 (base job) and 1 (awakening), as chapter book
                // and trophy rewards give them. The client keys its points by job
                // rank (job code % 10): 1 for the base job, 2 for awakening. The
                // global client counts them from 0.
                writer.WriteShort(ClientVersion.IsGms2 ? rank : (short) (rank + 1));
                writer.WriteInt(points);
            }
        }
    }
}
