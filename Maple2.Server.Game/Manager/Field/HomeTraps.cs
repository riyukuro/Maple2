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
    // No player farther than this from a trap is in its area (the widest is 150 to a side and 200 high).
    private const float Reach = 400;
    // The way in: the entry's cell and the ones around it, two blocks up and down.
    private const float EntrySide = 1.5f * Constant.BlockSize;
    private const float EntryHeight = 2 * Constant.BlockSize;

    private sealed class Trap(PlotCube cube) {
        public readonly PlotCube Cube = cube;
        public readonly Vector3B Position = cube.Position;
        public FieldSkill? Skill;
        public int NpcObjectId;
        public float Rotation = cube.Rotation;
    }

    private readonly ILogger logger = Log.Logger.ForContext<HomeTraps>();
    private readonly Dictionary<long, Trap> traps = [];
    private readonly Dictionary<int, int> versions = [];
    private readonly List<FieldPlayer> reached = [];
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

        reached.Clear();
        foreach ((_, FieldPlayer player) in field.Players) {
            if (!player.IsDead && Reaches(player)) {
                reached.Add(player);
            }
        }
        foreach (Trap trap in traps.Values) {
            if (trap.NpcObjectId != 0) {
                Turn(trap);
            } else if (trap.Skill is { } skill && AnyNear(skill.Position)) {
                skill.Update(tickCount);
            }
        }
    }

    private bool AnyNear(Vector3 position) {
        foreach (FieldPlayer player in reached) {
            Vector3 offset = Vector3.Abs(player.Position - position);
            if (offset.X <= Reach && offset.Y <= Reach && offset.Z <= Reach) {
                return true;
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
            if (held.TryGetValue(uid, out PlotCube? cube) && ReferenceEquals(cube, trap.Cube) && cube.Position == trap.Position) {
                continue;
            }
            traps.Remove(uid);
            if (trap.NpcObjectId != 0) {
                field.RemoveNpcNow(trap.NpcObjectId);
            }
        }
        foreach ((long uid, PlotCube cube) in held) {
            if (!traps.ContainsKey(uid)) {
                traps[uid] = Add(cube, cubeTraps[cube.Interact!.Metadata.Id]);
            }
        }
    }

    private Trap Add(PlotCube cube, CubeTrapTable.Entry entry) {
        var trap = new Trap(cube);
        Vector3 position = cube.Position;
        if (entry.SkillId != 0) {
            if (!field.SkillMetadata.TryGet(entry.SkillId, entry.SkillLevel, out SkillMetadata? skill)) {
                logger.Warning("No skill {SkillId} level {Level} for trap cube {ItemId}", entry.SkillId, entry.SkillLevel, cube.ItemId);
                return trap;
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
            return trap;
        }

        if (!field.NpcMetadata.TryGet(entry.NpcId, out NpcMetadata? npc)) {
            logger.Warning("No npc {NpcId} for cube {ItemId}", entry.NpcId, cube.ItemId);
            return trap;
        }
        if (field.SpawnNpc(npc, position, new Vector3(0, 0, cube.Rotation), cubeUid: cube.Id) is { } fieldNpc) {
            trap.NpcObjectId = fieldNpc.ObjectId;
            field.Broadcast(FieldPacket.AddNpc(fieldNpc));
            field.Broadcast(ProxyObjectPacket.AddNpc(fieldNpc));
        }
        return trap;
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
    // match): their applyTarget 5 and 7 are every player here, never a turret or a dummy.
    private IEnumerable<IActor> Targets(Prism[] prisms, int limit) => prisms.Filter(reached, limit);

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
