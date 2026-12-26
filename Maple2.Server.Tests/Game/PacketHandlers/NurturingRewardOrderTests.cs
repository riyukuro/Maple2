using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// FunctionCube 0x002E mode 5 on a nest: the drop of a feeding (rewardItemByFeeding) or of a play (the feed item) is
// made before the feed is taken and before the play counts. A drop the server cannot make (an item it has no data
// for) refuses the use whole: the owner keeps the feed, and a visitor's play neither counts for nurturing_play nor
// is left unrecorded with the trophy counted (a repeat would count again).
public class NurturingRewardOrderTests {
    private const int CubeId = 50800010;
    private const int TermId = 153;
    private const string Tag = "NurturingGhostCats";
    private const int FeedItem = 30001433;
    private const int FeedReward = 30001500;
    private const int PlayTrophy = 92000095;
    private const int StageGift = 30001600;
    private const int MailGift = 30001135;

    private TestGameSession test = null!;

    // The session stands in a home next to a nest; `visitor` makes the home another account's. The feed item is in
    // the bag when `withFeed`; `registered` lists the items the server has data for.
    // `mailGift` is the visitor's rewardItemByFeeding (the owner's mail); `stageExp` is the stored growth, so the owner's
    // use of a grown nest takes the stage gift.
    private (GameSession Session, FieldFunctionInteract Nest) Start(bool visitor, bool withFeed, params int[] registered) =>
        Start(visitor, withFeed, mailGift: 0, stageExp: 0, registered);

