using System.Numerics;
using Maple2.Model.Common;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;
using Maple2.Tools.Extensions;
using Serilog;

namespace Maple2.Server.Game.Manager.Field;

// What the trap cubes (ControlType Skill) and the npc cubes (ControlType InstallNPC: turrets, training dummies, the
// mushroom) of a home do. The client only parses both nodes, so the server drives them: it casts a trap's skill on who
// stands on the cube, and has the npc on the field as long as its cube is on the plot.
// They follow the plot's cubes, compared on the field's tick whenever the plot's cube list has changed (Plot.CubeVersion),
// so a load, a place, a replace, a pickup, a blueprint, a clear and a planner all go one way, and a cube has its skill
// or npc once. Everything here runs on the field's thread, and not at all while the home is empty.
public sealed class HomeTraps(HomeFieldManager field) : IUpdatable {
    // No player farther than this from a trap is in its area (the widest reaches 150 to a side and 200 up), with the
    // hit box of the ride a player sits on. Only a first cut: the area itself is tested after it.
    private const float Reach = 400;
    // The way in: the entry's cell and the ones around it, two blocks up and down.
    private const float EntrySide = 1.5f * Constant.BlockSize;
    private const float EntryHeight = 2 * Constant.BlockSize;

    private sealed class Trap(PlotCube cube) {
        public PlotCube Cube = cube;
        public readonly Vector3B Position = cube.Position;
        public FieldSkill? Skill;
        // The areas of the skill's attacks. The trap does not move, so they are made once.
        public Prism[] Areas = [];
        public readonly int ObjectId = cube.Interact!.Metadata.Id;
        public int NpcObjectId;
        public float Rotation = cube.Rotation;
    }

    private readonly ILogger logger = Log.Logger.ForContext<HomeTraps>();
    private readonly Dictionary<long, Trap> traps = [];
    private readonly Dictionary<int, int> versions = [];
    private readonly List<FieldPlayer> reached = [];
    // The hit box of each reached player, in the same order.
    private readonly List<IPrism> shapes = [];
    private readonly List<FieldSkill> near = [];
    private readonly List<Vector3> entries = [];
    private (int Version, int Area) entriesOf = (-1, -1);

    public void Update(long tickCount) {
        bool changed = false;
        foreach ((int number, Plot plot) in field.Plots) {
            // Read before the cubes: a change in between is compared again on the next tick.
            int version = plot.CubeVersion;
            if (!versions.TryGetValue(number, out int synced) || synced != version) {
                if (!changed) {
                    changed = true;
                    Sync();
                }
                versions[number] = version;
            }
        }
        if (traps.Count == 0) {
            return;
        }

        // Also here: a tick that threw did not reach its end.
        near.Clear();
        reached.Clear();
        shapes.Clear();
        foreach ((_, FieldPlayer player) in field.Players) {
            if (!player.IsDead && Reaches(player)) {
                reached.Add(player);
                shapes.Add(SkillUtils.HitShape(player));
            }
        }
        foreach (Trap trap in traps.Values) {
            if (trap.NpcObjectId != 0) {
                Turn(trap);
            } else if (trap.Skill is { } skill && AnyIn(trap, skill.Position)) {
                near.Add(skill);
            }
        }
        // Each on its own, as the field's entities are: one that throws does not stop the others.
        field.UpdateEach(near);
        near.Clear();
        // No player is held past the tick: the home may be empty on the next.
        reached.Clear();
        shapes.Clear();
    }

    // Only a trap someone is in fires: one that finds nobody sends nothing, and its whole search was most of the cost of
    // a home full of traps.
    private bool AnyIn(Trap trap, Vector3 position) {
        for (int i = 0; i < reached.Count; i++) {
            Vector3 offset = Vector3.Abs(reached[i].Position - position);
            if (offset.X > Reach || offset.Y > Reach || offset.Z > Reach) {
                continue;
            }
            foreach (Prism area in trap.Areas) {
                if (area.Intersects(shapes[i])) {
                    return true;
                }
            }
        }
        return false;
    }

    private void Sync() {
        IReadOnlyDictionary<int, CubeTrapTable.Entry> cubeTraps = field.TableMetadata.CubeTrapTable.Entries;
        var held = new Dictionary<long, PlotCube>();
        foreach ((_, Plot plot) in field.Plots) {
            foreach (PlotCube cube in plot.Cubes.Values) {
                if (cube.Interact is { } interact && cubeTraps.ContainsKey(interact.Metadata.Id)) {
                    held[cube.Id] = cube;
                }
            }
        }
        foreach ((long uid, Trap trap) in traps.ToList()) {
            // A save gives the plot new objects for the same placed cubes (FieldManager.SavePlot): the trap goes on
            // with the new one, so no turret or dummy leaves and comes back with every save.
            if (held.TryGetValue(uid, out PlotCube? cube) && cube.Position == trap.Position && cube.Interact!.Metadata.Id == trap.ObjectId) {
                trap.Cube = cube;
                continue;
            }
            traps.Remove(uid);
            if (trap.NpcObjectId != 0) {
                field.RemoveNpcNow(trap.NpcObjectId);
            }
        }
        foreach ((long uid, PlotCube cube) in held) {
            if (traps.ContainsKey(uid)) {
                continue;
            }
            // Held before it is filled: a cube that fails is logged once and does nothing, and the others get theirs.
            Trap trap = traps[uid] = new Trap(cube);
            try {
                Fill(trap, cubeTraps[trap.ObjectId]);
            } catch (Exception ex) {
                logger.Error(ex, "Cube {ItemId} of home {MapId} got no trap or npc", cube.ItemId, field.MapId);
            }
        }
    }

