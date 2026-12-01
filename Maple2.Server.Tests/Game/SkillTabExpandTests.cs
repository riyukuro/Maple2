using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Tools.Extensions;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// SkillManager.ExpandSkillTabs: one more tab in the skill book, paid with a skill tab coupon when asked for and owned,
// otherwise with the price in merets (SkillBookTreeAddTabFeeMerat, KR 990; uiskillbookautodistributedialog.cpp:1091-1115).
// Free while a paid tab has no stored row, refused at the cap (Constant.MaxSkillTabCount). Every request is answered:
// mode 4 when the tab is added, else Job 10 with the stored tree (the window waits for one of them).
public class SkillTabExpandTests {
    private const int Price = 990;
    private TestGameSession test = null!;
    private GameSession session = null!;

    private void Start(int tabs, int maxTabs, ItemMetadata? coupon = null, int coupons = 1) {
        test = new TestGameSession();
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { SkillBookTreeAddTabFeeMerat = Price });
        if (coupon != null) {
            test.Store(coupon, coupons);
        }
        test.Start();
        session = test.Session;
        test.EnterMap(TestGameSession.Map(2000001));
        var book = new SkillBook { MaxSkillTabs = maxTabs };
        for (int i = 0; i < tabs; i++) {
            book.SkillTabs.Add(new SkillTab($"tab{i}") { Id = i + 1 });
        }
        test.SetTable(new JobTable(new System.Collections.Generic.Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Newbie] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new System.Collections.Generic.Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [], [SkillRank.Awakening] = [],
            }, []),
        }));
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill))!.SetValue(session.Config, new SkillManager(session, book));
        session.Currency.Meret = 5000;
        test.TakeSent();
    }

    private int Max => session.Config.Skill.SkillBook.MaxSkillTabs;

    // A book with a tab that has no stored row (paid for, its row never made): nothing is taken and the client gets
    // its mode 4 answer with the book as it is, which it waits for (uiskillbookautodistributedialog.cpp:1116, :2019).
    // Before, nothing was sent and the window stayed waiting.
    [Test]
    public void AnOpenTabCostsNothingAndIsAnswered() {
        Start(tabs: 1, maxTabs: 2);

        Assert.Multiple(() => {
            Assert.That(session.Config.Skill.ExpandSkillTabs(), Is.True);
            Assert.That(Max, Is.EqualTo(2));
            Assert.That(session.Currency.Meret, Is.EqualTo(5000));
            Assert.That(test.TakeSent().Select(packet => (TestGameSession.Op(packet), packet[2], System.BitConverter.ToInt32(packet, 3))),
                Is.EqualTo(new[] { (SendOp.SkillBookTree, (byte) 4, 2) }));
        });
    }

    // What the request was answered with: mode 4 and its tab count, or the Job mode; notices are left out.
    private List<string> Answers() => test.TakeSent()
        .Where(packet => TestGameSession.Op(packet) != SendOp.Notice && TestGameSession.Op(packet) != SendOp.Meret)
        .Select(packet => TestGameSession.Op(packet) switch {
            SendOp.SkillBookTree => $"tree {packet[2]} {System.BitConverter.ToInt32(packet, 3)}",
            SendOp.Job => $"job {packet[6]}",
            SendOp op => op.ToString(),
        }).ToList();

    private ItemMetadata Coupon() {
        ItemMetadata metadata = TestGameSession.Metadata(20000077);
        return metadata with { Property = metadata.Property with { Tag = ItemTag.SkillBookTreeAddTabCoupon } };
    }

    [Test]
    public void TheMeretPriceIsTakenAndATabAdded() {
        Start(tabs: 1, maxTabs: 1);

        Assert.Multiple(() => {
            Assert.That(session.Config.Skill.ExpandSkillTabs(), Is.True);
            Assert.That(Max, Is.EqualTo(2));
            Assert.That(session.Currency.Meret, Is.EqualTo(5000 - Price));
            Assert.That(Answers(), Is.EqualTo(new[] { "tree 4 2" }));
        });
    }

    // Exactly the price: all of it is taken and the tab added.
    [Test]
    public void TheExactPricePays() {
        Start(tabs: 1, maxTabs: 1);
        session.Currency.Meret = Price;
        test.TakeSent();

        Assert.Multiple(() => {
            Assert.That(session.Config.Skill.ExpandSkillTabs(), Is.True);
            Assert.That(Max, Is.EqualTo(2));
            Assert.That(session.Currency.Meret, Is.EqualTo(0));
            Assert.That(Answers(), Is.EqualTo(new[] { "tree 4 2" }));
        });
    }

    // One meret short (with the coupon box ticked and no coupon held too): nothing is taken or added, the lack notice
    // is sent and the window gets its Job 10 answer. Before, it got nothing and waited.
    [TestCase(false)]
    [TestCase(true)]
    public void OneMeretShortTakesNothing(bool couponTicked) {
        Start(tabs: 1, maxTabs: 1);
        session.Currency.Meret = Price - 1;
        test.TakeSent();

        Assert.Multiple(() => {
            Assert.That(session.Config.Skill.ExpandSkillTabs(couponTicked), Is.False);
            Assert.That(Max, Is.EqualTo(1));
            Assert.That(session.Currency.Meret, Is.EqualTo(Price - 1));
            Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.Notice, SendOp.Job }));
        });
    }

    // At the cap of three tabs: nothing is taken, the coupon is kept, the Job 10 answer is sent.
    [Test]
    public void AtTheCapNothingIsTaken() {
        Start(tabs: Constant.MaxSkillTabCount, maxTabs: Constant.MaxSkillTabCount, Coupon());

        Assert.Multiple(() => {
            Assert.That(session.Config.Skill.ExpandSkillTabs(useCoupon: true), Is.False);
            Assert.That(Max, Is.EqualTo(Constant.MaxSkillTabCount));
            Assert.That(session.Currency.Meret, Is.EqualTo(5000));
            Assert.That(session.Item.Inventory.Find(ItemTag.SkillBookTreeAddTabCoupon).Sum(item => item.Amount), Is.EqualTo(1));
            Assert.That(Answers(), Is.EqualTo(new[] { "job 10" }));
        });
    }

    // A coupon is used only when asked for and owned: one is taken instead of the merets.
    [Test]
    public void ACouponPaysWhenAskedForAndOwned() {
        Start(tabs: 1, maxTabs: 1, Coupon(), coupons: 2);

        Assert.Multiple(() => {
            Assert.That(session.Config.Skill.ExpandSkillTabs(useCoupon: true), Is.True);
            Assert.That(Max, Is.EqualTo(2));
            Assert.That(session.Currency.Meret, Is.EqualTo(5000));
            Assert.That(session.Item.Inventory.Find(ItemTag.SkillBookTreeAddTabCoupon).Sum(item => item.Amount), Is.EqualTo(1));
            Assert.That(Answers(), Does.Contain("tree 4 2"));
        });
    }

    // A coupon held but the box not ticked: the merets pay and the coupon is kept.
    [Test]
    public void AnUntickedCouponIsKept() {
        Start(tabs: 1, maxTabs: 1, Coupon());

        Assert.Multiple(() => {
            Assert.That(session.Config.Skill.ExpandSkillTabs(useCoupon: false), Is.True);
            Assert.That(session.Currency.Meret, Is.EqualTo(5000 - Price));
            Assert.That(session.Item.Inventory.Find(ItemTag.SkillBookTreeAddTabCoupon).Sum(item => item.Amount), Is.EqualTo(1));
        });
    }

    // The client's save of the paid tab (AddPaidTab, uiskillbookautodistributedialog.cpp:715) whose row the database
    // refuses: the tab is not stored and the stored tabs are sent (mode 0); the paid room stays and costs nothing
    // again: the next request gets mode 4 with no charge, and the next save stores the tab. The price is taken once.
    [Test]
    public void APaidTabWhoseRowFailsIsKeptPaid() {
        Start(tabs: 1, maxTabs: 1);
        // What the save's tree check reads (the extra skill points).
        var any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ConfigManager).GetField("session", any)!.SetValue(session.Config, session);
        typeof(ConfigManager).GetField("skillPoints", any)!.SetValue(session.Config, new SkillPoint());
        Assert.That(session.Config.Skill.ExpandSkillTabs(), Is.True);
        test.TakeSent();

        var handler = new SkillBookHandler { BanWordStorage = null! };
        void Save() => handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteLong(1);
            writer.WriteLong(50);
            writer.WriteInt(0);
            writer.WriteInt(2);
            writer.WriteClass<SkillTab>(new SkillTab("tab0") { Id = 1 });
            writer.WriteClass<SkillTab>(new SkillTab("tab1") { Id = 50 });
        }));

        test.FailSave = _ => true;
        Save();
        test.FailSave = null;
        Assert.Multiple(() => {
            Assert.That(session.Config.Skill.SkillBook.SkillTabs.Select(tab => tab.Id), Is.EqualTo(new[] { 1L }));
            Assert.That(Answers(), Is.EqualTo(new[] { "tree 0 2" }));
            Assert.That(Max, Is.EqualTo(2));
            Assert.That(session.Currency.Meret, Is.EqualTo(5000 - Price));
        });

        Assert.That(session.Config.Skill.ExpandSkillTabs(), Is.True);
        Assert.Multiple(() => {
            Assert.That(Answers(), Is.EqualTo(new[] { "tree 4 2" }));
            Assert.That(Max, Is.EqualTo(2));
            Assert.That(session.Currency.Meret, Is.EqualTo(5000 - Price));
        });

        Save();
        Assert.Multiple(() => {
            Assert.That(session.Config.Skill.SkillBook.SkillTabs.Select(tab => tab.Id), Is.EqualTo(new[] { 1L, 50L }));
            Assert.That(Answers(), Is.EqualTo(new[] { "tree 1 1" }));
            Assert.That(session.Currency.Meret, Is.EqualTo(5000 - Price));
        });
    }

    // The stored rows: the account's merets, the config row's tab count, and a coupon row's amount (owner 0: given up).
    private long StoredMeret() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Account.AsNoTracking().Single(account => account.Id == test.AccountId).Currency.Meret;
    }

    private int StoredMax() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.CharacterConfig.AsNoTracking().Single(config => config.CharacterId == test.CharacterId).SkillBook!.MaxSkillTabs;
    }

    private int StoredCoupons() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Item.AsNoTracking().Where(item => item.OwnerId == test.CharacterId && item.ItemId == 20000077).Sum(item => item.Amount);
    }

    // The merets and the new tab count are stored together at the purchase (TrySavePurchase), not left to the next
    // session save: a purchase save of anything else stored the wallet with the price taken while the tab count was
    // in memory only, and a crash then kept the price and lost the tab.
    [Test]
    public void TheMeretPriceAndTheTabAreStoredTogether() {
        Start(tabs: 1, maxTabs: 1);

        Assert.That(session.Config.Skill.ExpandSkillTabs(), Is.True);
        Assert.Multiple(() => {
            Assert.That(StoredMeret(), Is.EqualTo(5000 - Price));
            Assert.That(StoredMax(), Is.EqualTo(2));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A purchase the database refuses: the merets are given back, the book keeps its tab count, nothing is stored, and
    // the window gets its Job 10 answer (mode 4 would add a tab).
    [Test]
    public void ARefusedStoreTakesNoMerets() {
        Start(tabs: 1, maxTabs: 1);
        test.FailSave = _ => true;

        bool expanded = session.Config.Skill.ExpandSkillTabs();
        test.FailSave = null;
        Assert.Multiple(() => {
            Assert.That(expanded, Is.False);
            Assert.That(Max, Is.EqualTo(1));
            Assert.That(session.Currency.Meret, Is.EqualTo(5000));
            Assert.That(StoredMax(), Is.EqualTo(1));
            Assert.That(Answers(), Is.EqualTo(new[] { "job 10" }));
        });
    }

    // The coupon's row and the tab count are stored together too; a refused store keeps the coupon.
    [TestCase(false)]
    [TestCase(true)]
    public void TheCouponAndTheTabAreStoredTogether(bool refused) {
        Start(tabs: 1, maxTabs: 1, Coupon(), coupons: 2);
        if (refused) {
            test.FailSave = _ => true;
        }

        bool expanded = session.Config.Skill.ExpandSkillTabs(useCoupon: true);
        test.FailSave = null;
        Assert.Multiple(() => {
            Assert.That(expanded, Is.EqualTo(!refused));
            Assert.That(Max, Is.EqualTo(refused ? 1 : 2));
            Assert.That(StoredMax(), Is.EqualTo(refused ? 1 : 2));
            Assert.That(session.Item.Inventory.Find(ItemTag.SkillBookTreeAddTabCoupon).Sum(item => item.Amount), Is.EqualTo(refused ? 2 : 1));
            Assert.That(StoredCoupons(), Is.EqualTo(refused ? 2 : 1));
            Assert.That(session.Currency.Meret, Is.EqualTo(5000));
            Assert.That(Answers().Where(answer => answer != nameof(SendOp.ItemInventory)), Is.EqualTo(new[] { refused ? "job 10" : "tree 4 2" }));
        });
    }

    // A request sent again before the paid tab's save (a retry, two in flight): the second finds the paid room free and
    // is answered with no charge, so the price is taken once.
    [Test]
    public void ASecondRequestBeforeTheSaveIsNotChargedAgain() {
        Start(tabs: 1, maxTabs: 1);

        Assert.Multiple(() => {
            Assert.That(session.Config.Skill.ExpandSkillTabs(), Is.True);
            Assert.That(session.Config.Skill.ExpandSkillTabs(), Is.True);
            Assert.That(Max, Is.EqualTo(2));
            Assert.That(session.Currency.Meret, Is.EqualTo(5000 - Price));
            Assert.That(StoredMeret(), Is.EqualTo(5000 - Price));
            Assert.That(Answers(), Is.EqualTo(new[] { "tree 4 2", "tree 4 2" }));
        });
    }
}
