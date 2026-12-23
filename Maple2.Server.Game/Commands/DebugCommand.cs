using Maple2.Server.Game.Session;
using System.CommandLine.Invocation;
using System.CommandLine;
using Maple2.Database.Storage;
using System.CommandLine.IO;
using Maple2.Server.Game.Util;
using Maple2.Model.Metadata;
using Maple2.Model.Game.Field;
using System.Numerics;
using Grpc.Core;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Game.Commands;

public class DebugCommand : GameCommand {

    public DebugCommand(GameSession session, NpcMetadataStorage npcStorage, MapDataStorage mapDataStorage, MapMetadataStorage mapMetadataStorage) : base(AdminPermissions.Debug, "debug", "Debug information management.") {
        AddCommand(new DebugNpcAiCommand(session, npcStorage));
        AddCommand(new DebugAnimationCommand(session));
        AddCommand(new DebugSkillsCommand(session));
        AddCommand(new SendRawPacketCommand(session));
        AddCommand(new FloodCommand(session));
        AddCommand(new ResolvePacketCommand(session));
        AddCommand(new DebugQueryCommand(session, mapDataStorage));
        AddCommand(new LogoutCommand(session));
        AddCommand(new ReloadCommandsCommand(session));
        AddCommand(new PrintInventoryCommand(session));
        AddCommand(new ResetHomeCommand(session, mapMetadataStorage));
        AddCommand(new ReloadPlotsCommand(session));
    }

    private class ReloadCommandsCommand : Command {
        private readonly GameSession session;

        public ReloadCommandsCommand(GameSession session) : base("reloadcommands", "Reloads all registered commands.") {
            this.session = session;
            this.SetHandler<InvocationContext>(Handle);
        }

        private void Handle(InvocationContext ctx) {
            try {
                session.CommandHandler.RegisterCommands();

                ctx.Console.Out.WriteLine("Commands reloaded successfully.");
            } catch (Exception e) {
                ctx.Console.Error.WriteLine($"Failed to reload commands: {e.Message}");
            }
        }
    }

    private class DebugNpcAiCommand : Command {
        private readonly GameSession session;
        private readonly NpcMetadataStorage npcStorage;

        public DebugNpcAiCommand(GameSession session, NpcMetadataStorage npcStorage) : base("ai", "Toggles displaying npc AI debug info.") {
            this.session = session;
            this.npcStorage = npcStorage;

            var enable = new Argument<bool?>("enable", () => true, "Enables & disables debug messages. Prints all AI state if true.");

            AddArgument(enable);

            this.SetHandler<InvocationContext, bool?>(Handle, enable);
        }

        private void Handle(InvocationContext ctx, bool? enabled) {
            if (session.Field == null) {
                ctx.Console.Error.WriteLine("No field loaded.");
                return;
            }

            session.Player.DebugAi = enabled ?? true;

            string message = enabled ?? true ? "Enabled" : "Disabled";
            ctx.Console.Out.WriteLine($"{message} AI debug info printing");
        }
    }

    private class DebugAnimationCommand : Command {
        private readonly GameSession session;

        public DebugAnimationCommand(GameSession session) : base("anims", "Prints player animation info.") {
            this.session = session;

            var enable = new Argument<bool?>("enable", () => true, "Enables & disables debug messages. Prints all animation state if true.");

            AddArgument(enable);

            this.SetHandler<InvocationContext, bool?>(Handle, enable);
        }

        private void Handle(InvocationContext ctx, bool? enabled) {
            session.Player.Animation.DebugPrintAnimations = enabled ?? true;

            string message = enabled ?? true ? "Enabled" : "Disabled";
            ctx.Console.Out.WriteLine($"{message} animation debug info printing");
        }
    }

    private class DebugSkillsCommand : Command {
        private readonly GameSession session;

        public DebugSkillsCommand(GameSession session) : base("skills", "Prints player skill packet info.") {
            this.session = session;

            var enable = new Argument<bool?>("enable", () => true, "Enables & disables debug messages. Prints all skill cast packets if true.");

            AddArgument(enable);

            this.SetHandler<InvocationContext, bool?>(Handle, enable);
        }

        private void Handle(InvocationContext ctx, bool? enabled) {
            session.Player.DebugSkills = enabled ?? true;

            string message = enabled ?? true ? "Enabled" : "Disabled";
            ctx.Console.Out.WriteLine($"{message} skill cast packet debug info printing");
        }
    }

