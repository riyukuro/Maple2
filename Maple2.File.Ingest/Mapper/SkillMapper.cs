using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using M2dXmlGenerator;
using Maple2.File.IO;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Utils;
using Maple2.File.Parser;
using Maple2.File.Parser.Xml.Skill;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Tools;

namespace Maple2.File.Ingest.Mapper;

public class SkillMapper : TypeMapper<StoredSkillMetadata> {
    private readonly SkillParser parser;
    private readonly SkillMoveTypes moveTypes;
    private readonly SkillAttackDirections directions;

    // The played client's own skill data (PlayedClientSkills); empty without a played client.
    private readonly Dictionary<int, PlayedClientSkills.Entry> played = [];
    // The played client's skill-hit effects by skill and level (PlayedClientActionAdditionals), and the effect ids and
    // levels of the data pack, which the ones added must have; empty without a played client.
    private readonly Dictionary<(int SkillId, short Level), PlayedClientActionAdditionals.LevelUses> clientEffects = [];
    private readonly HashSet<(int Id, short Level)> packEffects = [];
    // The played client's attackMethodType of each attack of its levels (PlayedClientSkills.ReadAttackMethods); empty
    // without a played client.
    private readonly Dictionary<(int Skill, short Level, int Motion, int Attack), (int Method, string Point)> clientAttackMethods = [];
    private int attackMethodPointMismatches;
    // The played client's splashActiveSkillID lists (PlayedClientSkills.ReadSplashActive); empty without a played client.
    private readonly Dictionary<(int Skill, short Level, int Motion, int Attack), (int[] Ids, string Point)> clientSplashActive = [];
    private int splashActivePointMismatches;
    // The played client's unrideOnHit of each attack that has one (PlayedClientSkills.ReadAttackUnrides); empty without
    // a played client.
    private readonly Dictionary<(int Skill, short Level, int Motion, int Attack), (int Unride, string Point)> clientUnrides = [];
    private int clientUnridesTaken, unridePointMismatches;
    // The played client's level cooldowns in milliseconds (PlayedClientSkills.ReadLevelCooldowns); empty without a
    // played client.
    private readonly Dictionary<(int Skill, short Level), int> clientCooldowns = [];
    private int clientCooldownsTaken;
    // The played client's level spirit and stamina costs (PlayedClientSkills.ReadLevelCosts); empty without a played
    // client.
    private readonly Dictionary<(int Skill, short Level), (int Sp, int Ep)> clientCosts = [];
    private int clientCostsTaken;
    // The played client's attack damage rates (PlayedClientSkills.ReadAttackDamageRates); empty without a played
    // client.
    private readonly Dictionary<(int Skill, short Level, int Motion, int Attack), (float Rate, string Point)> clientDamageRates = [];
    private int clientDamageRatesTaken;
    private int damageRatePointMismatches;
    // The played client's attack range shapes and target counts (PlayedClientSkills.ReadAttackRanges); empty without
    // a played client.
    private readonly Dictionary<(int Skill, short Level, int Motion, int Attack), PlayedClientSkills.AttackRange> clientRanges = [];
    private int clientRangesTaken;
    private int clientStateHitsTaken;
    private int clientTargetCountsTaken;
    private int clientTargetCountsZero;
    private int rangePointMismatches;
    // The played client's motion sequence speeds, move distances and splash life ticks
    // (PlayedClientSkills.ReadMotionTimings); empty without a played client.
    private readonly Dictionary<(int Skill, short Level, int Motion), PlayedClientSkills.MotionTiming> clientMotions = [];
    private int clientMotionsTaken;
    private int motionPointMismatches;
    // The data pack attacks put in the played client's order (MotionAttacks).
    private int clientAttacksMoved, clientAttacksBuilt, packAttacksDropped, clientSplashesAdded, clientSplashValues, clientMotionListsTaken;
    // The data pack's link rows the played client lacks, left out (DropLinksClientLacks): skill, level, motion and
    // attack (-1 for the level's own rows) and the row's skill ids.
    private readonly List<(int Skill, short Level, int Motion, int Attack, string Ids)> linksDropped = [];
    // The played client's attack pushes (PlayedClientSkills.ReadAttackPushes); empty without a played client.
    private readonly Dictionary<(int Skill, short Level, int Motion, int Attack), (PlayedClientSkills.AttackPush Push, string Point)> clientPushes = [];
    private int clientPushesTaken;
    // The played client's attack arrows (PlayedClientSkills.ReadAttackArrows); empty without a played client.
    private readonly Dictionary<(int Skill, short Level, int Motion, int Attack), (PlayedClientSkills.AttackArrow Arrow, string Point)> clientArrows = [];
    private int clientArrowsTaken;
    private int arrowPointMismatches;
    private int pushPointMismatches;
    // The skills a server pack changed in the played client, null without one.
    private readonly PackSkills? packSkills;
    // The played client's skills and levels as its SkillData::Load takes them (PlayedClientSkills.SelectSkills), to add
    // the levels and skills the data pack lacks (PlayedClientSkills.BuildLevel); empty without a played client.
    private readonly Dictionary<int, (System.Xml.XmlElement Skill, List<(short Value, System.Xml.XmlElement Level)> Levels)> playedSkills = [];
    // Per field of the skill's basic and of its attacks, how many the played client's value replaced the data pack's
    // (WithClientProperty, WithClientState, WithClientAttack): taken where the two differ, same where they agree. The
    // data pack's skills the client lacks and the attacks of levels it lacks keep the data pack's.
    private readonly SortedDictionary<string, (int Taken, int Same)> clientFields = new(StringComparer.Ordinal);
    private int packOnlySkills, packOnlyLevelAttacks;

    // The data pack and the played client, for the skills a player's client can cast (PlayerSkillSources).
    private readonly M2dReader xmlReader;
    private readonly M2dReader? playedReader;
    // The skills each data pack skill's cast turns into (combo output, change skill, default skill, jump), filled by MapSkills.
    private readonly Dictionary<int, HashSet<int>> castEdges = [];

    // Whether the effect ingest takes over an effect only the played client has (AdditionalEffectMapper.LeftOut), so a
    // use of it is kept: one whose <SpecialAbility> it reads counts too (before: "SpecialAbility" stayed unread).
    public static bool PlayedOnlyTakenOver(int id, PlayedClientAdditionalEffects.Entry entry, ClientSpecialAbility? abilities, FinalStatusRows? finals) {
        return entry.Rows.Count > 0 && AdditionalEffectMapper.LeftOut(id, entry, abilities, finals, out _).Count == 0;
    }

