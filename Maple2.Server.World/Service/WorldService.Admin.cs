using Grpc.Core;
using Maple2.Model.Validators;

namespace Maple2.Server.World.Service;

public partial class WorldService {
    public override Task<AdminResponse> Admin(AdminRequest request, ServerCallContext context) {
        switch (request.RequestCase) {
            case AdminRequest.RequestOneofCase.Alert:
            case AdminRequest.RequestOneofCase.AccountBlock:
            case AdminRequest.RequestOneofCase.ShutdownNotice:
            case AdminRequest.RequestOneofCase.BanWord:
                return Task.FromResult(Alert(request));
            case AdminRequest.RequestOneofCase.Rates:
                return Task.FromResult(worldServer.Rates(request.RequesterId, request.Rates));
            case AdminRequest.RequestOneofCase.BalanceReload:
                return Task.FromResult(worldServer.ReloadBalance(request.RequesterId));
            case AdminRequest.RequestOneofCase.AddStringBoard:
                return Task.FromResult(AddStringBoard(request.AddStringBoard));
            case AdminRequest.RequestOneofCase.RemoveStringBoard:
                return Task.FromResult(RemoveStringBoard(request.RemoveStringBoard));
            case AdminRequest.RequestOneofCase.ListStringBoard:
                return Task.FromResult(ListStringBoards());
            case AdminRequest.RequestOneofCase.Notice:
                return Task.FromResult(Notice(request));
            case AdminRequest.RequestOneofCase.Maintenance:
                return Task.FromResult(Maintenance(request.Maintenance));
            case AdminRequest.RequestOneofCase.Restart:
                return Task.FromResult(worldServer.Restart(request.RequesterId, request.Restart));
            default:
                return Task.FromResult(new AdminResponse());
        }
    }

    // Sent to every channel, the instanced-content one too (players in homes and dungeons): an alert, a shutdown notice, a
    // string board, the notice banner or the ban-word list to all players, an account restriction to whichever channel has
    // the account. All are asked at once: a channel that is down, stopping or hangs fails its own call only.
    private AdminResponse Alert(AdminRequest request) {
        string responseMessage = string.Empty;
        foreach ((int channel, AdminResponse? answer, Exception? error) in channelClients.AskAll((_, client) => client.Admin(request))) {
            string name = channelClients.IsInstanced(channel) ? "Instanced channel" : $"Channel {channel}";
            if (error != null) {
                if (error is not RpcException) {
                    logger.Error(error, "{Request} not sent to channel {Channel}", request.RequestCase, channel);
                }
                responseMessage += $"{name} failed: {(error as RpcException)?.StatusCode ?? StatusCode.Unknown}\n";
            } else if (answer == null) {
                responseMessage += $"{name} failed: null response\n";
            } else if (answer.Error > 0 || !string.IsNullOrEmpty(answer.Message)) {
                responseMessage += $"{name} failed: {answer.Error} - {answer.Message}\n";
            }
        }

        return new AdminResponse {
            Message = responseMessage,
        };
    }

    // The notice config (NoticeRules). A banner change or show goes to every channel; the login notice is read by the
    // login server at each login (a status request).
    private AdminResponse Notice(AdminRequest request) {
        AdminRequest.Types.Notice notice = request.Notice;
        if (!NoticeRules.ValidRequest(notice.Kind, notice.Action)) {
            (bool bannerNow, bool loginNow) = worldServer.NoticeConfig();
            return new AdminResponse {
                Error = 1,
                Message = $"Unknown notice request: kind {notice.Kind}, action {notice.Action}",
                NoticeBanner = bannerNow,
                NoticeLogin = loginNow,
            };
        }

        (bool banner, bool login) = worldServer.ApplyNotice(notice.Kind, notice.Action);
        AdminResponse response = notice.Kind == NoticeRules.Banner && notice.Action != NoticeRules.Status
            ? Alert(request)
            : new AdminResponse();
        response.NoticeBanner = banner;
        response.NoticeLogin = login;
        return response;
    }

    // The maintenance (LoginGateRules): read by the login check (GlobalService) at each login. Players in game stay.
    private AdminResponse Maintenance(AdminRequest.Types.Maintenance maintenance) {
        switch (maintenance.Action) {
            case 0:
                worldServer.SetMaintenance(null);
                break;
            case 1:
                if (string.IsNullOrWhiteSpace(maintenance.Message)) {
                    return new AdminResponse { Error = 1, Message = "The maintenance needs a message.", Maintenance = worldServer.Maintenance ?? string.Empty };
                }
                worldServer.SetMaintenance(maintenance.Message);
                break;
            case 2:
                break;
            default:
                return new AdminResponse { Error = 1, Message = $"Unknown maintenance action {maintenance.Action}", Maintenance = worldServer.Maintenance ?? string.Empty };
        }
        return new AdminResponse { Maintenance = worldServer.Maintenance ?? string.Empty };
    }

    private AdminResponse AddStringBoard(AdminRequest.Types.AddStringBoard add) {
        int id = worldServer.AddCustomStringBoard(add.Message);
        if (id < 0) {
            return new AdminResponse {
                Message = "Failed to add string board",
            };
        }

        return Alert(new AdminRequest {
            AddStringBoard = new AdminRequest.Types.AddStringBoard {
                Id = id,
                Message = add.Message,
            },
        });
    }

    private AdminResponse RemoveStringBoard(AdminRequest.Types.RemoveStringBoard remove) {
        if (!worldServer.RemoveCustomStringBoard(remove.Id)) {
            return new AdminResponse {
                Message = "Failed to remove string board",
            };
        }

        return Alert(new AdminRequest {
            RemoveStringBoard = new AdminRequest.Types.RemoveStringBoard {
                Id = remove.Id,
            },
        });
    }

    private AdminResponse ListStringBoards() {
        string responseMessage = string.Empty;

        IReadOnlyDictionary<int, string> stringBoards = worldServer.GetCustomStringBoards();
        foreach (KeyValuePair<int, string> stringBoard in stringBoards) {
            responseMessage += $"ID: {stringBoard.Key}, Message: {stringBoard.Value}\n";
        }

        return new AdminResponse {
            Message = responseMessage,
        };
    }
}
