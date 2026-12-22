using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using PlotMode = Maple2.Model.Enum.PlotMode;

namespace Maple2.Server.Game.PacketHandlers;

// On the field thread, as the field thread's handlers change the same inventory, wallet and quests. Some commands
// move the player, and the move saves first (GameSession.Migrate): queued, and the receive thread waits for it
// (FieldPacketHandler.QueueAndWait), as for the channel change.
public class MoveFieldHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.RequestMoveField;

    public override bool TryHandleDeferred(GameSession session, IByteReader reader) => QueueAndWait(session, reader);

    private enum Command : byte {
        Portal = 0,
        LeaveDungeon = 1,
        VisitHome = 2,
        Return = 3,
        DecorPlanner = 4,
        BlueprintDesigner = 5,
        ModelHome = 6,
    }

    // The blueprint designer (5, uihomemenudialog.cpp:412) and the model home (6, uimeratmarketdialog.cpp:4758) are
    // sent only with Blueprint on (MyPC::SendRequestMoveFieldMode5 and Mode6, mypc.cpp:3116/4966).
    public const string BlueprintFeature = "Blueprint";

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        if (command is Command.BlueprintDesigner or Command.ModelHome && !session.ServerTableMetadata.FeatureTable.IsOn(BlueprintFeature)) {
            return;
        }
        // A move revives (PrepareField), so a dead player's move would skip the revival's price. A dead character
        // uses no portal (the action key and touch run for a live one), and the planner and model home menus are
        // refused for it here: the way out of death is the revival box, and its leave (mode 1) stays served.
        if (command is Command.Portal or Command.DecorPlanner or Command.BlueprintDesigner or Command.ModelHome
            && session.Player.IsDead) {
            return;
        }

        switch (command) {
            case Command.Portal:
                HandlePortal(session, packet);
                return;
            case Command.VisitHome: // s_action_privilege_portal
                HandleVisitHome(session, packet);
                return;
            case Command.LeaveDungeon:
            case Command.Return:
                if (!LeaveOffered(session)) {
                    Logger.Debug("Leave {Command} on map {MapId}, which offers none", command, session.Field?.MapId);
                    return;
                }
                HandleReturn(session);
                return;
            case Command.DecorPlanner: // s_tutorial_designHome_limit
                HandleDecorPlanner(session);
                return;
            case Command.BlueprintDesigner: // s_tutorial_blueprint_limit
                HandleBlueprintDesigner(session);
                return;
            case Command.ModelHome: // s_meratmarket_ask_move_to_modelhouse
                HandleModelHome(session);
                return;
        }
    }

    private void HandlePortal(GameSession session, IByteReader packet) {
        if (session.Field == null) return;

        int mapId = packet.ReadInt();
        if (mapId != session.Field.MapId) {
            return;
        }

        int portalId = packet.ReadInt();
        packet.ReadInt();
        packet.ReadInt();
        // Two strings (FUN_1401fa9a0, packetpayloadserializers.cpp:446-454): MyPC::SendRequestMoveFieldMode0
        // (mypc.cpp:3143-3159) writes its strPwd first and strA second. The home password box answer puts the code in
        // the first (mypc.cpp:958-959, a home portal); a portal's own password box puts it in the second
        // (PortalAction::FUN_140956be0, actionkeyobject.cpp:1160). The other one is empty. Only the second was read,
        // so a home password never matched.
        string homeCode = packet.ReadUnicodeString();
        string portalCode = packet.ReadUnicodeString();
        string code = portalCode.Length > 0 ? portalCode : homeCode;

        // The client uses only a portal that reaches the character (FieldPortal.Reaches). It sends the use once, the moment
        // its own position is in the box, and the state sync that carries that position can come after it (a ladder climb into a
        // touch portal: one sync record a second while climbing). A use out of the box is held, and the next sync in the box uses the
        // portal (FieldPlayer.HeldPortalUse); one that never gets there is dropped.
        if (session.Field.TryGetPortal(portalId, out FieldPortal? fieldPortal) && !fieldPortal.Reaches(session.Player)) {
            Logger.Debug("Portal {PortalId} used out of its box: held for the next state sync", portalId);
            session.Player.HeldPortalUse = new PortalUseHold(session.Field, portalId, code, session.Field.FieldTick);
            return;
        }

        session.Player.HeldPortalUse = null;

        session.Field.UsePortal(session, portalId, code);
    }

    private void HandleVisitHome(GameSession session, IByteReader packet) {
        packet.ReadInt();
        packet.ReadInt();
        packet.ReadInt();
        long accountId = packet.ReadLong();
        string passcode = packet.ReadUnicodeString();

        switch (HomeVisitRules.Check(session.Player.IsDead, session.Field?.Metadata.Property.HomeReturnable == true,
                    session.Field is HomeFieldManager,
                    session.Field is HomeFieldManager { OwnerId: var ownerId } && ownerId == accountId)) {
            case HomeVisitRules.Refusal.Dead:
                session.Send(EnterUgcMapPacket.Dead());
                return;
            case HomeVisitRules.Refusal.DisabledMap:
                session.Send(EnterUgcMapPacket.DisabledMap());
                return;
            case HomeVisitRules.Refusal.MyHome:
                session.Send(EnterUgcMapPacket.MyHome());
                return;
        }

        if (CharacterLimits.RefuseHomeVisit(session, Environment.TickCount64)) {
            session.Send(EnterUgcMapPacket.CannotVisitThatCharacterHome());
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        Home? home = db.GetHome(accountId);
        if (home is not { IsHomeSetup: true }) {
            session.Send(EnterUgcMapPacket.CannotVisitThatCharacterHome());
            return;
        }

        if (!HomeEntry.TryEnter(session, home, passcode)) {
            return;
        }

        session.Migrate(home.Indoor.MapId, home.Indoor.OwnerId);
    }

    // The fields the client sends a leave or return from (FieldLeaveRules): the system menu's map types, a dungeon or
    // home of any map type, the OX quiz stadium (its host's leave), a guild's or wedding's own room, a design lab and a
    // Maple Survival game for a character that no longer plays (SurvivalGameField.LeaveOffered).
    private static bool LeaveOffered(GameSession session) {
        return session.Field is { } field
               && (FieldLeaveRules.LeaveOffered(field.Metadata.Property.Type)
                   || field is DungeonFieldManager or HomeFieldManager
                   || field.UgcOx != null
                   || field.Survival?.LeaveOffered(session.CharacterId) == true
                   || field.FieldInstance is { Type: InstanceType.GuildEvent or InstanceType.GuildHouse or InstanceType.WeddingHall }
               || field.DesignLabOwner != 0);
    }

    private void HandleReturn(GameSession session) {
        session.ReturnField();
    }

    private void HandleDecorPlanner(GameSession session) {
        Home home = session.Player.Value.Home;
        if (!home.IsHomeSetup) {
            return;
        }

        session.MigrateToPlanner(PlotMode.DecorPlanner);
    }

    private void HandleBlueprintDesigner(GameSession session) {
        Home home = session.Player.Value.Home;
        if (!home.IsHomeSetup) {
            return;
        }

        session.MigrateToPlanner(PlotMode.BlueprintPlanner);
    }

    private void HandleModelHome(GameSession session) {
        session.MigrateToPlanner(PlotMode.ModelHome);
    }
}
