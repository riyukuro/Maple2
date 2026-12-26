using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;

namespace Maple2.Server.Tests.Validators;

public class PetRulesTests {
    // RequestPet 4 after the mode byte: the new name.
    private static bool Read(byte[] body, int min = 2, int max = 12, string locale = "KR") {
        var packet = new ByteReader(body, 0);
        return PetRules.IsName(packet.ReadUnicodeString(), min, max, locale);
    }

    private static byte[] Body(string name) {
        var writer = new ByteWriter();
        writer.WriteUnicodeString(name);
        return writer.ToArray();
    }

    // Client: CBanTextChecker::CheckPetName (commonstringtable.cpp:754-761) reads constants.xml PetNameLengthMin (2)
    // and PetNameLengthMax (KR 12, NA 25) with wide characters counted twice, plus the < 32 guard (tabcontentspetinfo.cpp:608).
    [Test]
    public void NameFollowsConstantsTableLimitsAndWideWidth() {
        // "Bo": 02 00 and two wide characters.
        Assert.That(Read(new byte[] { 0x02, 0x00, 0x42, 0x00, 0x6F, 0x00 }), Is.True);
        // Empty and 1-char names are below PetNameLengthMin (2).
        Assert.That(Read(new byte[] { 0x00, 0x00 }), Is.False);
        Assert.That(Read(Body("a")), Is.False);
        // Leading/trailing whitespace is refused by ScanLimit (bSkipTrimCheck = false).
        Assert.That(Read(Body(" Bo")), Is.False);
        Assert.That(Read(Body("Bo ")), Is.False);
        // KR max = 12: 12 ASCII or 6 Hangul syllables (\uAC00 = Hangul syllable Ga) fit; 13 ASCII or 7 Hangul do not.
        Assert.That(Read(Body(new string('a', 12)), 2, 12, "KR"), Is.True);
        Assert.That(Read(Body(new string('a', 13)), 2, 12, "KR"), Is.False);
        Assert.That(Read(Body(new string('\uAC00', 6)), 2, 12, "KR"), Is.True);
        Assert.That(Read(Body(new string('\uAC00', 7)), 2, 12, "KR"), Is.False);
        // NA max = 25: 25 ASCII fit, 26 do not; hard cap stays at 31 even if a table sets a higher max.
        Assert.That(Read(Body(new string('a', 25)), 2, 25, "NA"), Is.True);
        Assert.That(Read(Body(new string('a', 26)), 2, 25, "NA"), Is.False);
        Assert.That(Read(Body(new string('a', 31)), 2, 40, "NA"), Is.True);
        Assert.That(Read(Body(new string('a', 32)), 2, 40, "NA"), Is.False);
        Assert.That(Read(Body(new string('a', 4000)), 2, 12, "KR"), Is.False);
    }

    // Client: CBanTextChecker::CheckPetName sets bAllowSpace=true, bSkipTrimCheck=false, bNoCharCheck=false,
    // bWideCountsTwice=true, bAllowPunct=true (commonstringtable.cpp:759; ScanLimit, :690-750).
    [Test]
    public void NameFollowsScanLimitCharacterSetAndSpaces() {
        // Single interior space and allowed punctuation (' - _ .) pass.
        Assert.That(Read(Body("Bo 1-_'."), 2, 12, "KR"), Is.True);
        // Consecutive spaces, control characters, and disallowed punctuation/markup are refused.
        Assert.That(Read(Body("Bo  1"), 2, 12, "KR"), Is.False);
        Assert.That(Read(Body("a\nb"), 2, 12, "KR"), Is.False);
        Assert.That(Read(Body("a\0b"), 2, 12, "KR"), Is.False);
        Assert.That(Read(Body("<font>"), 2, 12, "KR"), Is.False);
        // Locale letter sets: NA accepts umlauts (K\u00F6nig) and refuses Hangul (\uAC00 = Hangul syllable Ga);
        // KR refuses NA umlauts; CN counts CJK ideographs (\u4E00) twice.
        Assert.That(Read(Body("K\u00F6nig"), 2, 25, "NA"), Is.True);
        Assert.That(Read(Body("\uAC00\uAC00"), 2, 25, "NA"), Is.False);
        Assert.That(Read(Body("K\u00F6nig"), 2, 12, "KR"), Is.False);
        Assert.That(Read(Body(new string('\u4E00', 6)), 2, 12, "CN"), Is.True);
        Assert.That(Read(Body(new string('\u4E00', 7)), 2, 12, "CN"), Is.False);
    }

