using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;
using Maple2.Server.Web.Controllers;
using Maple2.Server.Web.Packet;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace Maple2.Server.Tests.Web;

// The ranking requests (irrq.aspx) come without a login and carry any search text. A board and a name that is found are
// kept; a name that is not found, or a text no name can be, is answered with no rows and leaves the cache as it was, as
// does the own rank of a character that has none.
public class RankingCacheTests {
    private const string Guild = "Ranked";

    // Every board that is searched by a name.
    private static readonly GameRankingType[] Searched = [
        GameRankingType.Trophy, GameRankingType.GuildTrophy, GameRankingType.DarkDescent, GameRankingType.DarkDescentPreviousSeason,
        GameRankingType.Pvp, GameRankingType.PvpPreviousSeason, GameRankingType.GuildPvp, GameRankingType.GuildPvpPreviousSeason,
        GameRankingType.Ugc, GameRankingType.UgcPreviousSeason, GameRankingType.BossClearCount, GameRankingType.WorldBossClearCount,
        GameRankingType.FameChallengeClearCount, GameRankingType.Arcade, GameRankingType.ArcadePreviousSeason,
        GameRankingType.Survival, GameRankingType.SurvivalSquad, GameRankingType.Colosseum, GameRankingType.ColosseumPreviousSeason,
    ];

    // The guild trophy list all guild trophy answers are made from, one entry whatever was searched.
    private const string GuildList = "GuildTrophyRankings";

