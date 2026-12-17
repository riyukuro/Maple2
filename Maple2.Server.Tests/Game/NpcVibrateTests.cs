using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Tests.Game;

// An npc's attack with a broken offence sends Vibrate for the vibrate objects its area meets (FieldManager.VibrateAttack,
// VibrateRules.Met). The client never sends it for an npc's cast, so without these the object never breaks: GitHub
// issue #190, where Pamokan's 50100869 in Ignicore (02000317) breaks the wall to the boss's second arena.
[NonParallelizable]
public class NpcVibrateTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Attack_01_F"];
    private static readonly Dictionary<string, (string Name, float Time)[]> Keys = new() {
        ["Attack_01_F"] = [("p0", 0.5f), ("end", 1.2f)],
    };

    private static FieldVibrateEntity Object(string id, Vector3 position, Vector3 size, int hideGroup = 0, Vector3 rotation = default) =>
        new(new FieldEntityId(1, 2, id), position, rotation, 1, new BoundingBox3(), BreakDefense: 80, BreakTick: 6000, VibrateIndex: 0,
            HideGroupId: hideGroup, MaterialTag: "stone", ShapeDimensions: size);

    // A square area of the given side around a point, from z to z + height.
    private static Prism Area(float x, float y, float z, float side = 20, float height = 10) =>
        new(new Rectangle(new Vector2(x, y), side, side, 0), z, height);

    private static readonly SkillMetadataRange BoxRange = new(SkillRegion.Box, 300, 150, 450, 0, 0, default, default, IncludeCasterType.Exclude,
        ApplyTargetType.Hostile, SkillTargetType.None);

    // The box stands on the object's position: half its size each way along x and y, its size up along z. The client's
    // own tag box (its size each way along x and z) would also meet the two areas below and beside it.
    [Test]
    public void ObjectBox_StandsOnTheObjectsPosition() {
        FieldVibrateEntity wall = Object("wall", Vector3.Zero, new Vector3(100, 100, 200));
        Assert.Multiple(() => {
            Assert.That(VibrateRules.Meets(wall, Area(0, 0, 150), BoxRange), Is.True, "inside, above its base");
            Assert.That(VibrateRules.Meets(wall, Area(0, 0, -60), BoxRange), Is.False, "below its base");
            Assert.That(VibrateRules.Meets(wall, Area(80, 0, 50), BoxRange), Is.False, "beyond half its size along x");
            Assert.That(VibrateRules.Meets(wall, Area(0, 80, 50), BoxRange), Is.False, "beyond half its size along y");
            Assert.That(VibrateRules.Meets(wall, Area(55, 0, 50), BoxRange), Is.True, "overlapping its side");
        });
    }

    // A long object turned a quarter about z lies along y.
    [Test]
    public void ObjectBox_TurnsWithTheObjectsRotation() {
        FieldVibrateEntity beam = Object("beam", Vector3.Zero, new Vector3(400, 20, 100), rotation: new Vector3(0, 0, 90));
        Assert.Multiple(() => {
            Assert.That(VibrateRules.Meets(beam, Area(0, 150, 50), BoxRange), Is.True);
            Assert.That(VibrateRules.Meets(beam, Area(150, 0, 50), BoxRange), Is.False);
        });
    }

    // An object of no size has no box: the area meets it when it holds the object's position.
    [Test]
    public void ObjectOfNoSize_IsMetWhenTheAreaHoldsItsPosition() {
        FieldVibrateEntity stone = Object("stone", new Vector3(500, 0, 0), Vector3.Zero);
        Assert.Multiple(() => {
            Assert.That(VibrateRules.Meets(stone, Area(500, 0, -5), BoxRange), Is.True);
            Assert.That(VibrateRules.Meets(stone, Area(530, 0, -5), BoxRange), Is.False);
        });
    }

    [Test]
    public void RangeOfNoShape_MeetsNothing() {
        FieldVibrateEntity wall = Object("wall", Vector3.Zero, new Vector3(100, 100, 200));
        Assert.That(VibrateRules.Meets(wall, Area(0, 0, 150), BoxRange with { Type = SkillRegion.None }), Is.False);
    }

    // Met skips a hidden group's object and one too far from the caster for the area to reach.
    [Test]
    public void Met_SkipsHiddenAndFarObjects() {
        FieldVibrateEntity[] objects = [
            Object("near", Vector3.Zero, new Vector3(100, 100, 200)),
            Object("hidden", Vector3.Zero, new Vector3(100, 100, 200), hideGroup: 1),
            Object("far", new Vector3(0, 9000, 0), new Vector3(100, 100, 200)),
        ];
        List<FieldVibrateEntity> met = VibrateRules.Met(objects, Vector3.Zero, Area(0, 0, 150), BoxRange, id => id == "hidden");
        Assert.That(met.Select(vibrate => vibrate.Id.Id), Is.EqualTo(new[] { "near" }));
    }

    // Each object takes its own vibrate index, as the map loader gives them.
    private void PlaceObjects(params FieldVibrateEntity[] objects) {
        objects = objects.Select((vibrate, index) => vibrate with { VibrateIndex = index }).ToArray();
        var structure = new FieldAccelerationStructure();
        structure.AddEntities(new Dictionary<Vector3S, List<FieldEntity>>(), new Vector3S(short.MaxValue, 0, 0),
            new Vector3S(0, 0, 0), objects.ToList<FieldEntity>(), objects.Length);
        typeof(FieldManager).GetField("<AccelerationStructure>k__BackingField", Any)!.SetValue(Field, structure);
        typeof(FieldManager).GetField("<Vibrate>k__BackingField", Any)!.SetValue(Field, new AiVibrate(objects));
    }

    // The skill with its one attack's broken offence.
    private static SkillMetadata Breaking(int id, int offence) {
        SkillMetadata skill = Skill(id, ("Attack_01_F", "p0"));
        SkillMetadataMotion motion = skill.Data.Motions[0];
        return skill with {
            Data = skill.Data with { Motions = [motion with { Attacks = [motion.Attacks[0] with { BrokenOffence = offence }] }] },
        };
    }

    private static bool Names(byte[] packet, string id) {
        byte[] name = Encoding.ASCII.GetBytes(id);
        return packet.AsSpan().IndexOf(name) >= 0;
    }

    // The npc's attack point sends one Vibrate per object its area meets: the object standing at the npc, not the far
    // one, not the hidden group's.
    [Test]
    public void NpcAttack_SendsVibrateForTheObjectsItsAreaMeets() {
        StartCaster(Rig, Keys, Breaking(50100869, 95));
        PlaceObjects(
            Object("near", npc.Position, new Vector3(150, 150, 300)),
            Object("hidden", npc.Position, new Vector3(150, 150, 300), hideGroup: 1),
            Object("far", npc.Position + new Vector3(0, 9000, 0), new Vector3(150, 150, 300)));
        Cast(50100869);
        test.TakeSent();

        npc.MovementState.StateSkillEvent("p0");

        Assert.That(Sent(SendOp.Vibrate, out List<byte[]> packets), Is.EqualTo(1));
        Assert.That(Names(packets[0], "near"), Is.True);
    }

    // An attack that does not break (offence 0) sends none.
    [Test]
    public void NpcAttackWithoutOffence_SendsNoVibrate() {
        StartCaster(Rig, Keys, Breaking(50100870, 0));
        PlaceObjects(Object("near", npc.Position, new Vector3(150, 150, 300)));
        Cast(50100870);
        test.TakeSent();

        npc.MovementState.StateSkillEvent("p0");

        Assert.That(Sent(SendOp.Vibrate, out _), Is.EqualTo(0));
    }
}
