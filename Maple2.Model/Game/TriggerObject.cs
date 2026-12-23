using System.Numerics;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Tools;
using Maple2.Tools.Collision;

namespace Maple2.Model.Game;

public interface ITriggerObject : IByteSerializable {
    public int Id { get; }
    public bool Visible { get; }
    // When it was last shown, in FieldManager.FieldTick's time.
    public long ShownTick { get; }
}

public abstract class TriggerObject<T> : ITriggerObject where T : Ms2Trigger {
    public readonly T Metadata;

    public int Id => Metadata.TriggerId;
    public long ShownTick { get; set; }
    private bool visible;
    public bool Visible {
        get => visible;
        set {
            if (value && !visible) {
                ShownTick = Environment.TickCount64;
            }
            visible = value;
        }
    }

    public TriggerObject(T metadata) {
        Metadata = metadata;
    }

    public virtual void WriteTo(IByteWriter writer) {
        writer.WriteInt(Id);
        writer.WriteBool(Visible);
    }
}

public class TriggerObjectSound(Ms2TriggerSound metadata) : TriggerObject<Ms2TriggerSound>(metadata);

public class TriggerObjectMesh : TriggerObject<Ms2TriggerMesh> {
    // The fade the retail server sends for set_mesh without a fade argument and for every set_random_mesh mesh.
    public const int DefaultFade = 3;

    // The mesh's own animations run (TriggerObjectMesh::vfunc_2, triggeractioncli.cpp:643, passes it to the entity's
    // animation controller: 0 stops them). Only set_mesh_animation changes it; a mesh starts with 0 and set_mesh sends it
    // as it is, as the retail server does.
    public bool Animate { get; set; }
    public int Fade { get; set; }
    public float Scale { get; set; }

    public TriggerObjectMesh(Ms2TriggerMesh metadata) : base(metadata) {
        Scale = metadata.Scale;
        Visible = metadata.Visible;
    }

    public override void WriteTo(IByteWriter writer) {
        base.WriteTo(writer);
        writer.WriteBool(Animate);
        writer.WriteInt(Fade); // tenths of a second: the client fades over Fade * 0.1 s
        writer.WriteUnicodeString();
        writer.WriteFloat(Scale);
    }
}

public class TriggerObjectActor(Ms2TriggerActor metadata) : TriggerObject<Ms2TriggerActor>(metadata) {
    public string SequenceName { get; set; } = string.Empty;

    public override void WriteTo(IByteWriter writer) {
        base.WriteTo(writer);
        writer.WriteUnicodeString(SequenceName);
    }
}

public class TriggerObjectRope(Ms2TriggerRope metadata) : TriggerObject<Ms2TriggerRope>(metadata) {
    public bool Animate { get; set; }
    public int Delay { get; set; }

    public override void WriteTo(IByteWriter writer) {
        base.WriteTo(writer);
        writer.WriteBool(Animate);
        writer.WriteInt(Delay);
    }
}

public class TriggerObjectLadder(Ms2TriggerLadder metadata) : TriggerObject<Ms2TriggerLadder>(metadata) {
    public bool Animate { get; set; }
    public int Delay { get; set; }

    public override void WriteTo(IByteWriter writer) {
        base.WriteTo(writer);
        writer.WriteBool(Animate);
        writer.WriteInt(Delay);
    }
}

public class TriggerObjectEffect(Ms2TriggerEffect metadata) : TriggerObject<Ms2TriggerEffect>(metadata) {
    public bool UnknownBool { get; set; }
    public int UnknownInt { get; set; }

    public override void WriteTo(IByteWriter writer) {
        base.WriteTo(writer);
        writer.WriteBool(UnknownBool);
        writer.WriteInt(UnknownInt);
    }
}

public class TriggerObjectCube(Ms2TriggerCube metadata) : TriggerObject<Ms2TriggerCube>(metadata);

public class TriggerObjectCamera(Ms2TriggerCamera metadata) : TriggerObject<Ms2TriggerCamera>(metadata);

// Client 2525 has no agent class: TriggerObject::Create (client/ms2/triggeractioncli.cpp:450) gives an agent the
// base TriggerObject, whose event handler (:435) reads nothing after the id that
// CTriggerService::FUN_141863a90 (client/ms2/triggerservice.cpp:951) takes.
public class TriggerObjectAgent(Ms2TriggerAgent metadata) : TriggerObject<Ms2TriggerAgent>(metadata) {
    public override void WriteTo(IByteWriter writer) {
        writer.WriteInt(Id);
    }
}

public class TriggerBox {
    // Some extra height to compensate for entity height
    private const float EXTRA_HEIGHT = 10f;

    // Extra to check for entity size
    private const float EXTRA_WIDTH = 10f;

    public readonly Ms2TriggerBox Metadata;

    public int Id => Metadata.TriggerId;

    private readonly Prism box;

    // The client tests a point against the box in the box's own frame (TriggerObject::Contains): centred on Position,
    // half Dimensions each way, turned by Rotation.Z degrees about Z (X and Y rotation are not used).
    public TriggerBox(Ms2TriggerBox metadata) {
        Metadata = metadata;

        var center = new Vector2(metadata.Position.X, metadata.Position.Y);
        float width = metadata.Dimensions.X + 2 * EXTRA_WIDTH;
        float length = metadata.Dimensions.Y + 2 * EXTRA_WIDTH;
        float angle = metadata.Rotation.Z % 360f;
        IPolygon shape;
        if (angle == 0) {
            shape = new BoundingBox(center - new Vector2(width / 2, length / 2), center + new Vector2(width / 2, length / 2));
        } else {
            shape = new Rectangle(center, width, length, angle);
        }
        box = new Prism(shape, metadata.Position.Z - metadata.Dimensions.Z / 2 - EXTRA_HEIGHT, metadata.Dimensions.Z + EXTRA_HEIGHT);
    }

    public bool Contains(in Vector3 point) => box.Contains(point);

    public bool Intersects(in IPrism shape) => box.Intersects(shape);

    public override string ToString() {
        return $"Id:{Id}\n- {box}";
    }
}