    [KmsClientOnly]
    [Test]
    public void OnlyASendableBannedNameGetsTheFilterMessage() {
        System.Func<string, bool> banned = name => name.Contains("bad") || name.Trim().Length == 0;
        // "bad": 03 00 62 00 61 00 64 00.
        var packet = new ByteReader(new byte[] { 0x03, 0x00, 0x62, 0x00, 0x61, 0x00, 0x64, 0x00 }, 0);
        Assert.That(PetRules.IsBannedName(packet.ReadUnicodeString(), 2, 12, "KR", banned), Is.True);
        Assert.That(PetRules.IsBannedName("Bo", 2, 12, "KR", banned), Is.False);
        // Names the client's box never sends stay unanswered.
        Assert.That(PetRules.IsBannedName("", 2, 12, "KR", banned), Is.False);
        Assert.That(PetRules.IsBannedName("   ", 2, 12, "KR", banned), Is.False);
        Assert.That(PetRules.IsBannedName(new string('a', 10) + "bad", 2, 12, "KR", banned), Is.False);
        // The message is the client's s_ban_check_err_any, string 2234 of the KMS table.
        Assert.That(Maple2.Model.Enum.StringCodeMap.ToClient(Maple2.Model.Enum.StringCode.s_ban_check_err_any), Is.EqualTo(2234));
    }

    [Test]
    public void BannedAndBlankNamesAreRefused() {
        System.Func<string, bool> banned = name => name.Contains("bad");
        Assert.That(PetRules.IsAllowedName("Bo", 2, 12, "KR", banned), Is.True);
        Assert.That(PetRules.IsAllowedName("sobad", 2, 12, "KR", banned), Is.False);
        // Three spaces: 03 00 20 00 20 00 20 00.
        var packet = new ByteReader(new byte[] { 0x03, 0x00, 0x20, 0x00, 0x20, 0x00, 0x20, 0x00 }, 0);
        Assert.That(PetRules.IsAllowedName(packet.ReadUnicodeString(), 2, 12, "KR", banned), Is.False);
    }

    [Test]
    public void FirstRenameIsFreeLaterOnesCost() {
        Assert.That(PetRules.RenameCost(1, 100), Is.EqualTo(0));
        Assert.That(PetRules.RenameCost(0, 100), Is.EqualTo(100));
        Assert.That(PetRules.RenameCost(-1, 100), Is.EqualTo(100));
    }

    [Test]
    public void CanSummon_FieldAllowsPetsAndLevelReached() {
        Assert.That(PetRules.CanSummon(fieldUsePet: true, requiredLevel: 50, level: 50), Is.True);
        Assert.That(PetRules.CanSummon(fieldUsePet: false, requiredLevel: 50, level: 50), Is.False);
        Assert.That(PetRules.CanSummon(fieldUsePet: true, requiredLevel: 50, level: 49), Is.False);
    }

    // Made-up values: a constant 100 at factor 0.05 gives 5 per pet level above the first; the product is cut,
    // not rounded.
    [TestCase(100, 0.05f, 1, 0)]
    [TestCase(100, 0.05f, 2, 5)]
    [TestCase(100, 0.05f, 50, 245)]
    [TestCase(19, 0.1f, 3, 2)]
    [TestCase(0, 0.05f, 50, 0)]
    public void LevelBonus_ConstantTimesFactorPerLevel(int constant, float factor, int level, int expected) {
        Assert.That(PetRules.LevelBonus(constant, factor, (short) level), Is.EqualTo(expected));
    }

    // RequestPet 16: only the pet the owner has summoned now is shown.
    [TestCase(77L, 77L, true)]
    [TestCase(77L, 78L, false)]
    [TestCase(null, 77L, false)]
    [TestCase(0L, 0L, false)]
    public void ShownPet_IsTheSummonedOne(long? summoned, long requested, bool expected) {
        Assert.That(PetRules.IsShownPet(summoned, requested), Is.EqualTo(expected));
    }

    [TestCase(8000, 10000, 10000, true)] // the feeding that fills the gauge
    [TestCase(5000, 8000, 10000, false)] // still hungry
    [TestCase(10000, 10000, 10000, false)] // already full
    public void Pacified_CountsTheFeedingThatFillsTheGauge(int before, int after, int max, bool expected) {
        Assert.That(PetRules.Pacified(before, after, max), Is.EqualTo(expected));
    }

