using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.IO;
using System.Net;
using System.Numerics;
using System.Text;
using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;
using MigrationType = Maple2.Server.World.Service.MigrationType;

namespace Maple2.Server.Game.Commands;

public class WarpCommand : GameCommand {
    private readonly GameSession session;
    private readonly MapMetadataStorage mapStorage;

    public WarpCommand(GameSession session, MapMetadataStorage mapStorage) : base(AdminPermissions.Warp, "warp", "Map warping.") {
        this.session = session;
        this.mapStorage = mapStorage;

        var mapId = new Argument<int>("id", "Id of map to warp to.");
        var portalId = new Option<int>(["--portal", "-p"], () => -1, "Id of portal to teleport to.");

        AddArgument(mapId);
        AddOption(portalId);
        this.SetHandler<InvocationContext, int, int>(Handle, mapId, portalId);
    }

    private void Handle(InvocationContext ctx, int mapId, int portalId) {
        try {
            if (!mapStorage.TryGet(mapId, out MapMetadata? map)) {
                ctx.Console.Error.WriteLine($"Invalid Map: {mapId}");
                return;
            }

            ctx.Console.Out.WriteLine($"Warping to '{map.Name}' ({map.Id})");
            session.SendFieldEnter(session.PrepareField(map.Id, portalId));

            ctx.ExitCode = 0;
        } catch (SystemException ex) {
            ctx.Console.Error.WriteLine(ex.Message);
            ctx.ExitCode = 1;
        }
    }
}

public class GotoCommand : GameCommand {
    public GotoCommand(GameSession session, MapMetadataStorage mapStorage) : base(AdminPermissions.Warp, "goto", "Map warping by name or player.") {
        AddCommand(new MapCommand(session, mapStorage));
        AddCommand(new PlayerCommand(session));
    }

    private class MapCommand : Command {
        private readonly GameSession session;
        private readonly MapMetadataStorage mapStorage;

        public MapCommand(GameSession session, MapMetadataStorage mapStorage) : base("map", "Go to map by name.") {
            this.session = session;
            this.mapStorage = mapStorage;

            var mapName = new Argument<string[]>("name", Array.Empty<string>, "Name of the map.");
            var mapIndex = new Option<int>(["--index", "-i"], () => -1, "Index of the map to warp to.");

            AddArgument(mapName);
            AddOption(mapIndex);
            this.SetHandler<InvocationContext, string[], int>(Handle, mapName, mapIndex);
        }

        private void Handle(InvocationContext ctx, string[] mapName, int mapIndex) {
            try {
                string query = string.Join(' ', mapName);
                List<MapMetadata> results = mapStorage.Search(query);
                if (results.Count == 0) {
                    ctx.Console.Out.WriteLine("No results found.");
                    return;
                }

                if (mapIndex >= 0 && mapIndex < results.Count && mapIndex != -1) {
                    MapMetadata choosenMap = results[mapIndex];
                    ctx.Console.Out.WriteLine($"Warping to '{choosenMap.Name}' ({choosenMap.Id})");
                    session.SendFieldEnter(session.PrepareField(choosenMap.Id, -1));

                    ctx.ExitCode = 0;
                    return;
                }

                if (results.Count > 1) {
                    session.Send(NoticePacket.Message(FormatMapResults(query, results), htmlEncoded: true));
                    ctx.ExitCode = 0;
                    return;
                }

                MapMetadata map = results.First();
                ctx.Console.Out.WriteLine($"Warping to '{map.Name}' ({map.Id})");
                session.SendFieldEnter(session.PrepareField(map.Id, -1));

                ctx.ExitCode = 0;
            } catch (SystemException ex) {
                ctx.Console.Error.WriteLine(ex.Message);
                ctx.ExitCode = 1;
            }
        }
    }

    // Formats the multi-match /goto map reply as client HTML (CSceneStateGame::OnNotice -> UIMessengerBrowser::FUN_141a247c0
    // -> Scaleform StyledText::ParseHtml): <b> stays markup for the header and map ids while query and map names are HTML-encoded.
    internal static string FormatMapResults(string query, IReadOnlyList<MapMetadata> results) {
        var builder = new StringBuilder($"<b>{results.Count} results for '{WebUtility.HtmlEncode(query)}':</b>");
        int index = 0;
        foreach (MapMetadata result in results) {
            builder.Append($"\n• {index++} - <b>{result.Id}:</b> {WebUtility.HtmlEncode(result.Name ?? string.Empty)}");
        }
        return builder.ToString();
    }

    // A GM goes to where the player stands, into the player's home when the player is in one (the home field with
    // the player's owner id, the instance the player is in). Without it the home map is prepared with no owner,
    // which is the GM's own home.
    internal static bool GoToPlayer(GameSession session, PlayerInfo playerInfo) {
        return PlayerWarpUtil.GoToPlayer(session, playerInfo, intoHome: true);
    }

    private class PlayerCommand : Command {
        private readonly GameSession session;
        public PlayerCommand(GameSession session) : base("player", "Go to player.") {
            this.session = session;

            var playerName = new Argument<string>("name", "Name of the player.");
            AddArgument(playerName);
            this.SetHandler<InvocationContext, string>(Handle, playerName);
        }

        private void Handle(InvocationContext ctx, string playerName) {
            if (session.Field is null) return;
            using GameStorage.Request db = session.GameStorage.Context();
            long characterId = db.GetCharacterId(playerName);
            if (characterId == 0) {
                ctx.Console.Out.WriteLine($"Player '{playerName}' not found.");
                return;
            }

            if (!session.PlayerInfo.GetOrFetch(characterId, out PlayerInfo? playerInfo)) {
                ctx.Console.Out.WriteLine($"Player '{playerName}' not found.");
                return;
            }

            if (!GoToPlayer(session, playerInfo)) {
                ctx.Console.Out.WriteLine($"Failed to warp to '{playerName}'.");
                return;
            }
            ctx.ExitCode = 0;
        }
    }
}
