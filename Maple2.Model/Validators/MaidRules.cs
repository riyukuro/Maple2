using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;

namespace Maple2.Model.Validators;

// Home maids: a furnishing with <maid maidID> places the maid of that row of table/maidproperty.xml.
public static class MaidRules {
    // The maid id of a cube that places a maid, 0 for other cubes and for a planner plot (its cubes are a preview).
    public static int MaidId(ItemMetadata metadata, bool planner) {
        return planner ? 0 : metadata.Housing?.MaidId ?? 0;
    }

    // The maid record of a maid cube placed at now (epoch seconds): affinity level 1, mood 0 and both talk times now
    // (a new CMaid's values), hired for PeriodOfMaidEmployment days.
    public static Maid Hire(PlotCube cube, int maidId, long ownerId, long now, int periodDays) {
        return new Maid {
            Uid = cube.Id,
            OwnerId = ownerId,
            ItemId = cube.ItemId,
            MaidId = maidId,
            CreationTime = now,
            MoodTime = now,
            AffinityTime = now,
            ExpiryTime = now + (long) Math.Max(periodDays, 0) * 24 * 60 * 60,
        };
    }

    // A furnishing storage entry an added furnishing may join. A maid furnishing never stacks: its maid is keyed by
    // the storage item uid while it is stored, so each maid item keeps an entry of its own. It may take an emptied
    // entry (amount 0, kept to reuse its uid): the maid of an emptied entry moved to the cube placed from it.
    // The design is matched by DesignKey, so a stack keeps one design.
    public static bool CanJoin(Item stored, int itemId, string? templateUrl, bool maidItem) {
        return stored.Id == itemId && DesignKey(stored.Template?.Url) == DesignKey(templateUrl) && (!maidItem || stored.Amount == 0);
    }

    // The design a furnishing's template url names: null for none (no template, or a template without a url, as a
    // new mesh item gets one).
    public static string? DesignKey(string? templateUrl) => string.IsNullOrEmpty(templateUrl) ? null : templateUrl;

    // The maids (by cube uid) whose cube is not among cubeIds, the cubes now on the field's plots.
    public static List<long> Orphans(IEnumerable<long> maidCubes, IEnumerable<long> cubeIds) {
        var placed = new HashSet<long>(cubeIds);
        return maidCubes.Where(uid => !placed.Contains(uid)).ToList();
    }

    // maid_auth: the talker's account owns the maid (null: the npc is not a placed maid).
    public static bool IsOwner(Maid? maid, long accountId) => maid != null && maid.OwnerId == accountId;

    // A maid_expired or maid_ready_to_pay value of npcScriptCondition: "1" true, "!1" false, null when the
    // condition does not have it (it is not checked).
    public static bool? ConditionFlag(string? value) => value switch {
        "1" => true,
        "!1" => false,
        _ => null,
    };

    // CMaid::IsExpired (commonfiles/maid.cpp:262): the contract end is before now (epoch seconds).
    public static bool IsExpired(Maid maid, long now) => maid.ExpiryTime < now;

    // maid_expired: a maid npc's script state for an expired contract ("1") or a running one ("!1"). The craft
    // choice of a maid goes to both a state of each kind (Goto 10 and 9010 of npc 11000512), so without the check
    // the talk picks one of them at random. null (no maid_expired) passes; a npc with no placed maid fails a check.
    public static bool ExpiredMatches(bool? expired, Maid? maid, long now) {
        if (expired is not { } wanted) {
            return true;
        }
        return maid != null && IsExpired(maid, now) == wanted;
    }

    // CMaid::IsTime38Over/IsTime40Over (commonfiles/maid.cpp:269): more than seconds have passed since time.
    public static bool IsTimeOver(long time, int seconds, long now) => seconds + time < now;