    public SkillMapper(M2dReader xmlReader, string language, M2dReader? playedReader = null, PackSkills? packSkills = null) {
        this.packSkills = packSkills;
        parser = new SkillParser(xmlReader, language);
        this.xmlReader = xmlReader;
        this.playedReader = playedReader;
        if (playedReader != null) {
            played = PlayedClientSkills.Read(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)));
            Console.WriteLine($"Skills in the played client's skill data: {played.Count} ({played.Values.Count(entry => PlayedClientSkills.UnrideMainType(entry.MainType))} of a main type that leaves the ride, {played.Values.Count(entry => entry.RechargeMaxCount > 0)} with recharge uses, {played.Values.Count(entry => entry.Weapons.Length > 0)} with hand weapons, {played.Values.Count(entry => entry.SplashMaxCount > 0)} with a region limit, {played.Values.Count(entry => entry.ChargingSkill)} charging skills)");
            clientEffects = PlayedClientActionAdditionals.Read(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)), out int unsupported, ClientListedRows.Available, SelectLevel);
            foreach ((int effectId, IList<Maple2.File.Parser.Xml.AdditionalEffect.AdditionalEffectData> datas) in new AdditionalEffectParser(xmlReader).Parse()) {
                foreach (Maple2.File.Parser.Xml.AdditionalEffect.AdditionalEffectData data in datas) {
                    packEffects.Add((effectId, data.BasicProperty.level));
                }
            }
            // And the played client's levels of effects the pack lacks, or has with fewer levels, that the effect ingest
            // takes over (AdditionalEffectMapper.ClientOnly): Focused Fire 10600181's charge 10600280, Critical Step's
            // 10700181 from level 2.
            var abilities = new ClientSpecialAbility(playedReader, xmlReader);
            var finals = new FinalStatusRows(xmlReader);
            foreach ((int effectId, PlayedClientAdditionalEffects.Entry whole) in PlayedClientAdditionalEffects.Read(playedReader.Files
                         .Where(file => PlayedClientAdditionalEffects.IsAdditionalFile(file.Name)).Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available)) {
                PlayedClientAdditionalEffects.Entry entry = AdditionalEffectMapper.ClientOnly(whole, level => packEffects.Contains((effectId, level)));
                if (!PlayedOnlyTakenOver(effectId, entry, abilities, finals)) {
                    continue;
                }
                foreach (short level in entry.Rows.Keys) {
                    packEffects.Add((effectId, level));
                }
            }
            Console.WriteLine($"Skill levels with effects in the played client's skill data: {clientEffects.Count} ({unsupported} effect rows left out for a condition the ingest does not read)");
            clientAttackMethods = PlayedClientSkills.ReadAttackMethods(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available, SelectLevel);
            Console.WriteLine($"Skill attacks in the played client's skill data: {clientAttackMethods.Count} ({clientAttackMethods.Values.Count(entry => entry.Method == 1)} of attack method type 1)");
            clientSplashActive = PlayedClientSkills.ReadSplashActive(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available, SelectLevel);
            Console.WriteLine($"Skill attacks with splash skills to fire in the played client's skill data: {clientSplashActive.Count}");
            clientUnrides = PlayedClientSkills.ReadAttackUnrides(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available, SelectLevel);
            Console.WriteLine($"Skill attacks with unrideOnHit in the played client's skill data: {clientUnrides.Count}");
            clientCooldowns = PlayedClientSkills.ReadLevelCooldowns(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available, SelectLevel);
            Console.WriteLine($"Skill levels with a cooldown in the played client's skill data: {clientCooldowns.Count}");
            clientCosts = PlayedClientSkills.ReadLevelCosts(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available, SelectLevel);
            Console.WriteLine($"Skill levels in the played client's skill data (spirit and stamina cost): {clientCosts.Count}");
            clientDamageRates = PlayedClientSkills.ReadAttackDamageRates(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available, SelectLevel);
            Console.WriteLine($"Skill attacks in the played client's skill data (damage rate): {clientDamageRates.Count}");
            clientRanges = PlayedClientSkills.ReadAttackRanges(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available, SelectLevel);
            Console.WriteLine($"Skill attacks in the played client's skill data (range and target count): {clientRanges.Count}");
            clientMotions = PlayedClientSkills.ReadMotionTimings(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available, SelectLevel);
            Console.WriteLine($"Skill motions in the played client's skill data: {clientMotions.Count}");
            clientPushes = PlayedClientSkills.ReadAttackPushes(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available, SelectLevel);
            Console.WriteLine($"Skill attacks in the played client's skill data (push): {clientPushes.Count}");
            clientArrows = PlayedClientSkills.ReadAttackArrows(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available, SelectLevel);
            Console.WriteLine($"Skill attacks in the played client's skill data (arrow): {clientArrows.Count}");
            playedSkills = PlayedClientSkills.SelectSkills(playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)), ClientListedRows.Available, SelectLevel);
        }
        moveTypes = new SkillMoveTypes(xmlReader);
        Console.WriteLine($"Skill motions with a move type: {moveTypes.Count} ({moveTypes.Conflicts} given two types)");
        directions = new SkillAttackDirections(xmlReader);
        Console.WriteLine($"Skill attacks with a target order other than nearest first: {directions.Count} ({directions.Conflicts} given two orders)");
    }

    // Of two of a skill's levels with the same value, the one the client's FUN_14028faa0 keeps
    // (CFeatureManager::SelectFeatureElement).
    private static System.Xml.XmlElement SelectLevel(System.Xml.XmlElement a, System.Xml.XmlElement b) =>
        PlayedNpcStats.SelectFeatureElement(a, b, feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale);

    // A skill no client path gives to a player is marked NoPlayerSource (PlayerSkillSources): the cast handler refuses
    // it outside the job trees. Nothing is marked without a played client or without the item ingest's items.
    protected override IEnumerable<StoredSkillMetadata> Map() {
        List<StoredSkillMetadata> skills = MapSkills().ToList();
        // The global client is the pack's own: its kinds stand on the skills already and no played client is needed.
        if ((!ClientVersion.IsGms2 && (playedReader == null || played.Count == 0)) || ItemMapper.ItemMetadataById.Count == 0) {
            return skills;
        }
        foreach ((int id, (System.Xml.XmlElement skill, _)) in playedSkills) {
            AddCastEdges(id, PlayerSkillSources.Edges(skill));
        }
        var granted = new HashSet<int>();
        var normalAttacks = new HashSet<int>();
        // The skill sets (both readers' rows of a set together), the sets a mount gives and the sets an effect gives.
        var skillSets = new Dictionary<int, HashSet<int>>();
        var rideSetIds = new HashSet<int>();
        var effectSetIds = new HashSet<int>();
        foreach (M2dReader reader in ClientVersion.IsGms2 ? [xmlReader] : new[] { xmlReader, playedReader! }) {
            foreach (Maple2.File.IO.Crypto.Common.PackFileEntry file in reader.Files.Where(file => file.Name.StartsWith("table/"))) {
                switch (Path.GetFileName(file.Name)) {
                    case "job.xml":
                        granted.UnionWith(PlayerSkillSources.TreeSkills(reader.GetXmlDocument(file)));
                        break;
                    case "skillset.xml":
                        foreach ((int setId, int[] setSkills) in PlayerSkillSources.SkillSets(reader.GetXmlDocument(file))) {
                            if (!skillSets.TryGetValue(setId, out HashSet<int>? held)) {
                                skillSets[setId] = held = [];
                            }
                            held.UnionWith(setSkills);
                        }
                        break;
                    case "weaponaction.xml":
                        normalAttacks.UnionWith(PlayerSkillSources.NormalAttacks(reader.GetXmlDocument(file)));
                        break;
                    case "constants.xml":
                        granted.UnionWith(PlayerSkillSources.ConstantSkills(reader.GetXmlDocument(file)));
                        break;
                }
            }
            foreach (Maple2.File.IO.Crypto.Common.PackFileEntry file in reader.Files.Where(file => file.Name.StartsWith("riding/"))) {
                rideSetIds.UnionWith(PlayerSkillSources.RideSkillSets(reader.GetXmlDocument(file)));
            }
            foreach (Maple2.File.IO.Crypto.Common.PackFileEntry file in reader.Files.Where(file => file.Name.StartsWith("additionaleffect/"))) {
                effectSetIds.UnionWith(PlayerSkillSources.EffectSkillSets(reader.GetXmlDocument(file)));
            }
        }
        // A mount's set (no effect gives it) counts only while on that mount (RideSkillSets); the other sets always.
        Dictionary<int, int[]> rideSets = skillSets
            .Where(entry => rideSetIds.Contains(entry.Key) && !effectSetIds.Contains(entry.Key))
            .ToDictionary(entry => entry.Key, entry => entry.Value.ToArray());
        foreach ((int setId, HashSet<int> setSkills) in skillSets) {
            if (!rideSets.ContainsKey(setId)) {
                granted.UnionWith(setSkills);
            }
        }
        foreach (ItemMetadata item in ItemMapper.ItemMetadataById.Values) {
            if (item.Skill is { } itemSkill) {
                granted.Add(itemSkill.Id);
                granted.Add(itemSkill.WeaponId);
            }
        }
        // The skills that need no learning. A global normal attack is cast by id from the weapon held (weaponaction.xml);
        // a skill set's attack has sub type 1 too, so the sub type does not tell one.
        HashSet<int> free = ClientVersion.IsGms2
            ? skills.Where(skill => GlobalSkillKinds.NeedsNoLearning(skill.Property) || normalAttacks.Contains(skill.Id))
                .Select(skill => skill.Id).ToHashSet()
            : PlayerSkillSources.NoLearnSkills(played.ToDictionary(entry => entry.Key, entry => entry.Value.MainType));
        HashSet<int> castable = PlayerSkillSources.Castable(free, castEdges, granted.Concat(rideSets.Values.SelectMany(setSkills => setSkills)));
        Dictionary<int, int[]> rideOnly = PlayerSkillSources.RideOnlySkills(free, castEdges, granted, rideSets);
        int marked = 0;
        int rideMarked = 0;
        for (int i = 0; i < skills.Count; i++) {
            if (!castable.Contains(skills[i].Id)) {
                skills[i] = skills[i] with { Property = skills[i].Property with { NoPlayerSource = true } };
                marked++;
            } else if (rideOnly.TryGetValue(skills[i].Id, out int[]? sets)) {
                skills[i] = skills[i] with { Property = skills[i].Property with { RideSkillSets = sets } };
                rideMarked++;
            }
        }
        Console.WriteLine($"Skills no client path gives to a player (refused outside the job trees): {marked} of {skills.Count} ({castable.Count} castable)");
        Console.WriteLine($"Skills only a mount's skill set gives (refused off those mounts): {rideMarked} ({rideSets.Count} mount skill sets, {effectSetIds.Count} effect skill sets)");
        return skills;
    }

    private void AddCastEdges(int id, IEnumerable<int> targets) {
        foreach (int target in targets) {
            if (target == 0 || target == id) {
                continue;
            }
            if (!castEdges.TryGetValue(id, out HashSet<int>? set)) {
                castEdges[id] = set = [];
            }
            set.Add(target);
        }
    }

    private IEnumerable<StoredSkillMetadata> MapSkills() {
        List<long> magicPaths = [];
        List<long> cubeMagicPaths = [];
        int clientAdded = 0, clientUnmatched = 0, clientSkills = 0, clientRowsChanged = 0;
        int playedLevelsAdded = 0, playedSkillsAdded = 0, playedLevelsOfPackSkills = 0, playedLevelsOfItemSkills = 0;
        var packIds = new HashSet<int>();
        foreach ((int id, string name, SkillData data) in parser.Parse()) {
            packIds.Add(id);
            if (data.basic == null) continue; // Old_JobChange_01
            PlayedClientSkills.Entry? client = played.TryGetValue(id, out PlayedClientSkills.Entry entry) ? entry : null;
            Debug.Assert(data.basic.kinds.groupIDs.Length <= 1);
            AddCastEdges(id, data.level.SelectMany(level => (level.combo?.outputSkill ?? []).Concat(level.changeSkill?.changeSkillID ?? []))
                .Append(data.basic.stateAttr.useDefaultSkillID).Append(data.basic.kinds.jump));


            // Note: 90000775 has cubeMagicPathID="2147483647" which should be cubeMagicPathID="9000073111"
            Dictionary<short, SkillMetadataLevel> levels = data.level.ToDictionary(
                level => level.value,
                level => new SkillMetadataLevel(
                    // The played client's hand weapons, cast flags, required effects, refused effect groups and level cooldown stand in for the data pack's (PlayedClientSkills).
                    Condition: WithClientCooldown(id, level.value, client is { } played ? level.beginCondition.Convert() with {
                        Weapon = played.Weapons.Select(weapon =>
                        new BeginConditionWeapon(new ItemType(1, (byte) weapon.LeftHand), new ItemType(1, (byte) weapon.RightHand))).ToArray(),
                        OnlyShadowWorld = played.OnlyShadowWorld,
                        OnlyFlyableMap = played.OnlyFlyableMap,
                        AllowOnBattleMount = played.AllowBattleRiding,
                        OnlyOnBattleMount = played.OnlyBattleRiding,
                        RequireEffects = played.RequireEffects,
                        NotEffectGroups = played.NotEffectGroups,
                        CooldownShownInUi = played.CooldownShownInUi,
                    }
                        : ClientVersion.IsGms2 ? level.beginCondition.Convert().WithGlobalNeeds(level.beginCondition) : level.beginCondition.Convert()),
                    Change: level.changeSkill?.Convert(),
                    AutoTargeting: level.autoTargeting?.Convert(),
                    Consume: new SkillMetadataConsume(
                        Meso: level.consume.money,
                        UseItem: level.consume.useItem,
                        HpRate: level.consume.hpRate,
                        Stat: WithClientCost(id, level.value, level.consume.stat.ToDictionary()),
                        TakesItem: TakesItem(level.targetItem)),
                    Detect: new SkillMetadataDetect(
                        IncludeCaster: level.detectProperty?.includeCaster == 1,
                        Distance: level.detectProperty?.distance ?? 0),
                    Recovery: new SkillMetadataRecovery(
                        SpValue: level.recoveryProperty.spValue,
                        SpRate: level.recoveryProperty.spRate),
                    Skills: LevelSkills(id, level),
                    Motions: Motions(id, level),
                    Upgrade: level.upgrade == null ? null : new SkillMetadataUpgrade(
                        Level: level.upgrade.level,
                        SkillIds: level.upgrade.skillIDs,
                        SkillLevels: level.upgrade.skillLevels,
                        QuestIds: level.upgrade.questIDs),
                    OnlyManualActiveSplash: level.splashManualActiveProperty?.onlyManualActiveSplash == true,
                    Sensor: Sensor(id, ConvertSensor(level.sensorProperty))
                ));

            // The played client's levels of the skill that the data pack lacks (PlayedClientSkills.BuildLevel), with
            // what the client does not read taken from the data pack's nearest level (PlayedClientSkills.WithPackLevel):
            // an item skill's level stays an item skill's.
            if (playedSkills.TryGetValue(id, out var playedSkill)) {
                short[] packValues = levels.Keys.Order().ToArray();
                foreach ((short value, System.Xml.XmlElement level) in playedSkill.Levels) {
                    if (value < 1 || levels.ContainsKey(value)) {
                        continue;
                    }
                    SkillMetadataLevel built = PlayedClientSkills.BuildLevel(playedSkill.Skill, level);
                    if (PlayedClientSkills.NearestLevel(packValues, value) is { } nearest) {
                        built = PlayedClientSkills.WithPackLevel(built, levels[nearest]);
                        playedLevelsOfPackSkills++;
                        if (built.Consume.UseItem) playedLevelsOfItemSkills++;
                    }
                    levels.Add(value, built);
                    playedLevelsAdded++;
                }
            }

            // The played client's effects of a level or attack on the data pack's rows, with those the rows lack
            // (PlayedClientActionAdditionals.Merge).
            AddClientEffects(id, levels, ref clientAdded, ref clientUnmatched, ref clientSkills, ref clientRowsChanged);

            ActorState skillState = string.IsNullOrEmpty(data.basic.kinds.state)
                ? ActorState.None
                : Enum.GetValues<ActorState>()
                    .FirstOrDefault(enumValue =>
                        enumValue.GetType()
                            .GetField(enumValue.ToString())
                            ?.GetCustomAttribute<DescriptionAttribute>()
                            ?.Description == data.basic.kinds.state);
            var property = new SkillMetadataProperty(
                Type: (SkillType) data.basic.kinds.type,
                SubType: (SkillSubType) data.basic.kinds.subType,
                RangeType: (RangeType) data.basic.kinds.rangeType,
                AttackType: (AttackType) data.basic.ui.attackType,
                Element: (Element) data.basic.kinds.element,
                State: skillState,
                ContinueSkill: data.basic.kinds.continueSkill,
                SpRecoverySkill: data.basic.kinds.spRecoverySkill,
                ImmediateActive: data.basic.kinds.immediateActive,
                UnrideOnHit: data.basic.kinds.unrideOnHit,
                UnrideOnUse: data.basic.kinds.unrideOnUse,
                ReleaseObjectWeapon: data.basic.kinds.releaseObjectWeapon,
                Emotion: data.basic.kinds.emotion,
                SkillGroup: data.basic.kinds.groupIDs.FirstOrDefault(),
                MaxLevel: levels.Keys.Max(),
                MainType: ClientVersion.IsGms2
                    ? GlobalSkillKinds.MainType((SkillType) data.basic.kinds.type, data.basic.kinds.subType, skillState, data.basic.kinds.emotion, data.basic.kinds.emotionType)
                    : client?.MainType ?? 0,
                DisableWater: data.basic.kinds.disableWater,
                MagicControl: client is { } clientEntry ? clientEntry.MagicControl : PackMagicControl(data.level),
                JumpSkillId: data.basic.kinds.jump);
            int rechargeOrigin = client?.RechargeOriginId ?? data.basic.stateAttr.rechargeOriginSkillID;
            if (rechargeOrigin == id) {
                rechargeOrigin = 0;
            }
            var state = new SkillMetadataState(
                InBattle: data.basic.stateAttr.battle == 1,
                SuperArmor: (SuperArmor) data.basic.stateAttr.superArmor,
                UseInGameTime: data.basic.stateAttr.useInGameTime == 1,
                IgnoreReduceCooldown: data.basic.stateAttr.ignoreReduceCooldown == 1,
                CooldownGroupId: data.basic.stateAttr.cooldownGroupID,
                RechargeMaxCount: client?.RechargeMaxCount ?? data.basic.stateAttr.rechargeMaxCount,
                RechargeShared: rechargeOrigin != 0,
                ClearCooldownOnPvpZone: data.basic.stateAttr.clearCooldownFromPVPZone != 0,
                SuperArmorApplyField: data.basic.stateAttr.superArmorApplyFieldType,
                SplashMaxCount: client?.SplashMaxCount ?? data.basic.stateAttr.splashMaxCount,
                // The global data has it on each level's combo, the same on all levels of a skill.
                ChargingSkill: ClientVersion.IsGms2 ? data.level.Any(level => level.combo is { chargingSkill: not 0 }) : client?.ChargingSkill ?? false,
                RechargeOriginId: rechargeOrigin);
            if (playedSkills.TryGetValue(id, out var playedBasic)) {
                property = WithClientProperty(property, PlayedClientSkills.BuildProperty(playedBasic.Skill, property.MaxLevel));
                state = WithClientState(state, PlayedClientSkills.BuildState(id, playedBasic.Skill));
            } else if (playedSkills.Count > 0) {
                packOnlySkills++;
            }
            if (packSkills != null && !packSkills.Lay(id, ref property, ref state, levels)) {
                continue; // the server pack took it out of the played client
            }

            yield return new StoredSkillMetadata(
                Id: id,
                Name: name,
                Property: property,
                State: state,
                Levels: levels
            );
        }
        // The played client's skills that the data pack lacks: the client casts them and fires them from other skills'
        // attacks like any other (PlayedClientSkills.BuildLevel, BuildProperty, BuildState).
        Dictionary<int, string> names = playedSkills.Count > 0 ? parser.LoadSkillNames() : [];
        foreach ((int id, (System.Xml.XmlElement skill, List<(short Value, System.Xml.XmlElement Level)> playedLevels)) in playedSkills.OrderBy(entry => entry.Key)) {
            if (packIds.Contains(id)) {
                continue;
            }
            var levels = new Dictionary<short, SkillMetadataLevel>();
            foreach ((short value, System.Xml.XmlElement level) in playedLevels) {
                if (value >= 1) {
                    levels.TryAdd(value, PlayedClientSkills.BuildLevel(skill, level));
                }
            }
            if (levels.Count == 0) {
                continue;
            }
            AddClientEffects(id, levels, ref clientAdded, ref clientUnmatched, ref clientSkills, ref clientRowsChanged);
            playedSkillsAdded++;
            playedLevelsAdded += levels.Count;
            yield return new StoredSkillMetadata(
                Id: id,
                Name: names.GetValueOrDefault(id, string.Empty),
                Property: PlayedClientSkills.BuildProperty(skill, levels.Keys.Max()),
                State: PlayedClientSkills.BuildState(id, skill),
                Levels: levels);
        }
        if (playedSkills.Count > 0) {
            Console.WriteLine($"Skills and levels added from the played client's skill data: {playedSkillsAdded} skills, {playedLevelsAdded} levels ({playedLevelsOfPackSkills} levels of data pack skills given the rest of their condition and the item use from the nearest data pack level, {playedLevelsOfItemSkills} of them an item skill's)");
        }
        if (clientEffects.Count > 0) {
            Console.WriteLine($"Skill effects added from the played client's skill data: {clientAdded} in {clientSkills} skills ({clientUnmatched} attack effects with no attack of their point)");
            Console.WriteLine($"Skill effect rows given the played client's level, link, chance or buff tests: {clientRowsChanged}");
        }
        if (clientSplashActive.Count > 0) {
            Console.WriteLine($"Skill attacks whose played splash skills to fire have another point: {splashActivePointMismatches} (left out)");
        }
        if (clientUnrides.Count > 0) {
            Console.WriteLine($"Skill attacks given the played client's unrideOnHit: {clientUnridesTaken} ({unridePointMismatches} with another point at that place, left out)");
        }
        if (clientAttackMethods.Count > 0) {
            Console.WriteLine($"Skill attacks whose played attack method has another point: {attackMethodPointMismatches} (the data pack's kept)");
        }
        if (clientCooldowns.Count > 0) {
            Console.WriteLine($"Skill levels given the played client's cooldown over the data pack's: {clientCooldownsTaken}");
        }
        if (clientCosts.Count > 0) {
            Console.WriteLine($"Skill levels given the played client's spirit and stamina cost over the data pack's: {clientCostsTaken}");
        }
        if (clientDamageRates.Count > 0) {
            Console.WriteLine($"Skill attacks given the played client's damage rate over the data pack's: {clientDamageRatesTaken} ({damageRatePointMismatches} with another point at that place, the data pack's kept)");
        }
        if (clientRanges.Count > 0) {
            Console.WriteLine($"Skill attacks given the played client's range shape over the data pack's: {clientRangesTaken}, target count: {clientTargetCountsTaken} ({rangePointMismatches} with another point at that place, the data pack's kept; {clientTargetCountsZero} with no client target count, the data pack's kept)");
            Console.WriteLine($"Skill attacks given the played client's stateHitIgnore or stateHitOnly: {clientStateHitsTaken}");
        }
        if (clientPushes.Count > 0) {
            Console.WriteLine($"Skill attacks given the played client's push over the data pack's: {clientPushesTaken} ({pushPointMismatches} with another point at that place, the data pack's kept)");
        }
        if (clientArrows.Count > 0) {
            Console.WriteLine($"Skill attacks given the played client's arrow over the data pack's: {clientArrowsTaken} ({arrowPointMismatches} with another point at that place, the data pack's kept)");
        }
        if (playedSkills.Count > 0) {
            Console.WriteLine($"Skill attacks put in the played client's order: {clientAttacksMoved} data pack attacks at another place, {clientAttacksBuilt} built from the client's row, {packAttacksDropped} data pack attacks the client lacks left out; {clientSplashesAdded} splash rows of the client's attacks added, {clientSplashValues} given the client's values; {clientMotionListsTaken} levels given the client's motions (another motion count)");
            int attackRows = linksDropped.Count(row => row.Attack >= 0), levelRows = linksDropped.Count - attackRows;
            Console.WriteLine($"Data pack link rows the played client lacks left out: {attackRows} attack rows in {linksDropped.Where(row => row.Attack >= 0).Select(row => row.Skill).Distinct().Count()} skills, {levelRows} level rows in {linksDropped.Where(row => row.Attack < 0).Select(row => row.Skill).Distinct().Count()} skills");
            foreach ((int skill, short value, int motionIndex, int attackIndex, string ids) in linksDropped) {
                Console.WriteLine(attackIndex < 0 ? $"  link left out: {skill} level {value} -> {ids}" : $"  link left out: {skill} level {value} motion {motionIndex} attack {attackIndex} -> {ids}");
            }
        }
        if (playedSkills.Count > 0) {
            Console.WriteLine($"Skill basic and attack values given the played client's over the data pack's, per field (taken where they differ / same): {string.Join(", ", clientFields.Select(field => $"{field.Key} {field.Value.Taken}/{field.Value.Same}"))}; the data pack's kept for {packOnlySkills} skills the client lacks and {packOnlyLevelAttacks} attacks of levels the client lacks");
        }
        if (clientMotions.Count > 0) {
            Console.WriteLine($"Skill motions given the played client's sequence name, sequence speed, move distance and splash life tick over the data pack's: {clientMotionsTaken} ({motionPointMismatches} with other attack points, or another motion count in the level and another sequence, at that place, the data pack's kept)");
        }
    }

    // The played client's effects of a level or attack on the data pack's rows, with those the rows lack
    // (PlayedClientActionAdditionals.Merge).
    private void AddClientEffects(int id, Dictionary<short, SkillMetadataLevel> levels, ref int clientAdded, ref int clientUnmatched,
            ref int clientSkills, ref int clientRowsChanged) {
        bool clientAddedHere = false;
        foreach (short value in levels.Keys.ToArray()) {
            if (!clientEffects.TryGetValue((id, value), out PlayedClientActionAdditionals.LevelUses? uses)) {
                continue;
            }
            levels[value] = PlayedClientActionAdditionals.Merge(levels[value], uses, (effectId, level) => packEffects.Contains((effectId, level)),
                out int added, out int changed, out int unmatched);
            clientAdded += added;
            clientRowsChanged += changed;
            clientUnmatched += unmatched;
            clientAddedHere |= added > 0;
        }
        if (clientAddedHere) clientSkills++;
    }

    // The played client's unrideOnHit where it has the attack at that place with the same point, else 0 (the data
    // pack's attacks have none the parser reads).
    private int Unride(int id, short level, int motion, int attack, string point) {
        if (!clientUnrides.TryGetValue((id, level, motion, attack), out (int Unride, string Point) played)) {
            return 0;
        }
        if (played.Point != point) {
            unridePointMismatches++;
            return 0;
        }
        clientUnridesTaken++;
        return played.Unride;
    }

    // The played client's type where it has the attack at that place with the same point, else the data pack's. Without a
    // played client the clients read the pack's own skill files, by the rule of those files (PackAttackMethod).
    private int AttackMethod(int id, short level, int motion, int attack, string point, int pack, string? arrowEffect) {
        if (clientAttackMethods.Count == 0) {
            return PackAttackMethod(pack, arrowEffect);
        }
        if (!clientAttackMethods.TryGetValue((id, level, motion, attack), out (int Method, string Point) played)) {
            return pack;
        }
        if (played.Point != point) {
            attackMethodPointMismatches++;
            return pack;
        }
        return played.Method;
    }

    // The attack type of a per-skill file (skill/<nn>/<id>.xml): those files give attackMethodType for one attack or two only,
    // and the client that reads them (GMS2, its test at 0x140467120) flies an attack as an arrow when the type is 1 or the
    // arrow has an effect. In the recorded GMS2 packets every hit of an attack with an effect is written by the arrow writer
    // (1710) and every hit of one without by the region writer (13138).
    internal static int PackAttackMethod(int method, string? arrowEffect) => string.IsNullOrEmpty(arrowEffect) ? method : 1;

    // The played client's damage rate where it has the attack at that place with the same point, else the data pack's.
    private float DamageRate(int id, short level, int motion, int attack, string point, float pack) {
        if (!clientDamageRates.TryGetValue((id, level, motion, attack), out (float Rate, string Point) played)) {
            return pack;
        }
        if (played.Point != point) {
            damageRatePointMismatches++;
            return pack;
        }
        if (played.Rate != pack) {
            clientDamageRatesTaken++;
        }
        return played.Rate;
    }

    // The played client's whole hit shape where it has the attack at that place with the same point, else the data
    // pack's (PlayedClientSkills.WithShape).
    private SkillMetadataRange WithClientRange(int id, short level, int motion, int attack, string point, SkillMetadataRange pack) {
        if (!clientRanges.TryGetValue((id, level, motion, attack), out PlayedClientSkills.AttackRange? played)) {
            return pack;
        }
        if (played.Point != point) {
            rangePointMismatches++;
            return pack;
        }
        SkillMetadataRange taken = PlayedClientSkills.WithShape(pack, played);
        if (taken with { StateHitIgnore = pack.StateHitIgnore, StateHitOnly = pack.StateHitOnly } != pack) {
            clientRangesTaken++;
        }
        if (taken.StateHitIgnore != ActorState.None || taken.StateHitOnly != ActorState.None) {
            clientStateHitsTaken++;
        }
        return taken;
    }
    // The level's motions: the played client's own where its level has another motion count
    // (PlayedClientSkills.ClientMotions), else the data pack's, each with the client's values (Motion).
    private SkillMetadataMotion[] Motions(int id, SkillLevelData level) {
        if (playedSkills.TryGetValue(id, out var playedSkill)
            && playedSkill.Levels.FirstOrDefault(entry => entry.Value == level.value).Level is { } clientLevel
            && PlayedClientSkills.ClientMotions(clientLevel, level.motion.Count) is { } client) {
            clientMotionListsTaken++;
            return client;
        }
        return level.motion.Select((motion, motionIndex) => Motion(id, level.value, motionIndex, level.motion.Count, motion)).ToArray();
    }

    // A data pack motion, its attacks in the played client's order where the client pairs them (MotionAttacks), and the
    // client's timing where its motion at that place has the same attack points (WithClientMotion).
    private SkillMetadataMotion Motion(int id, short level, int motionIndex, int motions, SkillMotionData motion) {
        SkillMetadataAttack[] attacks = MotionAttacks(id, level, motionIndex, motions, motion, out IReadOnlyDictionary<string, byte> points);
        return new SkillMetadataMotion(
            WithClientMotion(id, level, motionIndex, motions, string.Join(",", attacks.Select(attack => attack.Point)), new SkillMetadataMotionProperty(
                SequenceName: motion.motionProperty.sequenceName,
                SequenceSpeed: motion.motionProperty.sequenceSpeed,
                MoveDistance: motion.motionProperty.movedistance,
                MoveAngle: motion.motionProperty.moveangle,
                LoopCount: motion.motionProperty.loopCount,
                PushSpeed: Math.Abs(motion.motionProperty.pushCylinderVelH),
                PushReach: motion.motionProperty.pushCylinderOuter,
                FaceTarget: motion.motionProperty.faceTarget,
                MoveType: moveTypes.Get(id, level, motionIndex),
                SplashLifeTick: motion.motionProperty.splashLifeTick,
                SplashInvokeCoolTick: motion.motionProperty.splashInvokeCoolTick)),
            Attacks: attacks,
            AttackPoints: points);
    }

    // A motion's attacks in the played client's order where the client's level has as many motions as the data pack's
    // (PlayedClientSkills.MotionAttacks): the client fires an attack by its place in its motion (StateSkill), so each
    // client attack takes the data pack attack its point pairs with (PlayedClientSkills.AlignAttacks), with the
    // client's splash rows the data pack's attack lacks (PlayedClientSkills.MissingSplashes); a client attack with no
    // data pack attack is built from the client's row (PlayedClientSkills.BuildAttack), and a data pack attack no client
    // attack takes is left out. Else the data pack's attacks as they are.
    private SkillMetadataAttack[] MotionAttacks(int id, short level, int motionIndex, int motions, SkillMotionData motion,
            out IReadOnlyDictionary<string, byte> points) {
        List<SkillAttackData> pack = motion.attack;
        System.Xml.XmlElement[]? client = playedSkills.TryGetValue(id, out var playedSkill)
            && playedSkill.Levels.FirstOrDefault(entry => entry.Value == level).Level is { } clientLevel
            ? PlayedClientSkills.MotionAttacks(clientLevel, motionIndex, motions) : null;
        if (client == null) {
            if (playedSkills.Count > 0) packOnlyLevelAttacks += pack.Count;
            points = motion.CollectAttackPoints();
            return pack.Select((attack, attackIndex) => PackAttack(id, level, motionIndex, attackIndex, attackIndex, attack)).ToArray();
        }

        string[] clientPoints = client.Select(attack => attack.GetAttribute("point")).ToArray();
        int[] pairs = PlayedClientSkills.AlignAttacks(pack.Select(attack => attack.point).ToArray(), clientPoints);
        var attacks = new SkillMetadataAttack[client.Length];
        for (int i = 0; i < client.Length; i++) {
            if (pairs[i] < 0) {
                attacks[i] = PlayedClientSkills.BuildAttack(client[i]);
                clientAttacksBuilt++;
                continue;
            }
            if (pairs[i] != i) clientAttacksMoved++;
            SkillMetadataAttack attack = WithClientAttack(PackAttack(id, level, motionIndex, i, pairs[i], pack[pairs[i]]), client[i]);
            SkillEffectMetadata[] taken = PlayedClientSkills.WithClientSplashes(client[i], attack.Skills, out int changed);
            if (changed > 0) {
                attack = attack with { Skills = taken };
                clientSplashValues += changed;
            }
            attack = DropLinksClientLacks(id, level, motionIndex, i, client[i], attack);
            SkillEffectMetadata[] splashes = PlayedClientSkills.MissingSplashes(client[i], attack.Skills.Concat(attack.SkillsOnDamage));
            if (splashes.Length > 0) {
                attack = attack with { Skills = [.. attack.Skills, .. splashes] };
                clientSplashesAdded += splashes.Length;
            }
            attacks[i] = attack;
        }
        packAttacksDropped += pack.Count - pairs.Count(pair => pair >= 0);
        points = PlayedClientSkills.AttackPoints(clientPoints);
        return attacks;
    }

    // A paired attack without the data pack's link rows (on hit and on damage) the client's attack lacks
    // (PlayedClientSkills.WithoutRowsClientLacks), each logged in linksDropped.
    private SkillMetadataAttack DropLinksClientLacks(int id, short level, int motionIndex, int attackIndex, System.Xml.XmlElement client, SkillMetadataAttack attack) {
        var dropped = new List<SkillEffectMetadata>();
        SkillEffectMetadata[] skills = PlayedClientSkills.WithoutRowsClientLacks(client, attack.Skills, dropped);
        SkillEffectMetadata[] onDamage = PlayedClientSkills.WithoutRowsClientLacks(client, attack.SkillsOnDamage, dropped);
        if (dropped.Count == 0) {
            return attack;
        }
        LogDropped(id, level, motionIndex, attackIndex, dropped);
        return attack with { Skills = skills, SkillsOnDamage = onDamage };
    }

    // A level's own link rows: the data pack's, without the ones the played client's level lacks where the client
    // has the level (PlayedClientSkills.WithoutRowsClientLacks over the level's <actionAdditional> and <actionSkill>
    // rows; the client reads only the former, the latter are counted as the client's too, so nothing it names is
    // left out).
    private SkillEffectMetadata[] LevelSkills(int id, SkillLevelData level) {
        SkillEffectMetadata[] pack = level.conditionSkill.Select(skill => skill.Convert()).ToArray();
        if (!playedSkills.TryGetValue(id, out var playedSkill)
            || playedSkill.Levels.FirstOrDefault(entry => entry.Value == level.value).Level is not { } clientLevel) {
            return pack;
        }
        var dropped = new List<SkillEffectMetadata>();
        SkillEffectMetadata[] kept = PlayedClientSkills.WithoutRowsClientLacks(clientLevel, pack, dropped);
        LogDropped(id, level.value, -1, -1, dropped);
        return kept;
    }

    private void LogDropped(int id, short level, int motionIndex, int attackIndex, List<SkillEffectMetadata> dropped) {
        foreach (SkillEffectMetadata row in dropped) {
            linksDropped.Add((id, level, motionIndex, attackIndex, string.Join(",", row.Skills.Select(skill => $"{skill.Id}/{skill.Level}"))));
        }
    }

    // The skill's kinds and ui values the played client reads (SkillData::Load, commonfiles/skilloverlapcompare.cpp:
    // 815-850; PlayedClientSkills.BuildProperty) over the data pack's, where the client has the skill. The client has
    // no type, sub type, state, emotion, sp recovery or skill-level unrideOnHit; those stay the data pack's.
    private SkillMetadataProperty WithClientProperty(SkillMetadataProperty pack, SkillMetadataProperty client) {
        return pack with {
            RangeType = Take("kinds rangeType", pack.RangeType, client.RangeType),
            AttackType = Take("ui attackType", pack.AttackType, client.AttackType),
            Element = Take("kinds element", pack.Element, client.Element),
            ContinueSkill = Take("kinds continue", pack.ContinueSkill, client.ContinueSkill),
            ImmediateActive = Take("kinds immediateActive", pack.ImmediateActive, client.ImmediateActive),
            UnrideOnUse = Take("kinds unrideOnUse", pack.UnrideOnUse, client.UnrideOnUse),
            ReleaseObjectWeapon = Take("kinds releaseObjectWeapon", pack.ReleaseObjectWeapon, client.ReleaseObjectWeapon),
            SkillGroup = Take("kinds groupIDs", pack.SkillGroup, client.SkillGroup),
            DisableWater = Take("kinds disableWater", pack.DisableWater, client.DisableWater),
        };
    }

    // The skill's stateAttr values the played client reads (SkillData::Load, skilloverlapcompare.cpp:852-873;
    // PlayedClientSkills.BuildState) over the data pack's, where the client has the skill. The recharge count and share,
    // the region limit and the charging flag are the client's already (PlayedClientSkills.Read).
    private SkillMetadataState WithClientState(SkillMetadataState pack, SkillMetadataState client) {
        return pack with {
            InBattle = Take("stateAttr battle", pack.InBattle, client.InBattle),
            SuperArmor = Take("stateAttr superArmor", pack.SuperArmor, client.SuperArmor),
            UseInGameTime = Take("stateAttr useInGameTime", pack.UseInGameTime, client.UseInGameTime),
            CooldownGroupId = Take("stateAttr cooldownGroupID", pack.CooldownGroupId, client.CooldownGroupId),
            IgnoreReduceCooldown = Take("stateAttr ignoreReduceCooldown", pack.IgnoreReduceCooldown, client.IgnoreReduceCooldown),
            ClearCooldownOnPvpZone = Take("stateAttr clearCooldownFromPVPZone", pack.ClearCooldownOnPvpZone, client.ClearCooldownOnPvpZone),
            SuperArmorApplyField = Take("stateAttr superArmorApplyFieldType", pack.SuperArmorApplyField, client.SuperArmorApplyField),
        };
    }

    // A paired data pack attack (MotionAttacks: same point, same place in the client's motion) with the values the
    // played client's attack row gives (SkillAttackData::Load, commonfiles/skillattackdata.cpp:574-600;
    // PlayedClientSkills.BuildAttack): its point group, magic paths, hit immune break, broken offence, compulsion
    // types, grab target, target order (direction 3, nearest first, is null), object weapon release, attack type and
    // damageByTargetMaxHP (99910221: 1.3, none in the pack).
    // The target count stays as TargetCount took it (the client's 0 keeps the data pack's,
    // PlayedClientSkills.WithTargetCount); the range, damage rate, arrow, push, unride, method and splash ids are taken
    // field by field elsewhere. A cube magic path of int.MaxValue is 9000073111 as for the data pack's (90000775).
    private SkillMetadataAttack WithClientAttack(SkillMetadataAttack pack, System.Xml.XmlElement row) {
        SkillMetadataAttack client = PlayedClientSkills.BuildAttack(row);
        long cubeMagicPath = client.CubeMagicPathId == int.MaxValue ? 9000073111 : client.CubeMagicPathId;
        return pack with {
            PointGroup = Take("attack pointGroupID", pack.PointGroup, client.PointGroup),
            MagicPathId = Take("attack magicPathID", pack.MagicPathId, client.MagicPathId),
            CubeMagicPathId = Take("attack cubeMagicPathID", pack.CubeMagicPathId, cubeMagicPath),
            HitImmuneBreak = Take("attack hitImmuneBreak", pack.HitImmuneBreak, client.HitImmuneBreak),
            BrokenOffence = Take("attack brokenOffence", pack.BrokenOffence, client.BrokenOffence),
            CompulsionTypes = Take("attack compulsionType", pack.CompulsionTypes, pack.CompulsionTypes.SequenceEqual(client.CompulsionTypes) ? pack.CompulsionTypes : client.CompulsionTypes),
            GrabTargetType = Take("attack grabTargetType", pack.GrabTargetType, client.GrabTargetType),
            Direction = Take("attack direction", pack.Direction, client.Direction),
            KeepObjectWeaponOnHit = Take("attack releaseObjectWeaponOnHit", pack.KeepObjectWeaponOnHit, client.KeepObjectWeaponOnHit),
            AttackType = Take("attack attacktype", pack.AttackType, client.AttackType),
            Damage = pack.Damage with {
                DamageByTargetMaxHp = Take("attack damageByTargetMaxHP", pack.Damage.DamageByTargetMaxHp, client.Damage.DamageByTargetMaxHp),
            },
        };
    }

    // The played client's value, counted per field in clientFields (a list is the same one where its items are).
    private T Take<T>(string field, T pack, T client) {
        (int taken, int same) = clientFields.GetValueOrDefault(field);
        clientFields[field] = EqualityComparer<T>.Default.Equals(pack, client) ? (taken, same + 1) : (taken + 1, same);
        return client;
    }

    // A data pack attack, with the played client's values of the client attack at that place in the motion
    // (attackIndex) where the client has one; its target order is the data pack's attack's (packIndex).
    private SkillMetadataAttack PackAttack(int id, short level, int motionIndex, int attackIndex, int packIndex, SkillAttackData attack) {
        return new SkillMetadataAttack(

            Point: attack.point,
            PointGroup: attack.pointGroupID,
            TargetCount: TargetCount(id, level, motionIndex, attackIndex, attack.point, attack.targetCount),
            MagicPathId: attack.magicPathID,
            CubeMagicPathId: attack.cubeMagicPathID == int.MaxValue ? 9000073111 : attack.cubeMagicPathID,
            HitImmuneBreak: attack.hitImmuneBreak,
            BrokenOffence: attack.brokenOffence,
            CompulsionTypes: attack.compulsionType.Select(type => (CompulsionType) type).ToArray(),
            Pet: attack.petTamingProperty != null ? new SkillMetadataPet(
                TamingGroup: attack.petTamingProperty.tamingGroup,
                TrapLevel: attack.petTamingProperty.trapLevel,
                TamingPoint: attack.petTamingProperty.tamingPoint,
                ForcedTaming: attack.petTamingProperty.forcedTaming
            ) : null,
            Range: WithClientRange(id, level, motionIndex, attackIndex, attack.point, Convert(attack.rangeProperty)),
            Arrow: WithClientArrow(id, level, motionIndex, attackIndex, attack.point, new SkillMetadataArrow(
                Overlap: attack.arrowProperty.overlap,
                Explosion: attack.arrowProperty.explosion,
                RayPhysXTest: attack.arrowProperty.rayPhysxTest,
                NonTarget: (SkillTargetType) attack.arrowProperty.nonTarget,
                BounceType: (BounceType) attack.arrowProperty.bounceType,
                BounceCount: attack.arrowProperty.bounceCount,
                BounceRadius: attack.arrowProperty.bounceRadius,
                BounceOverlap: attack.arrowProperty.bounceType > 0 && attack.arrowProperty.bounceOverlap,
                Collision: attack.arrowProperty.collision,
                CollisionAdd: attack.arrowProperty.collisionAdd,
                RayType: attack.arrowProperty.rayType)),
            Damage: new SkillMetadataDamage(
                Count: attack.damageProperty.count,
                Rate: DamageRate(id, level, motionIndex, attackIndex, attack.point, attack.damageProperty.rate),
                HitSpeed: attack.damageProperty.hitSpeedRate,
                HitDelay: attack.damageProperty.hitPauseTime,
                IsConstDamage: attack.damageProperty.isConstDamageValue != 0,
                Value: attack.damageProperty.value,
                DamageByTargetMaxHp: attack.damageProperty.damageByTargetMaxHP,
                SuperArmorBreak: attack.damageProperty.superArmorBreak,
                Push: WithClientPush(id, level, motionIndex, attackIndex, attack.point, PlayedClientSkills.IsPush(attack.damageProperty.push) ? new SkillMetadataPush(
                    Type: attack.damageProperty.push,
                    EaseType: attack.damageProperty.pushEaseType,
                    ApplyField: attack.damageProperty.pushApplyField,
                    Distance: attack.damageProperty.pushdistance,
                    UpDistance: attack.damageProperty.pushUpDistance,
                    Down: attack.damageProperty.pushDown,
                    Fall: attack.damageProperty.pushFall,
                    Duration: attack.damageProperty.pushduration,
                    Probability: attack.damageProperty.pushprob,
                    Priority: attack.damageProperty.pushPriority,
                    PriorityHitImmune: attack.damageProperty.pushPriorityHitImmune
                ) : null),
                ConstDamageByTargetHp: attack.damageProperty.constDamageByTargetHP,
                ConstDamageByTargetSp: attack.damageProperty.constDamageByTargetSP,
                DamageEventDisable: attack.damageProperty.damageEventDisable
            ),
            Skills: attack.conditionSkill.Where(skill => !skill.dependOnDamageCount).Select(skill => skill.Convert()).ToArray(),
            SkillsOnDamage: attack.conditionSkill.Where(skill => skill.dependOnDamageCount).Select(skill => skill.Convert()).ToArray(),
            GrabTargetType: attack.grabTargetType,
            Direction: directions.Get(id, level, motionIndex, packIndex),
            AttackMethodType: AttackMethod(id, level, motionIndex, attackIndex, attack.point, (int) attack.attackMethodType, attack.arrowProperty.effect),
            SplashActiveSkillIds: SplashActive(id, level, motionIndex, attackIndex, attack.point),
            UnrideOnHit: Unride(id, level, motionIndex, attackIndex, attack.point),
            KeepObjectWeaponOnHit: attack.releaseObjectWeaponOnHit == 0,
            AttackType: (AttackType) attack.attacktype
        );
    }


    // The played client's sequence name, sequence speed, move distance, splash life tick, key move and loop count where it has the
    // motion at that place (PlayedClientSkills.SameMotion), else the data pack's (which has no key move); the rest of
    // the motion is the data pack's.
    private SkillMetadataMotionProperty WithClientMotion(int id, short level, int motion, int motions, string points, SkillMetadataMotionProperty pack) {
        if (!clientMotions.TryGetValue((id, level, motion), out PlayedClientSkills.MotionTiming? played)) {
            return pack;
        }
        if (!PlayedClientSkills.SameMotion(played, motions, pack.SequenceName, points)) {
            motionPointMismatches++;
            return pack;
        }
        SkillMetadataMotionProperty taken = pack with {
            SequenceName = PlayedClientSkills.SequenceName(played, pack.SequenceName),
            SequenceSpeed = played.SequenceSpeed,
            MoveDistance = played.MoveDistance,
            MoveAngle = played.MoveAngle,
            LoopCount = played.LoopCount,
            SplashLifeTick = played.SplashLifeTick,
            KeyMove = played.KeyMove,
            PushSpeed = played.PushSpeed,
            PushReach = played.PushReach,
        };
        if (taken != pack) {
            clientMotionsTaken++;
        }
        return taken;
    }

    // The played client's push where it has the attack at that place with the same point, else the data pack's. As
    // for the data pack's, only a push type of 0 is no push (PlayedClientSkills.IsPush).
    private SkillMetadataPush? WithClientPush(int id, short level, int motion, int attack, string point, SkillMetadataPush? pack) {
        if (!clientPushes.TryGetValue((id, level, motion, attack), out (PlayedClientSkills.AttackPush Push, string Point) played)) {
            return pack;
        }
        if (played.Point != point) {
            pushPointMismatches++;
            return pack;
        }
        PlayedClientSkills.AttackPush push = played.Push;
        SkillMetadataPush? taken = PlayedClientSkills.IsPush(push.Type) ? new SkillMetadataPush(
            Type: push.Type,
            EaseType: push.EaseType,
            ApplyField: push.ApplyField,
            Distance: push.Distance,
            UpDistance: push.UpDistance,
            Down: push.Down,
            Fall: push.Fall,
            Duration: push.Duration,
            Probability: push.Probability,
            Priority: push.Priority,
            PriorityHitImmune: push.PriorityHitImmune) : null;
        if (taken != pack) {
            clientPushesTaken++;
        }
        return taken;
    }

    // The played client's arrow where it has the attack at that place with the same point, else the data pack's
    // (PlayedClientSkills.TakeArrow).
    private SkillMetadataArrow WithClientArrow(int id, short level, int motion, int attack, string point, SkillMetadataArrow pack) {
        if (!clientArrows.TryGetValue((id, level, motion, attack), out (PlayedClientSkills.AttackArrow Arrow, string Point) played)) {
            return pack;
        }
        if (PlayedClientSkills.TakeArrow(played.Arrow, played.Point, point) is not { } taken) {
            arrowPointMismatches++;
            return pack;
        }
        if (taken != pack) {
            clientArrowsTaken++;
        }
        return taken;
    }

    // The played client's target count where it has the attack at that place with the same point and gives one, else
    // the data pack's (PlayedClientSkills.WithTargetCount).
    private int TargetCount(int id, short level, int motion, int attack, string point, int pack) {
        if (!clientRanges.TryGetValue((id, level, motion, attack), out PlayedClientSkills.AttackRange? played) || played.Point != point) {
            return pack;
        }
        int taken = PlayedClientSkills.WithTargetCount(pack, played.TargetCount);
        if (played.TargetCount == 0 && pack != 0) {
            clientTargetCountsZero++;
        }
        if (taken != pack) {
            clientTargetCountsTaken++;
        }
        return taken;
    }

    // The played client's splashActiveSkillID where it has the attack at that place with the same point, else none.
    private int[]? SplashActive(int id, short level, int motion, int attack, string point) {
        if (!clientSplashActive.TryGetValue((id, level, motion, attack), out (int[] Ids, string Point) played)) {
            return null;
        }
        if (played.Point != point) {
            splashActivePointMismatches++;
            return null;
        }
        return played.Ids;
    }

    // The level's cooldown in seconds as the played client counts it (its level cooldown in milliseconds), where its
    // level gives one; else the data pack's beginCondition cooldownTime.
    private Maple2.Model.Metadata.BeginCondition WithClientCooldown(int skillId, short level, Maple2.Model.Metadata.BeginCondition condition) {
        if (!clientCooldowns.TryGetValue((skillId, level), out int cooldownMs)) {
            return condition;
        }
        float seconds = cooldownMs / 1000f;
        if (seconds == condition.CooldownTime) {
            return condition;
        }
        clientCooldownsTaken++;
        return condition with { CooldownTime = seconds };
    }

    // Whether the level's cast takes the item it is cast from: its targetItem names an item with a count above 0
    // (elixir 20000004's skill 90000010 has <targetItem><item id="20000004" count="1"/></targetItem> and no useItem).
    // Every such skill the data pack has is an item's (90000000 on: potions, eggs, snares, fireworks).
    public static bool TakesItem(TargetItem? targetItem) => targetItem?.item?.Any(row => row.count > 0) ?? false;

    // The consume stats with the played client's level spirit and stamina cost (its level sp and ep, 0 when not
    // given) where the client has the level; else the data pack's.
    private Dictionary<BasicAttribute, long> WithClientCost(int skillId, short level, Dictionary<BasicAttribute, long> stat) {
        if (!clientCosts.TryGetValue((skillId, level), out (int Sp, int Ep) cost)
            || PlayedClientSkills.WithLevelCost(stat, cost) is not { } taken) {
            return stat;
        }
        clientCostsTaken++;
        return taken;
    }

    // The server pack's <magicControl> sits on each level with a bool enable; the first enabled level stands for the skill
    // (10600211 has the same values on every level). Used only without a played client, whose <basic> value wins.
    private static SkillMetadataMagicControl? PackMagicControl(IEnumerable<SkillLevelData> levels) {
        MagicControl? control = levels.Select(level => level.magicControl).FirstOrDefault(control => control is { enable: true });
        return control == null ? null : new SkillMetadataMagicControl(1, control.moveSpeed, control.duration, control.maxDistance);
    }

    private static SkillRegion RegionType(string rangeType) {
        return rangeType switch {
            "box" => SkillRegion.Box,
            "cylinder" => SkillRegion.Cylinder,
            "circle" => SkillRegion.Cylinder,
            "frustum" => SkillRegion.Frustum,
            "hole_cylinder" => SkillRegion.HoleCylinder,
            "1200" => SkillRegion.None, // skill/60/60012051.xml
            _ => SkillRegion.None,
        };
    }

    private static SkillMetadataRange Convert(RegionSkill region) {
        return new SkillMetadataRange(
            Type: RegionType(region.rangeType),
            Distance: region.distance,
            Height: region.height,
            Width: region.width,
            EndWidth: region.endWidth,
            RotateZDegree: region.rangeZRotateDegree,
            RangeAdd: region.rangeAdd,
            RangeOffset: region.rangeOffset,
            IncludeCaster: (IncludeCasterType) region.includeCaster,
            ApplyTarget: (ApplyTargetType) region.applyTarget,
            CastTarget: (SkillTargetType) region.castTarget,
            Select: ConvertSelect(region),
            IgnoreNpcClasses: region.applyTargetIgnoreNpcRanks.Length > 0 ? region.applyTargetIgnoreNpcRanks : null,
            HasNotBuffId: region.targetHasNotBuffID
        );
    }

    // The sensor with the played client's values, where the client has the skill (PlayedClientSkills.WithSensor).
    private SkillMetadataSensor? Sensor(int id, SkillMetadataSensor? pack) {
        return playedSkills.TryGetValue(id, out var playedSkill) ? Take("sensor", pack, PlayedClientSkills.WithSensor(pack, playedSkill.Skill)) : pack;
    }

    // The level's sensorProperty (SkillMetadataSensor), none when it gives no shape. The client's sensor loads its buff
    // fields whatever targetSelectType is (Unk_SkillSensor::LoadElement, skillleveldata.cpp:168-181), and neither the
    // party, guild and stat fields nor the npc ranks.
    private static SkillMetadataSensor? ConvertSensor(RegionSkill? sensor) {
        if (sensor == null || RegionType(sensor.rangeType) == SkillRegion.None) {
            return null;
        }
        return new SkillMetadataSensor(
            Range: Convert(sensor) with {
                Select = sensor.targetHasBuffID == 0 ? null
                    : new SkillMetadataRangeSelect(2, sensor.targetHasBuffID, sensor.targetHasBuffOwner, false, false, default, 0),
                IgnoreNpcClasses = null,
                HasNotBuffId = sensor.targetHasNotBuffID,
            },
            StartDelay: sensor.sensorStartDelay,
            SplashStartDelay: sensor.sensorSplashStartDelay,
            ForceInvokeByInterval: sensor.sensorForceInvokeByInterval);
    }

    // The client loads the buff, party and guild fields only when targetSelectType is set, and the stat sort always
    // (Unk_RangeProperty::LoadElement); its search filters by the first and sorts by the second (CBaseCollision).
    // Select modes other than 2 and 3 remove no target but put the passing ones first, so any mode keeps its fields.
    private static SkillMetadataRangeSelect? ConvertSelect(RegionSkill region) {
        bool filters = region.targetSelectType != 0;
        if (!filters && region.targetStatCompareFunction == 0) {
            return null;
        }
        return new SkillMetadataRangeSelect(
            Mode: filters ? region.targetSelectType : 0,
            BuffId: filters ? region.targetHasBuffID : 0,
            BuffFromCaster: filters && region.targetHasBuffOwner,
            SameParty: filters && region.targetSelectParty,
            SameGuild: filters && region.targetSelectGuild,
            Stat: (BasicAttribute) region.targetStatCompare,
            StatSort: region.targetStatCompareFunction);
    }
}
