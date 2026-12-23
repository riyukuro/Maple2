namespace Maple2.Model.Metadata;

// What a placed trap or npc cube does, by function cube (object) id: the object data's skillobject and spawner nodes
// (object/<id>.xml). The client only parses both (commonfiles/objectdata.cpp:222 and :259), so the server drives them.
public record CubeTrapTable(IReadOnlyDictionary<int, CubeTrapTable.Entry> Entries) : Table {
    public static readonly CubeTrapTable Empty = new(new Dictionary<int, Entry>());

    // SkillId, SkillLevel: the skill a trap casts on who stands on it (ControlType Skill; 7 cubes, all at level 1), 0 for
    // none. NpcId: the npc that stands on the cube (ControlType InstallNPC; 6 cubes: the fan, two octopuses, two
    // training dummies and the mushroom, each with one npc at radius 0 and no regen check), 0 for none.
    public record Entry(int SkillId, short SkillLevel, int NpcId);
}