    private class SendRawPacketCommand : Command {
        private readonly GameSession session;

        public SendRawPacketCommand(GameSession session) : base("packet", "Sends a raw packet to the server.") {
            this.session = session;

            var packet = new Argument<string[]>("packet", "The raw packet to send.");

            AddArgument(packet);

            this.SetHandler<InvocationContext, string[]>(Handle, packet);
        }

        private void Handle(InvocationContext ctx, string[] packet) {
            // Ensure packet is a valid hex string
            if (packet.Any(x => x.Length % 2 != 0)) {
                ctx.Console.Error.WriteLine("Invalid packet. Each byte must be represented by 2 characters.");
                return;
            }

            // If packet is less than 4 bytes, it's invalid
            if (packet.Length < 4) {
                ctx.Console.Error.WriteLine("Invalid packet. Must be at least 4 bytes (8 characters).");
                return;
            }


            byte[] bytes = packet.Select(x => byte.Parse(x, System.Globalization.NumberStyles.HexNumber)).ToArray();

            session.Send(bytes);
        }
    }

    // The test hook of the abuse checks: a burst of packets handed to this session's packet
    // router as if the client had sent them, so each limit is seen to trigger on its own path (PacketTape). Off unless
    // the server runs with MS2_DEBUG_FLOOD=on (AbuseLimitSetting.DebugFloodOn).
    //   flood tape on|hold|off               keep the last packet of each op code the client sends (hold: keep
    //                                        those, record no more; off: keep none)
    //   flood chat <type> <count> <text>     chat lines of a type (Normal, Party, Guild, World, ...)
    //   flood whisper <count> <name> <text>  whispers to a character
    //   flood trade <count> [name]           trade requests, each cancelled again, to a player in the field (the first other one)
    //   flood replay <op> <count>            the tape's last packet of an op code (Skill: a new cast each, UserSync: as sent)
    // Nothing handed over can run a command: a text that starts with "/" is refused, the tape keeps no command line
    // and replay takes only the ops of ReplayOps. So one flood is at most MaxCount packets (twice that for trade).
    internal class FloodCommand : Command {
        public const int MaxCount = 200;
        // The ops replay hands over: the cast and the position, whose checks it is for. Both are field packets, so
        // they run on the field thread in order with the client's own; another op's handler would run on the pool thread.
        public static readonly IReadOnlySet<RecvOp> ReplayOps = new HashSet<RecvOp> { RecvOp.Skill, RecvOp.UserSync };
        private readonly GameSession session;

        public FloodCommand(GameSession session) : base("flood", "Hands a burst of client packets to the server (abuse check test).") {
            this.session = session;
            var args = new Argument<string[]>("args", "tape on|hold|off; chat <type> <count> <text>; whisper <count> <name> <text>; trade <count> [name]; replay <op> <count>");
            AddArgument(args);
            this.SetHandler<InvocationContext, string[]>(Handle, args);
        }

        // What a flood command hands over (Packets) and its answer to the GM; Packets is null when nothing is handed
        // over (Error then says why, or Text answers a tape command).
        internal readonly record struct Plan(List<(GameSession From, byte[] Packet)>? Packets, string Text, bool Error);

