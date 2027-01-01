using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Grpc.Core;
using Maple2.Database.Model.Ranking;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Login.Service;
using Maple2.Server.Web.Packet;
using Maple2.Tools;
using Maple2.Tools.Extensions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Serilog;
using Enum = System.Enum;
using LoginClient = Maple2.Server.Login.Service.Login.LoginClient;

namespace Maple2.Server.Web.Controllers;

[Route("")]
public class WebController : ControllerBase {

    private readonly WebStorage webStorage;
    private readonly GameStorage gameStorage;
    private readonly IMemoryCache cache;
    private readonly TableMetadataStorage tableMetadata;
    private readonly LoginClient login;
    private static readonly TimeSpan RankingCacheDuration = TimeSpan.FromHours(1);

    public WebController(WebStorage webStorage, GameStorage gameStorage, IMemoryCache cache, TableMetadataStorage tableMetadata, LoginClient login) {
        this.webStorage = webStorage;
        this.gameStorage = gameStorage;
        this.cache = cache;
        this.tableMetadata = tableMetadata;
        this.login = login;
    }

    // The ranking and info requests are small: irrq is 40 bytes and the search text (CSoapClient::RequestGameRanking,
    // soapclient.cpp:189-199: UTF-16 after an int byte length), ruq 28 bytes (soapclient.cpp:257-262). Chosen here: 64 KiB,
    // a search of 32,000 characters, far past any name the client's search box takes. Before, both routes took
    // Kestrel's default 30 MB body, read whole into memory, from anyone (no login).
    public const int SmallRequestLimit = 0x10000;

    // Each entry kept in the memory cache counts 1 against WebCacheEntries (Program.cs sets it as the cache's SizeLimit).
    // The board keys take any search text and any board, season or job id, and the personal ones any character id, all
    // from requests without a login, so before, the cache grew with every new key for an hour. An answer that found no
    // name or no rank is not kept (CachedBoard, CachedPersonal). When the cache is full a new entry is not kept and the
    // least used ones are dropped, the answers to one name or character and the empty boards first. Chosen here: 4096
    // entries.
    public const long WebCacheEntries = 4096;

