using System.IO;
using Maple2.Server.Core.Network;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Maple2.Server.Web.Controllers;

// The files of this server's data pack for clients with the ServerData extension, with DATA_PACK_WEB=true: GET
// /server-data/list.json and /server-data/files/<sha256>. Only what the list names, and 404 for all else. The list is the one this
// process started with; a file that is gone or has another size since then is a 404, and the client compares each hash itself. A
// request for a range is answered with that part, so that a client goes on with a large file after a broken line.
[Route(ServerData.WebPath)]
public class ServerDataController : ControllerBase {
    private const string AnyBytes = "application/octet-stream";

    private static ServerData? Pack => ServerData.Current is { Served: true } data ? data : null;

    [HttpGet(ServerData.ListName)]
    public IResult List() => Pack is { } data ? Results.Bytes(data.List, "application/json") : Results.NotFound();

    [HttpGet("files/{hash}")]
    public IResult Get(string hash) {
        if (Pack?.File(hash) is not { } file || !System.IO.File.Exists(file.Path)) {
            return Results.NotFound();
        }
        FileStream stream = WebFiles.OpenShared(file.Path);
        if (stream.Length != file.Size) {
            stream.Dispose();
            return Results.NotFound();
        }
        return Results.File(stream, AnyBytes, enableRangeProcessing: true);
    }
}