        internal static Plan Build(GameSession session, string[] args, long now, bool enabled) {
            if (!enabled) {
                return new Plan(null, $"The flood test is off on this server ({AbuseLimitSetting.DebugFlood}=on turns it on).", true);
            }
            if (args.Length < 2 || session.Field == null) {
                return new Plan(null, "Usage: flood tape on|hold|off | chat <type> <count> <text> | whisper <count> <name> <text> | trade <count> [name] | replay <op> <count>", true);
            }
            var packets = new List<(GameSession From, byte[] Packet)>();
            switch (args[0].ToLowerInvariant()) {
                case "tape":
                    switch (args[1].ToLowerInvariant()) {
                        case "on":
                            session.Tape ??= new PacketTape();
                            session.Tape.Held = false;
                            break;
                        case "hold" when session.Tape != null:
                            session.Tape.Held = true;
                            break;
                        default:
                            session.Tape = null;
                            break;
                    }
                    return new Plan(null, $"Packet tape {(session.Tape == null ? "off" : session.Tape.Held ? "held" : "on")}", false);
                case "chat" or "whisper" when args.Length >= 4 && string.Join(' ', args[3..]).StartsWith('/'):
                    return new Plan(null, "Flood text cannot be a command.", true);
                case "chat" when args.Length >= 4 && Enum.TryParse(args[1], true, out ChatType type) && Count(args[2]) is { } count:
                    packets.AddRange(Enumerable.Range(0, count).Select(i => (session, PacketTape.ChatLine(type, $"{string.Join(' ', args[3..])} {i + 1}"))));
                    break;
                case "whisper" when args.Length >= 4 && Count(args[1]) is { } count:
                    packets.AddRange(Enumerable.Range(0, count).Select(i => (session, PacketTape.ChatLine(ChatType.WhisperTo, $"{string.Join(' ', args[3..])} {i + 1}", args[2]))));
                    break;
                case "trade" when Count(args[1]) is { } count:
                    FieldPlayer? target = args.Length > 2
                        ? session.Field.TryGetPlayer(args[2], out FieldPlayer? named) ? named : null
                        : session.Field.Players.Values.FirstOrDefault(player => player.Session.CharacterId != session.CharacterId);
                    if (target == null) {
                        return new Plan(null, "No other player in the field.", true);
                    }
                    // A request waits until it is answered or runs out (the sender cannot take it back): the
                    // asked player declines each one, as its client does, so the next request is a new one.
                    for (int i = 0; i < count; i++) {
                        packets.Add((session, PacketTape.TradeRequest(target.Value.Character.Id)));
                        packets.Add((target.Session, PacketTape.TradeDecline(session.CharacterId)));
                    }
                    break;
                case "replay" when args.Length >= 3 && Enum.TryParse(args[1], true, out RecvOp op) && Count(args[2]) is { } count:
                    if (!ReplayOps.Contains(op)) {
                        return new Plan(null, $"Replay takes only {string.Join(" and ", ReplayOps)}.", true);
                    }
                    if (session.Tape?.Last(op) is not { } recorded) {
                        return new Plan(null, $"No {op} packet on the tape (flood tape on first).", true);
                    }
                    packets.AddRange(Enumerable.Range(0, count).Select(i => (session, PacketTape.ForReplay(recorded.Packet, recorded.At, now, i))));
                    break;
                default:
                    return new Plan(null, "Bad flood arguments.", true);
            }
            return new Plan(packets, $"Handed {packets.Count} packets to the server", false);
        }

        private void Handle(InvocationContext ctx, string[] args) {
            Plan plan = Build(session, args, Environment.TickCount64, AbuseLimitSetting.DebugFloodOn);
            if (plan.Packets is not { } packets) {
                (plan.Error ? ctx.Console.Error : ctx.Console.Out).WriteLine(plan.Text);
                return;
            }
            Serilog.Log.Logger.ForContext<FloodCommand>().Information("Flood test: {Player} ({CharacterId}) hands {Count} packets to the server: {Args}",
                session.PlayerName, session.CharacterId, packets.Count, string.Join(' ', args));
            // Handed over from a pool thread, as the receive thread hands them: this command runs inside the field's
            // packet batch (UserChat is a field packet), so a field packet handed over here would join the batch
            // being run. From the pool thread it waits for the batch to end and runs in the next one, in order.
            Task.Run(() => {
                try {
                    foreach ((GameSession from, byte[] packet) in packets) {
                        from.OnPacket?.Invoke(from, new ByteReader(packet, 0));
                    }
                } catch (Exception ex) {
                    Serilog.Log.Logger.ForContext<FloodCommand>().Error(ex, "Flood test of {Player}: a handler failed", session.PlayerName);
                }
            });
            ctx.Console.Out.WriteLine(plan.Text);
        }

        private static int? Count(string value) => int.TryParse(value, out int count) && count is > 0 and <= MaxCount ? count : null;
    }

    private class ResolvePacketCommand : Command {
        private readonly GameSession session;

        public ResolvePacketCommand(GameSession session) : base("resolve", "Try to resolve packet") {
            this.session = session;

            var packet = new Argument<string>("opcode", "The packet opcode to try resolve.");

            AddArgument(packet);

            this.SetHandler<InvocationContext, string>(Handle, packet);
        }

