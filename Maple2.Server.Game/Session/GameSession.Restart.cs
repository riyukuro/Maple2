using Google.Protobuf;
using Grpc.Core;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.World.Service;

namespace Maple2.Server.Game.Session;

// The note the player's client logs in with after the planned restart (the MS2Godot client's
// docs/planned-restarts.md).
public sealed partial class GameSession {
    private const int NOTE_ASK_WAIT = 5_000;
    private static readonly TimeSpan NoteDeadline = TimeSpan.FromSeconds(5);
    private ByteString? notePlan;
    private long nextNoteAsk;
    private volatile bool noteGiven;

    // On the receive thread. One note per session and plan, and a new try for one the World did not answer. The account is
    // the session's own; the client names only the plan and its key.
    internal void AskReturnNote(byte[] planId, byte[] clientKey) {
        if (!entered || server.Restart is not { Now: false } plan || !plan.PlanId.Span.SequenceEqual(planId)) {
            return;
        }
        long now = Environment.TickCount64;
        if (plan.PlanId.Equals(notePlan) && (noteGiven || now < nextNoteAsk)) {
            return;
        }
        notePlan = plan.PlanId;
        noteGiven = false;
        nextNoteAsk = now + NOTE_ASK_WAIT;
        _ = SendReturnNote(plan.PlanId, clientKey);
    }

    private async Task SendReturnNote(ByteString planId, byte[] clientKey) {
        try {
            ReturnNoteResponse response = await World.ReturnNoteAsync(new ReturnNoteRequest {
                PlanId = planId,
                AccountId = AccountId,
                ClientKey = ByteString.CopyFrom(clientKey),
            }, deadline: DateTime.UtcNow.Add(NoteDeadline));
            if (response.Note.Length != ReturnProof.NOTE_SIZE || response.ServerKey.Length != ReturnProof.KEY_SIZE) {
                return;
            }
            noteGiven = true;
            Send(ExtensionPacket.RestartNote(planId.Span, response.ServerKey.Span, response.Note.Span));
        } catch (RpcException ex) {
            Logger.Warning("No note for the restart: {Status}", ex.StatusCode);
        } catch (Exception ex) {
            Logger.Error(ex, "No note for the restart");
        }
    }
}