    private void Fill(Trap trap, CubeTrapTable.Entry entry) {
        PlotCube cube = trap.Cube;
        Vector3 position = cube.Position;
        if (entry.SkillId != 0) {
            if (!field.SkillMetadata.TryGet(entry.SkillId, entry.SkillLevel, out SkillMetadata? skill)) {
                logger.Warning("No skill {SkillId} level {Level} for trap cube {ItemId}", entry.SkillId, entry.SkillLevel, cube.ItemId);
                return;
            }
            // The area lies in the cube's own cell (a trap is a flat cube a player stands in), where a map's cube
            // skill lies on top of its solid cube.
            int interval = (int) CubeSkillRules.Interval(field.Metadata.Property.CubeSkillIntervalTime, field.ServerTableMetadata.ConstantsTable.GlobalCubeSkillIntervalTime).TotalMilliseconds;
            trap.Skill = new FieldSkill(field, FieldManager.NextGlobalId(), field.FieldActor, skill, interval, position) {
                Position = position,
                Source = SkillSource.Cube,
                CubePosition = position,
                CubeUid = cube.Id,
                OwnTargets = Targets,
            };
            trap.Areas = skill.Data.Motions.SelectMany(motion => motion.Attacks).Select(attack => attack.GetRegionPrism(position, 0)).ToArray();
            return;
        }

        if (!field.NpcMetadata.TryGet(entry.NpcId, out NpcMetadata? npc)) {
            logger.Warning("No npc {NpcId} for cube {ItemId}", entry.NpcId, cube.ItemId);
            return;
        }
        if (field.SpawnNpc(npc, position, new Vector3(0, 0, cube.Rotation), cubeUid: cube.Id) is { } fieldNpc) {
            trap.NpcObjectId = fieldNpc.ObjectId;
            field.Broadcast(FieldPacket.AddNpc(fieldNpc));
            field.Broadcast(ProxyObjectPacket.AddNpc(fieldNpc));
        }
    }

    // The npc of a turned cube turns with it.
    private void Turn(Trap trap) {
        float rotation = trap.Cube.Rotation;
        if (rotation == trap.Rotation) {
            return;
        }
        trap.Rotation = rotation;
        if ((field.Mobs.TryGetValue(trap.NpcObjectId, out FieldNpc? npc) || field.Npcs.TryGetValue(trap.NpcObjectId, out npc)) && npc.FixedOnCube) {
            npc.Rotation = new Vector3(0, 0, rotation);
        }
    }

    // A trap's skills take whoever steps on it (their item texts; GMS2 sends the owner's own traps on it, without a
    // match): their applyTarget 5 and 7 are every player here, never a turret or a dummy. The range's own exclusions
    // count as in the field's search: the stun, freeze and dark traps leave a player who jumps (stateHitIgnore 6).
    private IEnumerable<IActor> Targets(Prism[] prisms, SkillMetadataAttack attack) => prisms.Filter(
        attack.Range.Filters() ? reached.Where(player => !RangeTargetSelect.Excludes(attack.Range, player)) : reached, attack.TargetCount);

    // Whether a home's traps and turrets reach the player. In the home's match they reach every participant. Chosen
    // here for the rest of the time: not a player who builds (holds a cube), and not one on the way in (the entry cell
    // or an entry or portal cube, and the cells around it), so no home is a trap to enter or to leave.
    public bool Reaches(FieldPlayer player) {
        if (InMatch(player)) {
            return true;
        }
        if (player.Session.HeldCube is PlotCube) {
            return false;
        }
        Vector3 position = player.Position;
        foreach (Vector3 entry in Entries()) {
            Vector3 offset = Vector3.Abs(position - entry);
            if (offset.X <= EntrySide && offset.Y <= EntrySide && offset.Z <= EntryHeight) {
                return false;
            }
        }
        return true;
    }

    // Whether the damage over time a caster of this home gave the player takes health. Chosen here: the traps' (5% of
    // the full health a tick from the burn and the bleed) do so only to a participant of the home's match; outside one
    // the effect shows and nothing is lost, also once the player has left with it (the burn stays on them).
    public bool Hurts(IActor caster, FieldPlayer player) =>
        caster is not (FieldActor or FieldNpc { CubeUid: not 0 }) || InMatch(player);

    private bool InMatch(FieldPlayer player) => player.Field == field && field.PvpZone is HomePvpField match && match.IsParticipant(player);

    private List<Vector3> Entries() {
        int version = 0;
        foreach ((_, Plot plot) in field.Plots) {
            version += plot.CubeVersion;
        }
        if (entriesOf == (version, field.ActiveArea)) {
            return entries;
        }
        entriesOf = (version, field.ActiveArea);
        entries.Clear();
        List<PlotCube> cubes = [];
        foreach ((_, Plot plot) in field.Plots) {
            cubes.AddRange(plot.Cubes.Values);
        }
        if (field.Home is not null) {
            entries.Add(field.Home.CalculateSafePosition(cubes));
        }
        entries.AddRange(cubes.Where(cube => cube.ItemId is Constant.PortalEntryId or Constant.InteriorPortalCubeId).Select(cube => (Vector3) cube.Position));
        return entries;
    }
}