        private void Handle(InvocationContext ctx, string packet) {
            PacketStructureResolver? resolver = PacketStructureResolver.Parse(packet);
            if (resolver == null) {
                ctx.Console.Error.WriteLine("Failed to resolve packet. Possible ways to use the opcode: 81 0081 0x81 0x0081");
                return;
            }

            resolver.Start(session);
        }
    }

    private class DebugQueryCommand : Command {
        public DebugQueryCommand(GameSession session, MapDataStorage mapDataStorage) : base("query", "Tests entity spatial queries.") {
            AddCommand(new DebugQuerySpawnCommand(session, mapDataStorage));
            AddCommand(new DebugQueryFluidCommand(session, mapDataStorage));
            AddCommand(new DebugQueryVibrateCommand(session, mapDataStorage));
            AddCommand(new DebugQuerySellableTileCommand(session, mapDataStorage));
            AddCommand(new DebugQueryBlockUnderPlayerCommand(session));
        }

        private class DebugQuerySpawnCommand : Command {
            private readonly GameSession session;
            private readonly MapDataStorage mapDataStorage;

            public DebugQuerySpawnCommand(GameSession session, MapDataStorage mapDataStorage) : base("spawns", "Searches for nearby valid mob spawn points.") {
                this.session = session;
                this.mapDataStorage = mapDataStorage;

                var radius = new Argument<float>("radius", () => 300, "Sphere radius of query.");

                AddArgument(radius);

                this.SetHandler<InvocationContext, float>(Handle, radius);
            }

            private void Handle(InvocationContext ctx, float radius) {
                if (session.Field is null) return;

                if (!session.Field.MapMetadata.TryGet(session.Field.MapId, out MapMetadata? map)) {
                    return;
                }

                if (!mapDataStorage.TryGet(map.XBlock, out FieldAccelerationStructure? mapData)) {
                    return;
                }

                Vector3 center = session.Player.Position;
                Vector3S cell = FieldAccelerationStructure.PointToCell(center);

                ctx.Console.Out.WriteLine($"Player at {center.X} {center.Y} {center.Z} in cell {cell.X} {cell.Y} {cell.Z}");

                mapData.QuerySpawns(session.Player.Position, radius, (spawn) => {
                    Vector3 center = spawn.Position;
                    Vector3S cell = FieldAccelerationStructure.PointToCell(center);

                    ctx.Console.Out.WriteLine($"Mob spawn found at {center.X} {center.Y} {center.Z} in cell {cell.X} {cell.Y} {cell.Z}");
                });
            }
        }

        private class DebugQueryFluidCommand : Command {
            private readonly GameSession session;
            private readonly MapDataStorage mapDataStorage;

            public DebugQueryFluidCommand(GameSession session, MapDataStorage mapDataStorage) : base("fluids", "Searches for nearby fluids.") {
                this.session = session;
                this.mapDataStorage = mapDataStorage;

                var x = new Argument<float>("x", () => 300, "How far along the x axis to search from the player.");
                var y = new Argument<float>("y", () => 300, "How far along the y axis to search from the player.");
                var z = new Argument<float>("z", () => 300, "How far along the z axis to search from the player.");

                AddArgument(x);
                AddArgument(y);
                AddArgument(z);

                this.SetHandler<InvocationContext, float, float, float>(Handle, x, y, z);
            }

            private void Handle(InvocationContext ctx, float x, float y, float z) {
                if (session.Field is null) return;

                if (!session.Field.MapMetadata.TryGet(session.Field.MapId, out MapMetadata? map)) {
                    return;
                }

                if (!mapDataStorage.TryGet(map.XBlock, out FieldAccelerationStructure? mapData)) {
                    return;
                }

                Vector3 center = session.Player.Position;
                Vector3S cell = FieldAccelerationStructure.PointToCell(center);

                ctx.Console.Out.WriteLine($"Player at {center.X} {center.Y} {center.Z} in cell {cell.X} {cell.Y} {cell.Z}");

                mapData.QueryFluidsCenter(session.Player.Position, 2 * new Vector3(x, y, z), (fluid) => {
                    Vector3 center = fluid.Position;
                    Vector3S cell = FieldAccelerationStructure.PointToCell(center);
                    string fluidType = !fluid.IsSurface ? "Deep fluid" : fluid.IsShallow ? "Shallow fluid" : "Fluid";

                    ctx.Console.Out.WriteLine($"{fluidType} found at {center.X} {center.Y} {center.Z} in cell {cell.X} {cell.Y} {cell.Z}");
                });
            }
        }

