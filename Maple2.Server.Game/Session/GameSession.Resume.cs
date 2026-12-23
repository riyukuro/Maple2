using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;

namespace Maple2.Server.Game.Session;

// The hold of a session whose connection is lost and its resume (extension SessionResume; the connection's side is
// Core.Network.Session). While it is held the character stays in the field: it is hit, healed, dies, its buffs and
// timers run out, a dungeon or match goes on, as for a player who does not touch the keys. Nothing it had open is
// closed but a trade, which the other side would wait on.
public sealed partial class GameSession {
    // The packets the client may keep for the resume; it keeps none of a time without a connection.
    private const int CLIENT_BUFFER_BYTES = 1024 * 1024;
    private const int RESUME_RETRY_SECONDS = 2;
    private const int RESUME_MODE = 1;
    // How long the hold's save waits for the field's thread.
    private static readonly TimeSpan HeldFieldWait = TimeSpan.FromSeconds(2);

    private readonly ResumeProof resumeProof = new();

    // Between ResponseVersion and ResponseKey the client of the extension may be about to resume, and the packets of
    // the session it goes on with are counted from there on: none of this connection's own may come between.
    private bool BeforeLogin => AccountId == 0 && Extensions.Has(ServerExtension.SessionResume);

    protected override TimeSpan HoldTime => Target.SessionHold;

    // Not one that left for another server or the character select, not one that never came in, and not one whose client
    // could not prove that it is the one.
    protected override bool Holdable => entered && resumeProof.Ready && !preMigrationSaved && !packetsClosed && !ending && Extensions.Has(ServerExtension.SessionResume);

    // At the end of the entry: the client reconnects only with these three.
    private void SendResumeOptions() {
        if (!Extensions.Has(ServerExtension.SessionResume)) {
            return;
        }
        int seconds = (int) HoldTime.TotalSeconds;
        // The attempts end with the time, never before it.
        Send(GvgPacket.ReconnectionOptions(CLIENT_BUFFER_BYTES, seconds, attempts: seconds, RESUME_RETRY_SECONDS));
        Send(ReconnectPacket.Context(RESUME_MODE, Target.GameIp.ToString(), Target.BaseGamePort + GameServer.GetChannel()));
        Send(ExtensionPacket.ResumeKey(resumeProof.PublicKey()));
    }

    public override void OnResumeKey(ReadOnlySpan<byte> key) => resumeProof.Take(key);

    /// <summary>
    /// A new connection asks to go on with a session of this channel: its own account, character and machine, and a
    /// code that only its client can make for this connection.
    /// This connection only carries that session from then on. False with nothing changed, whatever did not match.
    /// </summary>
    internal bool ResumeFor(ReconnectRequest request, byte[] code) {
        if (State != SessionState.ChangeMap || Player != null || AccountId != 0) {
            return false; // a connection that logged in is no new one
        }
        if (!server.GetSession(request.CharacterId, out GameSession? target) || target == this || !target.IsClient(request, code, HelloNumbers)
            || target.Extensions != Extensions) {
            return false;
        }
        if (!target.Resume(this, request.Sequence, ReconnectPacket.Success().ToArray())) {
            return false;
        }
        server.OnCarries(this);
        return true;
    }

    private bool IsClient(ReconnectRequest request, byte[] code, (uint Riv, uint Siv) hello) {
        return resumeProof.Matches(code, hello.Riv, hello.Siv, AccountId, CharacterId, request.Sequence) && request.AccountId == AccountId && request.CharacterId == CharacterId
            && request.MachineId == MachineText(MachineId);
    }

    // The machine id as the client writes it into its reconnect request: its 16 bytes in hex, joined by dashes.
    internal static string MachineText(Guid machineId) => BitConverter.ToString(machineId.ToByteArray());

    // What the loss itself ends, and the save the loss makes today: a server that stops during the hold loses nothing.
    // The close at the end of a hold saves again (Dispose).
    protected override void OnHeld() {
        PlayerConfigRequest? cache = null;
        FieldManager? field = Field;
        if (field == null) {
            Leave();
        } else if (!field.RunOnFieldAndWait(HeldFieldWait, Leave)) {
            Logger.Warning("Hold of {Session}: the field's thread did not take it (busy past {Wait}, or stuck before)", this, HeldFieldWait);
        }

        if (cache != null) {
            SaveCacheConfig(() => cache);
        }
        // A World that does not answer keeps the hold: the close at its end saves (Dispose).
        if (LockedSave(tries: 2, ResetWait) is not (SaveResult.Stored or SaveResult.NoAnswer)) {
            throw new InvalidOperationException("The save of the lost connection failed"); // ends as a loss without a hold
        }
        return;

        void Leave() {
            Trade?.Dispose();
            UgcFeeRefund.GiveBackAtLeave(this);
            CardReverseGameHandler.PayPicksLeft(this);
            if (field != null) {
                StandStill(field);
                cache = CacheConfig(field.FieldTick, HeldCacheBuffs(field));
            }
        }
    }

    // The buffs a login after a stop of the server gets back: those the end of the session would keep, which has left
    // the field by then (BuffManager.LeaveField).
    private List<Buff> HeldCacheBuffs(FieldManager field) {
        HashSet<int> entrance = field.Metadata.EntranceBuffs.Select(buff => buff.Id).ToHashSet();
        return Buffs.GetSaveCacheBuffs().Where(buff => !buff.Metadata.Property.RemoveOnLeaveField && !entrance.Contains(buff.Id)).ToList();
    }

    private void StandStill(FieldManager field) {
        if (Player.IsDead || Player.LastSync is not { } last || State != SessionState.Connected
            || HeldPose.Of(last, Player.LastGroundPosition) is not { } pose) {
            return;
        }
        using (var buffer = new PoolByteWriter()) {
            if (Ride?.Ride != null) {
                buffer.Ride(Player.ObjectId, pose);
            } else {
                buffer.Player(Player.ObjectId, pose);
            }
            field.Broadcast(buffer, sender: this);
        }
        Player.OnStateSync(pose);
    }
}
