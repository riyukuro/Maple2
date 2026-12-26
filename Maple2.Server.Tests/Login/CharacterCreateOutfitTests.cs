using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Packets.Helper;
using Maple2.Server.Core.Packets;
using Maple2.Server.Login.PacketHandlers;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;
using static Maple2.Model.Error.CharacterCreateError;

namespace Maple2.Server.Tests.Login;

// The outfit of a create (CharacterManagement 1): the client writes each item the player kept on the create screen as
// its id, its slot and its appearance (the colour, and the hair or cap positions). Each must be a default item of its
// slot for every job or for the picked one, an item the server knows, of the picked gender, one per slot.
public class CharacterCreateOutfitTests {
    private const int Top = 11400001;      // CL, a default of every job
    private const int Hair = 10200001;     // HR, a Knight default
    private const int Dress = 11400002;    // CL, a default, female only
    private const int Missing = 11400003;  // CL, a default the item data does not hold
    private const int Shield = 14000001;   // OH

    private TestLoginSession test = null!;
    private CharacterManagementHandler handler = null!;
    private LoginSession session = null!;
    private BanWordStorage banWords = null!;

    [SetUp]
    public void SetUp() {
        colorIndex = 3;
        skin = default;
        test = new TestLoginSession();
        var words = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var tutorial = new JobTable.Tutorial(2000023, 0, 0, [], [], [], []);
        var skills = new Dictionary<SkillRank, JobTable.Skill[]> { [SkillRank.Basic] = [], [SkillRank.Awakening] = [] };
        test.Rows.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Knight] = new(tutorial, skills, []),
            [JobCode.Berserker] = new(tutorial, skills, []),
        }));
        test.Rows.SetTable(new DefaultItemsTable(
            new Dictionary<EquipSlot, int[]> { [EquipSlot.CL] = [Top, Dress, Missing], [EquipSlot.OH] = [Shield] },
            new Dictionary<JobCode, IReadOnlyDictionary<EquipSlot, int[]>> {
                [JobCode.Knight] = new Dictionary<EquipSlot, int[]> { [EquipSlot.HR] = [Hair] },
            }));
        test.Rows.Register(TestGameSession.Metadata(Top, EquipSlot.CL), TestGameSession.Metadata(Hair, EquipSlot.HR),
            TestGameSession.Metadata(Dress, EquipSlot.CL, Gender.Female), TestGameSession.Metadata(Shield, EquipSlot.OH));
        handler = new CharacterManagementHandler {
            World = test.World, GameStorage = test.Storage, BanWordStorage = banWords = new BanWordStorage(words),
            ItemMetadata = test.Rows.ItemMetadata, TableMetadata = test.Rows.TableMetadata, ServerTableMetadata = test.Rows.ServerTableMetadata,
        };
        session = test.Start();
        using (var context = new Ms2Context(test.Rows.Options)) {
            context.Account.Find(test.AccountId)!.MaxCharacters = 4;
            context.SaveChanges();
        }
        session.ListCharacters();
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() {
        session.Dispose();
    }

    private int colorIndex;
    private SkinColor skin;

    private static void Color(Maple2.PacketLib.Tools.ByteWriter writer, int index) {
        writer.WriteInt(unchecked((int) 0xFF102030));
        writer.WriteInt(unchecked((int) 0xFF405060));
        writer.WriteInt(unchecked((int) 0xFF708090));
        writer.WriteInt(index);
        writer.WriteInt(0);
    }

    // Each item: its id, its slot byte and its appearance; a hair adds its two lengths and four positions.
    private void Create(JobCode job, string name, Gender gender, params (int id, EquipSlot slot)[] items) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteByte((byte) gender);
            writer.WriteShort((short) job);
            writer.WriteUnicodeString(name);
            writer.Write<SkinColor>(skin);
            writer.WriteShort(1);
            writer.WriteByte((byte) items.Length);
            foreach ((int id, EquipSlot slot) in items) {
                writer.WriteInt(id);
                writer.WriteSlot(slot);
                Color(writer, colorIndex);
                if (slot == EquipSlot.HR) {
                    writer.WriteFloat(1.5f);
                    for (int i = 0; i < 6; i++) {
                        writer.WriteFloat(i);
                    }
                    writer.WriteFloat(2.5f);
                    for (int i = 0; i < 6; i++) {
                        writer.WriteFloat(-i);
                    }
                }
            }
            writer.WriteInt(0);
        }));
    }

    // A create with a hair the client's creation window does not offer (LookRules): the lengths are the ones Create sends.
    // MS2_LOOK_CHECKS=log takes it.
    [TestCase(1.5f, true, true)]
    [TestCase(1.4f, true, false)]
    [TestCase(1.4f, false, true)]
    public void AHair_IsOneTheWindowOffers(float longest, bool refuse, bool offered) {
        ItemMetadata hair = TestGameSession.Metadata(Hair, EquipSlot.HR);
        test.Rows.Register(hair with {
            Customize = hair.Customize with {
                Look = new ItemMetadataLook(0, true) { Hair = new HairLook([new LookSize(0f, longest, []), new LookSize(0f, 2.5f, [])], [], true) },
            },
        });

        colorIndex = -1; // a mixed color
        bool before = LookCheckSetting.Refuse;
        try {
            LookCheckSetting.Refuse = refuse;
            Create(JobCode.Knight, "Fresh", Gender.Male, (Hair, EquipSlot.HR));
        } finally {
            LookCheckSetting.Refuse = before;
        }

        Assert.That(Count("Fresh"), Is.EqualTo(offered ? 1 : 0));
        Assert.That(test.TakeSent().Any(packet => Convert.ToHexString(packet) == Error(s_char_err_invalid_def_item)), Is.EqualTo(!offered));
    }

    private const int Palette = 9001;
    private static readonly Color Light = new(200, 210, 220, 255), Shade = new(100, 110, 120, 255);
    private static readonly Color Dark = new(60, 70, 80, 255), DarkShade = new(30, 40, 50, 255), LightThird = new(150, 160, 170, 255);

    private static IEnumerable<TestCaseData> Skins() {
        yield return new TestCaseData(new SkinColor(Light, Shade), true, true, true).SetArgDisplayNames("a row");
        yield return new TestCaseData(new SkinColor(new Color(201, 209, 220, 255), Shade), true, true, true).SetArgDisplayNames("a row, rounded by the client");
        yield return new TestCaseData(new SkinColor(Dark, DarkShade), true, true, true).SetArgDisplayNames("a row a trophy opens");
        yield return new TestCaseData(new SkinColor(Light, LightThird), true, true, true).SetArgDisplayNames("a row's first and third color, as MS2Godot sends it");
        yield return new TestCaseData(new SkinColor(Dark, LightThird), true, true, false).SetArgDisplayNames("the third color of another row");
        yield return new TestCaseData(new SkinColor(Light, DarkShade), true, true, false).SetArgDisplayNames("colors of two rows");
        yield return new TestCaseData(new SkinColor(new Color(1, 255, 3, 255), Shade), true, true, false).SetArgDisplayNames("no row");
        yield return new TestCaseData(default(SkinColor), true, true, false).SetArgDisplayNames("no color");
        yield return new TestCaseData(default(SkinColor), true, false, true).SetArgDisplayNames("checks only logged");
        yield return new TestCaseData(default(SkinColor), false, true, true).SetArgDisplayNames("palettes of an older ingest");
    }

    // The creation page starts with a row of the skin item's palette and offers its other rows, without a trophy check
    // (TCreateCharInfo; UICharacterCreateDialog::BuildColors, uicameraeditdialog.cpp:1977).
    [TestCaseSource(nameof(Skins))]
    [NonParallelizable]
    public void ASkinColor_IsARowOfThePalette(SkinColor sent, bool clientRows, bool refuse, bool offered) {
        test.Rows.SetTable(new ColorPaletteTable(new Dictionary<int, IReadOnlyDictionary<int, ColorPaletteTable.Entry>> {
            [Palette] = new Dictionary<int, ColorPaletteTable.Entry> { [0] = new(Light, Shade, LightThird, 0, 0), [1] = new(Dark, DarkShade, default, 23000001, 1) },
        }) { ClientRows = clientRows });
        test.Rows.Register(TestGameSession.Metadata(LookRules.SkinItemId) with { Customize = new ItemMetadataCustomize(Palette, 0) });
        skin = sent;

        bool before = LookCheckSetting.Refuse;
        try {
            LookCheckSetting.Refuse = refuse;
            Create(JobCode.Knight, "Fresh", Gender.Male, (Top, EquipSlot.CL));
        } finally {
            LookCheckSetting.Refuse = before;
        }

        Assert.That(Count("Fresh"), Is.EqualTo(offered ? 1 : 0));
        Assert.That(test.TakeSent().Any(packet => Convert.ToHexString(packet) == Error(s_char_err_invalid_def_item)), Is.EqualTo(!offered));
    }

    private int Count(string name) {
        using var context = new Ms2Context(test.Rows.Options);
        return context.Character.Count(character => character.Name == name);
    }

    private List<(int, short, ItemGroup)> Outfit(string name) {
        using var context = new Ms2Context(test.Rows.Options);
        long id = context.Character.Single(character => character.Name == name).Id;
        return context.Item.Where(item => item.OwnerId == id).AsEnumerable()
            .Select(item => (item.ItemId, item.Slot, item.Group)).OrderBy(item => item.ItemId).ToList();
    }

    private static string Error(Maple2.Model.Error.CharacterCreateError error) =>
        Convert.ToHexString(CharacterListPacket.CreateError(error).ToArray());

    [Test]
    public void KeptOutfit_IsWornByTheNewCharacter() {
        Create(JobCode.Knight, "Fresh", Gender.Male, (Top, EquipSlot.CL), (Hair, EquipSlot.HR));

        Assert.Multiple(() => {
            Assert.That(Count("Fresh"), Is.EqualTo(1));
            Assert.That(Outfit("Fresh"), Is.EqualTo(new[] {
                (Hair, (short) EquipSlot.HR, ItemGroup.Outfit), (Top, (short) EquipSlot.CL, ItemGroup.Outfit),
            }));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    [Test]
    public void FemaleOnlyDefault_IsKeptByAFemaleCharacter() {
        Create(JobCode.Knight, "Fresh", Gender.Female, (Dress, EquipSlot.CL));

        Assert.That(Outfit("Fresh"), Is.EqualTo(new[] { (Dress, (short) EquipSlot.CL, ItemGroup.Outfit) }));
    }

    // A running CharacterFirstConnect row mails the new character its system mail.
    // The mail is one the global client has a text for too: that mode sends no other (EventMailRules).
    [Test]
    public void FirstConnectEvent_MailsTheNewCharacter() {
        test.AddEvent(9001, GameEventType.CharacterFirstConnect, new Maple2.Model.Metadata.CharacterFirstConnectMail(190207001));

        Create(JobCode.Knight, "Fresh", Gender.Male, (Top, EquipSlot.CL));

        using var context = new Ms2Context(test.Rows.Options);
        long id = context.Character.Single(character => character.Name == "Fresh").Id;
        Assert.That(context.Mail.Where(mail => mail.ReceiverId == id).AsEnumerable().Select(mail => mail.Content), Is.EqualTo(new[] { "190207001" }));
    }

    // A weapon slot (and the off hand of a default table) is never an outfit item of the create screen; another job's
    // default, an item the data lacks, an item of the other gender and two items in one slot are not either.
    private static IEnumerable<TestCaseData> Refused() {
        yield return new TestCaseData(JobCode.Knight, Gender.Male, new[] { (Shield, EquipSlot.OH) }).SetName("OffHand");
        yield return new TestCaseData(JobCode.Knight, Gender.Male, new[] { (Top, EquipSlot.Unknown) }).SetName("UnknownSlot");
        yield return new TestCaseData(JobCode.Knight, Gender.Male, new[] { (Top, EquipSlot.PA) }).SetName("DefaultInAnotherSlot");
        yield return new TestCaseData(JobCode.Berserker, Gender.Male, new[] { (Hair, EquipSlot.HR) }).SetName("AnotherJobsDefault");
        yield return new TestCaseData(JobCode.Knight, Gender.Male, new[] { (Missing, EquipSlot.CL) }).SetName("NotInTheItemData");
        yield return new TestCaseData(JobCode.Knight, Gender.Male, new[] { (Dress, EquipSlot.CL) }).SetName("FemaleOnlyOnAMale");
        yield return new TestCaseData(JobCode.Knight, Gender.Male, new[] { (Top, EquipSlot.CL), (Top, EquipSlot.CL) }).SetName("SlotTwice");
    }

    [TestCaseSource(nameof(Refused))]
    public void InvalidOutfit_IsRefusedWithTheDefaultItemText(JobCode job, Gender gender, (int, EquipSlot)[] items) {
        Create(job, "Fresh", gender, items);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(s_char_err_invalid_def_item) }));
            Assert.That(Count("Fresh"), Is.Zero);
        });
    }

    // A create before the character list was sent (no account read yet) has no slot count: the system text.
    [Test]
    public void BeforeTheAccountIsKnown_SystemText() {
        session.Dispose();
        test = new TestLoginSession();
        handler = new CharacterManagementHandler {
            World = test.World, GameStorage = test.Storage, BanWordStorage = banWords,
            ItemMetadata = test.Rows.ItemMetadata, TableMetadata = test.Rows.TableMetadata, ServerTableMetadata = test.Rows.ServerTableMetadata,
        };
        session = test.Start(init: false);

        Create(JobCode.Knight, "Fresh", Gender.Male);

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(s_char_err_system) }));
    }
}