        private class DebugQueryVibrateCommand : Command {
            private readonly GameSession session;
            private readonly MapDataStorage mapDataStorage;

            public DebugQueryVibrateCommand(GameSession session, MapDataStorage mapDataStorage) : base("vibrate", "Searches for nearby vibrate objects.") {
                this.session = session;
                this.mapDataStorage = mapDataStorage;

                var x = new Argument<float>("x", () => 300, "How far along the x axis to search from the player.");
                var y = new Argument<float>("y", () => 300, "How far along the y axis to search from the player.");
                var z = new Argument<float>("z", () => 300, "How far along the z axis to search from the player.");

                AddArgument(x);
                AddArgument(y);
                AddArgument(z);

                this.SetHandler<InvocationContext, float, float, float>(Handle, x, y, z);
            }

            private void Handle(InvocationContext ctx, float x, float y, float z) {
                if (session.Field is null) return;

                if (!session.Field.MapMetadata.TryGet(session.Field.MapId, out MapMetadata? map)) {
                    return;
                }

                if (!mapDataStorage.TryGet(map.XBlock, out FieldAccelerationStructure? mapData)) {
                    return;
                }

                Vector3 center = session.Player.Position;
                Vector3S cell = FieldAccelerationStructure.PointToCell(center);

                ctx.Console.Out.WriteLine($"Player at {center.X} {center.Y} {center.Z} in cell {cell.X} {cell.Y} {cell.Z}");

                int count = 0;
                mapData.QueryVibrateObjectsCenter(session.Player.Position, 2 * new Vector3(x, y, z), (vibrate) => {
                    Vector3 center = vibrate.Position;
                    Vector3S cell = FieldAccelerationStructure.PointToCell(center);

                    count++;

                    ctx.Console.Out.WriteLine($"Vibrate object found at {center.X} {center.Y} {center.Z} in cell {cell.X} {cell.Y} {cell.Z}");
                });

                ctx.Console.Out.WriteLine($"Vibrate object count: {count}");
            }
        }

        private class DebugQuerySellableTileCommand : Command {
            private readonly GameSession session;
            private readonly MapDataStorage mapDataStorage;

            public DebugQuerySellableTileCommand(GameSession session, MapDataStorage mapDataStorage) : base("sellable", "Searches for nearby sellable tiles.") {
                this.session = session;
                this.mapDataStorage = mapDataStorage;

                var x = new Argument<float>("x", () => 300, "How far along the x axis to search from the player.");
                var y = new Argument<float>("y", () => 300, "How far along the y axis to search from the player.");
                var z = new Argument<float>("z", () => 300, "How far along the z axis to search from the player.");

                AddArgument(x);
                AddArgument(y);
                AddArgument(z);

                this.SetHandler<InvocationContext, float, float, float>(Handle, x, y, z);
            }

            private void Handle(InvocationContext ctx, float x, float y, float z) {
                if (session.Field is null) return;

                if (!session.Field.MapMetadata.TryGet(session.Field.MapId, out MapMetadata? map)) {
                    return;
                }

                if (!mapDataStorage.TryGet(map.XBlock, out FieldAccelerationStructure? mapData)) {
                    return;
                }

                Vector3 center = session.Player.Position;
                Vector3S cell = FieldAccelerationStructure.PointToCell(center);

                ctx.Console.Out.WriteLine($"Player at {center.X} {center.Y} {center.Z} in cell {cell.X} {cell.Y} {cell.Z}");

                mapData.QuerySellableTilesCenter(session.Player.Position, 2 * new Vector3(x, y, z), (sellableTile) => {
                    Vector3 position = sellableTile.Position;
                    Vector3S toCell = FieldAccelerationStructure.PointToCell(position);


                    ctx.Console.Out.WriteLine($"SellableGroupId {sellableTile.SellableGroup} found at {position.X} {position.Y} {position.Z} in cell {toCell.X} {toCell.Y} {toCell.Z}");
                });
            }
        }

        private class DebugQueryBlockUnderPlayerCommand : Command {
            private readonly GameSession session;

