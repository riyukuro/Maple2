using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

public class EnterEventFieldHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.EnterEventField;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required GameStorage GameStorage { private get; init; }
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        using GameStorage.Request db = GameStorage.Context();
        GameEvent? gameEvent = session.FindEvent(GameEventType.EventFieldPopup).FirstOrDefault();
        var fieldPopup = gameEvent?.Metadata.Data as EventFieldPopup;
        switch (EnterEventFieldRules.Decide(session.Field != null, session.Player.IsDead, fieldPopup != null,
                    session.Field != null && fieldPopup != null && session.Field.MapId == fieldPopup.MapId, session.Player.InBattle)) {
            case EnterEventFieldRules.Result.NoField:
                return;
            case EnterEventFieldRules.Result.Dead:
            case EnterEventFieldRules.Result.NoEvent:
                session.Send(ChatPacket.Alert(StringCode.s_err_timeevent_move_field));
                return;
            case EnterEventFieldRules.Result.SameField:
                session.Send(ChatPacket.Alert(StringCode.s_err_timeevent_samefield));
                return;
            case EnterEventFieldRules.Result.InBattle:
                session.Send(ChatPacket.Alert(StringCode.s_err_timeevent_battle));
                return;
        }

        // The client shows no popup in these fields (EventFieldRules.SourceAllows).
        MapMetadataProperty source = session.Field!.Metadata.Property;
        if (!EventFieldRules.SourceAllows(source.Type, source.TutorialType)) {
            session.Send(ChatPacket.Alert(StringCode.s_err_timeevent_move_field));
            return;
        }

        session.SendFieldEnter(session.PrepareField(fieldPopup!.MapId));
    }
}
