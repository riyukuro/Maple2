namespace Maple2.Model.Validators;

public static class PetRules {
    // Whether a pet may be summoned here. The client refuses in a field whose usePet is 0 (MyPC::FUN_14152b2d0,
    // mypc.cpp:3275; the pet item's quick slot is greyed out there too, skillslot.cpp:1345) and for a pet item
    // whose required level is above the character's (mypc.cpp:3270).
    public static bool CanSummon(bool fieldUsePet, int requiredLevel, int level) {
        return fieldUsePet && requiredLevel <= level;
    }

    // The auto-potion window has two rows (uiitemautouseoptiondialog.cpp, DAT_1439ed000) and writes one entry per
    // row (Unk_PetOptions::Write); a longer list never comes from the client and is refused, not stored.
    public const int PotionRows = 2;

    public static bool IsPotionCount(int count) => count <= PotionRows;

    // What a summoned pet adds to its owner's stat on top of the pet item's own values: the item's constant
    // value times the pet's option factor, cut to an int, for every pet level above the first
    // (CEquipment::FUN_1411e76c0, equipment.cpp:3037-3040; FUN_1406198a0, itemremakescrolldata.cpp:933).
    public static int LevelBonus(int constantValue, float optionFactor, short petLevel) {
        return (int) (constantValue * (double) optionFactor + 1e-06) * (petLevel - 1);
    }

    // FieldAddPet's level: a summoned pet shows the level of its pet item (KMS2 sends 1 to 50 for the same
    // pet as it levels), a wild pet level 1 (every wild pet in the KMS2 and GMS2 packets, whatever its npc
    // row's level: the hungry slime's row says 50).
    public const short WildLevel = 1;

    public static short FieldLevel(bool summoned, short? petLevel, short npcLevel) {
        if (!summoned) {
            return WildLevel;
        }
        return petLevel is > 0 ? petLevel.Value : npcLevel;
    }

    // The rarity of a captured pet from the wild pet's taming rank (1-100, FieldAddPet): the client's own grade of
    // that rank, the lua calc_TamingPetRank (3 from 95, 2 from 70, else 1) that picks the wild pet's grade effect.
    // The snares' texts (63100000 on) name normal, rare, exceptional and epic captures, epic at a very low chance;
    // no data gives that chance, so only the top rank (1 in 100) is epic. No capture is legendary.
    public const int TopTamingRank = 100;

    public static int CaptureRarity(int tamingRank) {
        if (tamingRank >= TopTamingRank) {
            return 4;
        }
        return tamingRank >= 95 ? 3 : tamingRank >= 70 ? 2 : 1;
    }

    // The pet taming mastery of a capture. No table or client code gives it (the client only names a gain the server
    // sends, scenestategame.cpp:3960), so the amount is the server's own: a snare craft's 30 (masteryreceipe type 11)
    // for a normal pet, doubled for each rarity above it.
    public const int CaptureMasteryBase = 30;

    public static int CaptureMastery(int rarity) {
        return CaptureMasteryBase << (Math.Clamp(rarity, 1, 4) - 1);
    }

    // RequestPet 16 (another player's pet): the popup names the pet the owner has summoned; a pet that was put
    // away or switched since then is not shown.
    public static bool IsShownPet(long? summonedUid, long requestedUid) {
        return requestedUid != 0 && summonedUid == requestedUid;
    }

    // RequestPet 4 (rename): the client caps the box at constants.xml PetNameLengthMax (PetInfoBasic::OnChangeName,
    // tabcontentspetinfo.cpp:583-590), rejects empty or >= 32 chars (tabcontentspetinfo.cpp:608), and checks
    // PetNameLengthMin..PetNameLengthMax with wide characters counted twice, no leading/trailing or consecutive
    // spaces, and the region's name letters plus ' - _ . (CBanTextChecker::CheckPetName,
    // commonstringtable.cpp:754-761; ScanLimit, commonstringtable.cpp:690-750).
    public const int DefaultMinNameLength = 2;
    public const int DefaultMaxNameLength = 12;
    public const int HardMaxNameLength = 31;