    // maid_mood_time and maid_affinity_time: "1800" passes once more than 1800 seconds have passed since the last talk
    // of its kind, "!1800" while they have not (maid 11000512: the mood talks 1000-1700 or the "later" talks
    // 2000-2200). No value (key 0) passes; a npc with no placed maid fails a check.
    public static bool TimeMatches(KeyValuePair<int, bool> condition, Maid? maid, Func<Maid, long> time, long now) {
        if (condition.Key <= 0) {
            return true;
        }
        return maid != null && IsTimeOver(time(maid), condition.Key, now) == condition.Value;
    }

    // CMaid::GetRemainDays (commonfiles/maid.cpp:233): whole days to the contract end, -1 once it has passed.
    public static int RemainDays(Maid maid, long now) => maid.ExpiryTime > now ? (int) ((maid.ExpiryTime - now) / (24 * 60 * 60)) : -1;

    // maid_ready_to_pay: the salary talk (maidPay) is open in the last MaidReadyToPay days of the contract (KR 7 of
    // the 30 that PeriodOfMaidEmployment hires for), that is while fewer than that many whole days are left by
    // GetRemainDays (7 d 23 h left is 7 whole days, not ready), and after it has ended (script 8010 has
    // maid_ready_to_pay and maid_expired). Inferred from the data and the constant's name; the client never tests it.
    public static bool IsReadyToPay(Maid maid, long now, int readyDays) => RemainDays(maid, now) < readyDays;

    // maid_ready_to_pay "1"/"!1"; null passes, a npc with no placed maid fails a check.
    public static bool ReadyToPayMatches(bool? ready, Maid? maid, long now, int readyDays) {
        if (ready is not { } wanted) {
            return true;
        }
        return maid != null && IsReadyToPay(maid, now, readyDays) == wanted;
    }

    // maid_day_before_expired: "3" passes in the contract's last 3 days (or after its end), "!3" before (maid
    // 11000512: the renewal reminder 8020 or the plain talk 20). Key 0 passes; no placed maid fails a check.
    public static bool DaysBeforeExpiredMatches(KeyValuePair<int, bool> condition, Maid? maid, long now) {
        if (condition.Key <= 0) {
            return true;
        }
        return maid != null && (RemainDays(maid, now) <= condition.Key) == condition.Value;
    }

    // maid_affinity_grade: the maid's affinity level is at least the grade (maid 11000512's affinity topics: 5000 and
    // 5100 at 1, 6000 at 3, 7000 at 6, offered together, so a higher level opens more). 0 passes; no placed maid fails.
    public static bool AffinityGradeMatches(int grade, Maid? maid) => grade <= 0 || maid != null && maid.Level >= grade;

    // CMaid::GetMoodGrade: 0 up to mood 30, 1 up to 70, else 2 (the recipe lead time of the mood).
    public static int MoodGrade(int mood) => mood <= 30 ? 0 : mood <= 70 ? 1 : 2;

    // CMaid::AddMood: the mood stays in 0..100; true when it changed.
    public static bool AddMood(Maid maid, int delta) {
        int old = maid.Mood;
        maid.Mood = Math.Clamp(maid.Mood + delta, 0, 100);
        return maid.Mood != old;
    }

    // The top affinity level: min(MaidAffinityMax, the maidexp row count), the row count when ignoreLimit is set
    // (CMaid::AddLevel, IsAffinityLevelAtMax).
    public static int AffinityLimit(int affinityMax, int maxLevel, bool ignoreLimit = false) {
        return ignoreLimit ? maxLevel : Math.Min(affinityMax, maxLevel);
    }

    public static bool IsAffinityLevelAtMax(Maid maid, int affinityMax, int maxLevel) {
        return AffinityLimit(affinityMax, maxLevel) <= maid.Level;
    }

    // CMaid::AddLevel: the level moves by delta within 0..limit; at the limit the exp is cleared.
    public static void AddLevel(Maid maid, int delta, int affinityMax, int maxLevel, bool ignoreLimit = false) {
        int limit = AffinityLimit(affinityMax, maxLevel, ignoreLimit);
        maid.Level += delta;
        if (limit <= maid.Level) {
            maid.Exp = 0;
        }
        maid.Level = Math.Max(0, Math.Min(limit, maid.Level));
    }