    public static void SetCached<T>(IMemoryCache cache, string key, T value, TimeSpan duration, CacheItemPriority priority = CacheItemPriority.Normal) {
        cache.Set(key, value, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = duration, Priority = priority });
    }

    // irrq carries no token either, and an answer can be a board query. The client asks once per board, tab or page it
    // shows (CGameRankingCli::RequestWeb, gamerankingcli.cpp:903 -> CSoapClient::RequestGameRanking), so each address
    // (an IPv6 /56) is held to RankingLimit a minute. A refused one gets the empty answer: a 400 makes the client ask
    // twice more. Chosen here: 120 a minute.
    public const int RankingLimit = 120;
    public static readonly TimeSpan RankingWindow = TimeSpan.FromMinutes(1);
    private static readonly AddressRateLimiter RankingLimiter = new(RankingLimit, RankingWindow);

    // The client's three pages are also served behind the upload token of its login (UgcPacket.SetEndpoint).
    private const string TokenPath = UgcPacket.UploadTokenPath + "/{token}/";

    [HttpPost("irrq.aspx")]
    [HttpPost(TokenPath + "irrq.aspx")]
    [RequestSizeLimit(SmallRequestLimit)]
    public async Task<IResult> Rankings() {
        // Before the body is read: a refused request costs no copy of it.
        if (!RankingLimiter.TryAcquire(AddressRateLimiter.Key(HttpContext.Connection.RemoteIpAddress), Environment.TickCount64)) {
            return Results.File(ZlibCompress(new ByteWriter()), "application/octet-stream");
        }
        Stream bodyStream = Request.Body;
        var memoryStream = new MemoryStream();
        await bodyStream.CopyToAsync(memoryStream);
        memoryStream.Position = 0; // reset position to beginning of stream before returning
        if (memoryStream.Length == 0) {
            return Results.BadRequest("Request was empty");
        }
        GameRankingRequest? request = GameRankingRequest.TryRead(memoryStream.ToArray());
        if (request == null) {
            return Results.BadRequest("Request was short");
        }
        (GameRankingType type, int unknown, long accountId, long characterId, long characterIdSearch, int rankingId, int seasonId, string userName) = request;

        // No key: an empty answer, as for a board with nothing to serve. A 400 makes the client send the request
        // twice more, 500 ms apart.
        if (request.KeyNotBuilt) {
            Log.Logger.Information("Ranking request without a board key (type 0): the played client's season table has no season at the server time for this board");
            return Results.File(ZlibCompress(new ByteWriter()), "application/octet-stream");
        }

        if (!Enum.IsDefined(typeof(GameRankingType), type)) {
            Log.Logger.Debug("Unimplemented ranking type: {Type}", type);
            return Results.BadRequest($"Invalid ranking type: {type}");
        }

        Log.Logger.Debug("[Request]Rankings: type={Type}, unknown={unknown} accountId={AccountId} characterId={CharacterId}, characterIdSearch={characterIdSearch}, rankingId={RankingId}, seasonId={seasonId}, userName={UserName}", type, unknown, accountId, characterId, characterIdSearch, rankingId, seasonId, userName);

        ByteWriter pWriter = type switch {
            GameRankingType.Trophy => Trophy(userName),
            GameRankingType.PersonalTrophy => PersonalTrophy(characterId),
            GameRankingType.GuildTrophy => GuildTrophy(userName),
            GameRankingType.PersonalGuildTrophy => PersonalGuildTrophy(characterId),
            GameRankingType.DarkDescent or GameRankingType.DarkDescentPreviousSeason => DarkStream(type, rankingId, userName),
            GameRankingType.DarkDescentPersonal or GameRankingType.DarkDescentPersonalPreviousSeason => PersonalDarkStream(type, rankingId, characterId),
            GameRankingType.BossClearCount or GameRankingType.BossFirstClears or GameRankingType.BossShortestClears => Boss(type, rankingId, userName),
            GameRankingType.BossClearCountPersonal => PersonalBoss(rankingId, characterId),
            GameRankingType.WorldBossClearCount or GameRankingType.WorldBossFirstClears or GameRankingType.WorldBossDamage => WorldBoss(type, rankingId, userName),
            GameRankingType.WorldBossClearCountPersonal or GameRankingType.WorldBossDamagePersonal => PersonalWorldBoss(type, rankingId, characterId),
            GameRankingType.FameChallengeClearCount or GameRankingType.FameChallengeFirstClears or GameRankingType.FameChallengeShortestClears => FameChallenge(type, rankingId, userName),
            GameRankingType.FameChallengeClearCountPersonal or GameRankingType.FameChallengeShortestClearPersonal => PersonalFameChallenge(type, rankingId, characterId),
            GameRankingType.Colosseum or GameRankingType.ColosseumPreviousSeason => Colosseum(type, seasonId, rankingId, userName),
            GameRankingType.ColosseumPersonal or GameRankingType.ColosseumPersonalPreviousSeason => PersonalColosseum(type, seasonId, rankingId, characterId),
            GameRankingType.GuildPvp or GameRankingType.GuildPvpPreviousSeason => GuildPvpBoard(type, seasonId, userName),
            GameRankingType.GuildPvpPersonal or GameRankingType.GuildPvpPersonalPreviousSeason => PersonalGuildPvp(type, seasonId, characterId),
            GameRankingType.Pvp or GameRankingType.PvpPreviousSeason => RankDuelBoard(type, seasonId, userName),
            GameRankingType.PvpPersonal or GameRankingType.PvpPersonalPreviousSeason => PersonalRankDuel(type, seasonId, characterId),
            GameRankingType.Survival or GameRankingType.SurvivalPreviousSeason
                or GameRankingType.SurvivalSquad or GameRankingType.SurvivalSquadPreviousSeason => SurvivalBoard(type, seasonId, userName),
            GameRankingType.SurvivalPersonal or GameRankingType.SurvivalPersonalPreviousSeason
                or GameRankingType.SurvivalSquadPersonal or GameRankingType.SurvivalSquadPersonalPreviousSeason => PersonalSurvival(type, seasonId, characterId),
            GameRankingType.Arcade or GameRankingType.ArcadePreviousSeason => ArcadeBoard(type, rankingId, seasonId, userName),
            GameRankingType.ArcadePersonal or GameRankingType.ArcadePersonalPreviousSeason => PersonalArcade(type, rankingId, seasonId, characterId),
            GameRankingType.Ugc or GameRankingType.UgcPreviousSeason => HomeCommend(type, seasonId, userName),
            GameRankingType.UgcPersonal or GameRankingType.UgcPersonalPreviousSeason => PersonalHomeCommend(type, seasonId, accountId),
            _ => new ByteWriter(),
        };

        return Results.File(ZlibCompress(pWriter), "application/octet-stream");
    }

    [HttpPost("ruq.aspx")]
    [HttpPost(TokenPath + "ruq.aspx")]
    [RequestSizeLimit(SmallRequestLimit)]
    public async Task<IResult> Info() {
        if (!MenteeSearchLimiter.TryAcquire(AddressRateLimiter.Key(HttpContext.Connection.RemoteIpAddress), Environment.TickCount64)) {
            return Results.File(ZlibCompress(MentorPacket.MenteeListRefused()), "application/octet-stream");
        }
        Stream bodyStream = Request.Body;
        var memoryStream = new MemoryStream();
        await bodyStream.CopyToAsync(memoryStream);
        memoryStream.Position = 0; // reset position to beginning of stream before returning
        if (memoryStream.Length == 0) {
            return Results.BadRequest("Request was empty");
        }
        MenteeSearchRequest? request = ReadMenteeSearch(memoryStream.ToArray());
        if (request == null) {
            return Results.BadRequest("Request too short");
        }

        return Results.File(ZlibCompress(MenteeList(request.AccountId, request.CharacterId)), "application/octet-stream");
    }

    // The client's only ruq.aspx request is the mentee search of the mentor page (CSoapClient::RequestMenteeSearch,
    // soapclient.cpp:244): i32 user type, i64 account, i64 character, i32 the mentoring event's id
    // (UIInviteMentoringDialog::OnLoadComplete, uiinvitementoringdialog.cpp:139), i32 2 (CMenteeSearchParam).
    public record MenteeSearchRequest(int UserType, long AccountId, long CharacterId, int MentoringId, int Option);

    public const int MenteeSearchSize = 4 + 8 + 8 + 4 + 4;

    // The request names its account and character and carries no token, so anyone who reaches this port can ask for
    // the list of recent players under any ids. The client asks once each time the mentor page opens
    // (UIInviteMentoringDialog::OnLoadComplete, uiinvitementoringdialog.cpp:140 -> CMenteeSearchManager::RequestSearch),
    // so each address (an IPv6 /56) is held to a few searches a minute, for at most
    // AddressRateLimiter.DefaultMaxTracked addresses at a time. Chosen here: 10 a minute.
    public const int MenteeSearchLimit = 10;
    public static readonly TimeSpan MenteeSearchWindow = TimeSpan.FromMinutes(1);
    private static readonly AddressRateLimiter MenteeSearchLimiter = new(MenteeSearchLimit, MenteeSearchWindow);

    public static MenteeSearchRequest? ReadMenteeSearch(byte[] body) {
        if (body.Length < MenteeSearchSize) {
            return null;
        }
        var packet = new ByteReader(body);
        return new MenteeSearchRequest(packet.ReadInt(), packet.ReadLong(), packet.ReadLong(), packet.ReadInt(), packet.ReadInt());
    }

    // The client's upload (CSoapClient::UploadUgcFile, soapclient.cpp:302): i32 user type, i32 kind, i64 account,
    // i64 character, i64 resource uid, i64, i64 size, then the file. UploadPendingUgc (:129) sends only a file of 1 byte
    // to under 1 MiB, and no session token: the ids are all the request names.
    public const int UploadHeaderSize = 4 + 4 + 8 + 8 + 8 + 8 + 8;
    public const int MaxUploadFileSize = 0x100000 - 1;

    public record UploadRequest(UgcType Type, long AccountId, long CharacterId, long UgcUid, long Size, byte[] File);

    // Null for a body shorter than the header (before, its reads ran past the end of the body).
    public static UploadRequest? ReadUpload(byte[] body) {
        if (body.Length < UploadHeaderSize) {
            return null;
        }
        var packet = new ByteReader(body);
        packet.ReadInt();
        var type = (UgcType) packet.ReadInt();
        long accountId = packet.ReadLong();
        long characterId = packet.ReadLong();
        long ugcUid = packet.ReadLong();
        packet.ReadLong(); // the upload's own value (FUN_1418a41a0); the folder id comes from the resource
        long size = packet.ReadLong(); // the file size the client wrote (nSize, the bytes that follow)
        return new UploadRequest(type, accountId, characterId, ugcUid, size, packet.ReadBytes(packet.Available));
    }

    // The upload names its account and character and carries no token either, and each one is a body of up to 1 MiB plus
    // database reads (a lobby picture also asks the login server), so each address (an IPv6 /56) is held to UploadLimit a
    // minute. A design is 2 posts (the image and its icon) of at most 3 tries each (UploadPendingUgc). A refused post is
    // tried again twice, 500 ms apart; then the client reports the upload failed (Ugc 0) and a paid one gets its fee
    // back. Players behind one address (a shared NAT, a reverse proxy) share the count. Chosen here: 60 a minute.
    public const int UploadLimit = 60;
    public static readonly TimeSpan UploadLimitWindow = TimeSpan.FromMinutes(1);
    private static readonly AddressRateLimiter UploadLimiter = new(UploadLimit, UploadLimitWindow);

    // The refusal of an upload whose address does not carry the token of the last login of the account it names.
    public const string WrongToken = "Not the account's upload address.";
    // Environment variable: "refuse" refuses such an upload; anything else, or unset, only logs it.
    public const string TokenOption = "MS2_UPLOAD_TOKEN";
    public bool RefusesWrongToken = RefuseToken(Environment.GetEnvironmentVariable(TokenOption));

    public static bool RefuseToken(string? value) => string.Equals(value?.Trim(), "refuse", StringComparison.OrdinalIgnoreCase);

    // The log line of a wrong token at most once per 10 s (chosen here), with the count since the last one.
    private static readonly LogEvery TokenLog = new(10000);

    // Whether the upload is refused for its address; logged either way.
    private bool RefuseUploadToken(GameStorage.Request db, string? token, UgcType type, long accountId, long characterId) {
        if (token != null && db.IsUploadToken(accountId, token)) {
            return false;
        }
        if (TokenLog.Count(Environment.TickCount64) is > 0 and int unlogged) {
            Log.Logger.Warning("Upload with {Address:l} ({Outcome:l}): type={Type}, accountId={AccountId}, characterId={CharacterId}, {Unlogged} since the last line",
                token == null ? "no token in its address" : "a token that is not the account's", RefusesWrongToken ? "refused" : "logged only", type, accountId, characterId, unlogged);
        }
        return RefusesWrongToken;
    }

    // Holds a log line that can come with every request to one per everyMs.
    private sealed class LogEvery(long everyMs) {
        private readonly object mutex = new();
        private int unlogged;
        private long next = long.MinValue;

        // How many to log now (those since the last line), 0 while the last line is too recent.
        public int Count(long now) {
            lock (mutex) {
                unlogged++;
                if (now < next) {
                    return 0;
                }
                next = now + everyMs;
                int count = unlogged;
                unlogged = 0;
                return count;
            }
        }
    }

    [HttpPost("urq.aspx")]
    [HttpPost(TokenPath + "urq.aspx")]
    [RequestSizeLimit(UploadHeaderSize + MaxUploadFileSize)]
    public async Task<IResult> Upload(string? token = null) {
        // Before the body is read: a refused request costs no copy of it.
        if (!UploadLimiter.TryAcquire(AddressRateLimiter.Key(HttpContext.Connection.RemoteIpAddress), Environment.TickCount64)) {
            return Results.BadRequest("Too many uploads.");
        }
        Stream bodyStream = Request.Body;
        var memoryStream = new MemoryStream();
        await bodyStream.CopyToAsync(memoryStream);
        memoryStream.Position = 0; // reset position to beginning of stream before returning
        if (memoryStream.Length == 0) {
            return Results.BadRequest("Request was empty");
        }

        UploadRequest? upload = ReadUpload(memoryStream.ToArray());
        if (upload == null) {
            return Results.BadRequest("Request was short");
        }
        (UgcType type, long accountId, long characterId, long ugcUid, long declaredSize, byte[] fileBytes) = upload;
        // The client writes the file's size and then exactly that many bytes (UploadUgcFile): a request whose file is
        // not the size it names was cut short or made up. Taken, it would store a truncated file and spend the part.
        if (declaredSize != fileBytes.Length) {
            Log.Logger.Warning("Upload refused: {Refusal} (type={Type}, accountId={AccountId}, characterId={CharacterId}, ugcUid={UgcUid}, size={Size}, declared={Declared})",
                SizeMismatch, type, accountId, characterId, ugcUid, fileBytes.Length, declaredSize);
            return Results.BadRequest(SizeMismatch);
        }

        Log.Logger.Debug("Upload: type={Type}, accountId={AccountId}, characterId={CharacterId}, ugcUid={UgcUid}", type, accountId, characterId, ugcUid);
        using (GameStorage.Request db = gameStorage.Context()) {
            if (RefuseUploadToken(db, token, type, accountId, characterId)) {
                return Results.BadRequest(WrongToken);
            }
        }

        UgcResource? resource = null;
        if (ugcUid != 0) {
            using WebStorage.Request db = webStorage.Context();
            resource = db.GetUgc(ugcUid);
            if (resource == null) {
                return Results.NotFound($"{ugcUid} does not exist.");
            }
        }

        DateTime now = DateTime.UtcNow;
        string? refusal = UploadRefusal(type, accountId, characterId, resource, fileBytes.Length, now) ?? FileTypeRefusal(type, fileBytes);
        if (refusal == null && IsProfile(type)) {
            using GameStorage.Request db = gameStorage.Context();
            refusal = await ProfileRefusal(db, type, accountId, characterId, OnCharacterList);
            if (refusal == null && !ProfileUploads.Take(type, characterId, now)) {
                refusal = ProfileTooSoon;
            }
        }
        UploadTarget? target = null;
        if (refusal == null) {
            target = Target(type, characterId, resource, Guid.NewGuid().ToString());
            if (target == null) {
                return HandleUnknownMode(type);
            }
            if (!IsProfile(type)) {
                IResult? stored = StoreResource(type, target, resource!, now, fileBytes);
                if (stored != null) {
                    return stored;
                }
                refusal = UploadTaken;
            }
        }
        // The client's retry (up to 3 tries 500 ms apart, UploadPendingUgc) of a file the server already stored, its
        // answer lost: the same bytes are answered with the stored file's key, and nothing is written.
        if (refusal is UploadTaken or ProfileTooSoon) {
            string? key = refusal == UploadTaken ? TakenKey(type, characterId, resource!, fileBytes)
                : StoredKey(Paths.WEB_DATA_DIR, type, characterId, resource, fileBytes);
            if (key != null) {
                Log.Logger.Information("Upload repeated: {Key}", key);
                return Results.Text($"0,{key}");
            }
        }
        if (refusal != null) {
            Log.Logger.Warning("Upload refused: {Refusal} (type={Type}, accountId={AccountId}, characterId={CharacterId}, ugcUid={UgcUid}, size={Size})",
                refusal, type, accountId, characterId, ugcUid, fileBytes.Length);
            return Results.BadRequest(refusal);
        }

        return StoreProfile(type, target!, characterId, now, fileBytes);
    }

    #region Ugc
    // Why an upload is refused, or null. The file is the size the client sends (1 byte to under 1 MiB). Every kind but
    // the profile picture writes to a resource the game server made for the uploading character (UgcHandler:
    // CreateUgc(type, session character)): it must exist, be that character's, and be of the kind's resource type. An
    // item icon goes with its item's resource (Item, Furniture or Mount; the client posts the image first,
    // UploadPendingUgc :114-116), a blueprint icon with its layout blueprint's. Before, any request could write to any
    // resource, and of any size.
    // A profile picture's ids must both be real (the client asks the game server nothing before it, CUgcManager
    // FUN_141882020 ugcmanager_4.cpp:1175-1205, and sends Ugc 11 with the answered path after): the controller then
    // needs that character of that account in game or, for kind 5, on the account's character list (ProfileRefusal),
    // and one picture per character in ProfileUploads.Gap. The wedding profile picture (kind 10,
    // CUgcManager::OpenWeddingProfileUpload ugcmanager_4.cpp:767, then Ugc 12 with the path) is the same, and also
    // needs the character married (the client uploads it only in state 2, CUgcViewerWeddingProfile::vfunc_3
    // ugcviewerequip.cpp:799). Every other kind needs the upload the game server opened for the resource
    // (UgcRules.UploadWindow), each file once.
    public static string? UploadRefusal(UgcType type, long accountId, long characterId, UgcResource? resource, int fileSize, DateTime now) {
        if (fileSize is < 1 or > MaxUploadFileSize) {
            return "Invalid file size.";
        }
        if (IsProfile(type)) {
            return accountId <= 0 || characterId <= 0 ? "Invalid character." : null;
        }
        if (resource == null) {
            return "Invalid UGC resource.";
        }
        if (resource.OwnerId != characterId) {
            return "Not the resource's owner.";
        }
        bool matches = type switch {
            UgcType.Item or UgcType.Furniture or UgcType.Mount or UgcType.ItemIcon => resource.Type is UgcType.Item or UgcType.Furniture or UgcType.Mount,
            UgcType.LayoutBlueprint or UgcType.BlueprintIcon => resource.Type == UgcType.LayoutBlueprint,
            _ => resource.Type == type,
        };
        if (!matches) {
            return "Wrong UGC resource type.";
        }
        if (resource.UploadUntil == null || now > resource.UploadUntil.Value) {
            return "No upload open.";
        }
        return (resource.UploadedParts & UgcRules.UploadPart(type)) != 0 ? UploadTaken : null;
    }

    // Why a profile picture of these ids is refused, or null. The character in game: both kinds (a wedding picture also
    // needs the character married). The character list uploads a new character's picture (kind 5 only) right after its
    // create, from the lobby (a character list of mode 1, UICharacterListDialog::OnCharacterListPacket @0x1418ed880,
    // calls CUgcManager::FUN_141880600 ugcmanager_4.cpp:886), and sends Ugc 11 with the answered path to the login
    // server (CUgcManager::FUN_141882d80 :1416, UICharacterListDialog::FUN_1418ed4e0): a character of the account is
    // taken while that account's login session is on its character list (onCharacterList, asked of the login server).
    // Before, the lobby upload was always refused: the client tried it 3 times and then sent Ugc 11 with no path.
    // Another account's character, or an account with neither a game nor a lobby session, stays refused.
    public static async Task<string?> ProfileRefusal(GameStorage.Request db, UgcType type, long accountId, long characterId, Func<long, Task<bool>> onCharacterList) {
        if (db.InGame(accountId, characterId)) {
            return type == UgcType.WeddingProfile && !db.IsMarried(characterId) ? "Character not married." : null;
        }
        if (type == UgcType.ProfileAvatar && db.IsAccountCharacter(accountId, characterId) && await onCharacterList(accountId)) {
            return null;
        }
        return "Character not in game.";
    }

    // The login server's answer for the account; a login server that does not answer has no session to vouch for.
    // Awaited, so the request's thread is not held while the login server answers.
    private async Task<bool> OnCharacterList(long accountId) {
        try {
            CharacterListResponse response = await login.CharacterListAsync(new CharacterListRequest { AccountId = accountId },
                deadline: DateTime.UtcNow.AddSeconds(5));
            return response.OnCharacterList;
        } catch (RpcException ex) {
            Log.Logger.Warning("Login server did not answer for account {AccountId}: {Status}", accountId, ex.StatusCode);
            return false;
        }
    }

    // The kinds with no resource: a picture of the character, one stored file each, its turns in ProfileUploads.
    public static bool IsProfile(UgcType type) => type is UgcType.ProfileAvatar or UgcType.WeddingProfile;

    // The client re-encodes every upload before it posts it (CUgcUploadCtrl::PrepareUploadByKind,
    // ugcviewerequip.cpp:1501): a design or banner is a zlib stream of the texture (CUgcCompress::Compress,
    // ugcmanager_1.cpp:141, deflate with no header of its own) saved as .m2u; every other kind is a PNG written by
    // D3DX (the 107x107 thumbnail of a profile, wedding or guild picture, ConvertThumbnail; the blueprint picture,
    // ConvertBanner; the 48x48 icons, ConvertIcon). A file that is not of its kind's format is refused before the
    // upload is taken. Kinds with no upload are left to the target lookup.
    public static string? FileTypeRefusal(UgcType type, ReadOnlySpan<byte> file) {
        bool matches = type switch {
            UgcType.Item or UgcType.Furniture or UgcType.Mount or UgcType.Banner => IsZlib(file),
            UgcType.ProfileAvatar or UgcType.WeddingProfile or UgcType.GuildEmblem or UgcType.GuildBanner
                or UgcType.LayoutBlueprint or UgcType.ItemIcon or UgcType.BlueprintIcon => file.StartsWith(PngSignature),
            _ => true,
        };
        return matches ? null : "Invalid file type.";
    }

    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte) 'P', (byte) 'N', (byte) 'G', 0x0D, 0x0A, 0x1A, 0x0A];

    // A zlib stream header (RFC 1950): deflate (CM 8) with a window of at most 32 KiB, no preset dictionary, and the
    // check bits that make the first two bytes a multiple of 31.
    private static bool IsZlib(ReadOnlySpan<byte> file) {
        return file.Length >= 2 && (file[0] & 0x0F) == 8 && file[0] >> 4 <= 7 && (file[1] & 0x20) == 0 && (file[0] << 8 | file[1]) % 31 == 0;
    }

    public const string UploadTaken = "Upload already taken.";
    public const string SizeMismatch = "File size does not match.";
    public const string ProfileTooSoon = "Profile picture too soon.";

    // The key of the file already stored under root for this upload when it holds exactly these bytes, else null. A
    // profile picture's file name is new for each upload, so each file of its folder is compared (the character's
    // current picture and the newest one, KeepCurrentProfile).
    public static string? StoredKey(string root, UgcType type, long characterId, UgcResource? resource, byte[] fileBytes) {
        UploadTarget? target = Target(type, characterId, resource, "");
        if (target == null) {
            return null;
        }
        string folder = Path.Combine(root, target.Folder);
        if (!IsProfile(type)) {
            return SameBytes(Path.Combine(folder, target.File), fileBytes) ? target.Key : null;
        }
        string[] files = Directory.Exists(folder) ? Directory.GetFiles(folder) : [];
        string? file = files.FirstOrDefault(stored => SameBytes(stored, fileBytes));
        return file == null ? null : Target(type, characterId, resource, Path.GetFileNameWithoutExtension(file))!.Key;
    }

    private static bool SameBytes(string file, byte[] fileBytes) {
        try {
            return System.IO.File.Exists(file) && new FileInfo(file).Length == fileBytes.Length
                && System.IO.File.ReadAllBytes(file).AsSpan().SequenceEqual(fileBytes);
        } catch (IOException) {
            return false;
        }
    }

    // Before a new profile picture (or wedding profile picture) is written, the folder's other files are deleted but
    // the one the character's stored path names (current: Ugc 11 or 12 applied it), so the folder holds that one and
    // the new one. The new file becomes the picture only when the owner's Ugc 11 or 12 applies its key. Before, the
    // whole folder was deleted: an upload with a character's ids (the client sends them, CSoapClient::UploadUgcFile)
    // deleted the file the character shows.
    public static void KeepCurrentProfile(string folder, UgcType type, long characterId, string? current) {
        if (!Directory.Exists(folder)) {
            return;
        }
        bool valid = type == UgcType.ProfileAvatar ? UgcRules.ProfilePathValid(current, characterId)
            : UgcRules.WeddingProfilePathValid(current, characterId);
        string? keep = valid ? Path.GetFileName(current) : null;
        foreach (string file in Directory.GetFiles(folder)) {
            if (Path.GetFileName(file) != keep) {
                System.IO.File.Delete(file);
            }
        }
    }

    // Where an upload's file goes (under Paths.WEB_DATA_DIR), the key the reply answers (the client keeps it as the
    // resource's path and fetches it from the GET routes), and whether the key is stored as the resource's path. The
    // folder id is the one the game server recorded with the resource (TargetId: the design's item, the banner, the
    // guild), never the request's. Null for a kind with no upload.
    public record UploadTarget(string Folder, string File, string Key, bool SavesPath);

    public static UploadTarget? Target(UgcType type, long characterId, UgcResource? resource, string fileName) {
        if (type == UgcType.ProfileAvatar) {
            return new UploadTarget(Path.Combine("profiles", characterId.ToString()), $"{fileName}.png",
                $"data/profiles/avatar/{characterId}/{fileName}.png", false);
        }
        if (type == UgcType.WeddingProfile) {
            return new UploadTarget(Path.Combine("weddingprofiles", characterId.ToString()), $"{fileName}.png",
                $"data/profiles/wedding/{characterId}/{fileName}.png", false);
        }
        if (resource == null) {
            return null;
        }
        long id = resource.Id;
        long target = resource.TargetId;
        return type switch {
            UgcType.Item or UgcType.Mount or UgcType.Furniture => new UploadTarget(Path.Combine("items", target.ToString()), $"{id}.m2u", $"item/ms2/01/{target}/{id}.m2u", true),
            UgcType.ItemIcon => new UploadTarget(Path.Combine("itemicon", target.ToString()), $"{id}.png", $"itemicon/ms2/01/{target}/{id}.png", false),
            UgcType.Banner => new UploadTarget(Path.Combine("banner", target.ToString()), $"{id}.m2u", $"banner/ms2/01/{target}/{id}.m2u", true),
            UgcType.GuildEmblem => new UploadTarget(Path.Combine("guildmark", target.ToString()), $"{id}.png", $"guildmark/ms2/01/{target}/{id}.png", true),
            UgcType.GuildBanner => new UploadTarget(Path.Combine("guildmark", target.ToString(), "banner"), $"{id}.png", $"guildmark/ms2/01/{target}/banner/{id}.png", true),
            UgcType.BlueprintIcon => new UploadTarget(Path.Combine("blueprint", id.ToString()), $"{id}_icon.png", $"blueprint/ms2/01/{id}/{id}_icon.png", false),
            UgcType.LayoutBlueprint => new UploadTarget(Path.Combine("blueprint", id.ToString()), $"{id}.png", $"blueprint/ms2/01/{id}/{id}.png", true),
            _ => null,
        };
    }

    // Stores a resource's file and answers its key ("0,<key>", CSoapClient::UploadUgcFile reads code and text); null when
    // the part could not be taken. The file is written under a name of its own first, then one save takes the part and
    // names the path, then the file gets its real name. So a write that fails has taken nothing, a save that fails leaves
    // the resource as it was and no file, and the client's next try (up to 3, UploadPendingUgc) can still store it. A
    // server that stops between the save and the rename leaves the part taken without its file: TakenKey stores the next
    // try's. The name of its own is the same for each try, so that try writes over what the stopped one left.
    private IResult? StoreResource(UgcType type, UploadTarget target, UgcResource resource, DateTime now, byte[] fileBytes) {
        IResult? stored;
        lock (UploadLock(resource.Id)) {
            stored = StoreResourceLocked(type, target, resource, now, fileBytes);
        }
        if (stored != null) {
            LimitUnconfirmed(resource);
        }
        return stored;
    }

    // An account's uploads that were never confirmed: with one more than UgcRules.UnconfirmedMax the oldest goes.
    private void LimitUnconfirmed(UgcResource stored) {
        try {
            long[] owners;
            using (GameStorage.Request db = gameStorage.Context()) {
                owners = db.CharactersOfItsAccount(stored.OwnerId);
            }
            List<UgcResource> unconfirmed;
            using (WebStorage.Request db = webStorage.Context()) {
                unconfirmed = db.UnconfirmedUploads(owners.Length > 0 ? owners : [stored.OwnerId]);
            }
            foreach (UgcResource oldest in unconfirmed.Take(unconfirmed.Count - UgcRules.UnconfirmedMax).Where(upload => upload.Id != stored.Id)) {
                DeleteUnconfirmed(webStorage, Paths.WEB_DATA_DIR, oldest.Id);
            }
        } catch (Exception ex) {
            Log.Warning(ex, "Unconfirmed uploads of {CharacterId} not limited", stored.OwnerId);
        }
    }

    /// <summary>Deletes an upload nobody confirmed, its row and its files under root. False when it stays.</summary>
    public static bool DeleteUnconfirmed(WebStorage storage, string root, long id) {
        lock (UploadLock(id)) {
            using WebStorage.Request db = storage.Context();
            return db.DeleteUpload(id, upload => DeleteFiles(root, upload));
        }
    }

    private static bool DeleteFiles(string root, UgcResource upload) {
        UgcType[] kinds = upload.Type switch {
            UgcType.Item or UgcType.Furniture or UgcType.Mount => [upload.Type, UgcType.ItemIcon],
            UgcType.LayoutBlueprint => [upload.Type, UgcType.BlueprintIcon],
            _ => [upload.Type],
        };
        try {
            foreach (UgcType kind in kinds) {
                if (Target(kind, upload.OwnerId, upload, "") is not { } target) {
                    continue;
                }
                string folder = Path.Combine(root, target.Folder), file = Path.Combine(folder, target.File);
                if (!Directory.Exists(folder)) {
                    continue;
                }
                System.IO.File.Delete(file);
                System.IO.File.Delete(WrittenName(file));
                // A blueprint has a folder of its own; the others share theirs.
                if (upload.Type == UgcType.LayoutBlueprint && !Directory.EnumerateFileSystemEntries(folder).Any()) {
                    Directory.Delete(folder);
                }
            }
            return true;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Log.Warning(ex, "Files of the unconfirmed upload {UgcUid} not deleted", upload.Id);
            return false;
        }
    }

    // One upload of a resource at a time: a second one that finds the part taken also finds the file in its place. A
    // fixed set of locks; two resources that share one only wait for each other.
    private static readonly object[] UploadLocks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();

    private static object UploadLock(long resourceId) => UploadLocks[(int) ((ulong) resourceId % (ulong) UploadLocks.Length)];

    // The key for an upload whose part is taken, null when it stays refused: the stored file's when it holds the same
    // bytes, and also when the part has no file at all, which is stored now. A file that is there is never replaced.
    // The row is read again: a part that was not taken after all (its save failed) stays the next try's to take.
    private string? TakenKey(UgcType type, long characterId, UgcResource resource, byte[] fileBytes) {
        lock (UploadLock(resource.Id)) {
            string? key = StoredKey(Paths.WEB_DATA_DIR, type, characterId, resource, fileBytes);
            if (key != null || FileTypeRefusal(type, fileBytes) != null || Target(type, characterId, resource, "") is not { } target) {
                return key;
            }
            string folder = Path.Combine(Paths.WEB_DATA_DIR, target.Folder), file = Path.Combine(folder, target.File);
            if (System.IO.File.Exists(file)) {
                return null;
            }
            using (WebStorage.Request db = webStorage.Context()) {
                if (db.GetUgc(resource.Id) is not { } row || (row.UploadedParts & UgcRules.UploadPart(type)) == 0) {
                    return null;
                }
            }
            try {
                Directory.CreateDirectory(folder);
                System.IO.File.WriteAllBytes(WrittenName(file), fileBytes);
                System.IO.File.Move(WrittenName(file), file);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                Log.Error(ex, "Failed storing upload: {Path}", folder);
                DeleteWritten(WrittenName(file));
                return null;
            }
            Log.Logger.Warning("Upload {Key}: its part was taken without a file, stored now", target.Key);
            return target.Key;
        }
    }

    private static string WrittenName(string file) => $"{file}.tmp";

    private IResult? StoreResourceLocked(UgcType type, UploadTarget target, UgcResource resource, DateTime now, byte[] fileBytes) {
        string folder = Path.Combine(Paths.WEB_DATA_DIR, target.Folder);
        string written = WrittenName(Path.Combine(folder, target.File));
        byte part = UgcRules.UploadPart(type);
        bool taken = false;
        try {
            Directory.CreateDirectory(folder);
            System.IO.File.WriteAllBytes(written, fileBytes);
            using (WebStorage.Request db = webStorage.Context()) {
                taken = db.TakeUpload(resource.Id, part, now, target.SavesPath ? target.Key : null);
            }
            if (!taken) {
                DeleteWritten(written);
                return null;
            }
            System.IO.File.Move(written, Path.Combine(folder, target.File), true);
        } catch (Exception ex) {
            Log.Error(ex, "Failed storing upload: {Path}", folder);
            DeleteWritten(written);
            if (taken) {
                using WebStorage.Request db = webStorage.Context();
                db.GiveBackUpload(resource.Id, part);
            }
            return Results.Problem("Internal Server Error", statusCode: 500);
        }
        return Results.Text($"0,{target.Key}");
    }

    private static void DeleteWritten(string path) {
        try {
            System.IO.File.Delete(path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Log.Warning(ex, "Failed deleting an upload that was not stored: {Path}", path);
        }
    }

    // Stores a profile picture (or wedding profile picture) and answers its key. Only the character's current one stays
    // in its folder beside it (KeepCurrentProfile). A file that cannot be written gives the picture's turn back, so the
    // client's next try can still take it.
    private IResult StoreProfile(UgcType type, UploadTarget target, long characterId, DateTime now, byte[] fileBytes) {
        string folder = Path.Combine(Paths.WEB_DATA_DIR, target.Folder);
        try {
            string? current;
            using (GameStorage.Request db = gameStorage.Context()) {
                current = type == UgcType.ProfileAvatar ? db.GetCharacterPicture(characterId) : db.GetWeddingProfile(characterId);
            }
            KeepCurrentProfile(folder, type, characterId, current);
            Directory.CreateDirectory(folder);
            System.IO.File.WriteAllBytes(Path.Combine(folder, target.File), fileBytes);
        } catch (Exception ex) {
            Log.Error(ex, "Failed storing upload: {Path}", folder);
            ProfileUploads.GiveBack(type, characterId, now);
            return Results.Problem("Internal Server Error", statusCode: 500);
        }
        return Results.Text($"0,{target.Key}");
    }

    private static IResult HandleUnknownMode(UgcType mode) {
        Log.Logger.Warning("Invalid upload mode: {Mode}", mode);
        return Results.BadRequest($"Invalid upload mode: {mode}");
    }
    #endregion

    #region Ranking
    // The cache key part of a board's search: "all" for the whole board, "name:<name>" for a search (so a search
    // for the name "all" is not the whole board).
    private static string SearchKey(string? userName) => string.IsNullOrEmpty(userName) ? "all" : $"name:{userName}";

    // The longest search text looked up. A character's name is at most 12 characters wide and a guild's no longer; a
    // longer text names no one, so it is answered as a name not found before the cache and the database.
    public const int MaxRankingSearch = 32;

    // A board, or the one row of a name searched on it, kept for RankingCacheDuration. A name that is not on the board is
    // answered but not kept: the text is the request's own, so those answers could fill the cache. A name that is found
    // is kept behind the boards, which are what every player asks for. A board without rows is kept there too: the board,
    // season or job id is the request's own as well, and one that no board has gives no rows.
    private ByteWriter CachedBoard(string cacheKey, GameRankingType type, string userName, Func<GameStorage.Request, ByteWriter> build) {
        bool search = !string.IsNullOrEmpty(userName);
        if (search && userName.Length > MaxRankingSearch) {
            return InGameRankPacket.NoRows(type);
        }
        return Cached(cacheKey, build, board => InGameRankPacket.HasRows(board) ? search ? CacheItemPriority.Low : CacheItemPriority.Normal
            : search ? null : CacheItemPriority.Low);
    }

    // A character's own rank: one entry for each character id asked for, so also behind the boards. The id is the
    // request's own, so an answer without a rank (no such character, or one that is not on the board) is not kept.
    private ByteWriter CachedPersonal(string cacheKey, Func<GameStorage.Request, ByteWriter> build) {
        return Cached(cacheKey, build, answer => InGameRankPacket.HasPersonalRank(answer) ? CacheItemPriority.Low : null);
    }

    // keep gives the priority the answer is kept with, null for one that is not kept.
    private ByteWriter Cached(string cacheKey, Func<GameStorage.Request, ByteWriter> build, Func<ByteWriter, CacheItemPriority?> keep) {
        if (cache.TryGetValue(cacheKey, out byte[]? cachedData)) {
            var result = new ByteWriter();
            result.WriteBytes(cachedData!);
            return result;
        }

        using GameStorage.Request db = gameStorage.Context();
        ByteWriter writer = build(db);
        if (keep(writer) is { } priority) {
            SetCached(cache, cacheKey, writer.Buffer[..writer.Length], RankingCacheDuration, priority);
        }
        return writer;
    }

    private ByteWriter Trophy(string userName) {
        return CachedBoard($"Trophy_{SearchKey(userName)}", GameRankingType.Trophy, userName, db => {
            if (string.IsNullOrEmpty(userName)) {
                return InGameRankPacket.Trophy(db.GetTrophyRankings());
            }
            TrophyRankInfo? info = db.GetTrophyRankInfo(userName);
            return InGameRankPacket.Trophy(info == null ? [] : [info]);
        });
    }

    private ByteWriter PersonalTrophy(long characterId) {
        return CachedPersonal($"PersonalTrophy_{characterId}", db =>
            InGameRankPacket.PersonalRank(GameRankingType.PersonalTrophy, db.GetTrophyRankInfo(characterId)?.Rank ?? 0));
    }

    private ByteWriter GuildTrophy(string userName) {
        if (string.IsNullOrEmpty(userName)) {
            return InGameRankPacket.GuildTrophy(GetCachedGuildTrophyRankings());
        }
        return CachedBoard($"GuildTrophy_{SearchKey(userName)}", GameRankingType.GuildTrophy, userName, db => {
            // The kept board first, then the database for a guild that is not on it.
            GuildTrophyRankInfo? info = GetCachedGuildTrophyRankings().FirstOrDefault(row => row.Name.Equals(userName, StringComparison.OrdinalIgnoreCase))
                ?? db.GetGuildTrophyRankInfo(userName);
            return InGameRankPacket.GuildTrophy(info == null ? [] : [info]);
        });
    }

    private ByteWriter PersonalGuildTrophy(long characterId) {
        return CachedPersonal($"PersonalGuildTrophy_{characterId}", db => {
            long guildId = db.GetGuildIdByCharacterId(characterId);
            int rank = guildId == 0 ? 0 : GetCachedGuildTrophyRankings().FirstOrDefault(row => row.GuildId == guildId)?.Rank ?? 0;
            return InGameRankPacket.PersonalRank(GameRankingType.PersonalGuildTrophy, rank);
        });
    }

    private ByteWriter DarkStream(GameRankingType type, int jobCode, string userName) {
        string cacheKey = $"DarkStream_{type}_{jobCode}_{SearchKey(userName)}";
        return CachedBoard(cacheKey, type, userName, db => DarkStreamRanking.Board(db, type, jobCode, userName));
    }

    private ByteWriter RankDuelBoard(GameRankingType type, int seasonId, string userName) {
        int season = RankDuelRanking.Season(type, seasonId, tableMetadata.SeasonDataTable.Pvp, DateTime.Now);
        string cacheKey = $"RankDuel_{type}_{season}_{SearchKey(userName)}";
        return CachedBoard(cacheKey, type, userName, db => RankDuelRanking.Board(db, type, season, userName));
    }

    private ByteWriter PersonalRankDuel(GameRankingType type, int seasonId, long characterId) {
        int season = RankDuelRanking.Season(type, seasonId, tableMetadata.SeasonDataTable.Pvp, DateTime.Now);
        string cacheKey = $"PersonalRankDuel_{type}_{season}_{characterId}";
        return CachedPersonal(cacheKey, db => RankDuelRanking.Personal(db, type, season, characterId));
    }

    // The Maple Survival open periods (the solo seasons the game keeps the records in), null without the table.
    private MapleSurvivalTable? SurvivalPeriods() {
        try {
            return tableMetadata.MapleSurvivalTable;
        } catch (InvalidOperationException) {
            return null;
        }
    }

    private ByteWriter SurvivalBoard(GameRankingType type, int seasonId, string userName) {
        IReadOnlyDictionary<int, SeasonDataTable.Entry> seasons = SurvivalRanking.Seasons(type, tableMetadata.SeasonDataTable);
        int season = SurvivalRanking.Season(type, seasonId, seasons, SurvivalPeriods(), DateTime.Now);
        string cacheKey = $"Survival_{type}_{season}_{SearchKey(userName)}";
        return CachedBoard(cacheKey, type, userName, db => SurvivalRanking.Board(db, type, season, seasons, userName));
    }

    private ByteWriter PersonalSurvival(GameRankingType type, int seasonId, long characterId) {
        int season = SurvivalRanking.Season(type, seasonId, SurvivalRanking.Seasons(type, tableMetadata.SeasonDataTable), SurvivalPeriods(), DateTime.Now);
        string cacheKey = $"PersonalSurvival_{type}_{season}_{characterId}";
        return CachedPersonal(cacheKey, db => SurvivalRanking.Personal(db, type, season, characterId));
    }

    private ByteWriter ArcadeBoard(GameRankingType type, int arcadeId, int seasonId, string userName) {
        seasonId = ArcadeBest.CurrentSeason(tableMetadata.SeasonDataTable.Arcade, seasonId, DateTime.Now);
        string cacheKey = $"Arcade_{type}_{arcadeId}_{seasonId}_{SearchKey(userName)}";
        return CachedBoard(cacheKey, type, userName, db => ArcadeRanking.Board(db, type, arcadeId, seasonId, userName));
    }

    private ByteWriter PersonalArcade(GameRankingType type, int arcadeId, int seasonId, long characterId) {
        seasonId = ArcadeBest.CurrentSeason(tableMetadata.SeasonDataTable.Arcade, seasonId, DateTime.Now);
        string cacheKey = $"PersonalArcade_{type}_{arcadeId}_{seasonId}_{characterId}";
        return CachedPersonal(cacheKey, db => ArcadeRanking.Personal(db, type, arcadeId, seasonId, characterId));
    }

    private ByteWriter GuildPvpBoard(GameRankingType type, int seasonId, string userName) {
        IReadOnlyDictionary<int, SeasonDataTable.Entry> seasons = tableMetadata.SeasonDataTable.GuildPvp;
        int season = GuildPvpRanking.Season(type, seasonId, seasons, DateTime.Now);
        string cacheKey = $"GuildPvp_{type}_{season}_{SearchKey(userName)}";
        return CachedBoard(cacheKey, type, userName, db => GuildPvpRanking.Board(db, type, season, seasons, userName));
    }

    private ByteWriter PersonalGuildPvp(GameRankingType type, int seasonId, long characterId) {
        int season = GuildPvpRanking.Season(type, seasonId, tableMetadata.SeasonDataTable.GuildPvp, DateTime.Now);
        string cacheKey = $"PersonalGuildPvp_{type}_{season}_{characterId}";
        return CachedPersonal(cacheKey, db => GuildPvpRanking.Personal(db, type, season, characterId));
    }

    private ByteWriter Colosseum(GameRankingType type, int seasonId, int jobCode, string userName) {
        int season = ColosseumRanking.Season(type, seasonId, tableMetadata.SeasonDataTable.Boss, DateTime.Now);
        string cacheKey = $"Colosseum_{type}_{season}_{jobCode}_{SearchKey(userName)}";
        return CachedBoard(cacheKey, type, userName, db => ColosseumRanking.Board(db, type, season, jobCode, userName));
    }

    private ByteWriter PersonalColosseum(GameRankingType type, int seasonId, int jobCode, long characterId) {
        int season = ColosseumRanking.Season(type, seasonId, tableMetadata.SeasonDataTable.Boss, DateTime.Now);
        string cacheKey = $"PersonalColosseum_{type}_{season}_{jobCode}_{characterId}";
        return CachedPersonal(cacheKey, db => ColosseumRanking.Personal(db, type, season, jobCode, characterId));
    }

    private ByteWriter HomeCommend(GameRankingType type, int seasonId, string userName) {
        (long Begin, long End)? month = HomeCommendRanking.Month(type, seasonId, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), TimeZoneInfo.Local);
        string cacheKey = $"HomeCommend_{type}_{month?.Begin}_{SearchKey(userName)}";
        return CachedBoard(cacheKey, type, userName, db => HomeCommendRanking.Board(db, type, month, userName));
    }

    private ByteWriter PersonalHomeCommend(GameRankingType type, int seasonId, long accountId) {
        (long Begin, long End)? month = HomeCommendRanking.Month(type, seasonId, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), TimeZoneInfo.Local);
        string cacheKey = $"PersonalHomeCommend_{type}_{month?.Begin}_{accountId}";
        return CachedPersonal(cacheKey, db => HomeCommendRanking.Personal(db, type, month, accountId));
    }

    private ByteWriter PersonalDarkStream(GameRankingType type, int jobCode, long characterId) {
        string cacheKey = $"PersonalDarkStream_{type}_{jobCode}_{characterId}";
        return CachedPersonal(cacheKey, db => DarkStreamRanking.Personal(db, type, jobCode, characterId));
    }

    private ByteWriter Boss(GameRankingType type, int rankingId, string userName) {
        // Only the clear counts are searched by name.
        string search = type == GameRankingType.BossClearCount ? userName : string.Empty;
        string cacheKey = $"Boss_{type}_{rankingId}_{SearchKey(search)}";
        return CachedBoard(cacheKey, type, search, db => BossRanking.Board(db, type, rankingId, search));
    }

    private ByteWriter WorldBoss(GameRankingType type, int rankingId, string userName) {
        // Only the clear counts are searched by name.
        string search = type == GameRankingType.WorldBossClearCount ? userName : string.Empty;
        string cacheKey = $"WorldBoss_{type}_{rankingId}_{SearchKey(search)}";
        return CachedBoard(cacheKey, type, search, db => BossRanking.WorldBossBoard(db, type, rankingId, search));
    }

    private ByteWriter PersonalWorldBoss(GameRankingType type, int rankingId, long characterId) {
        string cacheKey = $"PersonalWorldBoss_{type}_{rankingId}_{characterId}";
        return CachedPersonal(cacheKey, db => BossRanking.WorldBossPersonal(db, type, rankingId, characterId));
    }

    private ByteWriter FameChallenge(GameRankingType type, int rankingId, string userName) {
        // Only the clear counts are searched by name.
        string search = type == GameRankingType.FameChallengeClearCount ? userName : string.Empty;
        string cacheKey = $"FameChallenge_{type}_{rankingId}_{SearchKey(search)}";
        return CachedBoard(cacheKey, type, search, db => BossRanking.FameChallengeBoard(db, type, rankingId, search));
    }

    private ByteWriter PersonalFameChallenge(GameRankingType type, int rankingId, long characterId) {
        string cacheKey = $"PersonalFameChallenge_{type}_{rankingId}_{characterId}";
        return CachedPersonal(cacheKey, db => BossRanking.FameChallengePersonal(db, type, rankingId, characterId));
    }

    private ByteWriter PersonalBoss(int rankingId, long characterId) {
        string cacheKey = $"PersonalBoss_{rankingId}_{characterId}";
        return CachedPersonal(cacheKey, db => BossRanking.Personal(db, rankingId, characterId));
    }

    private IList<GuildTrophyRankInfo> GetCachedGuildTrophyRankings() {
        const string cacheKey = "GuildTrophyRankings";

        if (!cache.TryGetValue(cacheKey, out IList<GuildTrophyRankInfo>? rankings)) {
            using GameStorage.Request db = gameStorage.Context();
            rankings = db.GetGuildTrophyRankings();
            SetCached(cache, cacheKey, rankings, RankingCacheDuration);
        }

        return rankings!;
    }
    #endregion

    private ByteWriter MenteeList(long accountId, long characterId) {
        using GameStorage.Request db = gameStorage.Context();
        IList<long> list = db.GetMentorList(accountId, characterId);

        IList<PlayerInfo> players = [];
        foreach (long menteeId in list) {
            PlayerInfo? playerInfo = db.GetPlayerInfo(menteeId);
            if (playerInfo != null) {
                players.Add(playerInfo);
            }
        }

        return MentorPacket.MenteeList(players);
    }

    private static byte[] ZlibCompress(ByteWriter writer) {
        using var outputStream = new MemoryStream();
        using (var zlibStream = new ZLibStream(outputStream, CompressionLevel.Optimal, leaveOpen: true)) {
            zlibStream.Write(writer.Buffer, 0, writer.Length);
        }

        return outputStream.ToArray();
    }

}
