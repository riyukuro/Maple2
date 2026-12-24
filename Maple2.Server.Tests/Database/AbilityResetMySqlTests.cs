using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// The reset of the character's abilities: its mesos, the empty list and the reset time are one store. Refused, all three
// are as before and the player is told.
public class AbilityResetMySqlTests : MySqlSessionTests {
    private const int OpenQuest = 90000300, Strength = 90000311, Luck = 90000312;
    private const long Price = 300000, Left = 5;

    private Character Character => session.Player.Value.Character;

    [SetUp]
    public void SetUp() {
        Login();
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with {
            CharacterAbilityOpenQuestID = OpenQuest,
            CharacterAbilityDefaultPoint = 1,
            CharacterAbilityResetMeso = (int) Price,
            CharacterAbilityResetCoolTimeMinute = 60,
        });
        test.SetTable(new CharacterAbilityTable(new Dictionary<int, CharacterAbilityTable.Entry> {
            [Strength] = new(Strength, 1, 50, 0, 1),
            [Luck] = new(Luck, 2, 55, 0, 1),
        }));
        Start();
        typeof(ConfigManager).GetField("session", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session.Config, session);
        var options = new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session.Field, new SkillMetadataStorage(new MetadataContext(options)));
        Character.Level = 55;
        test.SetQuest(OpenQuest, QuestState.Completed);
        Character.Abilities.AddRange([Strength, Luck]);
        session.Currency.Meso = Price + Left;
        SaveAll();
    }

    private void Reset() => new CharacterAbilityHandler().Handle(session, TestGameSession.Packet(writer => writer.WriteByte(CharacterAbilityRules.Reset)));

    private (long Meso, int Abilities, bool Reset) Held() => (session.Currency.Meso, Character.Abilities.Count, Character.AbilityResetTime > 0);

    private (long Meso, int Abilities, bool Reset) Stored() {
        Character row = test.StoredCharacter();
        return (test.StoredMeso(), row.Abilities.Count, row.AbilityResetTime > 0);
    }

    [Test]
    public void TheReset_IsStoredWithItsPrice([Values("none", "character", "commit", "answer")] string at) {
        switch (at) {
            case "character":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Character>()
                    .Any(entry => entry.State != EntityState.Unchanged && entry.Entity.Cooldown.AbilityReset > 0);
                break;
            case "commit":
                FailCommit(stored: false);
                break;
            case "answer":
                FailCommit(stored: true);
                break;
        }

        Reset();

        test.FailSave = null;
        bool stored = at is "none" or "answer";
        (long, int, bool) after = (Left, 0, true), before = (Price + Left, 2, false);
        Assert.That((Held(), Stored()), Is.EqualTo(stored ? (after, after) : (before, before)));
        Assert.That(Character.Abilities, Is.EqualTo(stored ? Array.Empty<int>() : [Strength, Luck]));
        List<SendOp> sent = test.TakeSentOps();
        Assert.That((sent.Contains(SendOp.CharacterAbility), sent.Contains(SendOp.Notice)), Is.EqualTo((stored, !stored)));

        if (!stored) {
            Reset();
            Assert.That((Held(), Stored()), Is.EqualTo((after, after)));
        }
        test.Errors.Clear();
    }
}
