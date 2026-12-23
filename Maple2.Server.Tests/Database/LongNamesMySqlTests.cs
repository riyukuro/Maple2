using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Modules;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Club = Maple2.Model.Game.Club.Club;
using DbListing = Maple2.Database.Model.UgcMarketItem;
using DbMaid = Maple2.Database.Model.Maid;

namespace Maple2.Server.Tests.Database;

// The longest names and texts the global client's windows take (25 letters for a guild, a club and a design, 12 for each tag,
// 35 for a maid's texts) come back whole from MySQL, and two that differ only in the last letter are two names. Only a real
// database cuts or refuses a text too long for its column. Runs when MS2_TEST_GAME_DB holds the connection string of a scratch
// game database with the migrations applied; the rows are removed after each test.
public class LongNamesMySqlTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    private sealed class Players(PlayerInfo info) : IPlayerInfoProvider {
        public PlayerInfo? GetPlayerInfo(long id) => id == info.CharacterId ? info : null;
    }

    private DbContextOptions options = null!;
    private GameStorage storage = null!;
    private PlayerInfo info = null!;
    private string stem = null!;
    private long accountId;
    private long characterId;

    [SetUp]
    public void SetUp() {
        accountId = 0;
        if (Connection == null) {
            Assert.Ignore("the column lengths are MySQL's: set MS2_TEST_GAME_DB");
        }
        options = GameDbModule.Options(Connection);
        storage = new GameStorage(options, null!, null!, null!, null!, null!, null!, NullLogger<GameStorage>.Instance, null!);
        // 24 letters: a last one makes 25.
        stem = "Long" + Guid.NewGuid().ToString("N")[..20];
        using GameStorage.Request db = storage.Context();
        accountId = db.CreateAccount(new Account { Username = stem[..12] }, "pw").Id;
        var character = new Character { AccountId = accountId, Name = stem[..12], Mastery = new Mastery() };
        character.ReturnMaps.Push(2000062);
        characterId = db.CreateCharacter(character)!.Id;
        info = new PlayerInfo(new CharacterInfo(accountId, characterId, stem[..12], "", "", Gender.Male, Job.Newbie, 20), "", new AchievementInfo(), []);
    }

    [TearDown]
    public void TearDown() {
        if (accountId == 0) {
            return;
        }
        using var context = new Ms2Context(options);
        context.Database.ExecuteSqlRaw("DELETE FROM `guild-member` WHERE `CharacterId` = {0}", characterId);
        context.Database.ExecuteSqlRaw("DELETE FROM `guild` WHERE `LeaderId` = {0}", characterId);
        context.Database.ExecuteSqlRaw("DELETE FROM `club-member` WHERE `CharacterId` = {0}", characterId);
        context.Database.ExecuteSqlRaw("DELETE FROM `club` WHERE `LeaderId` = {0}", characterId);
        context.HomeLayout.Where(row => row.Name.StartsWith(stem)).ExecuteDelete();
        context.UgcMarketItem.Where(row => row.AccountId == accountId).ExecuteDelete();
        context.Maid.Where(row => row.OwnerId == accountId).ExecuteDelete();
        context.Database.ExecuteSqlRaw("DELETE FROM `character` WHERE `Id` = {0}", characterId);
        context.Database.ExecuteSqlRaw("DELETE FROM `ugcmap` WHERE `OwnerId` = {0}", accountId);
        context.Database.ExecuteSqlRaw("DELETE FROM `home` WHERE `AccountId` = {0}", accountId);
        context.Database.ExecuteSqlRaw("DELETE FROM `account` WHERE `Id` = {0}", accountId);
    }

    [Test]
    public void AGuildNameOf25_IsStoredWhole() {
        long id;
        using (GameStorage.Request db = storage.Context()) {
            Guild? guild = db.CreateGuild(stem + "a", characterId);
            Assert.That(guild, Is.Not.Null);
            id = guild!.Id;
        }

        using GameStorage.Request read = storage.Context();
        Assert.Multiple(() => {
            Assert.That(read.GetGuild(id)?.Name, Is.EqualTo(stem + "a"));
            Assert.That(read.GetGuild(stem + "a")?.Id, Is.EqualTo(id));
            Assert.That(read.GuildExists(guildName: stem + "a"), Is.True);
            Assert.That(read.GuildExists(guildName: stem + "b"), Is.False);
            Assert.That(read.SearchGuilds(0, stem + "a", 10).Select(entry => entry.Id), Is.EqualTo(new[] { id }));
        });
    }

    [Test]
    public void ClubNamesOf25_AreStoredWhole() {
        var players = new Players(info);
        var ids = new List<long>();
        foreach (string name in new[] { stem + "a", stem + "b" }) {
            using GameStorage.Request db = storage.Context();
            Club? club = db.CreateClub(players, name, characterId, [info]);
            Assert.That(club, Is.Not.Null, name);
            ids.Add(club!.Id);
        }

        using GameStorage.Request read = storage.Context();
        Assert.Multiple(() => {
            Assert.That(ids.Select(id => read.GetClub(players, id)?.Name), Is.EqualTo(new[] { stem + "a", stem + "b" }));
            Assert.That(read.ClubExists(stem + "a"), Is.True);
            Assert.That(read.ClubExists(stem + "c"), Is.False);
        });
    }

    [Test]
    public void DesignAndLayoutNamesOf25_AreStoredWhole() {
        string name = stem + "a";
        string[] tags = [new('x', 12), new('y', 12), new('z', 12)];
        using (var context = new Ms2Context(options)) {
            context.HomeLayout.Add(new HomeLayout(1, name, 10, 5, DateTimeOffset.UtcNow, []));
            DbListing listing = new UgcMarketItem(TestGameSession.Metadata(11300003, EquipSlot.CP, slotMax: 1)) {
                Price = 500, TabId = 1, Status = UgcMarketListingStatus.Active, ListingEndTime = 0, PromotionEndTime = 0,
                SellerAccountId = accountId, SellerCharacterId = characterId, SellerCharacterName = stem[..12],
                Description = string.Empty, Tags = tags,
                Look = new UgcItemLook { Id = 5001, Name = name, Url = "item/ugc/listed.png" },
                Blueprint = new ItemBlueprint(),
            };
            context.UgcMarketItem.Add(listing);
            context.SaveChanges();
        }

        using var read = new Ms2Context(options);
        DbListing row = read.UgcMarketItem.AsNoTracking().Single(entry => entry.AccountId == accountId);
        Assert.Multiple(() => {
            Assert.That(read.HomeLayout.AsNoTracking().Single(layout => layout.Name.StartsWith(stem)).Name, Is.EqualTo(name));
            Assert.That(row.Look.Name, Is.EqualTo(name));
            Assert.That(row.Tags, Is.EqualTo(tags));
        });
    }

    [Test]
    public void MaidTextsOf35_AreStoredWhole() {
        string text = new('m', 35);
        long id = 900000000000L + Random.Shared.Next(1, 1000000);
        using (var context = new Ms2Context(options)) {
            DbMaid maid = new Maid {
                Uid = id, OwnerId = accountId, ItemId = 50400001, MaidId = 3, CreationTime = 1700000000, ExpiryTime = 1702592000,
                Profile = new MaidProfile {
                    Title = text, Name = text, BirthDay = text, Constellation = text, Height = text, Weight = text, Specialty = text,
                    SpecialDetail = text, Like = text, Hate = text, Hobby = text, OwnerName = text, BelongTo = text,
                },
            };
            context.Maid.Add(maid);
            context.SaveChanges();
        }

        using var read = new Ms2Context(options);
        MaidProfile profile = read.Maid.AsNoTracking().Single(maid => maid.Id == id).Profile;
        Assert.That(typeof(MaidProfile).GetProperties().Select(property => property.GetValue(profile)), Is.All.EqualTo(text));
    }
}
