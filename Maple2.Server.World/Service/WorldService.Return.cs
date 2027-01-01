using Google.Protobuf;
using Grpc.Core;

namespace Maple2.Server.World.Service;

public partial class WorldService {
    public override Task<ReturnNoteResponse> ReturnNote(ReturnNoteRequest request, ServerCallContext context) {
        if (worldServer.ReturnNote(request.PlanId.Span, request.AccountId, request.ClientKey.Span) is not { } note) {
            return Task.FromResult(new ReturnNoteResponse());
        }
        return Task.FromResult(new ReturnNoteResponse {
            Note = ByteString.CopyFrom(note.Note),
            ServerKey = ByteString.CopyFrom(note.ServerKey),
        });
    }
}
