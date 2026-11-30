using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// An item skill (consume useItem) is paid by one piece of the item named in the cast, and only an item whose own
// skill is the one cast pays for it (SkillCastRules.ItemMissing). Before, any owned item paid for any item skill, so a
// changed client cast a potion's skill for one piece of junk. The ids are made up.
public class ItemSkillCastTests : TriggerTestBase {
    private const int PotionSkill = 90000901, OtherSkill = 90000902;
    private const int Potion = 20000901, Junk = 20000902;

    private static SkillMetadata ItemSkill(int id) {
        SkillMetadata skill = QuestConditionWiringTests.CastSkill(id);
        // The pack's condition of a KR potion: no allowMapleSurvival, which the client does not read.
        BeginCondition always = skill.Data.Condition with { Probability = 1f, Gender = Gender.All, PvpZone = PvpZoneApply.Everywhere, AllowOnSurvival = false };
        return skill with { Data = skill.Data with { Condition = always, Consume = skill.Data.Consume with { UseItem = true } } };
    }

    [SetUp]
    public void SetUp() {
        Start();
        test.EnterMap(TestGameSession.Map(2000001) with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true) });
        QuestConditionWiringTests.SetSkills(test, ItemSkill(PotionSkill), ItemSkill(OtherSkill));
        test.Session.Player.Stats.Values[BasicAttribute.Health].Current = 100;
        // The test's player is built without its constructor: a refused cast logs through the actor's logger.
        typeof(Actor<Player>).GetField("Logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Session.Player, Serilog.Log.ForContext<Player>());
        ItemMetadata potionData = TestGameSession.Metadata(Potion) with { Skill = new ItemMetadataSkill(PotionSkill, 1, 0, 0) };
        test.Register(potionData, TestGameSession.Metadata(Junk));
        Assert.That(test.Session.Item.Inventory.Add(new Item(potionData, amount: 5), commit: true), Is.True);
        Assert.That(test.Session.Item.Inventory.Add(new Item(TestGameSession.Metadata(Junk), amount: 5), commit: true), Is.True);
        test.TakeSent();
    }

    // The player's cast of the skill at level 1 (command 0, a use) paid with the item uid.
    private void Cast(int skillId, long itemUid, long castId = 1) {
        new SkillHandler { SkillMetadata = Field.SkillMetadata, TableMetadata = null! }.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(castId);
            writer.WriteInt((int) Field.FieldTick);
            writer.WriteInt(skillId);
            writer.WriteShort(1);
            writer.WriteByte(0);
            writer.Write(test.Session.Player.Position);
            writer.Write(Vector3.UnitY);
            writer.Write(Vector3.Zero);
            writer.WriteFloat(0);
            writer.WriteInt(0);
            writer.WriteBool(false);
            writer.WriteLong(itemUid);
            writer.WriteLong(0);
        }));
    }

    private long Uid(int itemId) => test.Session.Item.Inventory.Find(itemId).Single().Uid;

    private int Held(int itemId) => test.Session.Item.Inventory.Find(itemId).Sum(item => item.Amount);

    [Test]
    public void TheItemsOwnSkill_IsCastAndTakesOnePiece() {
        Cast(PotionSkill, Uid(Potion));
        Assert.Multiple(() => {
            Assert.That(Held(Potion), Is.EqualTo(4));
            Assert.That(test.Session.Player.ActiveSkills.Get(1), Is.Not.Null, "the cast runs");
        });
    }

    // The client tests none of the pack's beginCondition fields that only the server's condition check reads
    // (allowMapleSurvival, level, gender and the rest; SkillCondition::Load reads none of them), so a potion is cast in
    // a Maple Survival field (KR 82000000-82000003, map type 15) and by a player under the pack's level.
    [TestCase(MapType.SurvivalSolo, (short) 0)]
    [TestCase(MapType.SurvivalTeam, (short) 0)]
    [TestCase(MapType.None, (short) 99)]
    public void ThePacksOwnCondition_DoesNotStopThePotion(MapType type, short level) {
        MapMetadata map = TestGameSession.Map(2000001);
        test.EnterMap(map with {
            Property = map.Property with { Type = type },
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true),
        });
        SkillMetadata potion = ItemSkill(PotionSkill);
        QuestConditionWiringTests.SetSkills(test, potion with { Data = potion.Data with { Condition = potion.Data.Condition with { Level = level } } });
        test.TakeSent();

        Cast(PotionSkill, Uid(Potion));

        Assert.Multiple(() => {
            Assert.That(Held(Potion), Is.EqualTo(4));
            Assert.That(test.Session.Player.ActiveSkills.Get(1), Is.Not.Null, "the cast runs");
        });
    }

    // A second use on cooldown is refused, whether the cooldown is shown in the UI or not. The client sends one on a cooldown
    // it does not show only as the next record of a skill state a held quickslot key picks (SetCastAllowed(1),
    // CSkillSystem::FUN_14176a530), so it is taken only while another cast's skill state is running.
    [TestCase(true, false, 4)]
    [TestCase(false, false, 4)]
    [TestCase(true, true, 4)]
    [TestCase(false, true, 3)]
    public void ASecondUseOnCooldown_IsTakenOnlyAsTheNextRecordOfARunningState(bool shown, bool stateRunning, int left) {
        SkillMetadata potion = ItemSkill(PotionSkill);
        QuestConditionWiringTests.SetSkills(test, potion with { Data = potion.Data with { Condition = potion.Data.Condition with { CooldownTime = 5f, CooldownShownInUi = shown } } });
        Cast(PotionSkill, Uid(Potion), castId: 1);
        if (stateRunning) {
            test.Session.Player.ActiveSkills.StateSkill = test.Session.Player.ActiveSkills.Get(1);
        }
        Cast(PotionSkill, Uid(Potion), castId: 2);
        Assert.That(Held(Potion), Is.EqualTo(left));
    }

    // The last motion counts as a running state for the time its keys let the next cast in, plus the grace, and not after.
    [TestCase(0L, true)]
    [TestCase(1500L, true)]
    [TestCase(2400L, true)]
    [TestCase(2700L, false)]
    public void ALastMotion_CountsAsARunningStateForItsKeysAndTheGrace(long sinceCast, bool running) {
        // Next key 1 s, self key 1.5 s, speed 1, attack speed 100: the keys let a cast in 1.4 s after, the grace 1 s more.
        var last = new SkillCastRules.LastMotion(10100001, 1f, 1.5f, 1f, 100, ServerTick: 5000, CastTick: 5000);
        Assert.Multiple(() => {
            Assert.That(SkillCastRules.StateRunning(last, false, 100, 5000 + sinceCast), Is.EqualTo(running));
            Assert.That(SkillCastRules.StateRunning(null, false, 100, 5000 + sinceCast), Is.False, "no motion kept");
            Assert.That(SkillCastRules.StateRunning(null, true, 100, 5000 + sinceCast), Is.True, "a state skill held");
        });
    }

    // The client starts a potion's cooldown at its use, the server at the use's arrival: a first use the link held up
    // (here by 2 s, past the 1.5 s slack) makes the second, on time by the client's 5 s, arrive early here. The time it
    // is early by past the slack is drawn from the session's lag allowance (2 s), so one held use passes; a second use
    // further ahead than the allowance is still refused. Before, any use past the slack was refused.
    [TestCase(3500, 3)]
    [TestCase(3000, 3)]
    [TestCase(1600, 3)]
    [TestCase(1000, 4)]
    public void ASecondUseAfterAHeldFirst_IsTakenOnTheLagAllowance(long sinceFirstArrived, int left) {
        SkillMetadata potion = ItemSkill(PotionSkill);
        QuestConditionWiringTests.SetSkills(test, potion with { Data = potion.Data with { Condition = potion.Data.Condition with { CooldownTime = 5f, CooldownShownInUi = true } } });
        long first = Field.FieldTick;
        Cast(PotionSkill, Uid(Potion), castId: 1);
        typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("<FieldTick>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(Field, first + sinceFirstArrived);
        Cast(PotionSkill, Uid(Potion), castId: 2);
        Assert.That(Held(Potion), Is.EqualTo(left));
    }

    // The allowance is drawn once: right after a use taken on it, another held use is refused until it refills.
    [Test]
    public void TheLagAllowance_IsNotDrawnTwiceInARow() {
        SkillMetadata potion = ItemSkill(PotionSkill);
        QuestConditionWiringTests.SetSkills(test, potion with { Data = potion.Data with { Condition = potion.Data.Condition with { CooldownTime = 5f, CooldownShownInUi = true } } });
        long first = Field.FieldTick;
        FieldInfo tick = typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("<FieldTick>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Cast(PotionSkill, Uid(Potion), castId: 1);
        tick.SetValue(Field, first + 2000);
        Cast(PotionSkill, Uid(Potion), castId: 2);
        Assert.That(Held(Potion), Is.EqualTo(3), "the second use draws 1.5 s");
        tick.SetValue(Field, first + 4000);
        Cast(PotionSkill, Uid(Potion), castId: 3);
        Assert.That(Held(Potion), Is.EqualTo(3), "the third, 1.5 s early again, finds 0.7 s left");
    }

    // The item cooldown's allowance is its own: job casts the same stall held, which drew the cast allowance dry, do not
    // leave the held potion refused.
    [Test]
    public void EarlyJobCasts_DoNotSpendTheItemCooldownAllowance() {
        SkillMetadata potion = ItemSkill(PotionSkill);
        QuestConditionWiringTests.SetSkills(test, potion with { Data = potion.Data with { Condition = potion.Data.Condition with { CooldownTime = 5f, CooldownShownInUi = true } } });
        long first = Field.FieldTick;
        Cast(PotionSkill, Uid(Potion), castId: 1);
        typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("<FieldTick>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(Field, first + 3000);
        Assert.That(test.Session.Config.Lag.TryDraw(2000, first + 3000), Is.True, "job casts drain the cast allowance");
        Cast(PotionSkill, Uid(Potion), castId: 2);
        Assert.That(Held(Potion), Is.EqualTo(3));
    }

    // The ingest reads useCoolDownShowUI from the played client's <basic><condition>, 0 when not given (made-up rows),
    // for a skill it has (Read) and for a level only it has (BuildLevel, kept by WithPackLevel).
    [Test]
    public void TheIngestReadsTheCooldownUiFlagFromThePlayedClient() {
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="100"><basic><condition useCoolDownShowUI="1" /></basic><level value="1" cooldown="5000" /></skill>
              <skill id="101"><basic><condition /></basic><level value="1" cooldown="3000" /></skill>
            </ms2>
            """);
        var skills = document.SelectNodes("ms2/skill")!.OfType<System.Xml.XmlElement>().ToArray();
        System.Collections.Generic.Dictionary<int, PlayedClientSkills.Entry> read = PlayedClientSkills.Read([document]);
        SkillMetadataLevel pack = ItemSkill(PotionSkill).Data;
        Assert.Multiple(() => {
            Assert.That((read[100].CooldownShownInUi, read[101].CooldownShownInUi), Is.EqualTo((true, false)));
            Assert.That(skills.Select(skill => PlayedClientSkills.WithPackLevel(PlayedClientSkills.BuildLevel(skill, (System.Xml.XmlElement) skill.SelectSingleNode("level")!), pack).Condition.CooldownShownInUi),
                Is.EqualTo(new[] { true, false }));
        });
    }

    // The cast item meets the item use's requirements (ItemUseHandler.UseAllowed): one the player is too low for, of
    // another gender, outside the job list or bound to another character is not cast, and pays nothing.
    [TestCase(50, 10, Gender.All, 0L, false)]
    [TestCase(10, 10, Gender.All, 0L, true)]
    [TestCase(0, 10, Gender.Male, 0L, false)]
    [TestCase(0, 10, Gender.Female, 0L, false)]
    [TestCase(0, 10, Gender.All, 999L, false)]
    public void ACastItemTheCasterMayNotUse_IsNotCast(int itemLevel, short level, Gender gender, long boundTo, bool cast) {
        const int Locked = 20000903;
        test.Session.Player.Value.Character.Level = level;
        // The player is of the other gender than a gendered item names.
        test.Session.Player.Value.Character.Gender = gender == Gender.Male ? Gender.Female : Gender.Male;
        ItemMetadata data = TestGameSession.Metadata(Locked) with {
            Skill = new ItemMetadataSkill(PotionSkill, 1, 0, 0),
            Limit = TestGameSession.Metadata(Locked).Limit with { Level = itemLevel, Gender = gender },
        };
        test.Register(data);
        var item = new Item(data, amount: 5);
        if (boundTo != 0) {
            item.Transfer = new ItemTransfer(binding: new ItemBinding(boundTo, "name"));
        }
        Assert.That(test.Session.Item.Inventory.Add(item, commit: true), Is.True);
        test.TakeSent();

        Cast(PotionSkill, Uid(Locked));

        Assert.Multiple(() => {
            Assert.That(Held(Locked), Is.EqualTo(cast ? 4 : 5));
            Assert.That(test.Session.Player.ActiveSkills.Get(1) != null, Is.EqualTo(cast));
        });
    }

    // RequestItemUse (0x19) for an item that has a <skill> and no <function>: the client never sends it. Its use paths
    // (Unk_Inventory::RequestUseItem, inventory.cpp:1201, reached only for an item with a function, inventory.cpp:1403-1409,
    // and the instrument send) cast such an item's skill through Skill 0x20 instead. The server leaves a forged one a no-op:
    // no cast, no piece taken, no answer.
    [Test]
    public void AnItemUseOfAnItemWithOnlyASkill_DoesNothing() {
        var handler = new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = null! };
        handler.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteLong(Uid(Potion));
            writer.WriteUnicodeString("0");
        }));
        Assert.Multiple(() => {
            Assert.That(Held(Potion), Is.EqualTo(5));
            Assert.That(test.Session.Player.ActiveSkills.GetMostRecent(), Is.Null, "no cast runs");
            Assert.That(test.TakeSent(), Is.Empty, "no answer");
        });
    }

    [Test]
    public void AnItemWithNoSkill_PaysForNothing() {
        Cast(PotionSkill, Uid(Junk));
        Assert.Multiple(() => {
            Assert.That((Held(Junk), Held(Potion)), Is.EqualTo((5, 5)));
            Assert.That(test.Session.Player.ActiveSkills.Get(1), Is.Null, "no cast runs");
        });
    }

    [Test]
    public void AnotherItemSkillsItem_PaysForNothing() {
        Cast(OtherSkill, Uid(Potion));
        Assert.Multiple(() => {
            Assert.That((Held(Junk), Held(Potion)), Is.EqualTo((5, 5)));
            Assert.That(test.Session.Player.ActiveSkills.Get(1), Is.Null, "no cast runs");
        });
    }
}
