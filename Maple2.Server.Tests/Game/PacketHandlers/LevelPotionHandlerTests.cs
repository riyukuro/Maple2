using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.IO;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The level potion (item function LevelPotion): KMS2 takes the potion out of the bag, then sends the level up as for any
// other level up, with an empty ExpUp of its command reason (59002) that sets the exp to 0.
public class LevelPotionHandlerTests {
    [Test]
    public void ThePotionLeavesTheBagBeforeTheLevelUp() {
        var test = new TestGameSession();
        Item potion = test.Store(TestGameSession.Metadata(20301234,
            function: new ItemMetadataFunction(ItemFunction.LevelPotion, "LevelPotion", "<v targetLevel=\"50\"/>", false), type: 2));
        var handler = new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = null! };
        GameSession session = test.Start();
        LevelTables(test, session);
        session.Player.Value.Character.Exp = 1099;
        session.Player.Value.Character.RestExp = 21;
        test.EnterMap(TestGameSession.Map(2000062));
        test.TakeSent();

        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteLong(potion.Uid)));

        List<byte[]> sent = test.TakeSent();
        List<SendOp> ops = sent.Select(TestGameSession.Op).ToList();
        // The test session's stats have no actor and send no block between the skill tree and the hot bars.
        Assert.That(ops, Is.EqualTo(new[] {
            SendOp.ItemInventory, SendOp.ExpUp, SendOp.RevivalConfirm, SendOp.LevelUp, SendOp.Job, SendOp.AttributePoint, SendOp.KeyTable,
            SendOp.Quest, SendOp.Quest, SendOp.Achieve, SendOp.Achieve,
        }));
        // ExpUp 0: gained 0, reason 59002, total 0, rest exp 21.
        Assert.That(Convert.ToHexString(sent[1].AsSpan(2)), Does.StartWith("00" + "0000000000000000" + "7AE6" + "0000000000000000" + "1500000000000000"));
        Assert.That(session.Player.Value.Character.Exp, Is.Zero);
        Assert.That(session.Player.Value.Character.RestExp, Is.EqualTo(21));
        Assert.That(session.Item.Inventory.Get(potion.Uid), Is.Null);
        Assert.That(session.Player.Value.Character.Level, Is.EqualTo(50));
        Assert.That(test.World.PlayerUpdates.Select(update => update.Level), Is.EqualTo(new[] { 50 }));
        // One level up, to 50; the prestige stat points held below 50 are there. All of it is stored with the potion.
        Assert.That(test.TrophyCounter(LevelUpTrophy), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(LevelTrophy), Is.EqualTo(50));
        Assert.That(session.Config.StatPoints(AttributePointSource.Prestige), Is.EqualTo(2));
        using (GameStorage.Request db = test.Storage.Context()) {
            IDictionary<int, Achievement> stored = db.GetAchievements(test.CharacterId);
            Assert.That((stored[LevelUpTrophy].Counter, stored[LevelTrophy].Counter), Is.EqualTo((1L, 50L)));
        }
        Character character = test.StoredCharacter();
        Assert.That((character.Level, character.Exp), Is.EqualTo(((short) 50, 0L)));
        Assert.That(test.Errors, Is.Empty);
    }

    // The GM command goes the same way, a lower level too; that one is no level up for the trophies.
    [Test]
    public void TheGmLevel_IsTheSameLevelUp_AndALowerOneCountsNothing() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        LevelTables(test, session);
        test.EnterMap(TestGameSession.Map(2000062));
        session.Player.Value.Character.Exp = 1099;
        test.TakeSent();

        Assert.That(new PlayerCommand(session, null!).Invoke(["level", "50"], new TestConsole()), Is.EqualTo(0));
        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] {
            SendOp.ExpUp, SendOp.RevivalConfirm, SendOp.LevelUp, SendOp.Job, SendOp.AttributePoint, SendOp.KeyTable, SendOp.Achieve, SendOp.Achieve,
        }));
        Assert.That(session.Player.Value.Character.Exp, Is.Zero);

        Assert.That(new PlayerCommand(session, null!).Invoke(["level", "20"], new TestConsole()), Is.EqualTo(0));
        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] {
            SendOp.ExpUp, SendOp.RevivalConfirm, SendOp.LevelUp, SendOp.Job, SendOp.AttributePoint, SendOp.KeyTable,
        }));
        Assert.That(session.Player.Value.Character.Level, Is.EqualTo(20));
        Assert.That(session.Config.StatPoints(AttributePointSource.Prestige), Is.Zero);
        Assert.That((test.TrophyCounter(LevelUpTrophy), test.TrophyCounter(LevelTrophy)), Is.EqualTo((1L, 50L)));
        Assert.That(test.Errors, Is.Empty);
    }

    private const int LevelUpTrophy = 90000001;
    private const int LevelTrophy = 90000002;

    // A prestige level with 2 stat points, held below level 50, and the trophies of a level up.
    private static void LevelTables(TestGameSession test, GameSession session) {
        test.AddAchievement(TestGameSession.Trophy(LevelUpTrophy, ConditionType.level_up, [100]), TestGameSession.Trophy(LevelTrophy, ConditionType.level, [100]));
        test.SavingConfig(session);
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata> {
            [2] = new(2, PrestigeAwardType.statPoint, 0, 0, 2),
        }));
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { characterMaxLevel = 99, AdventureLevelStartLevel = 50, AdventureLevelLimit = 100 });
        session.Player.Value.Account.PrestigeLevel = 2;
    }

    // A potion without a target level is kept.
    [Test]
    public void APotionWithoutATargetLevelIsKept() {
        var test = new TestGameSession();
        Item potion = test.Store(TestGameSession.Metadata(20301234,
            function: new ItemMetadataFunction(ItemFunction.LevelPotion, "LevelPotion", "<v/>", false), type: 2));
        var handler = new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = null! };
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000062));
        test.TakeSent();

        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteLong(potion.Uid)));

        Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.LevelUp));
        Assert.That(session.Item.Inventory.Get(potion.Uid)?.Amount, Is.EqualTo(1));
    }
}