    public static bool IsName(string name, int minLength = DefaultMinNameLength, int maxLength = DefaultMaxNameLength, string locale = "KR") {
        int min = Math.Max(minLength > 0 ? minLength : DefaultMinNameLength, 1);
        int max = Math.Min(maxLength > 0 ? maxLength : DefaultMaxNameLength, HardMaxNameLength);
        if (name.Length < min || name.Length > HardMaxNameLength || name.Trim().Length != name.Length) {
            return false;
        }
        int width = 0;
        for (int i = 0; i < name.Length; i++) {
            char ch = name[i];
            width++;
            if (ch == ' ' && (i == 0 || name[i - 1] != ' ')) {
                continue;
            }
            if (ch is '\'' or '-' or '_' or '.') {
                continue;
            }
            if (!NameValidator.IsNameLetter(ch, locale, out bool wide)) {
                return false;
            }
            if (wide) {
                width++;
            }
        }
        return width <= max;
    }

    // The client also runs its pet name filter; the server runs its ban-word list.
    public static bool IsAllowedName(string name, int minLength, int maxLength, string locale, Func<string, bool> isBanned) {
        return IsName(name, minLength, maxLength, locale) && !string.IsNullOrWhiteSpace(name) && !isBanned(name);
    }

    // A name the client's box can send but the server's ban-word list refuses. The client's own filter
    // passed it, so the player has seen no error yet and the server has to show one.
    public static bool IsBannedName(string name, int minLength, int maxLength, string locale, Func<string, bool> isBanned) {
        return IsName(name, minLength, maxLength, locale) && !string.IsNullOrWhiteSpace(name) && isBanned(name);
    }

    // The client asks for no merets while the pet has a rename left, and for the pet rename price after that.
    public static int RenameCost(short renameRemaining, int price) {
        return renameRemaining > 0 ? 0 : price;
    }

    // Whether an item that names a pet (Property.PetId) comes before the one already held as the pet's item: the wild pet
    // spawns and is caught as it. Many pets are named by more than one item (75 on KR, 216 on NA), a variant beside the
    // pet's own (61000002 the Slime beside 61020002), and every one of them has an item whose id is the pet's id, the one
    // quests and achievements ask for (90000794 asks for the caught 61000002, 94000006 for 61000153). Without one, the
    // lowest id.
    public static bool PetItemFirst(int petId, int itemId, int heldItemId) {
        if (heldItemId == petId) {
            return false;
        }
        return itemId == petId || itemId < heldItemId;
    }

    // pet_taming ("Pacify a hungry monster", 70600025): the feeding that fills a wild pet's taming gauge. The
    // capture is its own step (a trap, pet_catch_*), so a gauge that was already full counts no more.
    public static bool Pacified(int pointBefore, int pointAfter, int maxPoint) {
        return pointBefore < maxPoint && pointAfter >= maxPoint;
    }

    // A wild pet's taming points as the original server played them (KMS2, eight feeds of the 1000 point candy
    // 63000000): the first candy on a hungry pet brought it to 3000, though the hit counts 1000, and the points then
    // fell by 100 a second (174 steps, all of 100, 1.01 s apart in the middle) until they were gone, 30 s later. No
    // table holds either number (TamingPetEscapeRate is 0).
    // STILL-OPEN: no pet was fed twice there, nor with the 2000 point candy: a later feed adds the points of its skill,
    // but leaves the pet with no less than a first one would, so that a candy just before the pet is hungry is worth no
    // less than one just after (chosen here).
    public const int FirstFeedPoint = 3000;
    public const int TamingFallPoint = 100;
    public const int TamingFallMs = 1000;

    public static int Fed(int pointBefore, int skillPoint, int maxPoint) {
        if (skillPoint <= 0) {
            return pointBefore;
        }
        return Math.Min(Math.Max(FirstFeedPoint, pointBefore + skillPoint), maxPoint);
    }

    // The points a snare that catches at once (forcedTaming) leaves. The one the original server played took a fed pet
    // from 2900 to 2901, not by the 9000 of its skill row, and its hit counted 0: the client names a pet Docile and tells
    // its tamer to use a snare when the sync brings a full gauge (petactor.cpp:555).
    public const int SnarePoint = 1;

    public static int Snared(int pointBefore, int maxPoint) => Math.Min(pointBefore + SnarePoint, maxPoint);

    // The points after one second. A full gauge is held: a docile pet waits for its trap, which needs the full gauge.
    // STILL-OPEN: how long the original server held it (no play shows a full gauge; TamingPetEscapeTime is 300).
    public static int FallenTaming(int point, int maxPoint) {
        return point >= maxPoint ? point : Math.Max(0, point - TamingFallPoint);
    }
}
