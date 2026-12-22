using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Storage;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Serilog;

namespace Maple2.Server.Game.Service;

public partial class ChannelService : Channel.Service.Channel.ChannelBase {
    private readonly GameServer server;
    private readonly PlayerInfoStorage playerInfos;
    private readonly GameStorage gameStorage;
    private readonly TableMetadataStorage tableMetadata;
    private readonly ServerTableMetadataStorage serverTableMetadata;
    private readonly BanWordStorage? banWords;
    private readonly ILogger logger = Log.Logger.ForContext<ChannelService>();

    public ChannelService(GameServer server, PlayerInfoStorage playerInfos, GameStorage gameStorage, ServerTableMetadataStorage serverTableMetadata, TableMetadataStorage tableMetadata, ItemMetadataStorage itemMetadata,
            BanWordStorage? banWords = null) {
        this.server = server;
        this.banWords = banWords;
        this.playerInfos = playerInfos;
        this.gameStorage = gameStorage;
        this.serverTableMetadata = serverTableMetadata;
        this.tableMetadata = tableMetadata;
    }

    // The session a guild, friend, group chat or marriage change is told to. The change is noted first, for a session
    // that reads its state at this moment (GameSession.RereadWorldState). One that has not made that part yet reads
    // the change with it, and is not told.
    private bool TryGetTold(long characterId, Func<GameSession, object?> part, [NotNullWhen(true)] out GameSession? session) {
        if (!server.GetSession(characterId, out session)) {
            return false;
        }
        session.NoteWorldChange();
        return part(session) != null;
    }
}