    private (GameSession Session, FieldFunctionInteract Nest) Start(bool visitor, bool withFeed, int mailGift, long stageExp, params int[] registered) {
        test = new TestGameSession();
        if (withFeed) {
            test.Store(TestGameSession.Metadata(FeedItem));
        }
        test.AddAchievement(TestGameSession.Trophy(PlayTrophy, ConditionType.nurturing_play, [1, 2], codeRange: (0, int.MaxValue)));
        GameSession session = test.Start();
        test.Register(registered.Select(id => TestGameSession.Metadata(id)).ToArray());
        Plot plot = test.EnterHome();
        long ownerId = visitor ? test.AccountId + 1000 : test.AccountId;
        plot.OwnerId = ownerId;
        test.SetServerTable(new ConstantsTable(MasteryObjectInteractionDistance: 300, NurturingQuestTag: Tag));
        if (ClientVersion.IsGms2) {
            // The global client asks for a running game event of the tag, not for a term.
            test.AddEvent(1, GameEventType.QuestTag, new QuestTag(Tag));
        }
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        test.SetServerTable(new TermTagTable(new Dictionary<int, TermTagTable.Entry> {
            [TermId] = new(TermId, Tag, now - 3600, now + 3600),
        }));
        RewardItem rewardFeed = visitor ? (mailGift == 0 ? default : new RewardItem(mailGift, 1, 1)) : new RewardItem(FeedReward, 1, 1);
        var data = new FunctionCubeMetadata.NurturingData(new RewardItem(FeedItem, 1, 1), rewardFeed,
            [new FunctionCubeMetadata.NurturingData.Growth(100, 1, new RewardItem(StageGift, 1, 1))], Tag);
        var cube = new InteractCube(new Vector3B(0, 0, 0), new FunctionCubeMetadata(CubeId, 0, ConfigurableCubeType.None,
            InteractCubeState.Available, InteractCubeControlType.Nurturing, [], 0, data));
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.CreateNurturing(ownerId, data, CubeId), Is.Not.Null);
        }
        if (stageExp > 0) {
            // The grown pet's exp, written to its row (UpdateNurturing stores only a claimed stage).
            using var context = new Maple2.Database.Context.Ms2Context(test.Options);
            context.Nurturing.Single(row => row.AccountId == ownerId && row.InteractId == CubeId).Exp = stageExp;
            context.SaveChanges();
        }
        FieldFunctionInteract nest = test.AddFunctionCube(cube, plot);
        nest.Position = session.Player.Position;
        return (session, nest);
    }

    private void Use(GameSession session, FieldFunctionInteract nest) {
        var handler = new FunctionCubeHandler {
            FunctionCubeMetadataStorage = session.FunctionCubeMetadata,
            ServerTableMetadataStorage = test.ServerTableMetadata,
        };
        handler.Handle(session, TestGameSession.UseCube(nest.InteractCube.Id, 0));
    }

    private Nurturing Stored(long ownerId) {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetNurturing(ownerId, CubeId, new FunctionCubeMetadata.NurturingData(default, default, [new(100, 1, default)], Tag))!;
    }

    private long StoredExp(long ownerId) => Stored(ownerId).Exp;

    [TestCase(true, 0, TestName = "Feed_RewardMade_TakesTheFeed")]
    [TestCase(false, 1, TestName = "Feed_RewardNotMade_KeepsTheFeed")]
    public void Feed_TakesTheFeedOnlyWithItsDrop(bool rewardKnown, int feedLeft) {
        (GameSession session, FieldFunctionInteract nest) = rewardKnown ? Start(false, true, FeedReward) : Start(false, true);

        Use(session, nest);

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(FeedItem).Sum(item => item.Amount), Is.EqualTo(feedLeft));
            Assert.That(StoredExp(test.AccountId), Is.EqualTo(rewardKnown ? 10 : 0));
        });
        // The feed's row is stored taken with the growth, with no session save: a crash does not give it back.
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        Assert.That(context.Item.Where(row => row.ItemId == FeedItem && row.OwnerId == test.CharacterId).AsEnumerable().Sum(row => row.Amount),
            Is.EqualTo(feedLeft));
    }

    [TestCase(true, 1L, TestName = "Play_DropMade_Counts")]
    [TestCase(false, null, TestName = "Play_DropNotMade_NotCounted")]
    public void Play_CountsOnlyWithItsDrop(bool dropKnown, long? counted) {
        (GameSession session, FieldFunctionInteract nest) = dropKnown ? Start(true, false, FeedItem) : Start(true, false);

        Use(session, nest);

        Assert.That(test.TrophyCounter(PlayTrophy), Is.EqualTo(counted));
    }

    // The owner's use of a grown nest takes the stage gift: the stage counts as claimed only with its gift made. It was
    // counted before the make, so a gift the server cannot make left the placed nest (what the field sends) claimed.
    [TestCase(true, (short) 2, TestName = "StageGift_Made_StageClaimed")]
    [TestCase(false, (short) 1, TestName = "StageGift_NotMade_StageKept")]
    public void StageGift_ClaimedOnlyWithItsItem(bool giftKnown, short claimed) {
        (GameSession session, FieldFunctionInteract nest) = giftKnown
            ? Start(false, false, mailGift: 0, stageExp: 100, StageGift)
            : Start(false, false, mailGift: 0, stageExp: 100);

        Use(session, nest);

        Assert.Multiple(() => {
            Assert.That(nest.InteractCube.Nurturing!.ClaimedGiftForStage, Is.EqualTo(claimed));
            Assert.That(Stored(test.AccountId).ClaimedGiftForStage, Is.EqualTo(claimed));
        });
    }

    // The claimed stage cannot be stored: no gift is dropped and the stage stays unclaimed, in memory and stored. The
    // gift was dropped with the stage counted in memory only, so a crash or a reload took the gift again.
    [Test]
    public void StageGift_ClaimNotStored_NoGift() {
        (GameSession session, FieldFunctionInteract nest) = Start(false, false, mailGift: 0, stageExp: 100, StageGift);
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Modified
                                                                               && entry.Entity.GetType().Name == "Nurturing");
        try {
            Use(session, nest);
        } finally {
            test.FailSave = null;
        }

        var ground = (ConcurrentDictionary<int, FieldItem>) typeof(FieldManager)
            .GetField("fieldItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.Field)!;
        Assert.Multiple(() => {
            Assert.That(nest.InteractCube.Nurturing!.ClaimedGiftForStage, Is.EqualTo((short) 1));
            Assert.That(Stored(test.AccountId).ClaimedGiftForStage, Is.EqualTo((short) 1));
            Assert.That(ground.Values.Select(item => item.Value.Id), Has.No.Member(StageGift));
        });
    }

    private void UseWithRecordFailing(GameSession session, FieldFunctionInteract nest) {
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Added
                                                                               && entry.Entity.GetType().Name == "NurturingDaily");
        try {
            Use(session, nest);
        } finally {
            test.FailSave = null;
        }
    }

    private ICollection<FieldItem> Ground(GameSession session) => ((ConcurrentDictionary<int, FieldItem>) typeof(FieldManager)
        .GetField("fieldItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.Field)!).Values;

    // The feeding's record cannot be stored: the feed stays in the bag, the pet does not grow and nothing drops. The
    // feed was taken and the drop made with the growth and the day's count in memory only.
    [Test]
    public void Feed_RecordNotStored_ChangesNothing() {
        (GameSession session, FieldFunctionInteract nest) = Start(false, true, FeedReward);

        UseWithRecordFailing(session, nest);

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(FeedItem).Sum(item => item.Amount), Is.EqualTo(1));
            Assert.That((nest.InteractCube.Nurturing!.Exp, StoredExp(test.AccountId)), Is.EqualTo((0L, 0L)));
            Assert.That(Ground(session), Is.Empty);
        });
    }

    // A visitor's play whose record cannot be stored: it is not counted, nothing drops and the visitor may play again.
    [Test]
    public void Play_RecordNotStored_ChangesNothing() {
        (GameSession session, FieldFunctionInteract nest) = Start(true, false, FeedItem);

        UseWithRecordFailing(session, nest);

        Assert.Multiple(() => {
            Assert.That(test.TrophyCounter(PlayTrophy), Is.Null);
            Assert.That(nest.InteractCube.Nurturing!.PlayedBy, Is.Empty);
            Assert.That(nest.InteractCube.Nurturing!.Exp, Is.Zero);
            Assert.That(Ground(session), Is.Empty);
        });
    }

    // A nest is the pet of the owner of the plot it is placed in. The plot of the caller's own home number was read: a
    // nest on another plot of the map gave the pet of that plot's owner (here the caller, who has none), so nothing.
    [Test]
    public void Play_NestOfAnotherPlot_PlaysWithThatOwnersPet() {
        (GameSession session, FieldFunctionInteract nest) = Start(true, false, FeedItem);
        long ownerId = test.AccountId + 1000;
        Plot home = session.Field!.Plots.Values.Single();
        home.OwnerId = test.AccountId;
        var other = new Plot(home.Metadata) {
            Number = home.Number + 1,
            OwnerId = ownerId,
            MapId = home.MapId,
        };
        session.Field.Plots[other.Number] = other;
        FieldFunctionInteract placed = test.AddFunctionCube(nest.InteractCube, other);
        placed.Position = session.Player.Position;

        Use(session, placed);

        Assert.Multiple(() => {
            Assert.That(Stored(ownerId).PlayedBy, Is.EqualTo(new[] { test.AccountId }));
            Assert.That(test.TrophyCounter(PlayTrophy), Is.EqualTo(1L));
        });
    }

    // A locked feed is not used (the client uses only a feed it can use): the owner gets error 1, the feed and the pet
    // stay as they were.
    [Test]
    public void Feed_LockedFeed_NotUsed() {
        (GameSession session, FieldFunctionInteract nest) = Start(false, true, FeedReward);
        session.Item.Inventory.Find(FeedItem).Single().IsLocked = true;

        Use(session, nest);

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(FeedItem).Sum(item => item.Amount), Is.EqualTo(1));
            Assert.That(StoredExp(test.AccountId), Is.Zero);
            Assert.That(Ground(session), Is.Empty);
        });
    }

    // The feed's take cannot be stored: the pet does not grow, in memory or stored, and nothing drops. The feeding was
    // stored first and the take was a save of its own, so a failed take kept the feed with the growth stored.
    [Test]
    public void Feed_TakeNotStored_NoGrowth() {
        (GameSession session, FieldFunctionInteract nest) = Start(false, true, FeedReward);
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Modified
            && entry.Entity is Maple2.Database.Model.Item row && row.ItemId == FeedItem);
        try {
            Use(session, nest);
        } finally {
            test.FailSave = null;
        }

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(FeedItem).Sum(item => item.Amount), Is.EqualTo(1));
            Assert.That((nest.InteractCube.Nurturing!.Exp, StoredExp(test.AccountId)), Is.EqualTo((0L, 0L)));
            Assert.That(Ground(session), Is.Empty);
        });
    }

    // A visitor's play mails the owner the feeding gift; the mail is written only with its item. It was written first,
    // so a gift the server cannot make left the owner an empty mail.
    [TestCase(true, 1, TestName = "OwnerMail_GiftMade_Mailed")]
    [TestCase(false, 0, TestName = "OwnerMail_GiftNotMade_NoMail")]
    public void OwnerMail_OnlyWithItsGift(bool giftKnown, int mails) {
        (GameSession session, FieldFunctionInteract nest) = giftKnown
            ? Start(true, false, mailGift: MailGift, stageExp: 0, FeedItem, MailGift)
            : Start(true, false, mailGift: MailGift, stageExp: 0, FeedItem);

        Use(session, nest);

        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.GetAllMail(test.AccountId + 1000).Count, Is.EqualTo(mails));
    }

    // The World is told of the owner's mail, by the owner's account, and not waited for.
    [Test]
    public void OwnerMail_DoesNotWaitForAHungWorld() {
        (GameSession session, FieldFunctionInteract nest) = Start(true, false, mailGift: MailGift, stageExp: 0, FeedItem, MailGift);

        bool ended = test.World.EndsWhileMailNoticesHang(() => Use(session, nest));

        using GameStorage.Request db = test.Storage.Context();
        Assert.Multiple(() => {
            Assert.That(ended, Is.True, "the play waited for the World's answer to the notice");
            Assert.That(test.World.MailNotifications.Select(notice => (notice.AccountId, notice.CharacterId, notice.MailId)),
                Is.EqualTo(new[] { (test.AccountId + 1000, 0L, db.GetAllMail(test.AccountId + 1000).Single().Id) }));
        });
    }

    // The gift's row not stored: no mail. Before, the mail was written first and the owner got it empty.
    [Test]
    public void OwnerMail_GiftNotStored_NoMail() {
        (GameSession session, FieldFunctionInteract nest) = Start(true, false, mailGift: MailGift, stageExp: 0, FeedItem, MailGift);
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Added
            && entry.Entity is Maple2.Database.Model.Item row && row.ItemId == MailGift);

        Use(session, nest);
        test.FailSave = null;

        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.GetAllMail(test.AccountId + 1000), Is.Empty);
    }
}
