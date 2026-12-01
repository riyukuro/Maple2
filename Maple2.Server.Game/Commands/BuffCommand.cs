using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.IO;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Commands;

public class BuffCommand : GameCommand {
    private readonly GameSession session;
    private readonly SkillMetadataStorage skillStorage;

    public BuffCommand(GameSession session, SkillMetadataStorage skillStorage) : base(AdminPermissions.GameMaster, "buff", "Add buff to player.") {
        this.session = session;
        this.skillStorage = skillStorage;

        var id = new Argument<int>("id", "Id of buff to activate.");
        var level = new Option<int>(["--level", "-l"], () => 1, "Buff level.");
        var stack = new Option<int>(["--stack", "-s"], () => 1, "Amount of stacks on the buff.");
        var duration = new Option<int>(["--duration", "-d"], () => -1, "Duration of the buff in seconds.");
        var all = new Option<bool>(["--all", "-a"], () => false, "Apply to all players in the field.");
        var target = new Option<string>(["--target", "-t"], () => string.Empty, "Target player by name.");
        var remove = new Option<bool>(["--remove", "-r"], () => false, "Remove buff from target.");
        var npc = new Option<int?>(["--npc", "-n"], () => null, "Apply to a monster instead (not with --all or --target): its object id, or 0 for the nearest living one.");

        AddArgument(id);
        AddOption(level);
        AddOption(stack);
        AddOption(duration);
        AddOption(all);
        AddOption(target);
        AddOption(remove);
        AddOption(npc);
        this.SetHandler<InvocationContext, int, int, int, int, bool, string, bool, int?>(Handle, id, level, stack, duration, all, target, remove, npc);
    }

    private void Handle(InvocationContext ctx, int buffId, int level, int stack, int duration, bool all, string target, bool remove, int? npcObjectId) {
        if (session.Field is null) return;
        try {
            if (!skillStorage.TryGetEffect(buffId, (short) level, out AdditionalEffectMetadata? _)) {
                ctx.Console.Error.WriteLine($"Invalid buff: {buffId}, level: {level}");
                return;
            }

            if (duration > 0) {
                duration = (int) TimeSpan.FromSeconds(1).TotalMilliseconds * duration;
            }

            long startTick = session.Field.FieldTick;
            if (npcObjectId is not null) {
                if (all || !string.IsNullOrEmpty(target)) {
                    ctx.Console.Error.WriteLine("--npc does not go with --all or --target.");
                    ctx.ExitCode = 1;
                    return;
                }
                HandleNpc(ctx, npcObjectId.Value, buffId, level, stack, duration, remove, startTick);
                return;
            }
            if (all) {
                foreach (FieldPlayer player in session.Field.Players.Values) {
                    if (remove) {
                        player.Buffs.Remove(buffId, session.Player.ObjectId);
                    } else {
                        player.Buffs.AddBuff(session.Player, player, buffId, (short) level, startTick, stacks: stack, durationMs: duration);
                    }

                }
            } else if (!string.IsNullOrEmpty(target)) {
                FieldPlayer? player = session.Field.GetPlayers().Values
                    .FirstOrDefault(player => string.Equals(player.Value.Character.Name, target, StringComparison.OrdinalIgnoreCase));
                if (player is null) {
                    ctx.Console.Error.WriteLine($"Player {target} not found.");
                    return;
                }

                if (remove) {
                    player.Buffs.Remove(buffId, session.Player.ObjectId);
                    return;
                }
                player.Buffs.AddBuff(session.Player, player, buffId, (short) level, startTick, stacks: stack, durationMs: duration);
            } else {
                if (remove) {
                    session.Player.Buffs.Remove(buffId, session.Player.ObjectId);
                    return;
                }
                session.Player.Buffs.AddBuff(session.Player, session.Player, buffId, (short) level, startTick, stacks: stack, durationMs: duration);
            }

            ctx.ExitCode = 0;
        } catch (SystemException ex) {
            ctx.Console.Error.WriteLine(ex.Message);
            ctx.ExitCode = 1;
        }
    }

    // A test way to put an effect on a monster (a snare, a freeze) as a player's skill would, with the GM as its
    // caster: the monster asked for by object id, else the living one nearest to the GM.
    private void HandleNpc(InvocationContext ctx, int objectId, int buffId, int level, int stack, int duration, bool remove, long startTick) {
        IEnumerable<MobAttackRules.Candidate> candidates = session.Field!.Mobs.Values
            .Select(mob => new MobAttackRules.Candidate(mob.ObjectId, mob.Position, mob.IsDead));
        int picked = MobAttackRules.Pick(candidates, objectId == 0 ? null : objectId, session.Player.Position);
        if (picked == 0 || !session.Field.Mobs.TryGetValue(picked, out FieldNpc? npc)) {
            ctx.Console.Error.WriteLine(objectId == 0 ? "No living monster on this map." : $"No monster with object id {objectId}.");
            ctx.ExitCode = 1;
            return;
        }
        if (npc.IsDead && !remove) {
            ctx.Console.Error.WriteLine($"Monster {objectId} is dead.");
            ctx.ExitCode = 1;
            return;
        }

        if (remove) {
            npc.Buffs.Remove(buffId, session.Player.ObjectId);
        } else {
            npc.Buffs.AddBuff(session.Player, npc, buffId, (short) level, startTick, stacks: stack, durationMs: duration);
        }
        bool held = npc.Buffs.EnumerateBuffs(buffId).Count > 0;
        // The npc takes or leaves the stun state at its next update (FieldNpc.Update, MovementState.SetStunned), so
        // the state read now is the one before this change; the line also says whether the stun effects it now holds
        // take it, which is the state it stands in from that update on.
        string line = $"{npc.Value.Metadata.Name} (Id: {npc.Value.Metadata.Id}, ObjectId: {npc.ObjectId}): buff {buffId} {(held ? "held" : "not held")}, state {npc.MovementState.State}, "
            + NpcStunLine(npc.Buffs.Stunned, npc.Buffs.StunBreak, npc.Value.Metadata.Basic.AbnormalImmune);
        ctx.Console.Out.WriteLine(line);
        Serilog.Log.Logger.ForContext<BuffCommand>().Information("buff --npc {Line}", line);
        ctx.ExitCode = 0;
    }

    // Whether the stun effects held take the npc (NpcControlRules.StunTakes), which is the state it stands in from its
    // next update on.
    internal static string NpcStunLine(bool stunned, int stunBreak, int immune) {
        if (!stunned) {
            return "no stun effect held: not stunned from its next update";
        }
        return NpcControlRules.StunTakes(stunBreak, immune)
            ? $"stunned from its next update, unless spawning or in a jump (break {stunBreak} > abnormalImmune {immune})"
            : $"stun effect held, not taken (break {stunBreak} <= abnormalImmune {immune})";
    }
}