    // CMaid::ResetLevel.
    public static void ResetLevel(Maid maid) {
        maid.Exp = 0;
        maid.Level = 1;
    }

    // Affinity exp gained. The maid dialog shows exp / maidexp[level] as the gauge of the level, so the exp of a level
    // is what it takes to reach the next one; the gain carries over and stops at the top level (where the exp is 0,
    // as in AddLevel). Returns true when the level changed.
    public static bool AddExp(Maid maid, int delta, IReadOnlyDictionary<int, int> exps, int affinityMax) {
        int limit = AffinityLimit(affinityMax, exps.Count);
        int oldLevel = maid.Level;
        if (maid.Level >= limit) {
            maid.Exp = 0;
            return false;
        }
        maid.Exp = Math.Max(0, maid.Exp + delta);
        while (maid.Level < limit && exps.TryGetValue(maid.Level, out int need) && need > 0 && maid.Exp >= need) {
            maid.Exp -= need;
            maid.Level++;
        }
        if (maid.Level >= limit) {
            maid.Exp = 0;
        }
        return maid.Level != oldLevel;
    }

    // The profile of the maid dialog's save (Maid mode 4): only the owner, and only while the profile has no name
    // (the dialog's "editable" outside debug mode).
    public static bool CanEditProfile(Maid maid, long accountId, bool debug) {
        return maid.OwnerId == accountId && (debug || string.IsNullOrEmpty(maid.Profile.Name));
    }

    // The 13 texts of a profile, for the ban word check.
    public static IEnumerable<string> ProfileTexts(MaidProfile profile) {
        return [profile.Title, profile.Name, profile.BirthDay, profile.Constellation, profile.Height, profile.Weight, profile.Specialty,
            profile.SpecialDetail, profile.Like, profile.Hate, profile.Hobby, profile.OwnerName, profile.BelongTo];
    }

    // The profile dialog gives its movie two input limits, MaidNameLengthMax and MaidDescLengthMax (UIMaidDialog,
    // uimaiddialog.cpp:371-372, maxChars1 and maxChars2; KR 12 and 16); which field takes which is in the movie,
    // so every text it edits is held to the larger. Before, any length was saved and shown to visitors. A limit of 0
    // (not ingested) leaves the length unchecked. Specialty is not one of the dialog's 12 fields
    // (UIMaidDialog::FUN_1412d8e10): the client sends back the text it holds, so the server keeps its own (KeepSpecialty).
    public static bool ProfileTextsFit(MaidProfile profile, int nameLengthMax, int descLengthMax) {
        int max = Math.Max(nameLengthMax, descLengthMax);
        return max <= 0 || EditedTexts(profile).All(text => text.Length <= max);
    }

    // The dialog's save checks the name with CBanTextChecker::CheckMaidProfileField (UIMaidDialog::FUN_1412d8e10,
    // uimaiddialog.cpp:463; commonstringtable.cpp:789), whose limit refuses a text shorter than 1 once trimmed
    // (ScanLimit, commonstringtable.cpp:693), so a name that is empty or only spaces is never sent. A profile is edited
    // only while the maid has no name (CanEditProfile), so such a save kept the profile open and counted maid_profile
    // on every send.
    public static bool HasName(MaidProfile profile) {
        return !string.IsNullOrWhiteSpace(profile.Name);
    }

    // The dialog's 12 fields, in its order: name, title, birthday, constellation, height, weight, special detail,
    // like, hate, hobby, owner name, belong to.
    public static IEnumerable<string> EditedTexts(MaidProfile profile) {
        return [profile.Name, profile.Title, profile.BirthDay, profile.Constellation, profile.Height, profile.Weight, profile.SpecialDetail,
            profile.Like, profile.Hate, profile.Hobby, profile.OwnerName, profile.BelongTo];
    }

