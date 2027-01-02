using System.Threading;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Caching;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.World.Service;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Tests.Game;

// A GameSession for handler tests: no socket, no world server, no field thread and no database server.
//
//   var test = new TestGameSession();                       // account and character rows in an in-memory storage
//   Item scroll = test.Store(TestGameSession.Metadata(...)); // rows the character owns before it logs in
//   test.SetTable(new DefaultItemsTable(...));              // client tables the handler reads
//   GameSession session = test.Start();                     // player, inventory, equips, currency, buffs, ...
//   test.AddEvent(1, GameEventType.StampEvent, new StampEvent(...)); // a live event the server holds
//   handler.Handle(session, TestGameSession.Packet(writer => writer.WriteLong(scroll.Uid)));
//   test.TakeSent()                                         // the packets sent since the last call, in order
//
// The session is made without its constructor, so only what Start sets exists: Player, Item (Equips, Inventory,
// Furnishing), ItemBox, ItemMerge, ItemEnchant, Stats (no actor: Refresh does nothing), PlayerInfo, Currency, Buffs, Achievement, Quest (no quests), Marriage (single), Exp, Dungeon (no room),
// Housing, Buddy (no entries), Guild (no guild), GameEvent (the user values stored for the events added with AddEvent), Field (a field
// that only broadcasts to this player and rolls item drops from the tables
// set here) and World (grants every lock, answers a move with MoveAddress). A handler that reaches anything else
// needs it set first.
//
// Trophies and maps come from AddAchievement and AddMap; EnterMap, EnterHome, EnterDungeon, StartQuest and SetQuest
// put the started session in a place or give it a quest. A move (GameSession.Migrate) saves nothing and closes
// nothing here.
// Storage is the real GameStorage; pass MySQL options to run the same test against a database.
public sealed class TestGameSession {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public readonly DbContextOptions Options;
    public readonly GameStorage Storage;
    public readonly TableMetadataStorage TableMetadata = Uninitialized<TableMetadataStorage>();
    public readonly ServerTableMetadataStorage ServerTableMetadata = Uninitialized<ServerTableMetadataStorage>();
    public readonly LockWorld World = new();
    public readonly MapMetadataStorage MapMetadata = Uninitialized<MapMetadataStorage>();
    public readonly long AccountId;
    public readonly long CharacterId;
    public GameSession Session { get; private set; } = null!;
    // What the session logged as an error. Several session methods catch and log (SavePurchase does), so a test
    // that expects a save should also expect this to be empty.
    public readonly List<string> Errors = [];
    // A save this returns true for throws, as a database that refuses the write would; TrySaveChanges then answers
    // false. Also on a MySQL store passed in, where the refused save rolls back the whole store.
    public Func<DbContext, bool>? FailSave {
        get => faults.Fail;
        set => faults.Fail = value;
    }
    private readonly SaveFault faults = new();

    // The next commit of this thread finds the stack gone from the bag, as when another thread moves it between its save
    // and the commit (the bag lock is not held across the transaction). Set back by the commit; a test whose store
    // never commits calls KeepAtCommit.
    public void LoseAtCommit(long uid) => GameStorage.Request.CommitFault = after => {
        if (!after) {
            KeepAtCommit();
            Session.Item.Inventory.Remove(uid, out _);
        }
    };

    public static void KeepAtCommit() => GameStorage.Request.CommitFault = null;

    // For FailSave: refuses the write of a new row of the item (a gift that cannot be stored), nothing else.
    public static Func<DbContext, bool> NewItem(int itemId) => context =>
        context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any(entry => entry.State == EntityState.Added && entry.Entity.ItemId == itemId);

    // The amount of the item in the character's mails, as the database has them.
    public int Mailed(int itemId) {
        using GameStorage.Request db = Storage.Context();
        return db.GetAllMail(CharacterId).SelectMany(mail => mail.Items).Where(item => item.Id == itemId).Sum(item => item.Amount);
    }

    // The wallet and an item's owner as the database has them, whatever the session holds in memory.
    public long StoredMeso() {
        using var context = new Maple2.Database.Context.Ms2Context(Options);
        return context.Character.AsNoTracking().Single(row => row.Id == CharacterId).Currency.Meso;
    }

    public long StoredMeret() {
        using var context = new Maple2.Database.Context.Ms2Context(Options);
        return context.Account.AsNoTracking().Single(row => row.Id == AccountId).Currency.Meret;
    }

    public bool StoredInBag(long uid) {
        using var context = new Maple2.Database.Context.Ms2Context(Options);
        return context.Item.AsNoTracking().Any(row => row.Id == uid && row.OwnerId == CharacterId && row.Amount > 0);
    }

