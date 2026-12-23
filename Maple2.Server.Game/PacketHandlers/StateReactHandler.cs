using System.Numerics;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

// CReactor::SendStateReact: the player finished the react cast on a reactor.
public class StateReactHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.StateReact;

    internal InteractCheckMode Checks = InteractCheckSetting.Mode;

    private enum Command : byte {
        React = 2,
    }

    // The client lets a player react within the reactor's reactDistance; the rest is room for movement.
    private const float DistanceSlack = 150f;

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        if (command != Command.React) {
            return;
        }

        int objectId = packet.ReadInt();
        if (session.Field == null) {
            return;
        }
        long now = session.Arrival?.Tick ?? session.Field.FieldTick;
        // A refused react is not the last one: the time until the next is counted from the one before it.
        if (session.Field.TryGetReactor(objectId, out FieldReactor? reactor) && RefuseTooSoon(session, reactor, now)) {
            return;
        }
        // The soonest this react's cast can have been over: one cast after the last react's.
        long? castTick = session.LastReactTick - session.LastReactSilence + (reactor?.Metadata.ReactTimeMs ?? 0);
        session.LastReactTick = now;
        session.LastReactSilence = InteractRules.HeldUp(session.Arrival?.SilenceMs ?? 0, now, castTick);
        if (reactor == null) {
            return;
        }
        if (Vector3.Distance(session.Player.Position, reactor.Position) > reactor.Metadata.ReactDistance + DistanceSlack) {
            return;
        }

        ReactorTable.State state = reactor.State;
        if (!ReactorRules.CanReact(state.Type, reactor.IsConnected(session.CharacterId))) {
            return;
        }
        // A full connect state takes nobody more, before any item is taken (ReactorRules.MaxConnected).
        if (state.Type == ReactorStateType.Connect && reactor.ConnectedCount >= ReactorRules.MaxConnected) {
            return;
        }
        if (!ReactorEvent.Check(session, reactor.Metadata, out GameEvent? gameEvent)) {
            return;
        }

        // An event reactor's reward state takes its condition items in the claim's transaction (ReactorEvent.Claim),
        // so a claim not stored takes nothing; the other states take them below.
        List<(long Uid, int Amount)>? plan;
        lock (session.Item) {
            // Every condition item must be held before any is taken (ReactorRules.Plan).
            (long Uid, int ItemId, int Rarity, int Amount)[] stacks = state.ConditionItems
                .Where(condition => condition.ItemId != 0)
                .Select(condition => condition.ItemId)
                .Distinct()
                .SelectMany(itemId => session.Item.Inventory.Find(itemId))
                .Select(item => (item.Uid, item.Id, item.Rarity, item.Amount))
                .ToArray();
            plan = ReactorRules.Plan(state.ConditionItems, stacks);
            if (plan == null) {
                return;
            }

            // The plan was made from these stacks under this lock; test all of it again before the first take,
            // so a take cannot fail half way.
            if (plan.Any(entry => (session.Item.Inventory.Get(entry.Uid)?.Amount ?? 0) < entry.Amount)) {
                return;
            }
        }
        if (state.Type == ReactorStateType.Connect) {
            // Stored at once (outside the bag lock, as its purchase save needs). A take that is not stored connects nobody.
            if (plan.Count > 0 && !session.Item.Inventory.ConsumeNow(plan)) {
                Logger.Error("Reactor {ReactorId}: the condition items of {CharacterId} were not taken", reactor.Metadata.Id, session.CharacterId);
                return;
            }
            reactor.Connect(session.CharacterId);
            return;
        }

        // Reward state.
        var items = new List<Item>();
        foreach (ReactorTable.Reward reward in reactor.Metadata.Rewards) {
            Item? item = session.Field.ItemDrop.CreateItem(reward.ItemId, reward.Rarity, reward.Amount);
            if (item != null) {
                items.Add(item);
            }
        }
        if (gameEvent != null) {
            // An event reactor's reward and the day's count are stored together (ReactorEvent.Claim); when they are
            // not, nothing is given and the count stays.
            if (!ReactorEvent.Claim(session, gameEvent, items, plan)) {
                reactor.Disconnect(session.CharacterId);
                return;
            }
        } else if (!StoredGift.Give(session, items, plan)) {
            // The condition items and the reward are stored together. Before, the take was stored first, so a reward
            // that could not be written lost them.
            Logger.Error("Reactor {ReactorId}: the reward of {CharacterId} was not stored, nothing taken", reactor.Metadata.Id, session.CharacterId);
            return;
        }
        session.Send(ReactorPacket.Reward(reactor.Metadata.Rewards));
        reactor.Disconnect(session.CharacterId);
    }

    // A react the client could not have sent yet: its cast bar runs the reactor's reactTimeMSec after the last react.
    // True when it is refused (InteractCheckSetting); the log line comes either way. A refused react gets no answer, as
    // one on a reactor in another state: the client leaves its react state when it sends the packet.
    private bool RefuseTooSoon(GameSession session, FieldReactor reactor, long now) {
        long byMs = ReactorRules.ReactEarlyBy(session.LastReactTick, now, reactor.Metadata.ReactTimeMs, session.LastReactSilence);
        if (byMs <= 0 || session.Config.InteractLag.TryDraw(byMs, now)) {
            return false;
        }
        bool refused = Checks == InteractCheckMode.Enforce;
        if (session.Config.ReactLog.Count(now) is > 0 and int unlogged) {
            Logger.Information("StateReact before its cast ({Outcome:l}): {Elapsed} ms since the last react, a {CastTime} ms cast, {Silence} ms silent before the last one, reactor {ReactorId} ({ObjectId}), {Unlogged} since the last line, {Player}",
                refused ? "refused" : "logged only", now - session.LastReactTick, reactor.Metadata.ReactTimeMs, session.LastReactSilence, reactor.Metadata.Id, reactor.ObjectId, unlogged, session.PlayerName);
        }
        return refused;
    }
}