    // The contract end after a salary payment of periodDays: from the current end, or from now once it has passed.
    public static long PaidUntil(long expiryTime, long now, int periodDays) {
        return Math.Max(expiryTime, now) + (long) Math.Max(periodDays, 0) * 24 * 60 * 60;
    }

    // A maid change scheduled on the field thread runs only while maid is still the placed maid of its uid (current,
    // read again on that thread): a maid removed or placed again meanwhile is left alone.
    public static bool StillPlaced(Maid? current, Maid maid) => current != null && ReferenceEquals(current, maid);

    // maidPay on the field thread: charge takes the salary and says whether it could; only a taken salary extends
    // the contract. The caller runs it after StillPlaced, so no salary is taken for a gone maid.
    public static bool Pay(Maid maid, Func<bool> charge, long now, int periodDays) {
        if (!charge()) {
            return false;
        }
        maid.ExpiryTime = PaidUntil(maid.ExpiryTime, now, periodDays);
        return true;
    }

    // Maid crafting (MaidCraftItem, CManufactureManager and UIManufactureDialog, client/ms2/manufacturemanager.cpp).
    // The results the client shows by number (CManufactureManager::GetMaidText).
    public const int CraftStarted = 1;
    public const int CraftReceived = 2;
    // A receive that gave the recipe's jackpot (GetMaidText case 3, the jackpot text and sounds); the dialog treats it
    // as a receive (FUN_1412e7170 refreshes on 2 and 3).
    public const int CraftJackpot = 3;
    public const int CraftCancelled = 4;
    public const int CraftNoRecord = 7;
    public const int CraftNotEnough = 8;
    public const int CraftNotReady = 0xd;
    public const int CraftExpired = 0x12;

    public static bool IsCrafting(Maid maid) => maid.CraftRecipeId != 0;

    // CManufacture::GetReadyTime.
    public static long CraftReadyTime(Maid maid) => maid.CraftStartTime + maid.CraftDuration;

    // The ingredient count a recipe takes at the ReduceMaidRecipe rate (CGameRule::FUN_14047b860, float math).
    public static int IngredientNeed(int count, float rate) {
        return rate > 0 ? (int) Math.Max(1.0f, count * (1.0f - rate)) : count;
    }

    // The affinity exp a finished recipe gives at the MaidExp rate (CGameRule::FUN_14047b7c0).
    public static int ExpGain(int exp, float rate) {
        return rate > 0 ? (int) Math.Max(exp, exp * (1.0 + rate)) : exp;
    }

    // The lead time of a recipe in seconds at the maid's mood (leadTimes[CMaid::GetMoodGrade]).
    public static int LeadTime(MaidTable.Recipe recipe, int mood) {
        int grade = MoodGrade(mood);
        return grade < recipe.LeadTimes.Length ? Math.Max(0, recipe.LeadTimes[grade]) : 0;
    }

    // The level a maid needs for a recipe of its group (CMaidRecipeGroupTable::GetRequireLevel); null when the group
    // does not list the recipe. The craft dialog lists CMaidRecipeGroupTable::Find(maid id), so the group is the
    // maid id.
    public static int? RequireLevel(IReadOnlyDictionary<int, IReadOnlyList<MaidTable.RecipeLevel>>? groups, int maidId, int recipeId) {
        if (groups == null || !groups.TryGetValue(maidId, out IReadOnlyList<MaidTable.RecipeLevel>? group)) {
            return null;
        }
        return group.FirstOrDefault(entry => entry.RecipeId == recipeId)?.RequireLevel;
    }

    // An owned item that counts toward an ingredient: by tag (any rarity) or by id. An id ingredient that is not
    // equipment (item type 1) needs the item's rank as its rarity when it has one; equipment takes any rarity (the
    // client's ingredient rarity, never set by the table). Expired items do not count, nor locked ones or ones still
    // unlocking (CItem::FUN_140528e20, the lock filter of the inventory count).
    public static bool Fills(MaidTable.Ingredient ingredient, Item item) {
        if (item.IsExpired() || item.IsLockedOrUnlocking() || item.Amount <= 0) {
            return false;
        }
        if (ingredient.Tag != ItemTag.None) {
            return item.Metadata.Property.Tag == ingredient.Tag;
        }
        if (item.Id != ingredient.ItemId) {
            return false;
        }
        int rarity = item.Metadata.Property.Type == 1 ? 0 : item.Metadata.Property.Rank ?? 0;
        return rarity == 0 || item.Rarity == rarity;
    }

