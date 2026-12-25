using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Shop;
using Maple2.Model.Game.Ugc;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Service;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog;
using GuildManager = Maple2.Server.Game.Manager.GuildManager;

namespace Maple2.Server.Tests.Database;

// A fee and what it pays for are one store (a banner's design), or the fee is stored first (a guild the World stores).
// An item that belongs to a change whose own store was refused waits with that change for the session's next save.
public class StoredFeeMySqlTests : MySqlSessionTests {
    private const int Town = 90000100, Coupon = 20300200, LevelItem = 30001133, Ticket = 20300901;
    private const long BannerId = 7001, Price = 50, CreatePrice = 2000, Donation = 1000;

    private void Refuse(string at) {
        switch (at) {
            case "mark":
                faults.Statement = "store-mark";
                break;
            case "commit":
                FailCommit(stored: false);
                break;
        }
    }

    private void Begin(params int[] items) {
        Login();
        foreach (int id in items) {
            test.Register(TestGameSession.Metadata(id));
        }
        test.SetTable(new ItemOptionPickTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionPickTable.Option>>()));
        test.SetTable(new ItemOptionConstantTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionConstant>>()));
        test.SetTable(new ItemOptionStaticTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.SetTable(new ItemOptionRandomTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
    }

    // Ugc 1 (the upload, kind 3) and Ugc 3 (its confirmation) share the head.
    private void BannerPacket(UgcHandler handler, long ugcUid, BannerSlot? slot) => handler.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte((byte) (slot != null ? 1 : 3));
        if (slot != null) {
            writer.WriteLong(0);
        }
        writer.WriteByte((byte) UgcType.Banner);
        writer.WriteShort(0);
        writer.WriteInt(0);
        writer.WriteLong(session.AccountId);
        writer.WriteLong(session.CharacterId);
        writer.WriteUnicodeString("");
        writer.WriteUnicodeString("");
        writer.WriteLong(ugcUid);
        writer.WriteUnicodeString("");
        writer.WriteByte(0);
        writer.WriteByte(0);
        writer.WriteUnicodeString("");
        if (slot != null) {
            writer.WriteLong(BannerId);
            writer.WriteByte(1);
            writer.WriteLong(slot.Id);
            writer.WriteInt(0);
            writer.WriteLong(0);
            writer.WriteInt(slot.Date);
            writer.WriteInt(slot.Hour);
            writer.WriteLong(0);
        }
    }));

    [Test]
    public void ABannerDesign_IsStoredWithItsFee([Values("stored", "mark", "commit")] string at) {
        Begin();
        test.SetTable(new BannerTable([new BannerTable.Entry(BannerId, Town, Enumerable.Repeat(Price, 24).ToList())]));
        Start();
        test.EnterMap(TestGameSession.Map(Town));
        typeof(FieldManager).GetField(nameof(FieldManager.Banners))!.SetValue(session.Field,
            new System.Collections.Concurrent.ConcurrentDictionary<long, FieldUgcBanner>());
        var banner = new FieldUgcBanner(session.Field!, BannerId, Town, []);
        session.Field!.Banners[BannerId] = banner;
        DateTime when = DateTime.Now.AddHours(2);
        var slot = new BannerSlot(BannerId, when.Year * 10000 + when.Month * 100 + when.Day, when.Hour) { OwnerId = session.CharacterId };
        using (GameStorage.Request db = test.Storage.Context()) {
            db.AddBannerSlots([slot]);
        }
        banner.Slots.Add(slot);
        session.Currency.Meret = 1000;
        Assume.That(session.SavePurchase(), Is.True);
        var handler = new UgcHandler {
            WebStorage = new WebStorage(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
                NullLogger<WebStorage>.Instance),
            ItemMetadata = session.ItemMetadata,
            TableMetadata = test.TableMetadata,
            World = null!,
        };
        BannerPacket(handler, 0, slot);
        long design = slot.Template!.Id;
        test.TakeSent();
        Refuse(at);

        BannerPacket(handler, design, null);
        faults.Statement = null;

        bool stored = at == "stored";
        long left = stored ? 1000 - Price : 1000;
        long? storedDesign;
        using (GameStorage.Request db = test.Storage.Context()) {
            storedDesign = db.FindBannerSlotsByBannerId(BannerId).Single(row => row.Id == slot.Id).Template?.Id;
        }
        string refusal = Convert.ToHexString(UgcPacket.Error(UgcType.Banner, UgcError.Refused).ToArray());
        Assert.Multiple(() => {
            Assert.That((session.Currency.Meret, test.StoredMeret()), Is.EqualTo((left, left)));
            Assert.That((slot.Template?.Id, storedDesign), Is.EqualTo(stored ? ((long?) design, (long?) design) : (null, null)));
            Assert.That(test.TakeSent().Select(Convert.ToHexString).Contains(refusal), Is.EqualTo(!stored), "a refusal is told");
        });
        // The upload is over: giving it up now gives nothing more.
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(0)));
        Assert.That(session.Currency.Meret, Is.EqualTo(left));
    }

    // The World stores the guild, in a database transaction of its own: the price is stored before it is asked.
    [Test]
    public void AGuildsPrice_IsStoredBeforeTheWorldIsAsked_AndGivenBackWhenItRefuses([Values("stored", "mark", "commit")] string at) {
        GuildHandler handler = BeginGuild();
        long whenAsked = -1;
        test.World.GuildWorld = _ => {
            whenAsked = test.StoredMeso();
            return new GuildResponse { Error = (int) GuildError.s_guild_err_name_exist };
        };
        Refuse(at);

        Create(handler);
        faults.Statement = null;

        GuildError told = at == "stored" ? GuildError.s_guild_err_name_exist : GuildError.s_guild_err_unknown;
        Assert.Multiple(() => {
            Assert.That(whenAsked, Is.EqualTo(at == "stored" ? 5000 - CreatePrice : -1), "a price that is not stored founds nothing");
            Assert.That((session.Currency.Meso, test.StoredMeso()), Is.EqualTo((5000L, 5000L)));
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(Convert.ToHexString(GuildPacket.Error(told).ToArray())));
        });
    }

    // The World's store of a guild, with the row of its price (GuildLookup.Create); null when it makes none.
    private Guild? Found() {
        using GameStorage.Request db = test.Storage.Context();
        return db.CreateGuild("g" + Guid.NewGuid().ToString("N")[..8], test.CharacterId, paid: true);
    }

    // What the next login of the character reads of a price that waits.
    private void ReadAgain() {
        using GameStorage.Request db = test.Storage.Context();
        session.PendingItem = new Maple2.Server.Game.Manager.Items.PendingItemManager(db, session);
    }

    // The World's answer never comes: the server stopped, or the call ran out. Without a guild the price comes back once, at
    // the next field entry; with one it stays paid. Before, it was gone in both cases.
    [Test]
    public void AGuildsPriceWithoutAnAnswer_IsForTheGuildOrComesBack([Values] bool founded) {
        GuildHandler handler = BeginGuild();
        Guild? guild = null;
        test.World.GuildWorld = _ => {
            guild = founded ? Found() : null;
            throw new RpcException(new Status(StatusCode.DeadlineExceeded, "no answer"));
        };

        Create(handler);

        Assert.That(guild != null, Is.EqualTo(founded));
        Assert.That((session.Currency.Meso, test.StoredMeso()), Is.EqualTo((5000 - CreatePrice, 5000 - CreatePrice)), "taken while the answer is open");
        ReadAgain();
        Maple2.Server.Game.Util.GuildPrice.GiveBack(session);
        ReadAgain();
        Maple2.Server.Game.Util.GuildPrice.GiveBack(session);
        long left = founded ? 5000 - CreatePrice : 5000;
        Assert.That((session.Currency.Meso, test.StoredMeso()), Is.EqualTo((left, left)));
        Assert.That(Found(), Is.Null, "a late store of the World finds no price");
        using var context = new Ms2Context(test.Options);
        Assert.That(context.Guild.Count(row => row.LeaderId == test.CharacterId), Is.EqualTo(founded ? 1 : 0));
    }

    // A give-back that is not stored: the price stays taken in memory as in the database, and the next try brings it.
    [Test]
    public void AGuildsPriceNotGivenBack_IsTriedAgain([Values("commit refused", "answer lost")] string how) {
        GuildHandler handler = BeginGuild();
        test.World.GuildWorld = _ => {
            FailCommit(stored: how == "answer lost");
            return new GuildResponse { Error = (int) GuildError.s_guild_err_name_exist };
        };

        Create(handler);

        long now = how == "answer lost" ? 5000 : 5000 - CreatePrice;
        Assert.That((session.Currency.Meso, test.StoredMeso()), Is.EqualTo((now, now)));
        Assert.That(Maple2.Server.Game.Util.GuildPrice.GiveBack(session) && Maple2.Server.Game.Util.GuildPrice.GiveBack(session), Is.True);
        Assert.That((session.Currency.Meso, test.StoredMeso()), Is.EqualTo((5000L, 5000L)));
    }

    // Logged in with 5000 mesos, as the master of a stored guild that takes three donations a day.
    private (GuildHandler Handler, Guild Guild) BeginDonation(Action? items = null) {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        GuildHandler handler = BeginGuild(items);
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { guildDonateMeso = (int) Donation });
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry>()));
        Guild guild;
        using (GameStorage.Request db = test.Storage.Context()) {
            guild = db.CreateGuild("g" + Guid.NewGuid().ToString("N")[..8], test.CharacterId) ?? throw new InvalidOperationException("guild row not created");
        }
        var info = new PlayerInfo(new CharacterInfo(session.AccountId, session.CharacterId, "Self", "", "", Gender.Male, Job.Newbie, 20), "",
            new AchievementInfo(), []);
        guild.Members[session.CharacterId] = new GuildMember { GuildId = guild.Id, Info = info, Rank = 0, JoinTime = 1000 };
        var property = (GuildTable.Property) RuntimeHelpers.GetUninitializedObject(typeof(GuildTable.Property));
        typeof(GuildManager).GetProperty("Properties", any)!.SetValue(session.Guild, property with { Level = 1, DonateMax = 3 });
        typeof(GuildManager).GetProperty("Guild", any)!.SetValue(session.Guild, guild);
        return (handler, guild);
    }

    private void Donate(GuildHandler handler, int count = 1) => handler.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte(113);
        writer.WriteInt(count);
    }));

    // The World's store of a donation (GuildManager.Donate): the fund and the member's count with the row of the mesos. The
    // channel's own copy of the member learns nothing of it.
    private bool Fund(Guild guild, long mesos, int count = 1) {
        guild.Funds += (int) mesos;
        GuildMember member = guild.Members[test.CharacterId];
        int before = member.DailyDonationCount;
        member.DailyDonationCount += count;
        using GameStorage.Request db = test.Storage.Context();
        bool saved = db.SaveGuild(guild, store => store.CountPendingDonation(test.CharacterId, mesos, count));
        member.DailyDonationCount = before;
        if (!saved) {
            guild.Funds -= (int) mesos;
        }
        return saved;
    }

    private int StoredFund(Guild guild) {
        using var context = new Ms2Context(test.Options);
        return context.Guild.AsNoTracking().Single(row => row.Id == guild.Id).Funds;
    }

    [Test]
    public void ADonation_IsStoredBeforeTheWorldIsAsked_AndGivenBackWhenItRefuses([Values("stored", "mark", "commit")] string at) {
        (GuildHandler handler, _) = BeginDonation();
        long whenAsked = -1;
        test.World.GuildWorld = _ => {
            whenAsked = test.StoredMeso();
            return new GuildResponse { Error = (int) GuildError.s_guild_err_unknown };
        };
        Refuse(at);

        Donate(handler);
        faults.Statement = null;

        Assert.That(whenAsked, Is.EqualTo(at == "stored" ? 5000 - Donation : -1), "mesos that are not stored raise no fund");
        Assert.That((session.Currency.Meso, test.StoredMeso()), Is.EqualTo((5000L, 5000L)));
    }

    // The World's answer never comes: a fund it raised is paid for, else the mesos come back, once. Before, they were gone
    // in both cases.
    [Test]
    public void ADonationWithoutAnAnswer_IsTheFundsOrComesBack([Values] bool raised, [Values(StatusCode.DeadlineExceeded, StatusCode.Unavailable)] StatusCode how) {
        (GuildHandler handler, Guild guild) = BeginDonation();
        test.World.GuildWorld = request => {
            Assert.That(!raised || Fund(guild, request.Donate.Fund), Is.True);
            throw new RpcException(new Status(how, "no answer"));
        };

        Donate(handler);

        if (how == StatusCode.DeadlineExceeded) {
            Assert.That((session.Currency.Meso, test.StoredMeso()), Is.EqualTo((5000 - Donation, 5000 - Donation)), "taken while the answer is open");
        }
        for (int i = 0; i < 2; i++) {
            ReadAgain();
            Assert.That(Maple2.Server.Game.Util.GuildPrice.GiveBack(session, kind: PendingItemKind.GuildDonation), Is.True);
        }
        long left = raised ? 5000 - Donation : 5000;
        Assert.That((session.Currency.Meso, test.StoredMeso()), Is.EqualTo((left, left)));
        Assert.That(Fund(guild, Donation), Is.False, "a late store of the World finds no mesos");
        Assert.That(StoredFund(guild), Is.EqualTo(raised ? Donation : 0));
    }

    // A donation of two is worth 440 exp, 6 guild coins and 2 of the quest's donations. The donor stands in a field.
    private Quest BeginReward() {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        test.Register(TestGameSession.Metadata(Constant.GuildCoinId));
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry> { [ExpType.guildUserExp] = new(1, 1f) }));
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>> {
            [1] = Enumerable.Range(1, 99).ToDictionary(level => level, level => level * 10L),
        }, Enumerable.Range(1, 99).ToDictionary(level => level, _ => 1_000_000L)));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        typeof(GuildManager).GetProperty("Properties", any)!.SetValue(session.Guild, session.Guild.Properties with { DonatePlayerExpRate = 1.1f, DonateCoin = 3 });
        Quest quest = test.StartQuest(TestGameSession.QuestData(91000001) with {
            Conditions = [new ConditionMetadata(ConditionType.guild_donate, 5, null, null)],
        });
        test.EnterMap(TestGameSession.Map(2000001));
        test.TakeSent();
        return quest;
    }

    private long StoredExp() {
        using var context = new Ms2Context(test.Options);
        return context.Character.AsNoTracking().Single(row => row.Id == test.CharacterId).Experience.Exp;
    }

    // What the donor has of the reward: exp, guild coins (each also as stored) and the quest's count.
    private (long, long, int, int, int) Rewarded(long exp, Quest quest) => (session.Player.Value.Character.Exp - exp, StoredExp() - exp,
        BagCount(Constant.GuildCoinId), StoredCount(Constant.GuildCoinId) + test.Mailed(Constant.GuildCoinId), quest.Conditions[0].Counter);

    // The World counted the donation, but its answer never comes: the donor gets the exp, the guild coins and the quest's
    // count once, and sees the day's count as it is stored. Before, the donor got nothing.
    [Test]
    public void ADonationCountedWithoutAnAnswer_RewardsTheDonorOnce([Values(StatusCode.DeadlineExceeded, StatusCode.Unavailable)] StatusCode how) {
        (GuildHandler handler, Guild guild) = BeginDonation();
        Quest quest = BeginReward();
        long exp = StoredExp();
        test.World.GuildWorld = request => {
            Assert.That(Fund(guild, request.Donate.Fund, request.Donate.Count), Is.True);
            throw new RpcException(new Status(how, "no answer"));
        };

        Donate(handler, 2);

        for (int i = 0; i < 2; i++) {
            ReadAgain();
            Assert.That(Maple2.Server.Game.Util.GuildPrice.GiveBack(session, kind: PendingItemKind.GuildDonation), Is.True);
        }
        Assert.Multiple(() => {
            Assert.That((session.Currency.Meso, test.StoredMeso()), Is.EqualTo((5000 - 2 * Donation, 5000 - 2 * Donation)));
            Assert.That(Rewarded(exp, quest), Is.EqualTo((440L, 440L, 6, 6, 2)));
            Assert.That(guild.Members[test.CharacterId].DailyDonationCount, Is.EqualTo(2));
            Assert.That(StoredFund(guild), Is.EqualTo(2 * Donation));
        });
    }

    // The World answered, but the reward's own store is refused: nothing of it is given, and the next try gives it once.
    [Test]
    public void ADonationsRewardNotStored_IsTriedAgain([Values("mark", "commit", "answer lost")] string at) {
        (GuildHandler handler, Guild guild) = BeginDonation();
        Quest quest = BeginReward();
        long exp = StoredExp();
        test.World.GuildWorld = request => {
            Assert.That(Fund(guild, request.Donate.Fund, request.Donate.Count), Is.True);
            if (at == "answer lost") {
                FailCommit(stored: true);
            } else {
                Refuse(at);
            }
            return new GuildResponse { DonationCount = 2, DonationTime = 123456 };
        };

        Donate(handler, 2);
        faults.Statement = null;

        Assert.That(Rewarded(exp, quest), Is.EqualTo(at == "answer lost" ? (440L, 440L, 6, 6, 2) : (0L, 0L, 0, 0, 0)));
        for (int i = 0; i < 2; i++) {
            Assert.That(Maple2.Server.Game.Util.GuildPrice.GiveBack(session, kind: PendingItemKind.GuildDonation), Is.True);
            ReadAgain();
        }
        Assert.That(Rewarded(exp, quest), Is.EqualTo((440L, 440L, 6, 6, 2)));
        Assert.That((session.Currency.Meso, test.StoredMeso()), Is.EqualTo((5000 - 2 * Donation, 5000 - 2 * Donation)));
    }

    // The master of a stored guild, with two rename tickets, in a field.
    private (ItemUseHandler Handler, Guild Guild, Item Tickets) BeginRename() {
        Item tickets = null!;
        (_, Guild guild) = BeginDonation(() => tickets = test.Store(TestGameSession.Metadata(Ticket,
            function: new ItemMetadataFunction(ItemFunction.ChangeGuildName, "ChangeGuildName", "", false), type: 2), amount: 2));
        test.EnterMap(TestGameSession.Map(2000001));
        test.TakeSent();
        var words = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        return (new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = new BanWordStorage(words) }, guild, tickets);
    }

    private void UseTicket(ItemUseHandler handler, Item tickets, string name) => handler.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteLong(tickets.Uid);
        writer.WriteUnicodeString(name);
    }));

    // The World's store of a rename (GuildManager.Rename): the name with the row of its ticket.
    private bool Name(Guild guild, string name) {
        string old = guild.Name;
        guild.Name = name;
        using GameStorage.Request db = test.Storage.Context();
        bool saved = db.SaveGuild(guild, store => store.TakePendingItemResult(test.CharacterId, PendingItemKind.GuildRename));
        guild.Name = old;
        return saved;
    }

    private string StoredName(Guild guild) {
        using var context = new Ms2Context(test.Options);
        return context.Guild.AsNoTracking().Single(row => row.Id == guild.Id).Name;
    }

    private static string NewName() => "r" + Guid.NewGuid().ToString("N")[..8];

    // The World's answer never comes: the ticket stays used for a renamed guild, else it comes back, once. Before, a call
    // that failed kept the ticket of a renamed guild, and one that ran out used it for nothing.
    [Test]
    public void ARenameWithoutAnAnswer_UsesTheTicketOrGivesItBack([Values] bool renamed, [Values(StatusCode.DeadlineExceeded, StatusCode.Unavailable)] StatusCode how) {
        (ItemUseHandler handler, Guild guild, Item tickets) = BeginRename();
        string old = guild.Name, name = NewName();
        test.World.GuildWorld = request => {
            Assert.That(!renamed || Name(guild, request.Rename.Name), Is.True);
            throw new RpcException(new Status(how, "no answer"));
        };

        UseTicket(handler, tickets, name);

        for (int i = 0; i < 2; i++) {
            ReadAgain();
            Assert.That(Maple2.Server.Game.Util.GuildTicket.GiveBack(session), Is.True);
        }
        int left = renamed ? 1 : 2;
        Assert.That((BagCount(Ticket), StoredCount(Ticket), test.Mailed(Ticket)), Is.EqualTo((left, left, 0)));
        Assert.That(Name(guild, NewName()), Is.False, "a late store of the World finds no ticket");
        Assert.That(StoredName(guild), Is.EqualTo(renamed ? name : old));
    }

    // The ticket's use is stored before the World is asked: one that is not stored renames nothing.
    [Test]
    public void ARenameTicket_IsStoredUsedBeforeTheWorldIsAsked([Values("stored", "mark", "commit")] string at) {
        (ItemUseHandler handler, Guild guild, Item tickets) = BeginRename();
        string old = guild.Name, name = NewName();
        int whenAsked = -1;
        test.World.GuildWorld = request => {
            whenAsked = StoredCount(Ticket);
            Assert.That(Name(guild, request.Rename.Name), Is.True);
            return new GuildResponse();
        };
        Refuse(at);

        UseTicket(handler, tickets, name);
        faults.Statement = null;

        bool stored = at == "stored";
        int left = stored ? 1 : 2;
        Assert.That(whenAsked, Is.EqualTo(stored ? 1 : -1));
        Assert.That((BagCount(Ticket), StoredCount(Ticket)), Is.EqualTo((left, left)));
        Assert.That(StoredName(guild), Is.EqualTo(stored ? name : old));
    }

    // The World refuses, and the ticket's way back is not stored: the next try brings it, once.
    [Test]
    public void ARenameTicketNotGivenBack_IsTriedAgain([Values("commit refused", "answer lost")] string how) {
        (ItemUseHandler handler, _, Item tickets) = BeginRename();
        test.World.GuildWorld = _ => {
            FailCommit(stored: how == "answer lost");
            return new GuildResponse { Error = (int) GuildError.s_guild_err_name_exist };
        };

        UseTicket(handler, tickets, NewName());

        int now = how == "answer lost" ? 2 : 1;
        Assert.That((BagCount(Ticket), StoredCount(Ticket)), Is.EqualTo((now, now)));
        for (int i = 0; i < 2; i++) {
            Assert.That(Maple2.Server.Game.Util.GuildTicket.GiveBack(session), Is.True);
        }
        Assert.That((BagCount(Ticket), StoredCount(Ticket), test.Mailed(Ticket)), Is.EqualTo((2, 2, 0)));
    }

    // A donation still open is settled before the next one, and a late store of it does not use up another amount.
    [Test]
    public void ADonationWithoutAnAnswer_IsSettledBeforeTheNext() {
        (GuildHandler handler, Guild guild) = BeginDonation();
        test.World.GuildWorld = _ => throw new RpcException(new Status(StatusCode.DeadlineExceeded, "no answer"));
        Donate(handler);

        bool late = true;
        test.World.GuildWorld = request => {
            late = Fund(guild, Donation);
            Assert.That(Fund(guild, request.Donate.Fund), Is.True);
            return new GuildResponse { DonationCount = request.Donate.Count, DonationTime = 123456 };
        };
        Donate(handler, 2);

        Assert.That(late, Is.False);
        Assert.That((session.Currency.Meso, test.StoredMeso(), (long) StoredFund(guild)), Is.EqualTo((5000 - 2 * Donation, 5000 - 2 * Donation, 2 * Donation)));
    }

    [Test]
    public void ADonationNotGivenBack_IsTriedAgain([Values("commit refused", "answer lost")] string how) {
        (GuildHandler handler, Guild guild) = BeginDonation();
        test.World.GuildWorld = _ => {
            FailCommit(stored: how == "answer lost");
            return new GuildResponse { Error = (int) GuildError.s_guild_err_unknown };
        };

        Donate(handler);

        long now = how == "answer lost" ? 5000 : 5000 - Donation;
        Assert.That((session.Currency.Meso, test.StoredMeso()), Is.EqualTo((now, now)));
        for (int i = 0; i < 2; i++) {
            Assert.That(Maple2.Server.Game.Util.GuildPrice.GiveBack(session, kind: PendingItemKind.GuildDonation), Is.True);
        }
        Assert.That((session.Currency.Meso, test.StoredMeso()), Is.EqualTo((5000L, 5000L)));
        Assert.That(StoredFund(guild), Is.Zero);
    }

    // Logged in with 5000 mesos and no guild. items: stores what the bag holds at the login.
    private GuildHandler BeginGuild(Action? items = null) {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Begin();
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with {
            GuildCreatePrice = (int) CreatePrice, GuildCreateMinLevel = 10, GuildNameLengthMin = 2, GuildNameLengthMax = 12,
        });
        items?.Invoke();
        Start();
        var guild = (GuildManager) RuntimeHelpers.GetUninitializedObject(typeof(GuildManager));
        typeof(GuildManager).GetField("session", any)!.SetValue(guild, session);
        typeof(GuildManager).GetField("tokenSource", any)!.SetValue(guild, new CancellationTokenSource());
        typeof(GuildManager).GetField("logger", any)!.SetValue(guild, Log.Logger);
        session.Guild = guild;
        session.Player.Value.Character.Level = 20;
        session.Currency.Meso = 5000;
        SaveAll();
        return new GuildHandler {
            World = test.World,
            TableMetadata = test.TableMetadata,
            BanWordStorage = new BanWordStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options)),
            ServerTableMetadata = test.ServerTableMetadata,
        };
    }

    private void Create(GuildHandler handler) => handler.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte(1);
        writer.WriteUnicodeString("Founders");
    }));

    // A session whose timed save can run.
    private void Saving() {
        test.EnterMap(TestGameSession.Map(2000023));
        test.SavingConfig(session);
        typeof(GameSession).GetField("preMigrationSaved", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, false);
        test.TakeSent();
    }

    private int StoredPrestige() {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetAccount(session.AccountId)!.PrestigeLevel;
    }

    [Test]
    public void APrestigeLevelNotStored_HasItsItemWaitForTheSaveOfTheLevel([Values("mark", "commit")] string at) {
        Begin(LevelItem);
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        Start();
        Saving();
        int level = session.Exp.PrestigeLevel;
        Refuse(at);

        session.Exp.PrestigeLevelUp();
        faults.Statement = null;

        Assert.Multiple(() => {
            Assert.That((session.Exp.PrestigeLevel, StoredPrestige()), Is.EqualTo((level + 1, level)));
            Assert.That((BagCount(LevelItem), StoredCount(LevelItem), test.Mailed(LevelItem)), Is.EqualTo((0, 0, 0)), "nothing of a level that is not stored");
        });

        Assert.That(session.SessionSave(), Is.True);
        session.SessionSave();

        Assert.Multiple(() => {
            Assert.That(StoredPrestige(), Is.EqualTo(level + 1));
            Assert.That((StoredCount(LevelItem), test.Mailed(LevelItem)), Is.EqualTo((0, 1)));
        });
    }

    // The save that stores the level fails at its commit: its item's mail is not there without it. Before, the mail was a
    // store of its own ahead of the save.
    [Test]
    public void AnItemThatWaitsForASave_IsStoredWithIt() {
        Begin(LevelItem);
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        Start();
        Saving();
        int level = session.Exp.PrestigeLevel;
        Refuse("mark");
        session.Exp.PrestigeLevelUp();
        faults.Statement = null;
        int commits = 0;
        (int, int) between = default;
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after) {
                return;
            }
            if (++commits == 1) {
                throw new InvalidOperationException("the test stopped this commit");
            }
            if (commits == 2) { // the save's second try, about to commit
                between = (StoredPrestige(), test.Mailed(LevelItem));
            }
        };

        Assert.That(session.SessionSave(), Is.True);
        DatabaseRequest<Ms2Context>.CommitFault = null;

        Assert.Multiple(() => {
            Assert.That(between, Is.EqualTo((level, 0)), "neither before the save is kept");
            Assert.That((StoredPrestige(), test.Mailed(LevelItem)), Is.EqualTo((level + 1, 1)), "both with it");
        });
    }

    [Test]
    public void AHairPutBackThatIsNotStored_HasItsCouponWaitForTheSaveOfTheHair([Values("mark", "commit")] string at) {
        const int hair = 10200002;
        Begin(Coupon);
        Item worn = test.Store(TestGameSession.Metadata(hair, EquipSlot.HR), 1, ItemGroup.Outfit, EquipSlot.HR);
        Start();
        Saving();
        session.Beauty = new BeautyManager(session);
        session.Beauty.SavePreviousHair(worn);
        var fee = new BeautyShopCostMetadata(ShopCurrencyType.Meso, 300, string.Empty, 0);
        session.BeautyShop = new BeautyShop(new BeautyShopMetadata(508, BeautyShopCategory.Hair, 0, fee, fee, true, false, Coupon, 0,
            ItemTag.None, [], []), []) {
            Type = BeautyShopType.Random,
        };
        if (at == "commit") {
            // The copy of the hair is a row of its own; the coupon's store is stopped at its commit.
            test.FailSave = context => {
                if (TestGameSession.NewItem(Coupon)(context)) {
                    FailCommit(stored: false);
                }
                return false;
            };
        } else {
            test.FailSave = TestGameSession.NewItem(Coupon);
        }

        new BeautyHandler {
            ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata, NpcMetadata = null!,
            ServerTableMetadata = test.ServerTableMetadata,
        }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteByte(0);
        }));
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That((BagCount(Coupon), StoredCount(Coupon), test.Mailed(Coupon)), Is.EqualTo((0, 0, 0)), "nothing for a hair that is not stored");
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(Convert.ToHexString(BeautyPacket.RandomHairResult(Coupon, true).ToArray())));
        });

        Assert.That(session.SessionSave(), Is.True);
        session.SessionSave();

        using var context = new Ms2Context(test.Options);
        long wornNow = session.Item.Equips.Get(EquipSlot.HR)!.Uid;
        Assert.Multiple(() => {
            Assert.That(context.Item.AsNoTracking().Single(row => row.Id == wornNow).Slot, Is.EqualTo((short) EquipSlot.HR), "the hair is stored worn");
            Assert.That((StoredCount(Coupon), test.Mailed(Coupon)), Is.EqualTo((0, 1)));
        });
    }
}
