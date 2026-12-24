using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.File.Ingest;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Manager;

// adventure_level_up (ExperienceManager.PrestigeLevelUp), with the KR quest row's condition as the ingest reads it.
public class AdventureLevelConditionTests {
    // KR 89000512: <condition type="adventure_level_up" value="3" />, each prestige level gained counts, also each
    // level of a gain of several.
    [Test]
    public void AdventureLevelUp_89000512_EachLevelGained() {
        var test = new TestGameSession();
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>> {
            [1] = Enumerable.Range(1, 99).ToDictionary(l => l, l => l * 10L),
        }, Enumerable.Range(1, 99).ToDictionary(l => l, _ => 100L)));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { AdventureLevelStartLevel = 50, AdventureLevelLimit = 100, characterMaxLevel = 99 });
        GameSession session = test.Start();
        PacketHandlers.ProgressionOrderTests.LoadConfig(test, session);
        session.Player.Value.Character.Level = 50;
        Quest quest = test.StartQuest(TestGameSession.QuestData(89000512) with {
            Conditions = [new ConditionMetadata(ConditionType.adventure_level_up, 3, new string[0].ConvertCodes(), new string[0].ConvertCodes())],
        });

        session.Exp.PrestigeLevelUp(2);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(2));
        session.Exp.PrestigeLevelUp();

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(3));
    }

    // KR 21100052 "Reach Prestige Rank {0}" (adventure_level, grades 10, 20, ...): the counter is the rank reached,
    // not the levels of the last gain.
    [Test]
    public void AdventureLevel_21100052_RankReached() {
        const int trophy = 21100052;
        var test = new TestGameSession();
        test.AddAchievement(new AchievementMetadata(trophy, $"{trophy}", true, AchievementCategory.Life, [],
            new Dictionary<int, AchievementMetadataGrade> {
                [1] = new(1, new ConditionMetadata(ConditionType.adventure_level, 10, null, null), null),
                [2] = new(2, new ConditionMetadata(ConditionType.adventure_level, 20, null, null), null),
            }, false));
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { AdventureLevelStartLevel = 50, AdventureLevelLimit = 100, characterMaxLevel = 99 });
        GameSession session = test.Start();
        PacketHandlers.ProgressionOrderTests.LoadConfig(test, session);
        session.Player.Value.Character.Level = 50;
        session.Exp.PrestigeLevel = 9;

        session.Exp.PrestigeLevelUp();
        Assert.That(test.TrophyCounter(trophy), Is.EqualTo(10));
        session.Exp.PrestigeLevelUp(2);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(test.TrophyCounter(trophy), Is.EqualTo(12));
    }
    // A prestige level is stored before its items are given (they get their rows at once): a crash after the items
    // cannot leave the level unstored, to be earned and given again. Before, the level stayed in memory until the
    // next save.
    [Test]
    public void PrestigeLevelUp_TheLevelIsStoredWithItsItems() {
        var test = new TestGameSession();
        test.Register(TestGameSession.Metadata(30001133));
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { AdventureLevelStartLevel = 50, AdventureLevelLimit = 100, characterMaxLevel = 99 });
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        PacketHandlers.ProgressionOrderTests.LoadConfig(test, session);
        session.Player.Value.Character.Level = 50;
        session.Exp.PrestigeLevel = 9;
        session.Exp.PrestigeCurrentExp = 5;

        session.Exp.PrestigeLevelUp(2);

        Assert.That(session.Item.Inventory.Find(30001133).Sum(item => item.Amount), Is.EqualTo(2));
        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        Player stored = db.LoadPlayer(test.AccountId, test.CharacterId, 1, 1)!;
        Assert.That((stored.Account.PrestigeLevel, stored.Account.PrestigeCurrentExp), Is.EqualTo((11, 5L)));
        Assert.That(test.Errors, Is.Empty);
    }

    // A refused store of the level does not take back the level already earned and shown: the stored
    // level stays as it was, and the next save stores the level and mails its items.
    [Test]
    public void PrestigeLevelUp_ARefusedStoreMailsTheItemsWithTheNextSave() {
        var test = new TestGameSession();
        test.Register(TestGameSession.Metadata(30001133));
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { AdventureLevelStartLevel = 50, AdventureLevelLimit = 100, characterMaxLevel = 99 });
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        PacketHandlers.ProgressionOrderTests.LoadConfig(test, session);
        session.Player.Value.Character.Level = 50;
        session.Exp.PrestigeLevel = 9;
        int storedBefore;
        using (Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context()) {
            storedBefore = db.LoadPlayer(test.AccountId, test.CharacterId, 1, 1)!.Account.PrestigeLevel;
        }
        // Only the account row's store is refused.
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Account>()
            .Any(entry => entry.State == Microsoft.EntityFrameworkCore.EntityState.Modified);

        session.Exp.PrestigeLevelUp(2);
        test.FailSave = null;

        Assert.That(session.Exp.PrestigeLevel, Is.EqualTo(11));
        Assert.That((session.Item.Inventory.Find(30001133).Count(), test.Mailed(30001133)), Is.EqualTo((0, 0)));
        using Maple2.Database.Storage.GameStorage.Request check = test.Storage.Context();
        Assert.That(check.LoadPlayer(test.AccountId, test.CharacterId, 1, 1)!.Account.PrestigeLevel, Is.EqualTo(storedBefore));
        Assert.That(storedBefore, Is.Not.EqualTo(11));
        // The refused store's own line (the refusal ran) and nothing else: no item neither added nor mailed.
        Assert.That(test.Errors, Is.Not.Empty.And.All.StartsWith("SavePurchase:"));
        // The items come once, with the save that stores the level.
        session.Item.MailKept();
        Assert.That(test.Mailed(30001133), Is.Zero, "not in a store of their own before it");
        session.TrySavePurchase(session.Item.MailWithSave);
        session.TrySavePurchase(session.Item.MailWithSave);
        Assert.That(test.Mailed(30001133), Is.EqualTo(2));
    }

    // Prestige 2 (level up): the client finds the PC by its object id and sets the level and plays the effect for
    // any PC in the field, so another player in the field gets it too, with the levelling player's object id.
    [Test]
    public void PrestigeLevelUp_GoesToTheField() {
        var a = new TestGameSession();
        a.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        a.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        a.SetServerTable(a.ServerTableMetadata.ConstantsTable with { AdventureLevelStartLevel = 50, AdventureLevelLimit = 100, characterMaxLevel = 99 });
        GameSession session = a.Start();
        PacketHandlers.ProgressionOrderTests.LoadConfig(a, session);
        session.Player.Value.Character.Level = 50;
        session.Exp.PrestigeLevel = 9;
        var b = new TestGameSession(a.Options);
        GameSession other = b.Start();
        FieldManager field = session.Field!;
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(other.Player, 2);
        field.Players[2] = other.Player;
        other.Field = field;
        a.TakeSent();
        b.TakeSent();

        session.Exp.PrestigeLevelUp();

        Assert.That(a.Errors, Is.Empty);
        byte[] expected = Packet(session.Player.ObjectId, 10);
        Assert.That(a.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.Prestige && p[2] == 2).Select(Convert.ToHexString),
            Is.EqualTo(new[] { Convert.ToHexString(expected) }));
        Assert.That(b.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.Prestige).Select(Convert.ToHexString),
            Is.EqualTo(new[] { Convert.ToHexString(expected) }));
    }

    private static byte[] Packet(int objectId, int level) {
        var writer = Maple2.Server.Game.Packets.PrestigePacket.LevelUp(objectId, level);
        return writer.Buffer[..writer.Length];
    }

    // The commit's answer was lost, so the level and its items may be stored: nothing is given again beside them.
    [Test]
    public void PrestigeLevelUp_AStoreWhoseEndIsUnknown_GivesTheItemsOnce() {
        var test = new TestGameSession();
        test.Register(TestGameSession.Metadata(30001133));
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { AdventureLevelStartLevel = 50, AdventureLevelLimit = 100, characterMaxLevel = 99 });
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        PacketHandlers.ProgressionOrderTests.LoadConfig(test, session);
        session.Player.Value.Character.Level = 50;
        session.Exp.PrestigeLevel = 9;
        Maple2.Database.Storage.DatabaseRequest<Maple2.Database.Context.Ms2Context>.CommitFault = after => {
            if (after) {
                Maple2.Database.Storage.DatabaseRequest<Maple2.Database.Context.Ms2Context>.CommitFault = null;
                throw new System.InvalidOperationException("the commit's answer was lost");
            }
        };

        try {
            session.Exp.PrestigeLevelUp(2);
        } finally {
            Maple2.Database.Storage.DatabaseRequest<Maple2.Database.Context.Ms2Context>.CommitFault = null;
        }

        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        Assert.That(context.Item.Where(item => item.ItemId == 30001133).ToList().Sum(item => item.Amount), Is.EqualTo(2));
        Assert.That(session.Item.Inventory.Find(30001133), Is.Empty);
    }

    // The level and its item are one store: at the item's write the stored level is still the old one. Before, the level
    // had a store of its own and the item was written after it, so a crash in between lost the item.
    [Test]
    public void PrestigeLevelUp_TheItemIsWrittenWithTheLevel() {
        var test = new TestGameSession();
        test.Register(TestGameSession.Metadata(30001133));
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { AdventureLevelStartLevel = 50, AdventureLevelLimit = 100, characterMaxLevel = 99 });
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        PacketHandlers.ProgressionOrderTests.LoadConfig(test, session);
        session.Player.Value.Character.Level = 50;
        session.Exp.PrestigeLevel = 9;
        session.SavePurchase(db => db.SavePrestigeProgress(session.Player));
        int StoredLevel() {
            using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
            return db.GetAccount(test.AccountId)!.PrestigeLevel;
        }
        var levels = new List<int>();
        test.FailSave = context => {
            if (TestGameSession.NewItem(30001133)(context)) {
                levels.Add(StoredLevel());
            }
            return false;
        };

        session.Exp.PrestigeLevelUp();
        test.FailSave = null;

        Assert.That(levels, Is.EqualTo(new[] { 9 }));
        Assert.That(StoredLevel(), Is.EqualTo(10));
        Assert.That(session.Item.Inventory.Find(30001133).Sum(item => item.Amount), Is.EqualTo(1));
    }
}