    // The items (uid, amount) a recipe takes from owned at the ReduceMaidRecipe rate; null when they are short. An
    // item counts once across all the ingredients.
    public static List<(long Uid, int Amount)>? TakeIngredients(IList<Item> owned, MaidTable.Recipe recipe, float reduceRate) {
        var left = owned.ToDictionary(item => item.Uid, item => item.Amount);
        var taken = new List<(long Uid, int Amount)>();
        foreach (MaidTable.Ingredient ingredient in recipe.Ingredients) {
            int need = IngredientNeed(ingredient.Count, reduceRate);
            foreach (Item item in owned) {
                if (need <= 0) break;
                if (!Fills(ingredient, item)) continue;
                int take = Math.Min(need, left[item.Uid]);
                if (take <= 0) continue;
                left[item.Uid] -= take;
                need -= take;
                taken.Add((item.Uid, take));
            }
            if (need > 0) {
                return null;
            }
        }
        return taken.GroupBy(entry => entry.Uid).Select(group => (group.Key, group.Sum(entry => entry.Amount))).ToList();
    }

    // A recipe's workbench (WorkbenchType > 0): a cube with that icon code on a plot of the field the account owns
    // (CubeMapInformationService::FUN_1410d2fb0). ownedCubes are the cubes of those plots.
    public static bool HasWorkbench(int workbenchType, IEnumerable<PlotCube> ownedCubes) {
        return workbenchType <= 0 || ownedCubes.Any(cube => cube.Metadata.Property.IconCode == workbenchType);
    }

    // MaidCraftItem 5, the craft dialog's debug craft (OnCraftAdmin; the button is shown only in debug mode), is for
    // AdminPermissions.Debug.
    public static bool CanDebugCraft(AdminPermissions permissions) => permissions.HasFlag(AdminPermissions.Debug);

    // Whether the owner may start recipe with maid (the request names it): the maid crafts nothing yet, its group
    // lists the recipe at a level it has. The contract and the ingredients are checked after (CraftExpired,
    // CraftNotEnough).
    public static bool CanStart(Maid maid, long accountId, MaidTable.Recipe? recipe,
                                IReadOnlyDictionary<int, IReadOnlyList<MaidTable.RecipeLevel>>? groups) {
        if (recipe == null || maid.OwnerId != accountId || IsCrafting(maid)) {
            return false;
        }
        int? level = RequireLevel(groups, maid.MaidId, recipe.Id);
        return level != null && level <= maid.Level;
    }

    public static void StartCraft(Maid maid, MaidTable.Recipe recipe, long now) {
        maid.CraftRecipeId = recipe.Id;
        maid.CraftStartTime = now;
        maid.CraftDuration = LeadTime(recipe, maid.Mood);
    }

    // The receive check: CraftNoRecord without a craft, CraftNotReady before the ready time, else CraftReceived.
    public static int ReceiveResult(Maid maid, long now) {
        if (!IsCrafting(maid)) {
            return CraftNoRecord;
        }
        return CraftReadyTime(maid) <= now ? CraftReceived : CraftNotReady;
    }

    // The answer to a receive whose clear of the stored craft failed (another channel changed it first, the row
    // is gone or the database failed), from the copy as read again: no product was given, so never
    // CraftReceived; null sends no result, only the craft record.
    public static int? FailedReceiveResult(Maid maid, long now) {
        int result = ReceiveResult(maid, now);
        return result == CraftReceived ? null : result;
    }