    [TestCase(0, 1000, 3000)] // the first 1000 point candy, as the original server played it
    [TestCase(0, 2000, 3000)]
    [TestCase(0, 9000, 9000)]
    [TestCase(0, 0, 0)] // a trap has no points
    [TestCase(2900, 0, 2900)]
    [TestCase(2900, 1000, 3900)]
    [TestCase(100, 1000, 3000)] // no less than a first candy a second later
    [TestCase(2100, 1000, 3100)]
    [TestCase(9500, 1000, 10000)]
    public void Fed_TheFirstCandyGives3000(int before, int skillPoint, int expected) {
        Assert.That(PetRules.Fed(before, skillPoint, 10000), Is.EqualTo(expected));
    }

    [TestCase(2900, 2901)] // the one the original server played
    [TestCase(0, 1)]
    [TestCase(10000, 10000)]
    public void Snared_AddsOnePoint(int before, int expected) {
        Assert.That(PetRules.Snared(before, 10000), Is.EqualTo(expected));
    }

    [TestCase(3000, 2900)]
    [TestCase(100, 0)]
    [TestCase(50, 0)]
    [TestCase(9999, 9899)]
    [TestCase(10000, 10000)] // full: held for the trap
    public void FallenTaming_TakesOneStep_ButNotFromAFullGauge(int point, int expected) {
        Assert.That(PetRules.FallenTaming(point, 10000), Is.EqualTo(expected));
    }

    // The item a wild pet spawns as and is caught as, among the items that name the pet (Property.PetId): many pets have
    // more than one (61000002 the Slime and its 61020002 variant), and 90000794 asks for the caught 61000002.
    [TestCase(61000002, new[] { 61000002, 61020002 }, 61000002)]
    [TestCase(61000002, new[] { 61020002, 61000002 }, 61000002)]
    [TestCase(61000153, new[] { 61030153, 61000153, 61020153 }, 61000153)]
    [TestCase(61000153, new[] { 61030153, 61020153 }, 61020153)]
    [TestCase(61000005, new[] { 61000005 }, 61000005)]
    public void PetItemFirst_KeepsThePetsOwnItemWhateverTheRowOrder(int petId, int[] rows, int expected) {
        int? held = null;
        foreach (int item in rows) {
            if (held is not { } h || PetRules.PetItemFirst(petId, item, h)) {
                held = item;
            }
        }
        Assert.That(held, Is.EqualTo(expected));
    }

    // FieldAddPet: a summoned pet's entry carries the pet item's level, a wild pet's level 1.
    [TestCase(true, (short) 29, (short) 1, (short) 29)]
    [TestCase(true, (short) 1, (short) 50, (short) 1)]
    [TestCase(false, (short) 29, (short) 12, (short) 1)]
    [TestCase(false, null, (short) 50, (short) 1)]
    [TestCase(true, (short) 0, (short) 12, (short) 12)]
    public void FieldLevel_IsThePetsOwnLevelWhenSummoned(bool summoned, short? petLevel, short npcLevel, short expected) {
        Assert.That(PetRules.FieldLevel(summoned, petLevel, npcLevel), Is.EqualTo(expected));
    }

    [Test]
    public void FieldLevel_WithoutPetData_IsTheNpcLevel() {
        Assert.That(PetRules.FieldLevel(true, null, 7), Is.EqualTo(7));
    }

    [Test]
    public void CaptureRarityIsTheClientsTamingGrade() {
        // calc_TamingPetRank: 3 from 95, 2 from 70, else 1; the rank is 1-100, and the top rank is an epic capture.
        Assert.That(PetRules.CaptureRarity(1), Is.EqualTo(1));
        Assert.That(PetRules.CaptureRarity(69), Is.EqualTo(1));
        Assert.That(PetRules.CaptureRarity(70), Is.EqualTo(2));
        Assert.That(PetRules.CaptureRarity(94), Is.EqualTo(2));
        Assert.That(PetRules.CaptureRarity(95), Is.EqualTo(3));
        Assert.That(PetRules.CaptureRarity(99), Is.EqualTo(3));
        Assert.That(PetRules.CaptureRarity(100), Is.EqualTo(4));
    }
}
