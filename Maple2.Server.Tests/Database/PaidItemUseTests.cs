using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Context;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Maple2.Tools;
using Maple2.Tools.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// Sockets, gemstones, repackaging, pets, lapenshards and the items that change the character: what is used up, the
// price and the change are written together. As PaidItemChangeTests, the server stops at each point of the store.
// The rollbacks need MySQL (MS2_TEST_GAME_DB, the connection string of a scratch game database).
public class PaidItemUseTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int GearId = 11200001, OutfitId = 11400002, OutfitTargetId = 11400003, ScrollGearId = 11200002, RepackGearId = 11300901;
    private const int ChipId = 40100001, DustId = 40300001, SkinCrystalId = 30000001, RedCrystalId = 40100002;
    private const int GemId = 40200001, NextGemId = 40200002, SkinSocketId = 9001;
    private const int SocketScrollId = 20300001, RepackScrollId = 20300002;
    private const int PetId = 60000001, KitId = 64000001, StoneId = 30000915;
    private const int ShardId = 41000001, NextShardId = 41000002;
    private const int TitleScrollId = 20000680, SlotTicketId = 20300052, VoucherId = 20300040, RenameId = 20300123, VipId = 20300662;
    private const int BagTicketId = 20300046, CodiId = 20301093, CoolTimeStoneId = 40190028, StickerId = 21100001;
    private const int BookId = 40000009, BookSkill = 20000051, EmoteItemId = 20200001, EmoteId = 90200001;
    private const int AbilityId = 90000311, AbilityQuest = 90000300;
    private const int EventId = 7001, PencilId = 20000011, CashPencilId = 20000012;
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    private static readonly string[] Changes = [
        "unlock a socket", "upgrade a gem on an item", "upgrade a gem", "upgrade one of several gems", "put a gem on", "take a gem off",
        "transfer sockets", "socket scroll", "repackage", "train a pet", "pet exp", "upgrade a lapenshard",
        "title", "character slot", "gender", "name", "premium club", "bag slots", "outfit tab", "ability cool time", "sticker", "skill book", "emote",
        "bingo number",
    ];

    private readonly Dictionary<string, long> uids = new();
    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private StoreFaults faults = null!;
    private Item? summoned;
    private IDisposable? held;

    private static ItemMetadata Material(int id, ItemTag tag) {
        ItemMetadata metadata = TestGameSession.Metadata(id, type: 2, slotMax: 30000);
        return metadata with { Property = metadata.Property with { Tag = tag } };
    }

    private static ItemMetadata Usable(int id, ItemFunction function, string parameters, int type = 2) =>
        TestGameSession.Metadata(id, type: type, function: new ItemMetadataFunction(function, function.ToString(), parameters, false));

    private static ItemMetadata SocketedOutfit(int id) {
        ItemMetadata metadata = TestGameSession.Metadata(id, type: 1);
        return metadata with {
            Property = metadata.Property with { IsSkin = true, SkinType = 1, SubType = 14, SocketId = SkinSocketId, SlotMax = 1 },
        };
    }

    private void Add(string name, ItemMetadata metadata, int amount = 1, int rarity = 1, ItemGroup group = ItemGroup.Default, EquipSlot slot = EquipSlot.Unknown) {
        uids[name] = test.Store(metadata, amount, group, slot, rarity).Uid;
    }

    private Item Held(string name) => session.Item.Inventory.Get(uids[name])!;

    private void Login(bool mysql) {
        if (mysql && Connection == null) {
            Assert.Ignore("a store's rollback needs a real database: set MS2_TEST_GAME_DB");
        }
        faults = new StoreFaults();
        summoned = null;
        uids.Clear();
        test = Connection == null ? new TestGameSession() : new TestGameSession(new DbContextOptionsBuilder()
            .UseMySql(Connection, ServerVersion.AutoDetect(Connection)).AddInterceptors(faults.Interceptors).Options);
        held = GameStorage.HoldOwners(test.AccountId, test.CharacterId);
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with {
            PetMaxLevel = 50,
            bagSlotTabMiscCount = [48, 96],
            GemStoneProbList = [100, 100, 100],
            SkinGemStoneProbList = [100, 100, 100],
            CharacterAbilityOpenQuestID = AbilityQuest,
            CharacterAbilityDefaultPoint = 1,
            CharacterAbilityResetCoolTimeMinute = 60,
        });
        AddItemChanges();
        AddCharacterChanges();
        GameEvent bingo = test.AddEvent(EventId, GameEventType.BingoEvent, new BingoEvent(PencilId, CashPencilId, [[17, 2], [10]],
            Enumerable.Range(0, 8).Select(_ => new BingoEvent.BingoReward([new RewardItem(ChipId, 1, 1)])).ToArray()), DateTime.Now);

        test.Start().State = SessionState.Connected;
        Character character = session.Player.Value.Character;
        character.Level = 55;
        character.Abilities.Add(AbilityId);
        character.AbilityResetTime = DateTime.Now.ToEpochSeconds() - 600;
        session.Player.Value.Account.MaxCharacters = 4;
        test.SetQuest(AbilityQuest, QuestState.Completed);
        test.SavingConfig(session);
        AddSkill(BookSkill);
        test.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [character.Job.Code()] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [],
                [SkillRank.Awakening] = [],
            }, []),
        }));
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill), Any)!.SetValue(session.Config, new SkillManager(session, session.Config.Skill.SkillBook));
        session.Currency.Meso = 10_000_000;
        session.Currency.Meret = 10_000;
        session.GameEvent.Get(GameEventUserValueType.BingoUid, EventId, bingo.EndTime);
        session.GameEvent.Set(EventId, GameEventUserValueType.BingoUid, 12345);

        foreach (string name in new[] { "gear", "material 1", "material 2", "gem gear" }) {
            Held(name).Socket = new ItemSocket(3, 1);
        }
        // Global mode: locked, so it joins no stack of the bag after the store (the row given and the stack are one only then).
        Held("gem gear").Socket!.Sockets[0] = new ItemGemstone(GemId, stats: new ItemStats(), isLocked: ClientVersion.IsGms2);
        Held("outfit").Socket = new ItemSocket(2, 2);
        Held("outfit target").Socket = new ItemSocket(2, 0);
        Held("scroll gear").Socket = new ItemSocket(3, 0);
        Held("repack gear").Transfer!.RemainTrades = 0;
        SaveBag();
    }

    private void AddItemChanges() {
        ItemMetadata gear = TestGameSession.Metadata(GearId, type: 1);
        Add("gear", gear);
        Add("material 1", gear);
        Add("material 2", gear);
        Add("gem gear", gear);
        Add("chips", Material(ChipId, ItemTag.CrystalPiece), 1000);
        Add("dust", Material(DustId, ItemTag.DustBlue), 100);
        Add("gem", TestGameSession.Metadata(GemId, type: 13));
        Add("gems", TestGameSession.Metadata(GemId, type: 13), 3);
        test.Register(TestGameSession.Metadata(NextGemId, type: 13));
        test.SetTable(new GemstoneUpgradeTable(new Dictionary<int, GemstoneUpgradeTable.Entry> {
            [GemId] = new(1, NextGemId, [new GemstoneUpgradeTable.Ingredient(ItemTag.DustBlue, 10)], 3),
        }));

        Add("outfit", SocketedOutfit(OutfitId));
        Add("outfit target", SocketedOutfit(OutfitTargetId));
        Add("skin crystals", Material(SkinCrystalId, ItemTag.SkinCrystal), 1000);
        test.SetTable(new ItemSocketTable(new Dictionary<int, IReadOnlyDictionary<int, ItemSocketMetadata>> {
            [SkinSocketId] = new Dictionary<int, ItemSocketMetadata> { [0] = new(2, 0) },
        }));

        ItemMetadata scrollGear = TestGameSession.Metadata(ScrollGearId, type: 1, slotMax: 1);
        Add("scroll gear", scrollGear with {
            Property = scrollGear.Property with { SkinType = 0 },
            Limit = scrollGear.Limit with { Level = 50 },
        }, rarity: 4);
        Add("socket scroll", Usable(SocketScrollId, ItemFunction.ItemSocketScroll, "10000001"));
        test.SetTable(new ItemSocketScrollTable(new Dictionary<int, ItemSocketScrollMetadata> {
            [10000001] = new(MinLevel: 50, MaxLevel: 50, ItemTypes: [12], Rarities: [4], SocketCount: 1, TradableCountDeduction: 0, SuccessRate: 10000),
        }));

        ItemMetadata repackGear = TestGameSession.Metadata(RepackGearId, type: 1);
        Add("repack gear", repackGear with {
            // The global client goes by the trade count, the Korean one by the transfer type.
            Property = repackGear.Property with { RepackCount = 2, RepackConsumeCount = 1, TradableCount = ClientVersion.IsGms2 ? 1 : 0 },
            Limit = repackGear.Limit with { Level = 40, TransferType = TransferType.BindOnEquip },
        }, rarity: 3);
        Add("repack scroll", Usable(RepackScrollId, ItemFunction.ItemRePackingScroll, "9001"));
        test.SetTable(new ItemRepackingScrollTable(new Dictionary<int, ItemRepackingScrollMetadata> {
            [9001] = new(30, 50, [13], [3], false),
        }));

        test.RegisterPet(PetId, 1);
        test.SetTable(new PetExpTable(Enumerable.Range(1, 50).ToDictionary(level => level, _ => Enumerable.Repeat(1000L, PetExpTable.Columns).ToArray())));
        ItemMetadata pet = TestGameSession.Metadata(PetId, type: 11, slotMax: 1);
        Add("pet", pet with { Property = pet.Property with { PetId = PetId } });
        Add("kit", Usable(KitId, ItemFunction.PetTraining, "<v offsetExp=\"1500\" />", type: 10), 2);
        Add("pet stone", Usable(StoneId, ItemFunction.AddPetEXP, "3000", type: 15), 2);

        Add("shards", TestGameSession.Metadata(ShardId, type: 21), 9);
        Add("red crystals", Material(RedCrystalId, ItemTag.RedCrystal), 50);
        test.Register(TestGameSession.Metadata(NextShardId, type: 21));
        test.SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [ShardId] = new(1, 1, NextShardId, 4, [new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 20)], 1000),
        }));
    }

    private void AddCharacterChanges() {
        Add("title", Usable(TitleScrollId, ItemFunction.TitleScroll, "10000393"));
        Add("character slot", Usable(SlotTicketId, ItemFunction.ExpendCharacterSlot, ""));
        Add("name", Usable(RenameId, ItemFunction.ChangeCharName, ""));
        Add("premium club", Usable(VipId, ItemFunction.VIPCoupon, "<v period=\"168\" />"));
        Add("bag slots", Usable(BagTicketId, ItemFunction.ExpandInven, "6,misc"));
        Add("outfit tab", Usable(CodiId, ItemFunction.ItemActiveCodiTab, "30"));
        Add("ability cool time", Usable(CoolTimeStoneId, ItemFunction.ResetAbilityCoolTime, ""));
        Add("sticker", Usable(StickerId, ItemFunction.ChatEmoticonAdd, "<v id=\"1\"/>"));
        test.SetTable(new CharacterAbilityTable(new Dictionary<int, CharacterAbilityTable.Entry> { [AbilityId] = new(AbilityId, 1, 50, 0, 0) }));

        ItemMetadata maleHair = TestGameSession.Metadata(10200001, EquipSlot.HR, Gender.Male, type: 1);
        ItemMetadata femaleHair = TestGameSession.Metadata(10200006, EquipSlot.HR, Gender.Female, type: 1);
        ItemMetadata maleFace = TestGameSession.Metadata(10300001, EquipSlot.FA, Gender.Male, type: 1);
        ItemMetadata femaleFace = TestGameSession.Metadata(10300002, EquipSlot.FA, Gender.Female, type: 1);
        ItemMetadata decoration = TestGameSession.Metadata(10400000, EquipSlot.FD, type: 1);
        ItemMetadata ear = TestGameSession.Metadata(10500001, EquipSlot.ER, type: 1);
        test.Register(maleHair, femaleHair, maleFace, femaleFace, decoration, ear);
        test.SetTable(new DefaultItemsTable(new Dictionary<EquipSlot, int[]> {
            [EquipSlot.HR] = [maleHair.Id, femaleHair.Id], [EquipSlot.FA] = [maleFace.Id, femaleFace.Id],
            [EquipSlot.FD] = [decoration.Id], [EquipSlot.ER] = [ear.Id],
        }, new Dictionary<JobCode, IReadOnlyDictionary<EquipSlot, int[]>>()));
        Add("hair", maleHair, group: ItemGroup.Outfit, slot: EquipSlot.HR);
        Add("face", maleFace, group: ItemGroup.Outfit, slot: EquipSlot.FA);
        Add("decoration", TestGameSession.Metadata(10400001, EquipSlot.FD, type: 1), group: ItemGroup.Outfit, slot: EquipSlot.FD);
        Add("ear", TestGameSession.Metadata(10500002, EquipSlot.ER, type: 1), group: ItemGroup.Outfit, slot: EquipSlot.ER);
        Add("gender", Usable(VoucherId, ItemFunction.ChangeGender, ""));

        ItemMetadata book = TestGameSession.Metadata(BookId);
        Add("skill book", book with {
            Property = book.Property with { Type = SkillBookRules.BookType, SubType = SkillBookRules.BookSubType },
            Limit = book.Limit with { Level = 0, JobLimits = [] },
            Skill = new ItemMetadataSkill(BookSkill, 1, 0, 0),
        });
        ItemMetadata emote = TestGameSession.Metadata(EmoteItemId);
        Add("emote", emote with {
            Property = emote.Property with { Type = 2, SubType = 14 },
            Skill = new ItemMetadataSkill(EmoteId, 1, 0, 0),
        });
        Add("pencils", TestGameSession.Metadata(CashPencilId), 10);
    }

    private void AddSkill(int skillId) {
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).BaseType!.GetField("Cache", Any)!.GetValue(skills)!;
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty)) with { Type = SkillType.Active, MaxLevel = 1 };
        var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel));
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(skillId, (short) 1), new SkillMetadata(skillId, 1, null, property, null!, level)]);
        typeof(GameSession).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(session, skills);
    }

    [TearDown]
    public void TearDown() {
        DatabaseRequest<Ms2Context>.CommitFault = null;
        held?.Dispose();
        held = null;
    }

    private void SaveBag() {
        Assume.That(session.TrySavePurchase(db => {
            session.Item.Inventory.Save(db);
            session.GameEvent.Save(db);
            return session.Config.Save(db) && db.SavePlayer(session.Player);
        }), Is.True, "all is stored");
        test.TakeSent();
    }

    private void Send(PacketHandler<GameSession> handler, params object[] values) => handler.Handle(session, TestGameSession.Packet(writer => {
        foreach (object value in values) {
            switch (value) {
                case long number:
                    writer.WriteLong(number);
                    break;
                case int number:
                    writer.WriteInt(number);
                    break;
                case short number:
                    writer.WriteShort(number);
                    break;
                case byte number:
                    writer.WriteByte(number);
                    break;
                case string text:
                    writer.WriteUnicodeString(text);
                    break;
                default:
                    throw new ArgumentException(value.GetType().Name);
            }
        }
    }));

    private void Use(string name, string text = "") => Send(
        new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = TestGameSession.BanWords() }, uids[name], text);

    private void Prepare(string change) {
        if (change != "pet exp") {
            return;
        }
        // Taken out: the pet is with the pet manager, its row stays the character's.
        Assert.That(session.Item.Inventory.Remove(uids["pet"], out summoned), Is.True);
        var fieldPet = (FieldPet) RuntimeHelpers.GetUninitializedObject(typeof(FieldPet));
        typeof(FieldPet).GetField(nameof(FieldPet.Pet), Any)!.SetValue(fieldPet, summoned);
        var manager = (PetManager) RuntimeHelpers.GetUninitializedObject(typeof(PetManager));
        typeof(PetManager).GetField("session", Any)!.SetValue(manager, session);
        typeof(PetManager).GetField("pet", Any)!.SetValue(manager, fieldPet);
        session.Pet = manager;
        test.TakeSent();
    }

    // A name of its own for each character: the scratch database keeps the renamed ones.
    private string NewName => $"R{test.CharacterId % 1_000_000}";

    private void Run(string change) {
        var sockets = new ItemSocketHandler { ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata };
        switch (change) {
            case "unlock a socket":
                Send(sockets, (byte) 0, uids["gear"], (byte) 2, uids["material 1"], uids["material 2"]);
                break;
            case "upgrade a gem on an item":
                Send(sockets, (byte) 4, uids["gem gear"], (byte) 0, 0L);
                break;
            case "upgrade a gem":
                Send(sockets, (byte) 4, 0L, (byte) 0xFF, uids["gem"]);
                break;
            case "upgrade one of several gems":
                Send(sockets, (byte) 4, 0L, (byte) 0xFF, uids["gems"]);
                break;
            case "put a gem on":
                Send(sockets, (byte) 8, uids["gear"], uids["gem"], (byte) 0);
                break;
            case "take a gem off":
                Send(sockets, (byte) 10, uids["gem gear"], (byte) 0);
                break;
            case "transfer sockets":
                Send(sockets, (byte) 12, uids["outfit"], uids["outfit target"]);
                break;
            case "socket scroll":
                Send(new ItemSocketScrollHandler { TableMetadata = test.TableMetadata }, (byte) 1, uids["scroll gear"], uids["socket scroll"]);
                break;
            case "repackage":
                Send(new ItemRepackHandler(), (byte) 1, uids["repack scroll"], uids["repack gear"]);
                break;
            case "train a pet":
                Use("kit", uids["pet"].ToString());
                break;
            case "pet exp":
                Use("pet stone");
                break;
            case "upgrade a lapenshard":
                Send(new LapenshardHandler { TableMetadata = test.TableMetadata, ItemMetadata = session.ItemMetadata },
                    (byte) 5, uids["shards"], ShardId, 0, 1, uids["shards"], 4);
                break;
            case "name":
                Use("name", NewName);
                break;
            case "skill book":
                Send(new JobHandler(), (byte) 7, (int) session.Player.Value.Character.Job.Code(), uids["skill book"], BookSkill, (short) 1);
                break;
            case "emote":
                Send(new EmoteHandler(), (byte) 1, uids["emote"]);
                break;
            case "bingo number":
                Send(new EventRewardHandler(), (byte) 22, CashPencilId, 17);
                break;
            default:
                Use(change);
                break;
        }
    }

    private static string Describe(Item item) {
        string worn = item.Group == ItemGroup.Outfit ? ((EquipSlot) item.Slot).ToString() : "";
        string sockets = item.Socket == null ? "" : $" sockets {item.Socket.MaxSlots}:{string.Join('/', item.Socket.Sockets.Select(gem => gem?.ItemId ?? 0))}";
        string pet = item.Pet == null ? "" : $" pet {item.Pet.Level}+{item.Pet.Exp}";
        string trades = item.Transfer == null ? "" : $" trades {item.Transfer.RemainTrades} repacks {item.Transfer.RepackageCount} {item.Transfer.Flag} {item.Transfer.Binding?.CharacterId}";
        return $"{item.Id}x{item.Amount} {worn}{sockets}{pet}{trades}";
    }

    // Everything the changes touch, without the items' uids.
    private static string Describe(IEnumerable<Item> items, long meso, long meret, Account account, Character character, Unlock unlock,
                                   IEnumerable<int> extraSkills, string bingo) => string.Join('\n', items.Select(Describe).Order().Concat([
        $"{meso} mesos {meret} merets",
        $"{character.Name} {character.Gender} characters {account.MaxCharacters} premium {account.PremiumTime} tab {character.SkinTabStart}-{character.SkinTabEnd}",
        $"ability cool time {character.AbilityResetTime}",
        $"titles {string.Join(',', unlock.Titles)} stickers {string.Join(',', unlock.StickerSets.Keys.Order())} emotes {string.Join(',', unlock.Emotes.Order())}",
        $"bag {string.Join(',', unlock.Expand.Where(tab => tab.Value != 0).OrderBy(tab => tab.Key).Select(tab => $"{tab.Key}+{tab.Value}"))}",
        $"skills {string.Join(',', extraSkills.Order())} bingo {bingo}",
    ]));

    private string Stored() {
        using var context = new Ms2Context(test.Options);
        long[] rows = context.Item.AsNoTracking().Where(row => row.OwnerId == test.CharacterId).Select(row => row.Id).ToArray();
        Account account = context.Account.AsNoTracking().Single(row => row.Id == test.AccountId)!;
        Unlock unlock = context.CharacterUnlock.AsNoTracking().Single(row => row.CharacterId == test.CharacterId)!;
        using GameStorage.Request db = test.Storage.Context();
        SkillBook? book = db.LoadCharacterConfig(test.CharacterId).Item15;
        return Describe(rows.Select(uid => db.GetItem(uid)!).Concat(db.GetAllMail(test.CharacterId).SelectMany(mail => mail.Items)).ToArray(),
            test.StoredMeso(), test.StoredMeret(), account, test.StoredCharacter(), unlock, book == null ? [] : book.ExtraSkills.Keys,
            test.StoredEventValues(EventId).TryGetValue(GameEventUserValueType.BingoNumbersChecked, out string? bingo) ? bingo : "");
    }

    private string InMemory() {
        IEnumerable<Item> items = session.Item.Inventory.Filter(_ => true).Concat(session.Item.Equips.Outfit.Values).Concat(summoned == null ? [] : [summoned]);
        Player player = session.Player.Value;
        return Describe(items, session.Currency.Meso, session.Currency.Meret, player.Account, player.Character, player.Unlock,
            session.Config.Skill.SkillBook.ExtraSkills.Keys, session.GameEvent.Peek(GameEventUserValueType.BingoNumbersChecked, EventId) ?? "");
    }

    // One store: what the commit wrote is what is kept, and the bag saved after it changes nothing more.
    [TestCaseSource(nameof(Changes))]
    public void AUse_IsOneStore(string change) {
        Login(mysql: false);
        Prepare(change);
        string before = Stored();
        Assert.That(InMemory(), Is.EqualTo(before));
        string? atCommit = null;
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                atCommit = Stored();
            }
        };

        Run(change);

        Assert.Multiple(() => {
            Assert.That(atCommit, Is.Not.Null.And.Not.EqualTo(before));
            Assert.That(Stored(), Is.EqualTo(atCommit));
            Assert.That(InMemory(), Is.EqualTo(atCommit));
            Assert.That(test.Errors, Is.Empty);
        });
        SaveBag();
        Assert.That(Stored(), Is.EqualTo(atCommit));
    }

    public static IEnumerable<object[]> Failures() => Changes.SelectMany(change => new[] { "first write", "last write", "commit" }.Select(failure => new object[] { change, failure }));

    // Stopped at its first write, after its last row, or at the commit: the database and memory are as before, and the
    // next try goes through.
    [TestCaseSource(nameof(Failures))]
    public void AUseThatFails_LeavesAllAsItWas(string change, string failure) {
        Login(mysql: true);
        Prepare(change);
        string before = Stored();
        bool failed = false;
        switch (failure) {
            case "first write":
                test.FailSave = _ => !failed && (failed = true);
                break;
            case "last write":
                faults.Statement = "store-mark";
                faults.OnStatement = _ => failed = true;
                break;
            case "commit":
                DatabaseRequest<Ms2Context>.CommitFault = after => {
                    if (!after) {
                        DatabaseRequest<Ms2Context>.CommitFault = null;
                        failed = true;
                        throw new InvalidOperationException("the commit failed");
                    }
                };
                break;
        }

        Run(change);
        test.FailSave = null;
        faults.Statement = null;

        Assert.Multiple(() => {
            Assert.That(failed, Is.True);
            Assert.That(Stored(), Is.EqualTo(before));
            Assert.That(InMemory(), Is.EqualTo(before));
        });

        Run(change);
        Assert.Multiple(() => {
            Assert.That(Stored(), Is.Not.EqualTo(before));
            Assert.That(InMemory(), Is.EqualTo(Stored()));
        });
    }

    // The commit is kept but its answer is lost: the change stands, and is not made a second time.
    [TestCaseSource(nameof(Changes))]
    public void AUseWhoseCommitAnswerIsLost_Stands(string change) {
        Login(mysql: true);
        Prepare(change);
        string before = Stored();
        string? atCommit = null;
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                atCommit = Stored();
                throw new InvalidOperationException("the commit's answer was lost");
            }
        };

        Run(change);

        Assert.Multiple(() => {
            Assert.That(atCommit, Is.Not.Null.And.Not.EqualTo(before));
            Assert.That(Stored(), Is.EqualTo(atCommit));
            Assert.That(InMemory(), Is.EqualTo(atCommit));
        });
    }

    // The stack each change uses up (one of them).
    private static string UsedUp(string change) => change switch {
        "unlock a socket" => "material 1",
        "upgrade a gem on an item" or "upgrade a gem" or "upgrade one of several gems" => "dust",
        "put a gem on" => "gem",
        "take a gem off" => "chips",
        "transfer sockets" => "skin crystals",
        "socket scroll" => "socket scroll",
        "repackage" => "repack scroll",
        "train a pet" => "kit",
        "pet exp" => "pet stone",
        "upgrade a lapenshard" => "red crystals",
        "bingo number" => "pencils",
        _ => change,
    };

    // The stack leaves the bag between its write and the commit: the commit stands, but nothing is changed or given, and
    // the rows are written back at once, not by the next session save. That save goes through and changes nothing more.
    [TestCaseSource(nameof(Changes))]
    public void AUseWhoseStackIsGoneAtTheCommit_IsWrittenBack(string change) {
        Login(mysql: false);
        Prepare(change);
        List<string> left = [.. Stored().Split('\n')];
        long uid = uids[UsedUp(change)];
        Item? gone = null;
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (!after) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                Assert.That(left.Remove(Describe(Held(UsedUp(change)))), Is.True);
                Assert.That(session.Item.Inventory.Remove(uid, out gone), Is.True);
            }
        };

        Run(change);

        Assert.That(gone, Is.Not.Null);
        // The one who has the stack now stores it.
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SaveItems(0, gone!), Is.True);
        }
        string expected = string.Join('\n', left);
        Assert.Multiple(() => {
            Assert.That(InMemory(), Is.EqualTo(expected));
            Assert.That(Stored(), Is.EqualTo(expected));
        });
        SaveBag();
        Assert.That(Stored(), Is.EqualTo(expected));
    }

    private ByteWriter RefusalOf(string change) {
        ByteWriter Socket(byte code) => ItemSocketPacket.Error(code: code, error: ItemSocketError.s_itemsocketsystem_error_server_default);
        ByteWriter NotStored(int itemId) => NoticePacket.MessageBox(new InterfaceText(StringCode.s_item_err_code, itemId.ToString()));
        return change switch {
            "unlock a socket" => Socket(1),
            "upgrade a gem on an item" => Socket(2),
            "upgrade a gem" or "upgrade one of several gems" => Socket(6),
            // Its own number: the window shows the code, and 6 is the gem upgrade's.
            "take a gem off" => Socket(9),
            "put a gem on" => Socket(8),
            "transfer sockets" => Socket(13),
            "socket scroll" => ItemSocketScrollPacket.Error(ItemSocketScrollError.s_itemsocket_scroll_error_server_fail_consume_scroll),
            "repackage" => ItemRepackPacket.Error(ItemRepackError.s_item_repacking_scroll_error_server_fail_consume_scroll),
            "train a pet" => NotStored(KitId),
            "pet exp" => NotStored(StoneId),
            "upgrade a lapenshard" => LapenshardPacket.Upgrade(0, ShardId, (LapenshardSlot) 0, success: false),
            "name" => NoticePacket.MessageBox(new InterfaceText(StringCode.s_change_charname_err_system, NewName, "0")),
            "bag slots" => ItemInventoryPacket.Error(ItemInventoryError.s_err_inventory),
            "gender" => NoticePacket.MessageBox(StringCode.s_change_gender_result_failed),
            "sticker" => ChatStickerPacket.Error(ChatStickerError.s_msg_chat_emoticon_add_failed),
            "skill book" => NotStored(BookId),
            "emote" => EmotePacket.Error(EmoteError.s_dynamic_action_item_invalid),
            "bingo number" => NotStored(CashPencilId),
            _ => NotStored(session.Item.Inventory.Get(uids[change])!.Id),
        };
    }

    // The player is told, the window gets the answer it reads, and nothing is announced as used, changed or given.
    [TestCaseSource(nameof(Changes))]
    public void ARefusedStore_TellsThePlayer(string change) {
        Login(mysql: false);
        Prepare(change);
        string before = InMemory();
        test.FailSave = _ => true;

        Run(change);
        test.FailSave = null;

        List<byte[]> sent = test.TakeSent();
        string refusal = Convert.ToHexString(RefusalOf(change).ToArray());
        Assert.Multiple(() => {
            Assert.That(sent.Select(Convert.ToHexString), Does.Contain(refusal));
            Assert.That(sent.Where(packet => Convert.ToHexString(packet) != refusal).Select(TestGameSession.Op), Has.None.EqualTo(SendOp.ItemInventory).And.None.EqualTo(SendOp.Meso).And.None.EqualTo(SendOp.Meret));
            Assert.That(InMemory(), Is.EqualTo(before));
        });
    }
}
