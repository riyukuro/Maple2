using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Tools;

namespace Maple2.Model.Game;

public enum GuideObjectType : short {
    Construction = 0,
    Fishing = 1,
    SkillGuide = 2,
}

public interface IGuideObject : IByteSerializable {
    public GuideObjectType Type { get; }
}

public class ConstructionGuideObject : IGuideObject {
    public GuideObjectType Type => GuideObjectType.Construction;

    public void WriteTo(IByteWriter writer) {
        writer.WriteLong(1);
    }
}

public class FishingGuideObject : IGuideObject {
    public GuideObjectType Type => GuideObjectType.Fishing;

    public readonly FishingRodTable.Entry Rod;
    public readonly FishTable.Spot Spot;

    public FishingGuideObject(FishingRodTable.Entry rod, FishTable.Spot spot) {
        Rod = rod;
        Spot = spot;
    }

    public void WriteTo(IByteWriter writer) { }
}

// The guide a magicControl cast's magic follows (SkillMetadataMagicControl). Create body after the common header, as
// CSceneStateGame::OnGuideObject reads type 2 (scenestategame.cpp:12285): long tag (the cast uid), int skill id, short
// level, u8 motion point, u8 attack point, u8 count x (long tag sub, u8 hit index): one record per magic the cast fired,
// as its point tags; a watcher makes one magic model per record at the guide (CSkillMagicControlGuide::vfunc_127,
// cubecraft_1.cpp:1404). The header's direction is a direction vector for this type, not euler degrees.
public class SkillMagicControlGuide : IGuideObject {
    public GuideObjectType Type => GuideObjectType.SkillGuide;

    public long TagId { get; init; }
    public int SkillId { get; init; }
    public short Level { get; init; }
    public byte MotionPoint { get; init; }
    public byte AttackPoint { get; init; }
    public int StartTick { get; init; }
    public IReadOnlyList<(long TagSub, byte Index)> Records { get; init; } = [];

    // Server side only: where it was made (the owner may steer it up to MaxDistance from here, on the same z), when it
    // ends, and whether a newer cast released it (it stops; GuideObject mode 3).
    public System.Numerics.Vector3 Origin { get; init; }
    public float MaxDistance { get; init; }
    public long EndTick { get; init; }
    public bool Released { get; set; }

    public void WriteTo(IByteWriter writer) {
        writer.WriteLong(TagId);
        writer.WriteInt(SkillId);
        writer.WriteShort(Level);
        writer.WriteByte(MotionPoint);
        writer.WriteByte(AttackPoint);
        if (ClientVersion.IsGms2) {
            writer.WriteInt(StartTick); // when the cast began; the Korean client does not take it
        }
        writer.WriteByte((byte) Records.Count);
        foreach ((long tagSub, byte index) in Records) {
            writer.WriteLong(tagSub);
            writer.WriteByte(index);
        }
    }
}

public class BallGuideObject : IGuideObject {
    public GuideObjectType Type => GuideObjectType.Construction;

    private readonly float size;

    public BallGuideObject(float size) {
        this.size = size;
    }

    public void WriteTo(IByteWriter writer) {
        writer.WriteFloat(size);
    }
}