    // The chance (0..1) that a receive of recipe gives its jackpot: the recipe's JackpotRate (MaidRecipeSvr.xml) times
    // the JackpotRate of the maid's grade (MaidGradeInfo.xml; 1 for a grade it does not list, KR lists 0 to 6). Both
    // tables are the server pack's. The client loads MaidGradeInfo (CMaidGradeJockpotTable::Load @0x1406847c0,
    // commonfiles/maidgradejockpottable.cpp:112), but nothing calls its rate getter (GetJackpotRate @0x140684b00,
    // which answers 0 for an unlisted grade), so the client rolls no jackpot of its own. Inferred here:
    // the grade is the maid furnishing's rarity (grades 0 to 6 as rarities); JackpotMood and the Feel*Rate columns
    // are not used, as nothing says how they apply.
    public static double JackpotChance(MaidTable.Recipe recipe, IReadOnlyDictionary<int, float>? gradeRates, int grade) {
        if (recipe.Jackpot == null) {
            return 0;
        }
        float gradeRate = gradeRates != null && gradeRates.TryGetValue(grade, out float rate) ? rate : 1f;
        return Math.Clamp((double) recipe.Jackpot.Rate * gradeRate, 0, 1);
    }

    // A received or cancelled craft leaves the maid free.
    public static void ClearCraft(Maid maid) {
        maid.CraftRecipeId = 0;
        maid.CraftStartTime = 0;
        maid.CraftDuration = 0;
    }

    // The affinity and mood a finished recipe gives; returns the exp gained.
    public static int Finish(Maid maid, MaidTable.Recipe recipe, float expRate, IReadOnlyDictionary<int, int> exps, int affinityMax) {
        int exp = ExpGain(recipe.MaidExp, expRate);
        AddExp(maid, exp, exps, affinityMax);
        AddMood(maid, recipe.MaidMood);
        ClearCraft(maid);
        return exp;
    }

    // The maid dialog's debug buttons (Maid modes 5-9; 10 is Expiry). Mood moves by moodStep.
    public enum DebugCommand { AffinityGrade = 5, AffinityUp = 6, AffinityReset = 7, MoodUp = 8, MoodDown = 9, Expiry = 10 }

    // Applies a debug button to maid: Expiry moves the contract end by seconds, earlier for flag 0, later for 1.
    public static void ApplyDebug(Maid maid, DebugCommand command, byte flag, long seconds, IReadOnlyDictionary<int, int> exps,
                                  int affinityMax, int moodStep) {
        switch (command) {
            case DebugCommand.AffinityGrade:
                AddLevel(maid, 1, affinityMax, exps.Count);
                break;
            case DebugCommand.AffinityUp:
                AddExp(maid, exps.GetValueOrDefault(maid.Level), exps, affinityMax);
                break;
            case DebugCommand.AffinityReset:
                ResetLevel(maid);
                break;
            case DebugCommand.MoodUp:
                AddMood(maid, moodStep);
                break;
            case DebugCommand.MoodDown:
                AddMood(maid, -moodStep);
                break;
            case DebugCommand.Expiry:
                maid.ExpiryTime += flag == 0 ? -Math.Max(0, seconds) : Math.Max(0, seconds);
                break;
        }
    }

    // The first talk state of a maid npc, from its randomPick states (Chosen here: the data gives no rule). Each maid
    // script has pick states behind maid_auth="1" (the owner's greetings, 1-6 and 9001-9003) and one pick state with
    // no scriptCondition row, 100, the guest greeting (its choices go to 101-106). No scriptCondition row of any
    // maid has another maid_auth value, so the data cannot keep 100 from the owner. Here a pick state with no
    // condition row is used only when no conditioned pick state passes: the owner gets an owner greeting, a guest 100.
    // Other npcs keep all of them.
    public static List<T> PickStates<T>(bool maid, List<T> passed, List<T> unconditioned) {
        if (maid) {
            return passed.Count > 0 ? passed : unconditioned;
        }
        return [.. passed, .. unconditioned];
    }
}