            public DebugQueryBlockUnderPlayerCommand(GameSession session) : base("block", "Searches for the block under the player.") {
                this.session = session;

                this.SetHandler<InvocationContext>(Handle);
            }

            private void Handle(InvocationContext ctx) {
                if (session.Field is null) return;

                bool found = false;
                session.Field.AccelerationStructure?.FindBlockUnderPlayer(session.Player.Position, entity => {
                    found = true;
                    ctx.Console.Out.WriteLine($"Block under player: {entity}");
                });

                if (!found) {
                    ctx.Console.Out.WriteLine("No block found under player.");
                }
            }
        }
    }

    private class LogoutCommand : Command {
        private readonly GameSession session;

        public LogoutCommand(GameSession session) : base("logout", "Logs out.") {
            this.session = session;

            this.SetHandler<InvocationContext>(Handle);
        }

        private void Handle(InvocationContext ctx) {
            ctx.Console.Out.WriteLine("Logging out...");
            session.CutAfterHandler(); // the client did not close anything itself
        }
    }

    private class PrintInventoryCommand : Command {
        private readonly GameSession session;

        public PrintInventoryCommand(GameSession session) : base("print-inventory", "Print player inventory items.") {
            this.session = session;

            var tab = new Argument<string>("tab", $"Inventory tab to print. One of: {string.Join(", ", Enum.GetNames(typeof(InventoryType)))}");

            AddArgument(tab);
            this.SetHandler<InvocationContext, string>(Handle, tab);
        }

        private void Handle(InvocationContext ctx, string tab) {
            try {
                if (!Enum.TryParse(tab, true, out InventoryType inventoryType)) {
                    ctx.Console.Error.WriteLine($"Invalid inventory tab: {tab}. Must be one of: {string.Join(", ", Enum.GetNames(typeof(InventoryType)))}");
                    ctx.ExitCode = 1;
                    return;
                }

                ctx.Console.Out.WriteLine(session.Item.Inventory.Print(inventoryType));
                ctx.ExitCode = 0;
            } catch (SystemException ex) {
                ctx.Console.Error.WriteLine(ex.Message);
                ctx.ExitCode = 1;
            }
        }
    }

    private class ResetHomeCommand : Command {
        private readonly GameSession session;
        private readonly MapMetadataStorage mapMetadata;

        public ResetHomeCommand(GameSession session, MapMetadataStorage mapMetadata) : base("reset-home", "Resets the player's home to default values.") {
            this.session = session;
            this.mapMetadata = mapMetadata;

            this.SetHandler<InvocationContext>(Handle);
        }

        private void Handle(InvocationContext ctx) {
            using GameStorage.Request db = session.GameStorage.Context();
            long indoorId = session.Player.Value.Home.Indoor.Id;
            int number = session.Player.Value.Home.Indoor.Number;
            if (!mapMetadata.TryGetUgc(Constant.DefaultHomeMapId, out UgcMapMetadata? metadata)) {
                return;
            }

            if (!metadata.Plots.TryGetValue(number, out UgcMapGroup? group)) {
                return;
            }
            session.Player.Value.Home = new Home {
                AccountId = session.AccountId,
                Indoor = new PlotInfo(group) {
                    OwnerId = session.AccountId,
                    Id = indoorId,
                    MapId = Constant.DefaultHomeMapId,
                    Name = string.Empty,
                    Number = number,
                    ExpiryTime = 0,
                },
            };
            ctx.Console.Out.WriteLine("Player home has been reset to default values. Relog now to apply changes.");
        }
    }

    private class ReloadPlotsCommand : Command {
        private readonly GameSession session;

        public ReloadPlotsCommand(GameSession session) : base("reload-plots", "Request a reload for all plots in world for current map.") {
            this.session = session;

            this.SetHandler<InvocationContext>(Handle);
        }

        private void Handle(InvocationContext ctx) {
            if (session.Field == null) {
                ctx.Console.Error.WriteLine("No field loaded.");
                return;
            }
            try {
                session.World.UpdateFieldPlot(new FieldPlotRequest {
                    MapId = -1,
                });
            } catch (RpcException ex) {
                ctx.Console.Error.WriteLine($"The World server did not take the reload: {ex.StatusCode}");
                ctx.ExitCode = 1;
                return;
            }
            ctx.Console.Out.WriteLine("Requested reload for all plots in current map.");
        }
    }
}