    private TestGameSession test = null!;
    private MemoryCache cache = null!;
    private WebController controller = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        Dictionary<int, SeasonDataTable.Entry> none = [];
        test.SetTable(new SeasonDataTable(none, none, none, none, none, none, none, none, none));
        test.SetTable(new MapleSurvivalTable(new Dictionary<int, MapleSurvivalTable.Period>(), new Dictionary<int, long>(),
            new Dictionary<int, IReadOnlyList<MapleSurvivalTable.Reward>>(),
            new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyList<MapleSurvivalTable.Reward>>>(),
            new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyList<MapleSurvivalTable.Reward>>>()));
        test.Start();
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.CreateGuild(Guild, test.CharacterId), Is.Not.Null);
        }
        cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = WebController.WebCacheEntries });
        controller = new WebController(null!, test.Storage, cache, test.TableMetadata, null!);
    }

    [TearDown]
    public void TearDown() {
        cache.Dispose();
    }

    private async Task<byte[]> Ask(GameRankingType type, string search, long characterId = 0, int rankingId = 0) {
        using var body = new MemoryStream();
        using (var writer = new BinaryWriter(body, Encoding.Unicode, leaveOpen: true)) {
            writer.Write((int) type);
            writer.Write(0);
            writer.Write(test.AccountId);
            writer.Write(characterId == 0 ? test.CharacterId : characterId);
            writer.Write(0L);
            writer.Write(rankingId);
            writer.Write(0);
            byte[] text = Encoding.Unicode.GetBytes(search);
            writer.Write(text.Length);
            writer.Write(text);
        }
        body.Position = 0;
        var context = new DefaultHttpContext();
        // An address of its own, so these requests are not counted with another test's.
        context.Connection.RemoteIpAddress = IPAddress.Parse($"198.18.{Random.Shared.Next(256)}.{Random.Shared.Next(256)}");
        context.Request.Body = body;
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        IResult result = await controller.Rankings();
        using var zlib = new ZLibStream(new MemoryStream(((FileContentHttpResult) result).FileContents.ToArray()), CompressionMode.Decompress);
        using var answer = new MemoryStream();
        await zlib.CopyToAsync(answer);
        return answer.ToArray();
    }

    // The type, the result 0, the time (it is not compared) and a count of 0.
    private static void AssertNoRows(byte[] answer, GameRankingType type) {
        Assert.That(answer, Has.Length.EqualTo(InGameRankPacket.NoRows(type).Length), $"{type}");
        Assert.That(answer.Take(8), Is.EqualTo(BitConverter.GetBytes((int) type).Concat(new byte[4])), $"{type}");
        Assert.That(answer.TakeLast(4), Is.EqualTo(new byte[4]), $"{type}");
    }

    private int Entries() => cache.Count - (cache.TryGetValue(GuildList, out _) ? 1 : 0);

    [TestCaseSource(nameof(Searched))]
    public async Task ANameNotFound_IsAnsweredAndNotKept(GameRankingType type) {
        AssertNoRows(await Ask(type, "Nobody"), type);
        AssertNoRows(await Ask(type, "Noone"), type);
        Assert.That(Entries(), Is.Zero);
    }

    [TestCaseSource(nameof(Searched))]
    public async Task ATextNoNameCanBe_IsAnsweredBeforeTheCacheAndTheDatabase(GameRankingType type) {
        // With no database behind it, only an answer made before it can come back.
        controller = new WebController(null!, null!, cache, test.TableMetadata, null!);
        AssertNoRows(await Ask(type, new string('a', WebController.MaxRankingSearch + 1)), type);
        Assert.That(cache.Count, Is.Zero);
    }

    [TestCaseSource(nameof(Searched))]
    public async Task TheBoardItself_IsKeptAlsoWithoutRows(GameRankingType type) {
        byte[] first = await Ask(type, "");
        Assert.That(cache.Count, Is.EqualTo(1));
        Assert.That(await Ask(type, ""), Has.Length.EqualTo(first.Length));
        Assert.That(cache.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task ANameFound_IsKept() {
        string name;
        using (GameStorage.Request db = test.Storage.Context()) {
            name = db.GetCharacter(test.CharacterId)!.Name;
        }
        byte[] trophy = await Ask(GameRankingType.Trophy, name);
        byte[] guild = await Ask(GameRankingType.GuildTrophy, Guild);

        Assert.That(trophy, Has.Length.GreaterThan(InGameRankPacket.NoRows(GameRankingType.Trophy).Length));
        Assert.That(guild, Has.Length.GreaterThan(InGameRankPacket.NoRows(GameRankingType.GuildTrophy).Length));
        Assert.That(Entries(), Is.EqualTo(2));
        Assert.That(await Ask(GameRankingType.Trophy, name), Is.EqualTo(trophy));
        Assert.That(await Ask(GameRankingType.GuildTrophy, Guild), Is.EqualTo(guild));
    }

    // The rank is the last int of every personal answer.
    private static int Rank(byte[] answer) => BitConverter.ToInt32(answer, answer.Length - sizeof(int));

    // The character id of a request is its own: an id no character has must not add an entry each time.
    [TestCase(GameRankingType.PersonalTrophy)]
    [TestCase(GameRankingType.PersonalGuildTrophy)]
    [TestCase(GameRankingType.BossClearCountPersonal)]
    [TestCase(GameRankingType.WorldBossClearCountPersonal)]
    [TestCase(GameRankingType.FameChallengeClearCountPersonal)]
    [TestCase(GameRankingType.DarkDescentPersonal)]
    [TestCase(GameRankingType.ColosseumPersonal)]
    [TestCase(GameRankingType.PvpPersonal)]
    [TestCase(GameRankingType.GuildPvpPersonal)]
    [TestCase(GameRankingType.SurvivalPersonal)]
    [TestCase(GameRankingType.ArcadePersonal)]
    public async Task AnOwnRankThatIsNone_IsAnsweredAndNotKept(GameRankingType type) {
        for (int i = 1; i <= 3; i++) {
            byte[] answer = await Ask(type, "", characterId: test.CharacterId + 1000 + i, rankingId: i);
            Assert.That(BitConverter.ToInt32(answer), Is.EqualTo((int) type));
            Assert.That(Rank(answer), Is.Zero);
        }
        Assert.That(Entries(), Is.Zero);
    }

    [Test]
    public async Task AnOwnRank_IsKept() {
        byte[] answer = await Ask(GameRankingType.PersonalTrophy, "");
        Assert.That(Rank(answer), Is.EqualTo(1));
        Assert.That(Entries(), Is.EqualTo(1));
        Assert.That(await Ask(GameRankingType.PersonalTrophy, ""), Is.EqualTo(answer));
    }

    // The board id is the request's own too: the empty boards of made up ids go before a board that has rows.
    [Test]
    public async Task AFullCache_DropsEmptyBoardsBeforeABoardWithRows() {
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.AddBossClear(990000, 1, test.CharacterId, 60, 1700000000, [test.CharacterId]), Is.Not.Zero);
        }
        byte[] board = await Ask(GameRankingType.BossFirstClears, "", rankingId: 990000);
        Assert.That(board, Has.Length.GreaterThan(InGameRankPacket.NoRows(GameRankingType.BossFirstClears).Length));
        for (int i = 1; i <= 9; i++) {
            AssertNoRows(await Ask(GameRankingType.BossFirstClears, "", rankingId: 990000 + i), GameRankingType.BossFirstClears);
        }
        Assert.That(cache.Count, Is.EqualTo(10));

        cache.Compact(0.5);

        Assert.That(cache.TryGetValue("Boss_BossFirstClears_990000_all", out _), Is.True);
        Assert.That(cache.Count, Is.EqualTo(5));
    }

    // The client keeps the second int as the answer's result (gamerankingcli.cpp:1574): 0, on this board too.
    [Test]
    public async Task TheTrophyBoard_AnswersResult0() {
        Assert.That(BitConverter.ToInt32(await Ask(GameRankingType.Trophy, ""), 4), Is.Zero);
    }

    // A full cache drops the answers to single names and characters before the boards every player asks for.
    [Test]
    public void AFullCache_DropsSingleAnswersFirst() {
        using var small = new MemoryCache(new MemoryCacheOptions { SizeLimit = 10, CompactionPercentage = 0.5 });
        WebController.SetCached(small, "board", "rows", TimeSpan.FromHours(1));
        for (int i = 0; i < 9; i++) {
            WebController.SetCached(small, $"name{i}", "row", TimeSpan.FromHours(1), CacheItemPriority.Low);
        }

        small.Compact(0.5);

        Assert.That(small.TryGetValue("board", out _), Is.True);
        Assert.That(small.Count, Is.LessThan(10));
    }
}
