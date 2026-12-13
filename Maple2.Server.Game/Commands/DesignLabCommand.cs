using System.CommandLine;
using System.CommandLine.Invocation;
using Maple2.Model.Enum;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Commands;

// /designlab opens the player's design lab (GameSession.EnterDesignLab), /designlab leave goes back. Every account has
// the command; DESIGN_LAB decides who the lab takes (DesignLabRules.EntryRefusal).
public class DesignLabCommand : GameCommand {
    private readonly GameSession session;

    public DesignLabCommand(GameSession session) : base(AdminPermissions.None, "designlab", "Open your design lab room.") {
        this.session = session;
        AddCommand(new LeaveCommand(session));
        this.SetHandler<InvocationContext>(Handle);
    }

    private void Handle(InvocationContext context) {
        if (session.Field is { } field && field.DesignLabOwner == session.CharacterId) {
            session.Send(NoticePacket.Message("You are in your design lab. /designlab leave goes back."));
            return;
        }
        DesignLabRules.Refusal refusal = session.EnterDesignLab(Target.DesignLab, Target.DesignLabRooms);
        if (refusal != DesignLabRules.Refusal.None) {
            session.Send(NoticePacket.Message(DesignLabRules.Message(refusal)));
        }
    }

    private class LeaveCommand : Command {
        private readonly GameSession session;

        public LeaveCommand(GameSession session) : base("leave", "Leave your design lab room.") {
            this.session = session;
            this.SetHandler<InvocationContext>(Handle);
        }

        private void Handle(InvocationContext context) {
            if (!session.LeaveDesignLab()) {
                session.Send(NoticePacket.Message("You are not in a design lab."));
            }
        }
    }
}