    private readonly LRUCache<int, ItemMetadata> items = new(1024, 1);
    private readonly ScriptMetadataStorage scripts = new(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
    private readonly Dictionary<int, GameEvent> events = new();
    private readonly ItemMetadataStorage itemMetadata = Uninitialized<ItemMetadataStorage>();
    public ItemMetadataStorage ItemMetadata => itemMetadata;
    public ItemStatsCalculator ItemStats => stats;
    private BlockingCollection<(byte[] packet, int length)> sendQueue;
    // Runs at each packet the session sends, on the sending thread, before the packet is queued: a test acts there in
    // the middle of the step that sent it.
    public Action<byte[]>? OnSend;
    private GameSession? started;
    private readonly LRUCache<int, MapMetadata> maps = new(64, 1);
    private readonly LRUCache<int, AchievementMetadata> achievements;
    private readonly AchievementMetadataStorage achievementMetadata;
    private ItemStatsCalculator stats = null!;
    private FieldPlayer fieldPlayer = null!;

    // A scratch database made from the model alone (EnsureCreated) counts accounts and characters both from 1, the
    // server's migrations from two ranges that never meet. A mail to an account goes to the first character that loads on
    // it (BindAccountMailsToCharacter), so a new account with the number of an earlier test's character took over that
    // one's mails. Set once for each database; one that counts from there already is left as it is.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> idsApart = new();
    private static void AccountIdsApart(Ms2Context context) {
        if (context.Database.IsMySql() && idsApart.TryAdd(context.Database.GetConnectionString() ?? string.Empty, true)) {
            context.Database.ExecuteSqlRaw("ALTER TABLE `account` AUTO_INCREMENT = 10000000000");
        }
    }

    // accountId: a character of that account (made by an earlier session on the same options) instead of a new account.
    public TestGameSession(DbContextOptions? options = null, Gender gender = Gender.Male, long accountId = 0) {
        sendQueue = NewSendQueue();
        Options = options != null ? new DbContextOptionsBuilder(options).AddInterceptors(faults).Options : new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(faults)
            .Options;
        // ItemMetadataStorage's constructor runs SQL the in-memory provider lacks; TryGet looks in the cache first.
        typeof(MetadataStorage<int, ItemMetadata>).GetField("Cache", Any)!.SetValue(itemMetadata, items);
        // An empty item table behind the registered items, so an unknown id is not found rather than a fault.
        typeof(MetadataStorage<int, ItemMetadata>).GetField("Context", Any)!.SetValue(itemMetadata,
            new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        // The home's plot, which LoadPlayer looks up for the account's home.
        typeof(MetadataStorage<int, MapMetadata>).GetField("Cache", Any)!.SetValue(MapMetadata, maps);
        var ugcMaps = new LRUCache<int, UgcMapMetadata>(4, 1);
        var cost = new UgcMapGroup.Cost(0, 0, 0);
        ugcMaps.AddReplace(Constant.DefaultHomeMapId, new UgcMapMetadata(Constant.DefaultHomeMapId, new Dictionary<int, UgcMapGroup> {
            [Constant.DefaultHomeNumber] = new(Constant.DefaultHomeNumber, 0, 0, cost, cost, new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0)),
        }));
        typeof(MapMetadataStorage).GetField("UgcCache", Any)!.SetValue(MapMetadata, ugcMaps);
        typeof(MapMetadataStorage).GetField("ExportedUgcCache", Any)!.SetValue(MapMetadata, new Dictionary<string, ExportedUgcMapMetadata>());
        // The trophies: an empty store that AddAchievement fills.
        var metadataOptions = new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var metadataContext = new MetadataContext(metadataOptions);
        achievementMetadata = new AchievementMetadataStorage(metadataContext);
        // A map that AddMap did not add is looked up in the empty store and not found.
        typeof(MetadataStorage<int, MapMetadata>).GetField("Context", Any)!.SetValue(MapMetadata, metadataContext);
        achievements = (LRUCache<int, AchievementMetadata>) typeof(MetadataStorage<int, AchievementMetadata>).GetField("Cache", Any)!.GetValue(achievementMetadata)!;
        Storage = new GameStorage(Options, itemMetadata, MapMetadata, achievementMetadata, null!, TableMetadata, ServerTableMetadata, NullLogger<GameStorage>.Instance, null!);
        SetServerTable(new ConstantsTable(
            bagSlotTabGameCount: [48, 48], bagSlotTabSkinCount: [48, 48], bagSlotTabSummonCount: [48, 48],
            bagSlotTabMaterialCount: [48, 48], bagSlotTabMasteryCount: [48, 48], bagSlotTabLifeCount: [48, 48],
            bagSlotTabQuestCount: [48, 48], bagSlotTabGemCount: [48, 48], bagSlotTabPetCount: [48, 48],
            bagSlotTabActiveSkillCount: [48, 48], bagSlotTabCoinCount: [48, 48], bagSlotTabBadgeCount: [48, 48],
            bagSlotTabMiscCount: [48, 48], bagSlotTabLapenShardCount: [48, 48], bagSlotTabPieceCount: [48, 48]));
        // Every created item asks for its sockets.
        SetTable(new ItemSocketTable(new Dictionary<int, IReadOnlyDictionary<int, ItemSocketMetadata>>()));
        // What the Exp and Dungeon managers read when they are made, and a move reads: empty until a test sets them.
        SetTable(new PrestigeMissionTable(new Dictionary<int, PrestigeMissionMetadata>()));
        SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata>()));
        SetTable(new DungeonConfigTable(new Dictionary<int, int>(), new Dictionary<int, DungeonMissionRankMetadata>()));
        SetTable(new DungeonSeasonTable([]));
        SetTable(InventoryTabNameTable.Empty);
        // Guild ranks are shown as stored (no client default names).
        SetTable(GuildRankNameTable.Empty);
        SetTable(ItemNameTable.Empty);
        // The mentoring caps and coins: KMS2's file.
        SetTable(MentoringConfigTable.Kms2);
        // No client item option tables (the GMS2 profile) until a test sets them: items take the server pack's options.
        SetTable(ClientItemOptionTable.Empty);
        // No portal has a table quest mask until a test sets one.
        SetTable(QuestMaskPortalTable.Empty);
        // Every cast of a tree skill asks for the tier bonus; a test of the tiers sets its own rows.
        SetTable(SkillTierTable.Empty);
        SetTable(CubeTrapTable.Empty);
        SetTable(new UgcCubeCategoryTable(new Dictionary<int, int>()));
        // Beauty saves look up the palette row of every picked color (BeautyHandler.PaletteLocked).
        SetTable(new ColorPaletteTable(new Dictionary<int, IReadOnlyDictionary<int, ColorPaletteTable.Entry>>()));
        SetTable(new WeddingTable(new Dictionary<MarriageExpType, WeddingReward>(), new Dictionary<int, WeddingPackage>()));
        // A field mission's progress reads the indoor parents (QuestManager.Update): none until a test sets them.
        SetTable(new FieldMetaTable(new Dictionary<int, IReadOnlyList<int>>(), new Dictionary<int, IReadOnlyList<int>>()));
        SetServerTable(new InstanceFieldTable(new Dictionary<int, InstanceFieldMetadata>()));
        // A shop load reads the running game events (NpcShopShowItem).
        SetServerTable(new GameEventTable(new Dictionary<int, GameEventMetadata>()));
        // An eventTag quest asks for its term tag: no terms until a test sets them.
        SetServerTable(new TermTagTable(new Dictionary<int, TermTagTable.Entry>()));
        // A cast of a skill in no tree asks which skills a shard gives (SkillCastRules.ShardSourceRefuses): no shard
        // rows until a test sets them.
        SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry>()));
        // Every feature is on until a test turns one off (SetFeaturesOff).
        SetServerTable(new FeatureTable(new AllFeatures([])));
        // A field init asks whether a world champion season is fought on its map: none until a test sets them.
        SetServerTable(new WorldChampionTable(new Dictionary<int, WorldChampionTable.Season>()));
        // A field init asks for its birthdaytable npcs: none until a test sets them.
        SetServerTable(new BirthdayTable(1, 7, new Dictionary<int, BirthdayTable.Field>()));
        // An enchant reads the row of the gear's client subtype (the id's digits, GearScoreRules.SubType): any test gear
        // may be enchanted at any level to the last grade until a test sets the client's rows.
        SetServerTable(new EnchantLimitTable(System.Linq.Enumerable.Range(0, 100)
            .ToDictionary(subType => subType, _ => new EnchantLimitTable.Limit(0, 99, ItemEnchantRules.MaxGrade))));
        // Every counted condition reads the promotionContents rows: none until a test sets them.
        SetServerTable(new PromotionTable([]));
        // The global factor request reads the rate tables: 1.0 until a test sets them.
        SetServerTable(GlobalFactorTable.Default);

        // The rows a login finds. The account row is added directly: CreateAccount hashes a password, which is slow.
        string name = Guid.NewGuid().ToString("N")[..12];
        if (accountId > 0) {
            AccountId = accountId;
        } else {
            using var context = new Ms2Context(Options);
            if (options != null) {
                AccountIdsApart(context);
            }
            Maple2.Database.Model.Account account = new Account { Username = name };
            // In the in-memory store the account's id differs from the character's (both would be 1), so the rows
            // an account owns (its storage) are not mixed up with the character's.
            account.Id = options == null ? 1000 : 0;
            context.Account.Add(account);
            context.SaveChanges();
            AccountId = account.Id;
            context.Home.Add(new Maple2.Database.Model.Home { AccountId = AccountId });
            context.UgcMap.Add(new Maple2.Database.Model.UgcMap {
                OwnerId = AccountId,
                MapId = Constant.DefaultHomeMapId,
                Indoor = true,
                Number = Constant.DefaultHomeNumber,
            });
            context.SaveChanges();
        }
        using GameStorage.Request db = Storage.Context();
        Character character = db.CreateCharacter(new Character {
            AccountId = AccountId,
            Name = name,
            Gender = gender,
            Job = Job.Newbie,
            Mastery = new Mastery(),
            MapId = 2000023,
            ReturnMaps = new Maple2.Tools.LimitedStack<int>(3, 2000023),
        }) ?? throw new InvalidOperationException("character row not created");
        CharacterId = character.Id;
        // A Debug build's CreateCharacter starts the character with mesos; the tests start from none in any build.
        using (var context = new Ms2Context(Options)) {
            context.Character.Find(CharacterId)!.Currency = new Maple2.Database.Model.CharacterCurrency();
            context.SaveChanges();
        }
        if (!db.InitNewCharacter(CharacterId, new Unlock())) {
            throw new InvalidOperationException("character unlock row not created");
        }
    }

    #region Before Start
    public static ItemMetadata Metadata(int id, EquipSlot? slot = null, Gender gender = Gender.All, ItemMetadataFunction? function = null,
                                        int type = 0, int slotMax = 100) {
        var property = new ItemMetadataProperty(false, 0, slotMax, type, 0, string.Empty, string.Empty, ItemTag.None, 0, 0, 0, 0, 0, 0, 0, 0, 0, [], false, 0, false, [], [], [], 0, 0);
        var limit = new ItemMetadataLimit(gender, 0, 0, 4, true, true, true, true, true, false, false, 0, [], []);
        return new ItemMetadata(id, $"{id}", slot is null ? [] : [slot.Value], "", [], new ItemMetadataLife(0, 0), property, new ItemMetadataCustomize(0, 0), limit, null, function, [], null, null, null, null);
    }

    // An npc script the session's ScriptMetadata finds.
    public void Register(ScriptMetadata script) {
        var cache = (LRUCache<int, ScriptMetadata>) typeof(MetadataStorage<int, ScriptMetadata>).GetField("Cache", Any)!.GetValue(scripts)!;
        cache.AddReplace(script.Id, script);
    }

    // Quest data the session's QuestMetadata finds (after Start).
    public void Register(QuestMetadata quest) {
        var cache = (LRUCache<int, QuestMetadata>) typeof(MetadataStorage<int, QuestMetadata>).GetField("Cache", Any)!.GetValue(Session.QuestMetadata)!;
        cache.AddReplace(quest.Id, quest);
    }

    // Pet data the session's ItemMetadata finds by pet id.
    public void RegisterPet(int petId, int type = 1, bool extraction = false) {
        var field = typeof(ItemMetadataStorage).GetField("petLookup", Any)!;
        var lookup = (Maple2.Tools.ConcurrentMultiDictionary<int, int, PetMetadata>?) field.GetValue(itemMetadata);
        if (lookup == null) {
            lookup = new Maple2.Tools.ConcurrentMultiDictionary<int, int, PetMetadata>();
            field.SetValue(itemMetadata, lookup);
        }
        lookup.TryAdd(petId, petId, new PetMetadata(petId, $"{petId}", type, [], petId, 0, extraction, 0, 0f, null, [],
            new PetMetadataDistance(0, 0, 0), new PetMetadataTime(0, 0, 0, 0, 0)));
    }

    // Item data the storage and the session's ItemMetadata find. Store registers its item by itself.
    public void Register(params ItemMetadata[] metadata) {
        foreach (ItemMetadata entry in metadata) {
            items.AddReplace(entry.Id, entry);
        }
    }

    // A row of the character: in the bag (group Default), or worn (group Gear/Outfit with the slot).
    public Item Store(ItemMetadata metadata, int amount = 1, ItemGroup group = ItemGroup.Default, EquipSlot slot = EquipSlot.Unknown, int rarity = 1) {
        Register(metadata);
        Item item;
        using (GameStorage.Request create = Storage.Context()) {
            item = create.CreateItem(CharacterId, new Item(metadata, rarity, amount)) ?? throw new InvalidOperationException("item row not created");
        }
        if (group != ItemGroup.Default) {
            item.Group = group;
            item.Slot = (short) slot;
            using GameStorage.Request db = Storage.Context();
            if (!db.SaveItems(CharacterId, item)) {
                throw new InvalidOperationException("item row not saved");
            }
        }
        return item;
    }

    // A trophy the session's AchievementMetadata finds, before or after Start.
    public void AddAchievement(params AchievementMetadata[] metadata) {
        foreach (AchievementMetadata entry in metadata) {
            achievements.AddReplace(entry.Id, entry);
        }
        typeof(AchievementMetadataStorage).GetField("byType", Any)!.SetValue(achievementMetadata,
            AchievementMetadataStorage.ByType(achievements.All().Values));
    }

    // A character trophy of one condition type: one grade per goal, in order, without rewards. codes are the
    // condition's code ids; codeRange its code range.
    public static AchievementMetadata Trophy(int id, ConditionType type, long[] goals, int[]? codes = null, (int Min, int Max)? codeRange = null,
                                             bool locked = false, AchievementCategory category = AchievementCategory.Life) {
        ConditionMetadata.Parameters? code = null;
        if (codes != null || codeRange != null) {
            code = new ConditionMetadata.Parameters(Integers: codes,
                Range: codeRange is { } range ? new ConditionMetadata.Range<int>(range.Min, range.Max) : null);
        }
        var grades = new Dictionary<int, AchievementMetadataGrade>();
        for (int i = 0; i < goals.Length; i++) {
            grades[i + 1] = new AchievementMetadataGrade(i + 1, new ConditionMetadata(type, goals[i], code, null), null);
        }
        return new AchievementMetadata(id, $"{id}", false, category, [], grades, locked);
    }

    // A map the session's MapMetadata and the handlers' MapMetadataStorage find.
    public void AddMap(params MapMetadata[] metadata) {
        foreach (MapMetadata entry in metadata) {
            maps.AddReplace(entry.Id, entry);
        }
    }

    // A map a field change may go to: the session's MapMetadata finds it, with a limit that lets everyone in. A field
    // change to a map with no metadata is refused (GameSession.PrepareFieldInternal), and Map() has no limit row.
    public void AddEnterableMap(MapMetadata map) {
        AddMap(map.Limit == null ? map with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true) } : map);
    }

    // A ban word list holding the given words, as the metadata db would.
    public static BanWordStorage BanWords(params string[] banned) {
        var words = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        for (int i = 0; i < banned.Length; i++) {
            words.BanWordMetadata.Add(new BanWordMetadata(i + 1, banned[i]));
        }
        words.SaveChanges();
        return new BanWordStorage(words);
    }

    // A ban word list holding words of the given kinds (the client's word tables), as the metadata db would.
    public static BanWordStorage BanWordsOfKind(params (BanWordKind Kind, string Word)[] banned) {
        var words = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        for (int i = 0; i < banned.Length; i++) {
            words.BanWordMetadata.Add(new BanWordMetadata(i + 1, banned[i].Word, banned[i].Kind));
        }
        words.SaveChanges();
        return new BanWordStorage(words);
    }

    // The static words plus the GM list kept in storage (the banword command's words).
    public static BanWordStorage GmBanWords(GameStorage storage, params string[] banned) {
        var words = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        for (int i = 0; i < banned.Length; i++) {
            words.BanWordMetadata.Add(new BanWordMetadata(i + 1, banned[i]));
        }
        words.SaveChanges();
        return new BanWordStorage(words, storage);
    }

    // checkClimb is on, as it is in the client for a field that does not set it (fielddata.cpp:554).
    public static MapMetadata Map(int id, bool homeReturnable = true, bool notInPlayedClient = false, int limitContent = 0,
            float cameraHAngle = PlayedClientMaps.DefaultCameraHAngle) {
        var property = new MapMetadataProperty(Continent.VictoriaIsland, MapRegion.None, 0, MapType.None, false, 0, 0, 0, 0, AutoReviveType.None, 0,
            false, false, false, false, homeReturnable, false, false, false, false, true, 0f, NotInPlayedClient: notInPlayedClient,
            LimitContent: limitContent, CameraHAngle: cameraHAngle);
        return new MapMetadata(id, $"{id}", string.Empty, property, null!, null!, [], null!, []);
    }

    // A quest without requirements or rewards, of the character.
    public static QuestMetadata QuestData(int id, QuestType type = QuestType.EpicQuest) {
        var basic = new QuestMetadataBasic(0, type, 0, 0, false, string.Empty, false, false, false, 0, 0, null, null);
        var require = new QuestMetadataRequire(0, 0, [], [], [], 0, (0, 0), 0);
        var reward = new QuestMetadataReward(0, 0, ExpType.none, 0, 0, 0, 0, 0, 0, 0, [], []);
        return new QuestMetadata(id, $"{id}", basic, require, reward, reward, new QuestRemoteAccept(QuestRemoteType.None, 0),
            new QuestRemoteComplete(QuestRemoteType.None, 0, false), new QuestMetadataGoToNpc(false, 0, 0),
            new QuestMetadataGoToDungeon(QuestState.None, 0, 0), null, null, null, QuestEventMissionType.none, []);
    }

    // The clears that make a veteran of a test room (dungeonHelperRequireClearCount; 10 is what most rooms name).
    public const int HelperClears = 10;

    // A veteran of the room: the Korean client's by the flag alone, the global client's by the clears.
    public static DungeonRecord VeteranRecord(int id) =>
        new(id) { Flag = DungeonRecordFlag.Veteran, TotalClears = ClientVersion.IsGms2 ? HelperClears : 0 };

    // A dungeon room without limits whose clear gives no exp, mesos or items; rewardCount clears count per period.
    public static DungeonRoomMetadata DungeonRoom(int id, int lobbyFieldId, int rewardCount = 10) {
        var reward = new DungeonRoomRewardMetadata(false, rewardCount, 0, 0, 0f, 0, [], [], 0, 0, 0);
        var limit = new DungeonRoomLimitMetadata(1, 4, 0, 0, 0, false, [], [], [], false, false, false, false, false, 0);
        return new DungeonRoomMetadata(id, 1, DungeonPlayType.none, DungeonGroupType.none, DungeonCooldownType.dayOfWeeks, 0, 0, lobbyFieldId,
            [lobbyFieldId], reward, limit, 0, 0, HelperClears, false, 0, 0, false, [], [], false, DungeonTimerType.clock, false);
    }

    // A client table (TableMetadata) or a server table (ServerTableMetadata) the handler reads.
    public void SetTable<T>(T table) where T : Table => SetLazy(TableMetadata, table);
    public void SetServerTable<T>(T table) where T : ServerTable => SetLazy(ServerTableMetadata, table);

    // The features the server reads as off; every other name is on.
    public void SetFeaturesOff(params string[] names) => SetServerTable(new FeatureTable(new AllFeatures(names)));

    // A feature table that holds every name but the given ones, at level 1.
    private sealed class AllFeatures(IEnumerable<string> off) : IReadOnlyDictionary<string, int> {
        private readonly HashSet<string> off = new(off, StringComparer.Ordinal);
        public int this[string key] => ContainsKey(key) ? 1 : throw new KeyNotFoundException(key);
        public IEnumerable<string> Keys => [];
        public IEnumerable<int> Values => [];
        public int Count => 0;
        public bool ContainsKey(string key) => !off.Contains(key);
        public bool TryGetValue(string key, out int value) {
            value = ContainsKey(key) ? 1 : 0;
            return value == 1;
        }
        public IEnumerator<KeyValuePair<string, int>> GetEnumerator() => Enumerable.Empty<KeyValuePair<string, int>>().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // A live event (started three days ago, ending in thirty) of the game server the session asks for its events.
    // Added before Start: the login reads the character's stored user values of it. One added after Start goes
    // to the started session's server too (its stored user values are read on the first use of one).
    public GameEvent AddEvent(int id, GameEventType type, GameEventData data, DateTime? start = null, DateTime? end = null) {
        var gameEvent = new GameEvent(new GameEventMetadata(id, type, start ?? DateTime.Now.AddDays(-3), end ?? DateTime.Now.AddDays(30),
            TimeSpan.Zero, TimeSpan.Zero, [], data, string.Empty, string.Empty, string.Empty, string.Empty));
        events[id] = gameEvent;
        if (started != null) {
            object server = typeof(GameSession).GetField("server", Any)!.GetValue(started)!;
            var cache = (IDictionary<int, GameEvent>) typeof(Maple2.Server.Game.GameServer).GetField("eventCache", Any)!.GetValue(server)!;
            cache[id] = gameEvent;
        }
        return gameEvent;
    }

    // An individual drop box whose groups each give all of their rows' items: one group per item id list, every
    // row certain (so a test knows what the box gives).
    public static IDictionary<int, IndividualDropItemTable.Entry> DropBox(params (int ItemId, int Amount)[][] groups) {
        var box = new Dictionary<int, IndividualDropItemTable.Entry>();
        foreach ((int ItemId, int Amount)[] rows in groups) {
            int groupId = box.Count + 1;
            box[groupId] = new IndividualDropItemTable.Entry(groupId, 0, [new IndividualDropItemTable.Entry.DropCount(1, 100)], 0, false, false,
                rows.Select(row => new IndividualDropItemTable.Item([row.ItemId], false, 0, 0, 100,
                    new IndividualDropItemTable.Range<int>(row.Amount, row.Amount), [], 0, 0, false, false, false, false, [], false)).ToList());
        }
        return box;
    }
    #endregion

    // The login: the player and the managers read the stored rows, as GameSession.EnterServer does.
    public GameSession Start() {
        var session = Uninitialized<GameSession>();
        GC.SuppressFinalize(session);
        Type core = typeof(Maple2.Server.Core.Network.Session);
        core.GetField("sendQueue", Any)!.SetValue(session, sendQueue);
        core.GetField("DropLog", Any)!.SetValue(session, new Maple2.Server.Core.Network.DropLogLimiter());
        core.GetField("lastSentPackets", Any)!.SetValue(session, new ConcurrentDictionary<SendOp, byte[]>());
        core.GetField(nameof(Maple2.Server.Core.Network.Session.UnhandledOps), Any)!.SetValue(session, new Maple2.Server.Core.Network.UnhandledOpLog());
        core.GetField("Logger", Any)!.SetValue(session, new LoggerConfiguration().WriteTo.Sink(new ErrorSink(Errors)).CreateLogger());
        Set(session, nameof(GameSession.AccountId), AccountId);
        typeof(GameSession).GetField(nameof(GameSession.WhisperedBy), Any)!.SetValue(session, new ConcurrentDictionary<string, long>());
        // A party or guild left closes its recall (GameSession.CloseRecall).
        typeof(GameSession).GetField(nameof(GameSession.Recalls), Any)!.SetValue(session, new PendingRecall?[3]);
        // The home invites this player sent and that wait for an answer (HomeHandler).
        typeof(GameSession).GetField($"<{nameof(GameSession.HomeInvites)}>k__BackingField", Any)!.SetValue(session, new Maple2.Server.Game.Util.HomeInviteTracker());
        // The progress checks' rates and log gates.
        typeof(GameSession).GetField(nameof(GameSession.Progress), Any)!.SetValue(session, new ProgressChecks());
        // The session's own timed tasks (a party that is asked for again): kept, and run only by a test that asks.
        typeof(GameSession).GetField(nameof(GameSession.Scheduler), Any)!.SetValue(session, new Maple2.Tools.Scheduler.EventQueue(Log.Logger));
        Set(session, nameof(GameSession.CharacterId), CharacterId);
        Set(session, nameof(GameSession.GameStorage), Storage);
        Set(session, nameof(GameSession.ItemMetadata), itemMetadata);
        Set(session, nameof(GameSession.TableMetadata), TableMetadata);
        Set(session, nameof(GameSession.ServerTableMetadata), ServerTableMetadata);
        Set(session, nameof(GameSession.World), World);
        Set(session, nameof(GameSession.AchievementMetadata), achievementMetadata);
        Set(session, nameof(GameSession.MapMetadata), MapMetadata);
        // A move (Migrate) ends with the save and the disconnect of a session that leaves this server: the save and
        // the teardown are marked as done, so the move changes only what it sends and sets. The disconnect itself
        // closes the send queue; TakeSent opens a new one, so a test can go on with the same session.
        typeof(GameSession).GetField("preMigrationSaved", Any)!.SetValue(session, true);
        typeof(GameSession).GetField("gameDisposeState", Any)!.SetValue(session, 2);
        started = session;
        // The server, for its events (those added with AddEvent).
        var server = Uninitialized<Maple2.Server.Game.GameServer>();
        FieldInfo eventCache = typeof(Maple2.Server.Game.GameServer).GetField("eventCache", Any)!;
        var cache = (IDictionary<int, GameEvent>) Activator.CreateInstance(eventCache.FieldType)!;
        foreach ((int id, GameEvent gameEvent) in events) {
            cache[id] = gameEvent;
        }
        eventCache.SetValue(server, cache);
        typeof(Maple2.Server.Game.GameServer).GetField("endedOpenPeriods", Any)!.SetValue(server, new List<GameEvent>());
        // No other player on the server: a lookup of another character's session (a partner, a party member) finds none.
        typeof(Maple2.Server.Game.GameServer).GetField("sessions", Any)!.SetValue(server, new ConcurrentDictionary<long, GameSession>());
        typeof(GameSession).GetField("server", Any)!.SetValue(session, server);
        var metadataOptions = new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var quests = new QuestMetadataStorage(new MetadataContext(metadataOptions));
        Set(session, nameof(GameSession.QuestMetadata), quests);
        // The storage reads a stored quest's data from the same place (a quest the session starts is stored).
        typeof(GameStorage).GetField("questMetadata", Any)!.SetValue(Storage, quests);
        Set(session, nameof(GameSession.ScriptMetadata), scripts);
        // What placing a cube and a design upload read: no function cubes, and no upload fee held.
        Set(session, nameof(GameSession.FunctionCubeMetadata), new FunctionCubeMetadataStorage(new MetadataContext(metadataOptions)));
        typeof(GameSession).GetField(nameof(GameSession.UgcFees), Any)!.SetValue(session, new Maple2.Model.Validators.UgcFeeBook());
        Set(session, nameof(GameSession.PlayerInfo), new PlayerInfoStorage(World, inlineSend: true));

        using GameStorage.Request db = Storage.Context();
        // As EnterServer: the entry claims the account's session before its load (its saves hold it).
        typeof(GameSession).GetField("sessionGen", Any)!.SetValue(session, db.ClaimSession(AccountId));
        Player player = db.LoadPlayer(AccountId, CharacterId, 1, 1) ?? throw new InvalidOperationException("player not loaded");
        fieldPlayer = Uninitialized<FieldPlayer>();
        GC.SuppressFinalize(fieldPlayer);
        typeof(FieldPlayer).GetField(nameof(FieldPlayer.Session), Any)!.SetValue(fieldPlayer, session);
        typeof(Actor<Player>).GetField("<Value>k__BackingField", Any)!.SetValue(fieldPlayer, player);
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(fieldPlayer, player.ObjectId);
        typeof(Actor<Player>).GetField("<Transform>k__BackingField", Any)!.SetValue(fieldPlayer, new Maple2.Tools.VectorMath.Transform());
        // The moves the client synced: a server move (MoveByPortal) starts them again.
        typeof(FieldPlayer).GetField(nameof(FieldPlayer.Moves), Any)!.SetValue(fieldPlayer, new MoveWindow());
        typeof(FieldPlayer).GetField(nameof(FieldPlayer.Climb), Any)!.SetValue(fieldPlayer, new ClimbWatch());
        typeof(FieldPlayer).GetField(nameof(FieldPlayer.StunLog), Any)!.SetValue(fieldPlayer, new LogGate());
        typeof(FieldPlayer).GetField(nameof(FieldPlayer.TrophyMoves), Any)!.SetValue(fieldPlayer, new TrophyMoveBudget());
        Set(session, nameof(GameSession.Player), fieldPlayer);
        // The objects and cubes whose interaction the session began.
        typeof(GameSession).GetField(nameof(GameSession.InteractStarted), Any)!.SetValue(session, new HashSet<string>());
        typeof(GameSession).GetField(nameof(GameSession.CubeStarted), Any)!.SetValue(session, new HashSet<string>());
        typeof(GameSession).GetField("attendRefused", Any)!.SetValue(session, new Dictionary<int, Action>());

        stats = Uninitialized<ItemStatsCalculator>();
        typeof(ItemStatsCalculator).GetField("<TableMetadata>k__BackingField", Any)!.SetValue(stats, TableMetadata);
        // What an item box roll reads from the field: its map, the tables and the item data.
        var map = Uninitialized<MapMetadata>();
        typeof(MapMetadata).GetField("<Id>k__BackingField", Any)!.SetValue(map, player.Character.MapId);
        typeof(MapMetadata).GetField("<Property>k__BackingField", Any)!.SetValue(map, Map(player.Character.MapId).Property);
        session.Field = NewField<FieldManager>(map);

        session.Currency = new CurrencyManager(session);
        session.Buffs = new BuffManager(fieldPlayer);
        session.Achievement = new AchievementManager(session);
        var quest = Uninitialized<QuestManager>();
        typeof(QuestManager).GetField("session", Any)!.SetValue(quest, session);
        typeof(QuestManager).GetField("accountValues", Any)!.SetValue(quest, new Dictionary<int, Quest>());
        typeof(QuestManager).GetField("characterValues", Any)!.SetValue(quest, new Dictionary<int, Quest>());
        // What QuestManager.Load reads: the mission lists (none) and the exploration progress (0).
        typeof(QuestManager).GetField("dailyMissions", Any)!.SetValue(quest, new HashSet<int>());
        typeof(QuestManager).GetField("weeklyMissions", Any)!.SetValue(quest, new HashSet<int>());
        typeof(QuestManager).GetField("missionMetadata", Any)!.SetValue(quest, new List<QuestMetadata>());
        // No condition type is throttled here: every counted update is sent.
        typeof(QuestManager).GetField("throttleStates", Any)!.SetValue(quest, new HashSet<ConditionType>());
        typeof(QuestManager).GetField("dispatchOffers", Any)!.SetValue(quest, new Dictionary<int, QuestDispatchType>());
        typeof(QuestManager).GetField("logger", Any)!.SetValue(quest, Serilog.Log.Logger.ForContext<QuestManager>());
        session.Config = Uninitialized<ConfigManager>();
        // No favorite designer: what the meret market manager reads.
        typeof(ConfigManager).GetField("favoriteDesigners", Any)!.SetValue(session.Config, new List<long>());
        // No shard worn: what the skill cast check reads.
        typeof(ConfigManager).GetField("lapenshards", Any)!.SetValue(session.Config, new Dictionary<LapenshardSlot, int>());
        // A fresh gate for each logged-only check (the cast, hit and interact logs).
        foreach (FieldInfo gate in typeof(ConfigManager).GetFields(Any).Where(field => field.FieldType == typeof(LogGate))) {
            gate.SetValue(session.Config, new LogGate());
        }
        typeof(ConfigManager).GetField(nameof(ConfigManager.FallWatch))!.SetValue(session.Config, new FallHeightWatch());
        typeof(ConfigManager).GetField(nameof(ConfigManager.InteractLag))!.SetValue(session.Config, new LagBudget());
        session.Quest = quest;
        var marriage = Uninitialized<MarriageManager>();
        typeof(MarriageManager).GetField("session", Any)!.SetValue(marriage, session);
        typeof(MarriageManager).GetField("logger", Any)!.SetValue(marriage, Serilog.Log.Logger.ForContext<MarriageManager>());
        typeof(MarriageManager).GetField("ticketsSent", Any)!.SetValue(marriage, new HashSet<(long, long)>());
        typeof(MarriageManager).GetField("skillEffects", Any)!.SetValue(marriage, new Dictionary<int, short>());
        marriage.Marriage = Marriage.Default;
        // As MarriageManager's constructor: no stored hall is the default one (id 0), not null.
        marriage.WeddingHall = WeddingHall.Default;
        session.Marriage = marriage;
        session.Guild = Uninitialized<GuildManager>();
        session.Exp = new ExperienceManager(session);
        session.Mastery = new MasteryManager(session);
        session.Stats = Uninitialized<StatsManager>();
        typeof(StatsManager).GetField("<Values>k__BackingField", Any)!.SetValue(session.Stats, new Stats(new Dictionary<BasicAttribute, long>(), 0));
        typeof(StatsManager).GetField("attackSpeed", Any)!.SetValue(session.Stats, new RecentHighest());
        typeof(StatsManager).GetField("reduceCooldown", Any)!.SetValue(session.Stats, new RecentHighest());
        session.Dungeon = new DungeonManager(session);
        session.Housing = new HousingManager(session, TableMetadata);
        session.Item = new ItemManager(db, session, stats);
        session.ItemBox = new ItemBoxManager(session);
        session.Mail = new MailManager(session);
        // An empty friend and block list: what a mail send reads.
        session.Buddy = new BuddyManager(db, session);
        session.BlackMarket = new BlackMarketManager(session);
        // The account's listings, read from the db at Start.
        session.UgcMarket = new UgcMarketManager(session);
        session.Shop = new ShopManager(session);
        session.ItemMerge = new ItemMergeManager(session);
        session.PendingItem = new PendingItemManager(db, session);
        typeof(GameSession).GetField(nameof(GameSession.DismantleStaging), Any)!.SetValue(session, new (long Uid, int Amount)[100]);
        typeof(GameSession).GetField(nameof(GameSession.Limits), Any)!.SetValue(session, new CharacterLimits());
        typeof(GameSession).GetField(nameof(GameSession.ClubInvites), Any)!.SetValue(session, new ClubInviteList());
        session.ItemEnchant = new ItemEnchantManager(session);
        // Stats without an actor: Refresh does nothing. The values start empty.
        session.GameEvent = new GameEventManager(session);
        session.Mentoring = new MentoringManager(session);
        session.AdventureProtect = new AdventureProtectManager(session);
        session.PcBang = new PcBangManager(session);

        Session = session;
        return session;
    }

    // The session's server (its events set up by Start), with the session playing on it.
    public GameServer Serve() {
        var server = (GameServer) typeof(GameSession).GetField("server", Any)!.GetValue(Session)!;
        var sessions = new ConcurrentDictionary<long, GameSession>();
        sessions[Session.CharacterId] = Session;
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, sessions);
        typeof(GameServer).GetField("mutex", Any)!.SetValue(server, new object());
        typeof(GameServer).GetField("connectingSessions", Any)!.SetValue(server, new HashSet<GameSession>());
        typeof(Maple2.Server.Core.Network.Server<GameSession>).GetField("Logger", Any)!.SetValue(server, Log.Logger);
        return server;
    }

    // A session that plays: its Dispose runs whole (the last save included).
    public GameServer Play() {
        GameServer server = Serve();
        Session.GroupChats = new ConcurrentDictionary<int, GroupChatManager>();
        Session.Clubs = new ConcurrentDictionary<long, ClubManager>();
        typeof(GameSession).GetField(nameof(GameSession.ItemLockStaging), Any)!.SetValue(Session, new long[18]);
        typeof(GameSession).GetField(nameof(GameSession.DismantleStaging), Any)!.SetValue(Session, new (long Uid, int Amount)[100]);
        typeof(GameSession).GetField(nameof(GameSession.Scheduler), Any)!.SetValue(Session, new Maple2.Tools.Scheduler.EventQueue(Log.Logger));
        // No party: its disband at logout sends nothing.
        Session.Party = (PartyManager) RuntimeHelpers.GetUninitializedObject(typeof(PartyManager));
        typeof(GameSession).GetField("gameDisposeState", Any)!.SetValue(Session, 0);
        typeof(GameSession).GetField("preMigrationSaved", Any)!.SetValue(Session, false);
        Session.State = SessionState.Connected;
        return server;
    }

    // A second connection that enters the game: it names its account and character, and nothing is loaded yet.
    public static GameSession Entering(long accountId, long characterId) {
        var entering = (GameSession) RuntimeHelpers.GetUninitializedObject(typeof(GameSession));
        GC.SuppressFinalize(entering); // Never built: its Dispose must not run on the finalizer thread.
        Set(entering, nameof(GameSession.AccountId), accountId);
        Set(entering, nameof(GameSession.CharacterId), characterId);
        return entering;
    }

    // A config whose save runs (Start's is a bare one, whose save throws), so a full save of the session stores.
    public void SavingConfig(GameSession session) {
        SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Newbie] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [],
                [SkillRank.Awakening] = [],
            }, []),
        }));
        SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        using GameStorage.Request db = Storage.Context();
        session.Config = new ConfigManager(db, session);
    }

    #region After Start
    public static ByteReader Packet(Action<ByteWriter> write) {
        var writer = new ByteWriter();
        write(writer);
        return new ByteReader(writer.ToArray(), 0);
    }

    // FunctionCube from the running client: the use of one cube (the global client's mode is one lower and has no
    // count), and the close of its dialog.
    public static ByteReader UseCube(string id, byte via = 1) => Packet(writer => {
        writer.WriteByte(CubeMode(5));
        if (!ClientVersion.IsGms2) {
            writer.WriteInt(1);
        }
        writer.WriteUnicodeString(id);
        writer.WriteByte(via);
    });

    public static ByteReader CloseCube(string id) => Packet(writer => {
        writer.WriteByte(CubeMode(7));
        writer.WriteUnicodeString(id);
    });

    // The running client's number of a FunctionCube mode from the furniture use on.
    public static byte CubeMode(byte mode) => (byte) (ClientVersion.IsGms2 ? mode - 1 : mode);

    // The packets sent since the last call, in the order they were sent; each starts with its opcode.
    // A quest the player holds in the given state (an account quest, as the event quests are). Only its id is
    // set in the quest's data.
    public Quest SetQuest(int questId, QuestState state) {
        var quest = new Quest(QuestData(questId)) { State = state };
        var held = (Dictionary<int, Quest>) typeof(QuestManager).GetField("accountValues", Any)!.GetValue(Session.Quest)!;
        held[questId] = quest;
        // Its row is stored too, under the owner Complete stores it for (the account for an account quest).
        long ownerId = quest.Metadata.Basic.Account > 0 ? AccountId : CharacterId;
        using (GameStorage.Request db = Storage.Context()) {
            db.DeleteQuest(ownerId, questId);
            db.CreateQuest(ownerId, quest);
        }
        return quest;
    }

    // The character's stored user values of an event, as the logout stores them.
    public Dictionary<GameEventUserValueType, string> StoredEventValues(int eventId) {
        using var context = new Ms2Context(Options);
        return context.GameEventUserValue.AsNoTracking().Where(row => row.CharacterId == CharacterId && row.EventId == eventId)
            .ToDictionary(row => row.Type, row => row.Value);
    }

    public List<byte[]> TakeSent() {
        var sent = new List<byte[]>();
        while (sendQueue.TryTake(out (byte[] packet, int length) entry)) {
            sent.Add(entry.packet);
        }
        if (sendQueue.IsAddingCompleted && started != null) {
            Type core = typeof(Maple2.Server.Core.Network.Session);
            sendQueue = NewSendQueue();
            core.GetField("sendQueue", Any)!.SetValue(started, sendQueue);
            core.GetField("disconnecting", Any)!.SetValue(started, 0);
        }
        return sent;
    }

    private BlockingCollection<(byte[] packet, int length)> NewSendQueue() =>
        new(new HookedQueue(entry => OnSend?.Invoke(entry.packet)));

    // The send queue with the OnSend call at each add.
    private sealed class HookedQueue(Action<(byte[] packet, int length)> onAdd) : IProducerConsumerCollection<(byte[] packet, int length)> {
        private readonly ConcurrentQueue<(byte[] packet, int length)> queue = new();

        public bool TryAdd((byte[] packet, int length) item) {
            onAdd(item);
            queue.Enqueue(item);
            return true;
        }

        public bool TryTake(out (byte[] packet, int length) item) => queue.TryDequeue(out item);
        public (byte[] packet, int length)[] ToArray() => queue.ToArray();
        public void CopyTo((byte[] packet, int length)[] array, int index) => queue.CopyTo(array, index);
        public void CopyTo(Array array, int index) => ((System.Collections.ICollection) queue).CopyTo(array, index);
        public int Count => queue.Count;
        public bool IsSynchronized => false;
        public object SyncRoot => throw new NotSupportedException();
        public IEnumerator<(byte[] packet, int length)> GetEnumerator() => queue.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => queue.GetEnumerator();
    }

    public static SendOp Op(byte[] packet) => (SendOp) (packet[1] << 8 | packet[0]);

    // The packet with every long that holds the present time (unix seconds, within five of now) set to 0. A player's
    // info writes the time of writing, so a packet built a moment after the sent one can differ by one second.
    public static byte[] NoClock(byte[] packet) {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        byte[] result = (byte[]) packet.Clone();
        for (int i = 2; i + 8 <= result.Length; i++) {
            if (Math.Abs(BitConverter.ToInt64(result, i) - now) <= 5) {
                Array.Clear(result, i, 8);
                i += 7;
            }
        }
        return result;
    }

    public List<SendOp> TakeSentOps() => TakeSent().Select(Op).ToList();

    // A row as the database holds it now. A discarded item keeps its row with owner 0.
    internal Maple2.Database.Model.Item? Row(long uid) {
        using var context = new Ms2Context(Options);
        return context.Item.AsNoTracking().SingleOrDefault(row => row.Id == uid);
    }

    internal List<Maple2.Database.Model.Item> Rows() {
        using var context = new Ms2Context(Options);
        return context.Item.AsNoTracking().Where(row => row.OwnerId == CharacterId).ToList();
    }

    // The session stands in a field of this map (AddMap is not needed for it).
    public void EnterMap(MapMetadata map) {
        Session.Field = NewField<FieldManager>(map);
    }

    // The game server answers GetField (session.FindField) with the session's own field, so a path that looks its field
    // up through the server (a plot forfeit) finds it.
    public void ServeField() {
        FieldManager field = Session.Field!;
        var factory = (FieldManager.Factory) RuntimeHelpers.GetUninitializedObject(typeof(FieldManager.Factory));
        void Set(string name, object value) => typeof(FieldManager.Factory).GetField(name, Any)!.SetValue(factory, value);
        Set("mapLocks", new ConcurrentDictionary<int, SemaphoreSlim>());
        Set("fields", new ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>> {
            [field.MapId] = new ConcurrentDictionary<int, FieldManager> { [0] = field },
        });
        Set("<ServerTableMetadata>k__BackingField", ServerTableMetadata);
        object server = typeof(GameSession).GetField("server", Any)!.GetValue(Session)!;
        typeof(Maple2.Server.Game.GameServer).GetField("fieldFactory", Any)!.SetValue(server, factory);
    }

    // An interact object of the session's field, at the player's place and ready to be used.
    public FieldInteract AddInteract(InteractObjectMetadata metadata, IInteractObject interactObject) {
        var interact = new FieldInteract(Session.Field, 9000 + metadata.Id, interactObject.EntityId, metadata, interactObject);
        typeof(FieldInteract).GetField("<State>k__BackingField", Any)!.SetValue(interact, InteractState.Reactable);
        var interacts = (ConcurrentDictionary<string, FieldInteract>) typeof(FieldManager).GetField("fieldInteracts", Any)!.GetValue(Session.Field)!;
        interacts[interact.EntityId] = interact;
        return interact;
    }

    // A billboard standing in the session's field.
    public FieldInteract AddBillboard(InteractObjectMetadata metadata, InteractBillBoardObject board) {
        var interact = new FieldInteract(Session.Field, 9000 + metadata.Id, board.EntityId, metadata, board);
        typeof(FieldInteract).GetField("<State>k__BackingField", Any)!.SetValue(interact, InteractState.Reactable);
        var boards = (ConcurrentDictionary<string, FieldInteract>) typeof(FieldManager).GetField("fieldAdBalloons", Any)!.GetValue(Session.Field)!;
        boards[interact.EntityId] = interact;
        return interact;
    }

    // The field's delayed steps that are due run now.
    public void RunFieldQueue() {
        Session.Field!.Scheduler.InvokeAll();
    }

    // A function cube of the session's field, at the player's place; plot: the plot it is placed in.
    public FieldFunctionInteract AddFunctionCube(InteractCube cube, Plot? plot = null) {
        var interact = new FieldFunctionInteract(Session.Field, 9500, cube, 1) { PlotNumber = plot?.Number };
        var interacts = (ConcurrentDictionary<string, FieldFunctionInteract>) typeof(FieldManager).GetField("fieldFunctionInteracts", Any)!.GetValue(Session.Field)!;
        interacts[cube.Id] = interact;
        return interact;
    }

    // The session's gathering counts start empty (the config manager is not loaded here).
    public void SetGatheringCounts() {
        typeof(ConfigManager).GetField(nameof(ConfigManager.GatheringCounts), Any)!.SetValue(Session.Config, new Dictionary<int, int>());
    }

    // The session stands in its own home, whose plot is returned (cubes can be put into Plot.Cubes), or in the home of
    // another account (owner).
    public Plot EnterHome(long owner = 0) {
        Home own = Session.Player.Value.Home;
        Home home = owner == 0 ? own : new Home { AccountId = owner, Indoor = own.Indoor };
        var field = NewField<HomeFieldManager>(Map(home.Indoor.MapId));
        typeof(HomeFieldManager).GetField("<Home>k__BackingField", Any)!.SetValue(field, home);
        var plot = new Plot(home.Indoor.Metadata) {
            Number = home.Indoor.Number,
            OwnerId = home.AccountId,
            MapId = home.Indoor.MapId,
            Name = home.Indoor.Name,
        };
        field.Plots[plot.Number] = plot;
        Session.Field = field;
        return plot;
    }

    // The session stands in the lobby field of a dungeon room it entered; the room's record is returned (its State
    // decides whether CompleteDungeon is a clear).
    public DungeonRoomRecord EnterDungeon(DungeonRoomMetadata metadata, bool randomMatch = false) {
        var field = NewField<DungeonFieldManager>(Map(metadata.LobbyFieldId));
        var record = new DungeonRoomRecord(metadata) { RandomMatch = randomMatch };
        typeof(DungeonFieldManager).GetField(nameof(DungeonFieldManager.DungeonMetadata), Any)!.SetValue(field, metadata);
        typeof(DungeonFieldManager).GetField("<DungeonRoomRecord>k__BackingField", Any)!.SetValue(field, record);
        typeof(DungeonFieldManager).GetField("<Lobby>k__BackingField", Any)!.SetValue(field, field);
        typeof(FieldManager).GetField("<DungeonId>k__BackingField", Any)!.SetValue(field, metadata.Id);
        Session.Field = field;
        typeof(DungeonManager).GetField("<Lobby>k__BackingField", Any)!.SetValue(Session.Dungeon, field);
        Session.Dungeon.Metadata = metadata;
        Session.Dungeon.UserRecord = new DungeonUserRecord(metadata.Id, CharacterId);
        return record;
    }

    // The session stands in a field of this map from which every field change is a move to another server: the lobby
    // of a dungeon with no rooms (GameSession.PrepareFieldInternal migrates out of it), so a change that goes needs no
    // field factory here. World.MoveAddress decides whether the move goes.
    public void EnterMovingOut(MapMetadata map) {
        EnterDungeon(new DungeonRoomMetadata(23000001, 0, DungeonPlayType.none, DungeonGroupType.normal, DungeonCooldownType.none, 0, 0,
            LobbyFieldId: map.Id, FieldIds: [], Reward: null!, Limit: null!, 0, 0, 3, false, 0, 0, false, [], [], false, default, false));
        var lobby = (DungeonFieldManager) Session.Field!;
        typeof(FieldManager).GetField(nameof(FieldManager.Metadata), Any)!.SetValue(lobby, map);
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(lobby,
            new InstanceFieldMetadata(map.Id, InstanceType.DungeonLobby, 0, false, 0, false, 0, 0, 0, 0));
        typeof(DungeonFieldManager).GetField(nameof(DungeonFieldManager.RoomFields), Any)!.SetValue(lobby, new ConcurrentDictionary<int, DungeonFieldManager>());
    }

    // A room field of the dungeon whose lobby the session stands in (EnterDungeon), as the factory adds it.
    public DungeonFieldManager AddRoomField(int mapId) {
        var lobby = (DungeonFieldManager) Session.Field!;
        var field = NewField<DungeonFieldManager>(Map(mapId));
        typeof(FieldManager).GetField("<Players>k__BackingField", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldPlayer>());
        typeof(DungeonFieldManager).GetField(nameof(DungeonFieldManager.DungeonMetadata), Any)!.SetValue(field, lobby.DungeonMetadata);
        typeof(DungeonFieldManager).GetField("<DungeonRoomRecord>k__BackingField", Any)!.SetValue(field, lobby.DungeonRoomRecord);
        typeof(DungeonFieldManager).GetField("<Lobby>k__BackingField", Any)!.SetValue(field, lobby);
        foreach (DungeonFieldManager f in new[] { lobby, field }) {
            if (f.RoomFields == null) {
                typeof(DungeonFieldManager).GetField(nameof(DungeonFieldManager.RoomFields), Any)!.SetValue(f, new ConcurrentDictionary<int, DungeonFieldManager>());
            }
        }
        lobby.RoomFields[mapId] = field;
        return field;
    }

    // A quest the character has in progress, with its row stored as a started quest's is (Complete stores the row).
    public Quest StartQuest(QuestMetadata metadata) {
        var quest = new Quest(metadata) { State = QuestState.Started };
        for (int i = 0; i < metadata.Conditions.Length; i++) {
            quest.Conditions.Add(i, new Quest.Condition(metadata.Conditions[i]));
        }
        // The row comes back as null when the storage has no metadata of a test quest; it is stored all the same.
        using (GameStorage.Request db = Storage.Context()) {
            db.CreateQuest(metadata.Basic.Account > 0 ? AccountId : CharacterId, quest);
        }
        string values = metadata.Basic.Account > 0 ? "accountValues" : "characterValues";
        ((IDictionary<int, Quest>) typeof(QuestManager).GetField(values, Any)!.GetValue(Session.Quest)!).Add(metadata.Id, quest);
        return quest;
    }

    // The counter of a trophy the character has; null when it was never counted.
    public long? TrophyCounter(int id) {
        return Session.Achievement.TryGetAchievement(id, out Achievement? achievement) ? achievement.Counter : null;
    }

    public Character StoredCharacter() {
        using GameStorage.Request db = Storage.Context();
        return db.GetCharacter(CharacterId) ?? throw new InvalidOperationException("character row gone");
    }
    #endregion

    // The world's account lock, granted at once.
    private sealed class SaveFault : SaveChangesInterceptor {
        public Func<DbContext, bool>? Fail;

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) {
            if (eventData.Context != null && Fail?.Invoke(eventData.Context) == true) {
                throw new DbUpdateException("The test made this save fail");
            }
            return result;
        }
    }

    public sealed class LockWorld : WorldClient {
        public int Acquired;
        public int Released;
        // The answer to a move to another game server, and the moves asked for. An empty address is a refusal
        // (the session sends the move error).
        public string MoveAddress = "127.0.0.1";
        public int MovePort = 20002;
        public readonly List<MigrateOutRequest> Moves = [];

        // The rank duel queue's answers (PvpResponse by request kind, none when not set) and the requests.
        public readonly List<PvpRequest> PvpRequests = [];
        public readonly Dictionary<PvpRequest.PvpOneofCase, PvpResponse> PvpResponses = [];

        // The world's online counts per field and channel (MapPopulation); none when null.
        public MapPopulationResponse? Population;
        public readonly List<DateTime?> PopulationDeadlines = [];

        public override MapPopulationResponse MapPopulation(MapPopulationRequest request, CallOptions options) {
            PopulationDeadlines.Add(options.Deadline);
            return Population ?? throw new RpcException(new Status(StatusCode.Unavailable, "no world"));
        }

        public override PvpResponse Pvp(PvpRequest request, CallOptions options) {
            PvpRequests.Add(request);
            return PvpResponses.TryGetValue(request.PvpCase, out PvpResponse? response) ? response : new PvpResponse();
        }

        // The buffs and cooldowns a session left with the World; not taken (as before) when null.
        public List<PlayerConfigRequest>? PlayerConfigs;

        public override PlayerConfigResponse PlayerConfig(PlayerConfigRequest request, CallOptions options) {
            if (PlayerConfigs == null) {
                return base.PlayerConfig(request, options);
            }
            PlayerConfigs.Add(request);
            return new PlayerConfigResponse();
        }

        // The answer to a login's MigrateIn (the game ResponseKeyHandler): this character, the given map.
        public MigrateInResponse? MigrateInAnswer;
        public RpcException? MigrateInFault;
        public readonly List<MigrateInRequest> MigrateIns = [];

        public override MigrateInResponse MigrateIn(MigrateInRequest request, CallOptions options) {
            MigrateIns.Add(request);
            if (MigrateInFault != null) {
                throw MigrateInFault;
            }
            return MigrateInAnswer ?? throw new RpcException(new Status(StatusCode.NotFound, "no MigrateInAnswer set"));
        }

        // The World's answer to a client's key for a planned restart; the requests.
        public Func<ReturnNoteRequest, ReturnNoteResponse>? NoteAnswer;
        public readonly List<ReturnNoteRequest> NoteRequests = [];

        public override AsyncUnaryCall<ReturnNoteResponse> ReturnNoteAsync(ReturnNoteRequest request, CallOptions options) {
            NoteRequests.Add(request);
            return Unwaited(() => NoteAnswer == null ? throw new RpcException(new Status(StatusCode.Unavailable, "no world")) : NoteAnswer(request));
        }

        // The answer to a PlayerWarp (where a player stands); none set is a refusal. PlayerWarpRelay, when set,
        // answers instead (a stand-in for the World passing the request to another server). Each request is kept.
        public PlayerWarpResponse? PlayerWarpAnswer;
        public Func<PlayerWarpRequest, PlayerWarpResponse>? PlayerWarpRelay;
        public readonly List<PlayerWarpRequest> PlayerWarps = [];

        // The calls whose answer nobody reads are not waited for (WorldNotices.Tell): a waited one is refused here, so
        // it is not recorded and the test that looks for it fails.
        private static void Refuse(bool oneWay, object request) {
            if (oneWay) {
                throw new InvalidOperationException($"Waited for the World's answer to {request}");
            }
        }

        public static AsyncUnaryCall<T> Unwaited<T>(Func<T> ask) {
            System.Threading.Tasks.Task<T> answer;
            try {
                answer = System.Threading.Tasks.Task.FromResult(ask());
            } catch (Exception ex) {
                answer = System.Threading.Tasks.Task.FromException<T>(ex);
            }
            return new AsyncUnaryCall<T>(answer, System.Threading.Tasks.Task.FromResult(new Grpc.Core.Metadata()), () => Status.DefaultSuccess, () => new Grpc.Core.Metadata(), () => { });
        }

        public override AsyncUnaryCall<PlayerWarpResponse> PlayerWarpAsync(PlayerWarpRequest request, CallOptions options) => Unwaited(() => Warp(request));
        public override AsyncUnaryCall<TimeEventResponse> TimeEventAsync(TimeEventRequest request, CallOptions options) => Unwaited(() => AskTimeEvent(request, options));
        public override AsyncUnaryCall<GuildResponse> GuildAsync(GuildRequest request, CallOptions options) => Unwaited(() => AskGuild(request));
        public override AsyncUnaryCall<ChatResponse> ChatAsync(ChatRequest request, CallOptions options) => Unwaited(() => AskChat(request, options));
        public override AsyncUnaryCall<MentoringResponse> MentoringAsync(MentoringRequest request, CallOptions options) => Unwaited(() => AskMentoring(request));
        public override AsyncUnaryCall<MarriageResponse> MarriageAsync(MarriageRequest request, CallOptions options) => Unwaited(() => AskMarriage(request));

        public override PlayerWarpResponse PlayerWarp(PlayerWarpRequest request, CallOptions options) {
            Refuse(request.RecallResult != null || request.HomeInviteResult != null, request);
            return Warp(request);
        }

        private PlayerWarpResponse Warp(PlayerWarpRequest request) {
            PlayerWarps.Add(request);
            if (PlayerWarpRelay != null) {
                return PlayerWarpRelay(request);
            }
            return PlayerWarpAnswer ?? new PlayerWarpResponse { Error = -1 };
        }

        // The online character of an account (AccountInfo); none set answers as for an account nobody plays.
        public Func<PlayerInfoRequest, PlayerInfoResponse>? AccountInfoWorld;

        public override PlayerInfoResponse AccountInfo(PlayerInfoRequest request, CallOptions options) {
            return AccountInfoWorld != null ? AccountInfoWorld(request) : new PlayerInfoResponse();
        }

        // Thrown by MigrateOut after the move is recorded, as the World server refuses a move (a channel that is gone).
        public Exception? MoveError;

        // The deadline of each move call.
        public readonly List<DateTime?> MoveDeadlines = [];

        public override MigrateOutResponse MigrateOut(MigrateOutRequest request, CallOptions options) {
            Moves.Add(request);
            MoveDeadlines.Add(options.Deadline);
            if (MoveError != null) {
                throw MoveError;
            }
            return new MigrateOutResponse { IpAddress = MoveAddress, Port = MovePort, Token = 1 };
        }

        // The channel list (ChannelPacket.Load), the World's active channels.
        public readonly List<int> ChannelList = [1, 2];
        // The characters on each listed channel (ChannelsResponse.channel_online); empty: a World that sends no counts.
        public readonly List<int> ChannelOnline = [];
        // The deadline of the last Channels call (null: none was set).
        public DateTime? ChannelsDeadline;

        public override ChannelsResponse Channels(ChannelsRequest request, CallOptions options) {
            ChannelsDeadline = options.Deadline;
            var response = new ChannelsResponse();
            response.Channels.AddRange(ChannelList);
            response.ChannelOnline.AddRange(ChannelOnline);
            return response;
        }

        // Called at each account lock taken (on the taking thread).
        public Action? OnAcquire;
        // Set: the account lock is held by another holder, and each take is refused with this error.
        public string? LockError;
        // Set: the ask for the account lock fails so (a World that hangs: DeadlineExceeded).
        public RpcException? LockFault;
        // The tokens the asks named, and the ones given back after an ask or a release that got no answer.
        public readonly List<long> AskedTokens = [];
        public readonly System.Collections.Concurrent.ConcurrentQueue<long> GivenBack = [];

        public override AsyncUnaryCall<LockResponse> ReleaseLockAsync(LockRequest request, CallOptions options) {
            GivenBack.Enqueue(request.Token);
            return new AsyncUnaryCall<LockResponse>(System.Threading.Tasks.Task.FromResult(new LockResponse()),
                System.Threading.Tasks.Task.FromResult(new Grpc.Core.Metadata()), () => Status.DefaultSuccess, () => new Grpc.Core.Metadata(), () => { });
        }

        public override LockResponse AcquireLock(LockRequest request, CallOptions options) {
            Acquired++;
            AskedTokens.Add(request.Token);
            OnAcquire?.Invoke();
            if (LockFault != null) {
                throw LockFault;
            }
            if (LockError != null) {
                return new LockResponse { Error = LockError };
            }
            return new LockResponse { Token = ++LastToken };
        }

        // The token of the last lock taken, and the tokens the releases passed back (in order).
        public long LastToken;
        public readonly List<long> ReleasedTokens = [];

        // Called at each account lock given back (on the giving thread, before the release returns).
        public Action? OnRelease;

        public override LockResponse ReleaseLock(LockRequest request, CallOptions options) {
            Released++;
            ReleasedTokens.Add(request.Token);
            OnRelease?.Invoke();
            return new LockResponse();
        }

        // The plot changes sent to the other channels.
        public readonly List<FieldPlotRequest> PlotUpdates = [];
        // The World's failure to take one (a deadline that passed).
        public Exception? PlotUpdateError;

        public override FieldPlotResponse UpdateFieldPlot(FieldPlotRequest request, CallOptions options) {
            PlotUpdates.Add(request);
            if (PlotUpdateError != null) {
                throw PlotUpdateError;
            }
            return new FieldPlotResponse();
        }

        // The world's open global portal (the answer to GetGlobalPortal and JoinGlobalPortal); none is open while it is null.
        public GlobalPortalInfo? OpenPortal;
        public int TimeEventError;
        public FieldWarInfo? OpenFieldWar;
        // The field war joins the World was asked for.
        public readonly List<TimeEventRequest.Types.JoinFieldWar> FieldWarJoins = [];
        // The world champion state the World answers (none: the call answers no info).
        public WorldChampionInfo? WorldChampion;
        // The world bosses the World answers as alive (GetActiveWorldBosses).
        public readonly List<TimeEventResponse.Types.ActiveWorldBoss> ActiveWorldBosses = [];

        // A World server that does not answer TimeEvent (the call throws it) when set.
        public RpcException? TimeEventFailure;
        // The deadline of each TimeEvent call.
        public readonly List<DateTime?> TimeEventDeadlines = [];
        // The world boss starts the World was asked for.
        public readonly List<TimeEventRequest.Types.StartWorldBoss> WorldBossStarts = [];
        // The world bosses the channel said are gone.
        public readonly List<TimeEventRequest.Types.WorldBossGone> WorldBossesGone = [];
        // The field war starts the World was asked for.
        public readonly List<TimeEventRequest.Types.StartFieldWar> FieldWarStarts = [];

        public override TimeEventResponse TimeEvent(TimeEventRequest request, CallOptions options) {
            Refuse(request.WorldBossGone != null, request);
            return AskTimeEvent(request, options);
        }

        private TimeEventResponse AskTimeEvent(TimeEventRequest request, CallOptions options) {
            TimeEventDeadlines.Add(options.Deadline);
            if (request.StartWorldBoss != null) {
                WorldBossStarts.Add(request.StartWorldBoss);
            }
            if (request.WorldBossGone != null) {
                WorldBossesGone.Add(request.WorldBossGone);
            }
            if (request.StartFieldWar != null) {
                FieldWarStarts.Add(request.StartFieldWar);
            }
            if (TimeEventFailure != null) {
                throw TimeEventFailure;
            }
            var response = new TimeEventResponse { Error = TimeEventError };
            if ((request.GetGlobalPortal != null || request.JoinGlobalPortal != null) && OpenPortal != null) {
                response.GlobalPortalInfo = OpenPortal;
            }
            if (request.JoinFieldWar != null) {
                FieldWarJoins.Add(request.JoinFieldWar);
            }
            if ((request.GetFieldWar != null || request.JoinFieldWar != null) && OpenFieldWar != null) {
                response.FieldWarInfo = OpenFieldWar;
            }
            if (request.GetActiveWorldBosses != null) {
                response.ActiveWorldBosses.AddRange(ActiveWorldBosses);
            }
            if (request.WorldChampion != null && WorldChampion != null) {
                response.WorldChampionInfo = WorldChampion;
            }
            return response;
        }

        // The black market's world side: every listing change is answered with BlackMarketAnswer (none: accepted).
        public readonly List<BlackMarketRequest> BlackMarketRequests = [];
        public int BlackMarketAnswer;
        // The answer to a request when set (a search's listing ids); BlackMarketAnswer's otherwise.
        public Func<BlackMarketRequest, BlackMarketResponse>? BlackMarketReply;

        public override BlackMarketResponse BlackMarket(BlackMarketRequest request, CallOptions options) {
            BlackMarketRequests.Add(request);
            return BlackMarketReply?.Invoke(request) ?? new BlackMarketResponse { Error = BlackMarketAnswer };
        }

        // The other players the world knows; a character that was not added is not found.
        public readonly Dictionary<long, PlayerInfoResponse> Players = [];

        public void AddPlayer(long accountId, long characterId, string name) {
            Players[characterId] = new PlayerInfoResponse {
                AccountId = accountId,
                CharacterId = characterId,
                Name = name,
                Motto = "",
                Picture = "",
                GuildName = "",
                Health = new HealthUpdate(),
                Trophy = new TrophyUpdate(),
                Home = new HomeUpdate { Name = "", ExpiryTime = new Google.Protobuf.WellKnownTypes.Timestamp() },
            };
        }

        // The character ids the PlayerInfo requests asked for.
        public readonly List<long> PlayerInfoAsked = [];

        // Runs at each PlayerInfo request, before the answer: a test acts there in the middle of the step that asked.
        public Action<long>? OnPlayerInfo;
        public Func<PlayerInfoRequest, PlayerInfoResponse>? PlayerInfoWorld;

        public override PlayerInfoResponse PlayerInfo(PlayerInfoRequest request, CallOptions options) {
            PlayerInfoAsked.Add(request.CharacterId);
            OnPlayerInfo?.Invoke(request.CharacterId);
            if (PlayerInfoWorld != null) {
                return PlayerInfoWorld(request);
            }
            // As the world server: no character id is a refused request, not a missing character.
            if (request.CharacterId <= 0) {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "AccountId and CharacterId not specified"));
            }
            if (Players.TryGetValue(request.CharacterId, out PlayerInfoResponse? response)) {
                return response;
            }
            throw new RpcException(new Status(StatusCode.NotFound, "no such character"));
        }

        // The world's party side: no party at login; a test scripts what the world answers to a party request.
        public Func<PartyRequest, PartyResponse>? PartyWorld;

        // What the world answers to a party lookup (a party moved to by the matchmaker); none by default.
        public Func<PartyInfoRequest, PartyInfoResponse>? PartyInfoWorld;

        public override PartyInfoResponse PartyInfo(PartyInfoRequest request, CallOptions options) {
            return PartyInfoWorld?.Invoke(request) ?? new PartyInfoResponse();
        }

        public override PartyResponse Party(PartyRequest request, CallOptions options) {
            return PartyWorld?.Invoke(request) ?? new PartyResponse();
        }

        // The field requests (dungeon room create and destroy) handed to the world, and its answer (an empty
        // answer, error 0 and room 0, without FieldWorld).
        public readonly List<FieldRequest> FieldRequests = [];
        public Func<FieldRequest, FieldResponse>? FieldWorld;

        public override FieldResponse Field(FieldRequest request, CallOptions options) {
            FieldRequests.Add(request);
            return FieldWorld?.Invoke(request) ?? new FieldResponse();
        }

        // The guild requests handed to the world.
        public readonly List<GuildRequest> GuildRequests = [];
        // How many of them were waited for.
        public int GuildWaits;
        // The world's answer to a guild request; an empty answer without it.
        public Func<GuildRequest, GuildResponse>? GuildWorld;

        public override GuildResponse Guild(GuildRequest request, CallOptions options) {
            Refuse(request.TrophyNotice != null, request);
            GuildWaits++;
            return AskGuild(request);
        }

        private GuildResponse AskGuild(GuildRequest request) {
            GuildRequests.Add(request);
            return GuildWorld?.Invoke(request) ?? new GuildResponse();
        }

        // The world's answer to a guild lookup (a login, an accepted application); no guild without it.
        public Func<GuildInfoRequest, GuildInfoResponse>? GuildInfoWorld;

        public override GuildInfoResponse GuildInfo(GuildInfoRequest request, CallOptions options) {
            return GuildInfoWorld?.Invoke(request) ?? new GuildInfoResponse();
        }

        public readonly List<MailNotificationRequest> MailNotifications = [];

        public override MailNotificationResponse MailNotification(MailNotificationRequest request, CallOptions options) {
            MailNotifications.Add(request);
            MailNoticeHang?.Wait();
            return new MailNotificationResponse();
        }

        // While set, a mail notice is answered only once it is set (a World that hangs).
        public System.Threading.ManualResetEventSlim? MailNoticeHang;

        // Whether the action ends by itself (10 s, for a busy machine) while the World answers no mail notice; the World answers afterwards.
        public bool EndsWhileMailNoticesHang(Action action) {
            var hang = new System.Threading.ManualResetEventSlim(false);
            MailNoticeHang = hang;
            var run = System.Threading.Tasks.Task.Run(action);
            bool ended = System.Threading.Tasks.Task.WhenAny(run, System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(10))).Result == run;
            MailNoticeHang = null;
            hang.Set();
            run.Wait(TimeSpan.FromSeconds(30)); // throws what the action threw
            return ended;
        }

        // The notice sent without waiting (WorldNotices.NotifyMail): recorded when it is sent.
        public override AsyncUnaryCall<MailNotificationResponse> MailNotificationAsync(MailNotificationRequest request, CallOptions options) {
            MailNotifications.Add(request);
            System.Threading.ManualResetEventSlim? hang = MailNoticeHang;
            System.Threading.Tasks.Task<MailNotificationResponse> answer = hang == null
                ? System.Threading.Tasks.Task.FromResult(new MailNotificationResponse())
                : System.Threading.Tasks.Task.Run(() => {
                    hang.Wait();
                    return new MailNotificationResponse();
                });
            return new AsyncUnaryCall<MailNotificationResponse>(answer, System.Threading.Tasks.Task.FromResult(new Grpc.Core.Metadata()), () => Status.DefaultSuccess, () => new Grpc.Core.Metadata(), () => { });
        }

        // The chat lines handed to the world.
        public readonly List<ChatRequest> Chats = [];
        // Where the world hands a chat line on (the recipient's game server); it may throw what the world would.
        public Action<ChatRequest>? ChatDelivery;

        // The deadline of each chat call.
        public readonly List<DateTime?> ChatDeadlines = [];

        public override ChatResponse Chat(ChatRequest request, CallOptions options) {
            Refuse(request.SystemNotice != null || request.UgcEvent != null || request.Whisper?.Reject == true, request);
            return AskChat(request, options);
        }

        private ChatResponse AskChat(ChatRequest request, CallOptions options) {
            Chats.Add(request);
            ChatDeadlines.Add(options.Deadline);
            ChatDelivery?.Invoke(request);
            return new ChatResponse();
        }

        // The group chat requests handed to the world.
        public readonly List<GroupChatRequest> GroupChats = [];

        public override GroupChatResponse GroupChat(GroupChatRequest request, CallOptions options) {
            GroupChats.Add(request);
            return GroupChatWorld?.Invoke(request) ?? new GroupChatResponse();
        }

        // The world's answer to a group chat lookup of a player's chats (it may throw); no chats without it.
        public Func<GroupChatInfoRequest, GroupChatInfoResponse>? GroupChatInfoWorld;

        public override GroupChatInfoResponse GroupChatInfo(GroupChatInfoRequest request, CallOptions options) {
            return GroupChatInfoWorld?.Invoke(request) ?? new GroupChatInfoResponse();
        }

        // The world's answer to a group chat request (it may throw what an unreachable world would); empty without it.
        public Func<GroupChatRequest, GroupChatResponse>? GroupChatWorld;

        // The party search requests handed to the world, and its answer (empty without PartySearchWorld).
        public readonly List<PartySearchRequest> PartySearches = [];
        public Func<PartySearchRequest, PartySearchResponse>? PartySearchWorld;

        public override PartySearchResponse PartySearch(PartySearchRequest request, CallOptions options) {
            PartySearches.Add(request);
            return PartySearchWorld?.Invoke(request) ?? new PartySearchResponse();
        }

        // The club requests handed to the world; ClubError is what the world answers (0: done).
        public readonly List<ClubRequest> Clubs = [];
        public int ClubError;
        // When set, answers in place of ClubError (a test of a World that cannot be reached throws from it).
        public Func<ClubRequest, Maple2.Server.World.Service.ClubResponse>? ClubWorld;

        public override Maple2.Server.World.Service.ClubResponse Club(ClubRequest request, CallOptions options) {
            Clubs.Add(request);
            return ClubWorld?.Invoke(request) ?? new Maple2.Server.World.Service.ClubResponse { Error = ClubError };
        }

        // The friend changes handed to the world; BuddyWorld answers as the world would (the other player's game
        // server, or none when it is offline). Without it the world finds no one.
        public readonly List<BuddyRequest> BuddyRequests = [];
        public Func<BuddyRequest, BuddyResponse>? BuddyWorld;

        public override BuddyResponse Buddy(BuddyRequest request, CallOptions options) {
            BuddyRequests.Add(request);
            return BuddyWorld?.Invoke(request) ?? new BuddyResponse();
        }

        // The mentoring changes handed to the world; MentoringWorld delivers them as the world would (the receiver's
        // game server), none when it is not set.
        public readonly List<MentoringRequest> MentoringRequests = [];
        public Action<MentoringRequest>? MentoringWorld;

        public override MentoringResponse Mentoring(MentoringRequest request, CallOptions options) {
            Refuse(request.Coins != null || request.Requested != null || request.Reload != null, request);
            return AskMentoring(request);
        }

        private MentoringResponse AskMentoring(MentoringRequest request) {
            MentoringRequests.Add(request);
            MentoringWorld?.Invoke(request);
            return new MentoringResponse();
        }

        // The marriage requests sent to the world (for a partner on another channel or offline).
        public readonly List<MarriageRequest> MarriageRequests = [];

        public override MarriageResponse Marriage(MarriageRequest request, CallOptions options) {
            Refuse(request.RemoveMarriage != null || request.RemoveWeddingHall != null || request.Reload != null, request);
            return AskMarriage(request);
        }

        private MarriageResponse AskMarriage(MarriageRequest request) {
            MarriageRequests.Add(request);
            return new MarriageResponse();
        }

        // What PlayerInfo.SendUpdate/SendUpdateAsync sent to the world; PlayerUpdateWorld forwards it to a real WorldService when set.
        public readonly List<PlayerUpdateRequest> PlayerUpdates = [];
        public readonly List<DateTime?> PlayerUpdateDeadlines = [];
        public Action<PlayerUpdateRequest>? PlayerUpdateWorld;
        // While set, UpdatePlayer / UpdatePlayerAsync waits on this gate (simulates a stalled World).
        public System.Threading.ManualResetEventSlim? PlayerUpdateHang;
        public RpcException? PlayerUpdateError;

        public override PlayerUpdateResponse UpdatePlayer(PlayerUpdateRequest request, CallOptions options) {
            PlayerUpdateHang?.Wait();
            return RecordPlayerUpdate(request, options);
        }

        public override AsyncUnaryCall<PlayerUpdateResponse> UpdatePlayerAsync(PlayerUpdateRequest request, CallOptions options) {
            System.Threading.ManualResetEventSlim? hang = PlayerUpdateHang;
            System.Threading.Tasks.Task<PlayerUpdateResponse> answer = hang == null
                ? RunPlayerUpdate(request, options)
                : System.Threading.Tasks.Task.Run(() => {
                    hang.Wait();
                    return RecordPlayerUpdate(request, options);
                });
            return new AsyncUnaryCall<PlayerUpdateResponse>(
                answer,
                System.Threading.Tasks.Task.FromResult(new Grpc.Core.Metadata()),
                () => Status.DefaultSuccess,
                () => new Grpc.Core.Metadata(),
                () => { });
        }

        private System.Threading.Tasks.Task<PlayerUpdateResponse> RunPlayerUpdate(PlayerUpdateRequest request, CallOptions options) {
            try {
                return System.Threading.Tasks.Task.FromResult(RecordPlayerUpdate(request, options));
            } catch (Exception ex) {
                return System.Threading.Tasks.Task.FromException<PlayerUpdateResponse>(ex);
            }
        }

        private PlayerUpdateResponse RecordPlayerUpdate(PlayerUpdateRequest request, CallOptions options) {
            lock (PlayerUpdates) {
                PlayerUpdates.Add(request);
                PlayerUpdateDeadlines.Add(options.Deadline);
            }
            if (PlayerUpdateError != null) {
                throw PlayerUpdateError;
            }
            PlayerUpdateWorld?.Invoke(request);
            return new PlayerUpdateResponse();
        }

        // The restriction pushes (restrict) and the disconnects (ban) asked for.
        public readonly List<AdminRequest> AdminRequests = [];
        public readonly List<DisconnectRequest> Disconnects = [];

        public override AdminResponse Admin(AdminRequest request, CallOptions options) {
            AdminRequests.Add(request);
            return new AdminResponse();
        }

        // The World's side of a kick (it answers once the kicked session closed); none: answered at once.
        public Func<DisconnectRequest, DisconnectResponse>? OnDisconnect;

        // The World's answer to an address ban's search (every channel asked); none set: the player is on none.
        public Func<PlayerAddressRequest, PlayerAddressResponse>? OnPlayerAddress;

        public override PlayerAddressResponse PlayerAddress(PlayerAddressRequest request, CallOptions options) {
            return OnPlayerAddress?.Invoke(request) ?? new PlayerAddressResponse();
        }

        public override DisconnectResponse Disconnect(DisconnectRequest request, CallOptions options) {
            Disconnects.Add(request);
            return OnDisconnect?.Invoke(request) ?? new DisconnectResponse { Success = true };
        }
    }

    private sealed class ErrorSink(List<string> errors) : Serilog.Core.ILogEventSink {
        public void Emit(Serilog.Events.LogEvent logEvent) {
            if (logEvent.Level >= Serilog.Events.LogEventLevel.Error) {
                lock (errors) {
                    errors.Add($"{logEvent.RenderMessage()} {logEvent.Exception}");
                }
            }
        }
    }

    // A field of the map that holds only this player.
    private T NewField<T>(MapMetadata map) where T : FieldManager {
        var field = Uninitialized<T>();
        GC.SuppressFinalize(field);
        var players = new ConcurrentDictionary<int, FieldPlayer>();
        players[fieldPlayer.ObjectId] = fieldPlayer;
        typeof(FieldManager).GetField("<Players>k__BackingField", Any)!.SetValue(field, players);
        typeof(FieldManager).GetField("initialized", Any)!.SetValue(field, true);
        typeof(FieldManager).GetField("logger", Any)!.SetValue(field, Serilog.Log.Logger.ForContext<FieldManager>());
        // The players on the way in (none) and the lock a retire takes against them.
        typeof(FieldManager).GetField("arriving", Any)!.SetValue(field, new ConcurrentDictionary<int, byte>());
        typeof(FieldManager).GetField("entryLock", Any)!.SetValue(field, new object());
        typeof(FieldManager).GetField(nameof(FieldManager.Metadata), Any)!.SetValue(field, map);
        typeof(FieldManager).GetField("<MapId>k__BackingField", Any)!.SetValue(field, map.Id);
        // The constructor's instance before an instance field's own: a plain field.
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        typeof(FieldManager).GetField(nameof(FieldManager.Plots), Any)!.SetValue(field, new ConcurrentDictionary<int, Plot>());
        typeof(FieldManager).GetField("<ItemMetadata>k__BackingField", Any)!.SetValue(field, itemMetadata);
        // An item a player drops is saved before it lands (SpawnItem).
        typeof(FieldManager).GetField("<GameStorage>k__BackingField", Any)!.SetValue(field, Storage);
        typeof(FieldManager).GetField("<TableMetadata>k__BackingField", Any)!.SetValue(field, TableMetadata);
        typeof(FieldManager).GetField("<ServerTableMetadata>k__BackingField", Any)!.SetValue(field, ServerTableMetadata);
        typeof(FieldManager).GetField("<ItemStatsCalc>k__BackingField", Any)!.SetValue(field, stats);
        typeof(FieldManager).GetField("<ItemDrop>k__BackingField", Any)!.SetValue(field, new ItemDropManager(field));
        // The field's own lists that an interaction reads: its objects, its cubes and the items on the ground.
        typeof(FieldManager).GetField("fieldInteracts", Any)!.SetValue(field, new ConcurrentDictionary<string, FieldInteract>());
        // The field's portals: a move out of the field asks whether it has a contents guide portal (SendDispatchMove).
        typeof(FieldManager).GetField("fieldPortals", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldPortal>());
        typeof(FieldManager).GetField("fieldFunctionInteracts", Any)!.SetValue(field, new ConcurrentDictionary<string, FieldFunctionInteract>());
        typeof(FieldManager).GetField("fieldItems", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldItem>());
        // The field's region skills: an npc that leaves ends its own.
        typeof(FieldManager).GetField("fieldSkills", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldSkill>());
        typeof(FieldManager).GetField("removedSkills", Any)!.SetValue(field, new ConcurrentDictionary<int, (FieldSkill, long)>());
        typeof(FieldManager).GetField("<Npcs>k__BackingField", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldNpc>());
        // A leaving player's fed pets are looked for among these.
        typeof(FieldManager).GetField("<Pets>k__BackingField", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldPet>());
        // The drawn effects of the npcs: a removed npc takes its own out.
        System.Reflection.FieldInfo npcEffects = typeof(FieldManager).GetField(nameof(FieldManager.NpcEffects), Any)!;
        npcEffects.SetValue(field, Activator.CreateInstance(npcEffects.FieldType));
        typeof(FieldManager).GetField("fieldInstruments", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldInstrument>());
        // The maids of the placed cubes (none): a removed cube asks for its maid.
        System.Reflection.FieldInfo maids = typeof(FieldManager).GetField("maids", Any)!;
        maids.SetValue(field, Activator.CreateInstance(maids.FieldType));
        // The billboards and the field's queue of delayed steps (a removed object leaves through it).
        typeof(FieldManager).GetField("fieldAdBalloons", Any)!.SetValue(field, new ConcurrentDictionary<string, FieldInteract>());
        typeof(FieldManager).GetField("fieldChests", Any)!.SetValue(field, new ConcurrentDictionary<string, FieldInteract>());
        typeof(FieldManager).GetField("fieldLiftables", Any)!.SetValue(field, new ConcurrentDictionary<string, FieldLiftable>());
        var scheduler = new Maple2.Tools.Scheduler.EventQueue(Log.Logger);
        scheduler.Start();
        typeof(FieldManager).GetField(nameof(FieldManager.Scheduler), Any)!.SetValue(field, scheduler);
        return field;
    }

    private static T Uninitialized<T>() => (T) RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void Set(GameSession session, string property, object value) {
        PropertyInfo info = typeof(GameSession).GetProperty(property, Any)!;
        (info.DeclaringType!.GetProperty(property, Any) ?? info).SetValue(session, value);
    }

    private static void SetLazy<T>(object storage, T table) where T : class {
        FieldInfo field = storage.GetType().GetFields(Any).Single(candidate => candidate.FieldType == typeof(Lazy<T>));
        field.SetValue(storage, new Lazy<T>(() => table));
    }
}
