using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// Job 7: a skill book item's learn (UIMessageBox::HandleLearnSkillButton sends the job, the item uid and the item's
// skill and level). A good book is taken and its skill added to the book as an extra skill, answered with Job 7; a
// refused one takes nothing and adds nothing. Before, the request was read and dropped: nothing was taken or learned.
public class SkillBookLearnTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    // A skill in no tree (an action skill a book teaches), a base skill of the tree (held at level 1), a tree skill
    // not learned, and a skill of another job's tree.
    private const int BookSkill = 20000051;
    private const int BaseSkill = 20000001;
    private const int TreeSkill = 10500001;
    private const int OtherJobSkill = 10100041;
    private const int BookId = 40000009;

    private TestGameSession test = null!;
    private GameSession session = null!;

    private static ItemMetadata Book(int id = BookId, int skillId = BookSkill, int type = SkillBookRules.BookType,
                                     int subType = SkillBookRules.BookSubType, int level = 0, JobCode[]? jobs = null) {
        ItemMetadata metadata = TestGameSession.Metadata(id);
        return metadata with {
            Property = metadata.Property with { Type = type, SubType = subType },
            Limit = metadata.Limit with { Level = level, JobLimits = jobs ?? [] },
            Skill = new ItemMetadataSkill(skillId, 1, 0, 0),
        };
    }

    // A beginner at level 10 holding the given items.
    private Item[] Start(params ItemMetadata[] items) => StartWith(1, items);

    private Item[] StartWith(int amount, params ItemMetadata[] items) {
        test = new TestGameSession();
        Item[] stored = items.Select(item => test.Store(item, amount)).ToArray();
        test.Start();
        session = test.Session;
        session.Player.Value.Character.Level = 10;
        ProgressionOrderTests.LoadConfig(test, session);
        test.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Newbie] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [new JobTable.Skill(BaseSkill, [], 1, 0), new JobTable.Skill(TreeSkill, [], 10, 0)],
                [SkillRank.Awakening] = [],
            }, [BaseSkill]),
            [JobCode.Knight] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [new JobTable.Skill(OtherJobSkill, [], 10, 0)],
                [SkillRank.Awakening] = [],
            }, []),
        }));
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).BaseType!.GetField("Cache", Any)!.GetValue(skills)!;
        foreach ((int skillId, short maxLevel) in new[] { (BookSkill, (short) 1), (BaseSkill, (short) 1), (TreeSkill, (short) 10), (OtherJobSkill, (short) 10) }) {
            var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty)) with {
                Type = SkillType.Active,
                MaxLevel = maxLevel,
            };
            var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel));
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(skillId, (short) 1), new SkillMetadata(skillId, 1, null, property, null!, level)]);
        }
        typeof(GameSession).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(session, skills);
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill), Any)!.SetValue(session.Config, new SkillManager(session, new SkillBook()));
        test.TakeSent();
        return stored;
    }

    private void Learn(long itemUid, int skillId = BookSkill, short level = 1, int job = (int) JobCode.Newbie) {
        new JobHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(7);
            writer.WriteInt(job);
            writer.WriteLong(itemUid);
            writer.WriteInt(skillId);
            writer.WriteShort(level);
        }));
    }

    private int Held(int itemId) => session.Item.Inventory.Find(itemId).Sum(item => item.Amount);

    // The skill's entry in a Job packet's book: level, changed, learned, extra; null when not in it.
    // op, object id, mode, rank, job code, count, then per skill id, level, changed, learned, extra.
    private static (int Level, bool Changed, bool Learned, bool Extra)? Entry(byte[] job, int skillId) {
        int count = job[15];
        for (int i = 0, at = 16; i < count; i++, at += 11) {
            if (BitConverter.ToInt32(job, at) == skillId) {
                return (BitConverter.ToInt32(job, at + 4), job[at + 8] != 0, job[at + 9] != 0, job[at + 10] != 0);
            }
        }
        return null;
    }

    private (List<SendOp> Ops, byte[]? Job) Sent() {
        List<byte[]> sent = test.TakeSent();
        return (sent.Select(TestGameSession.Op).ToList(), sent.Find(packet => TestGameSession.Op(packet) == SendOp.Job));
    }

    // A good book: one is taken, the skill is in the book as a learned extra skill marked changed (the client's
    // "learned skill" notice), and the answer is Job 7.
    [KmsClientOnly]
    [Test]
    public void AGoodBookIsTakenAndItsSkillLearned() {
        Item book = Start(Book())[0];

        Learn(book.Uid);

        (List<SendOp> ops, byte[]? job) = Sent();
        Assert.Multiple(() => {
            Assert.That(Held(BookId), Is.EqualTo(0));
            Assert.That(session.Config.Skill.SkillBook.ExtraSkills, Is.EqualTo(new Dictionary<int, short> { [BookSkill] = 1 }));
            Assert.That(ops.Count(op => op == SendOp.Job), Is.EqualTo(1));
            Assert.That(job![6], Is.EqualTo(7));
            Assert.That(job[15], Is.EqualTo(3));
            Assert.That(Entry(job, BookSkill), Is.EqualTo((1, true, true, true)));
            Assert.That(Entry(job, TreeSkill), Is.EqualTo((1, false, false, false)));
        });

        // The next book sent marks it changed no more; a book made again from the stored skills still has it.
        Assert.That(Entry(JobPacketOf(session.Config.Skill.SkillInfo), BookSkill), Is.EqualTo((1, false, true, true)));
        var again = new SkillManager(session, session.Config.Skill.SkillBook);
        Assert.Multiple(() => {
            Assert.That(again.SkillInfo.HasExtraSkill(BookSkill), Is.True);
            Assert.That(Entry(JobPacketOf(again.SkillInfo), BookSkill), Is.EqualTo((1, false, true, true)));
        });
    }

    private byte[] JobPacketOf(SkillInfo info) => Maple2.Server.Game.Packets.JobPacket.Load(session.Player, info).ToArray();

    // Of a stack, one book is taken.
    [Test]
    public void OneOfAStackIsTaken() {
        Item book = StartWith(3, Book())[0];

        Learn(book.Uid);

        Assert.Multiple(() => {
            Assert.That(Held(BookId), Is.EqualTo(2));
            Assert.That(session.Config.Skill.SkillBook.ExtraSkills.Keys, Is.EqualTo(new[] { BookSkill }));
        });
    }

    // The learned skills are stored with the character's config and loaded with it.
    [Test]
    public void TheLearnedSkillIsStoredAndLoaded() {
        Item book = Start(Book())[0];
        Learn(book.Uid);
        var limits = new Dictionary<string, int>();
        var stats = new StatAttributes(limits);

        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SaveCharacterConfig(test.CharacterId, [], [], [], [], [], [], new Dictionary<LapenshardSlot, int>(), 0, 0,
                stats.Allocation, stats.Sources, new SkillPoint(), new Dictionary<int, int>(), new Dictionary<int, int>(),
                session.Config.Skill.SkillBook), Is.True);
        }
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.LoadCharacterConfig(test.CharacterId).Item15?.ExtraSkills, Is.EqualTo(new Dictionary<int, short> { [BookSkill] = 1 }));
        }
    }

    // A row stored before the column held anything (a character made before the migration, or never taught a book):
    // the column is null and loads as no extra skills, and the book made from it writes none.
    [Test]
    public void ARowWithNoExtraSkillsLoadsNone() {
        Start();
        using (var context = new Maple2.Database.Context.Ms2Context(test.Options)) {
            Assert.That(context.CharacterConfig.AsNoTracking().Single(config => config.CharacterId == test.CharacterId).ExtraSkills, Is.Null);
        }
        using (GameStorage.Request db = test.Storage.Context()) {
            SkillBook? book = db.LoadCharacterConfig(test.CharacterId).Item15;
            Assert.That(book?.ExtraSkills, Is.Empty);
            var manager = new SkillManager(session, book!);
            Assert.That(manager.SkillInfo.HasExtraSkill(BookSkill), Is.False);
        }
    }

    // Refused: an item that is no skill book (a book's skill on another item type or subtype), an item not held, a
    // request naming another skill, level or job than the item and the character. Nothing is taken, learned or sent.
    [TestCase("type")]
    [TestCase("subtype")]
    [TestCase("missing")]
    [TestCase("skill")]
    [TestCase("level")]
    [TestCase("job")]
    public void AWrongOrMissingItemTakesNothing(string wrong) {
        Item book = Start(wrong switch {
            "type" => Book(type: 7),
            "subtype" => Book(subType: 0),
            _ => Book(),
        })[0];

        Learn(wrong == "missing" ? book.Uid + 1000 : book.Uid,
            skillId: wrong == "skill" ? BaseSkill : BookSkill,
            level: (short) (wrong == "level" ? 2 : 1),
            job: wrong == "job" ? (int) JobCode.Knight : (int) JobCode.Newbie);

        Assert.Multiple(() => {
            Assert.That(Held(BookId), Is.EqualTo(1));
            Assert.That(session.Config.Skill.SkillBook.ExtraSkills, Is.Empty);
            Assert.That(session.Config.Skill.SkillInfo.HasExtraSkill(BookSkill), Is.False);
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    // A skill held already (a book learned before; a base skill of the own tree) is refused with the client's
    // "already learned" box, and the book is kept.
    [Test]
    public void ASkillAlreadyHeldKeepsTheBook() {
        Item[] books = Start(Book(), Book(id: BookId + 1), Book(id: BookId + 2, skillId: BaseSkill));
        Learn(books[0].Uid);
        test.TakeSent();

        Learn(books[1].Uid);
        List<SendOp> second = Sent().Ops;
        Learn(books[2].Uid, skillId: BaseSkill);
        List<SendOp> baseSkill = Sent().Ops;

        Assert.Multiple(() => {
            Assert.That(Held(BookId + 1), Is.EqualTo(1));
            Assert.That(Held(BookId + 2), Is.EqualTo(1));
            Assert.That(second, Is.EqualTo(new[] { SendOp.Notice }));
            Assert.That(baseSkill, Is.EqualTo(new[] { SendOp.Notice }));
            Assert.That(session.Config.Skill.SkillBook.ExtraSkills.Keys, Is.EqualTo(new[] { BookSkill }));
        });
    }

    // The client check's other refusals, each with its box: another job's book, a level below the item's, an expired
    // book. A skill of another job's tree is refused as the job's (the cast check takes a tree skill only from the
    // own tree), a tree skill not learned yet is refused with no box (the tree's points decide it), and so is a book the
    // item's other use rules refuse (no box of the learn check names them). Nothing is taken.
    [TestCase("job", true)]
    [TestCase("level", true)]
    [TestCase("expired", true)]
    [TestCase("otherTree", true)]
    [TestCase("ownTree", false)]
    [TestCase("gender", false)]
    public void TheClientChecksRefuseAndKeepTheBook(string why, bool box) {
        Item book = Start(why switch {
            "job" => Book(jobs: [JobCode.Knight]),
            "level" => Book(level: 11),
            "otherTree" => Book(skillId: OtherJobSkill),
            "ownTree" => Book(skillId: TreeSkill),
            // The item's other use rules (ItemUseHandler.UseAllowed): a book for the other gender.
            "gender" => Book() with { Limit = Book().Limit with { Gender = Gender.Female } },
            _ => Book(),
        })[0];
        if (why == "expired") {
            session.Item.Inventory.Get(book.Uid)!.ExpiryTime = 1;
        }

        Learn(book.Uid, skillId: why switch {
            "otherTree" => OtherJobSkill,
            "ownTree" => TreeSkill,
            _ => BookSkill,
        });

        Assert.Multiple(() => {
            // By uid: an expired item is not found by its id.
            Assert.That(session.Item.Inventory.Get(book.Uid)?.Amount, Is.EqualTo(1));
            Assert.That(session.Config.Skill.SkillBook.ExtraSkills, Is.Empty);
            Assert.That(Sent().Ops, Is.EqualTo(box ? new[] { SendOp.Notice } : Array.Empty<SendOp>()));
        });
    }

    // The GMS2 client's job rule of a book: a beginner is not a knight here (ItemLimit::IsJobAllowed counts it so).
    [Test]
    public void ABookJobRuleCountsNoBeginnerAsAKnight() {
        Assert.Multiple(() => {
            Assert.That(SkillBookRules.LearnJobAllowed([JobCode.Knight], null, JobCode.Newbie), Is.False);
            Assert.That(SkillBookRules.LearnJobAllowed([JobCode.Knight], null, JobCode.Knight), Is.True);
            Assert.That(SkillBookRules.LearnJobAllowed([], null, JobCode.Newbie), Is.True);
            Assert.That(SkillBookRules.LearnJobAllowed([JobCode.Newbie], null, JobCode.Archer), Is.True);
            Assert.That(SkillBookRules.LearnJobAllowed([], [JobCode.Archer], JobCode.Archer), Is.False);
            Assert.That(SkillBookRules.LearnJobAllowed([], null, JobCode.None), Is.False);
        });
    }
}
