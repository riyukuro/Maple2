using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Rates;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.PacketHandlers;

public class GlobalFactorHandler : PacketHandler<GameSession> {
    public override RecvOp OpCode => RecvOp.GlobalFactor;

    public override void Handle(GameSession session, IByteReader packet) {
        // CSceneStateGame sends this with no fields on every server entry until it has read the rates
        // once; the reply sets them and stops the requests. One reply per connection: a repeated request would
        // otherwise cost the full table every time. The server's own rates (RatePlan) are in the reply of a client
        // that gets them no other way, as they are at this moment; the extension ServerRates tells each change.
        if (Interlocked.Exchange(ref session.GlobalFactorSent, 1) != 0) {
            return;
        }
        RateSet rates = session.Extensions.Has(ServerExtension.ServerRates) ? RateSet.One : session.Rates;
        session.Send(GlobalFactorPacket.Rates(session.ServerTableMetadata.GlobalFactorTable, rates));
    }
}
