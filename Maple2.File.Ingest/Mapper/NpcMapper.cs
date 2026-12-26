using System.Diagnostics;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Utils;
using Maple2.File.Parser;
using Maple2.File.Parser.Xml.Common;
using Maple2.File.Parser.Xml.Npc;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Tools;

namespace Maple2.File.Ingest.Mapper;

public class NpcMapper : TypeMapper<NpcMetadata> {
    private readonly NpcParser parser;
    private readonly M2dReader xmlReader;
    private readonly M2dReader? playedReader;
    // The server pack (Server.m2d), for whether an AI file the played client names exists; none without it, and then
    // the pack's AI path stays (PlayedNpcFields).
    private readonly M2dReader? serverReader;
    private readonly string language;
    // The locale's shops (shop_game_info and the beauty shops); null without the server tables, and then the pack's
    // shopId stays (PlayedNpcShops.Select).
    private readonly IReadOnlySet<int>? shopIds;
    // The fork's own npc AI instead of the server pack's (MS2_REBUILT_TABLES npcAi, npcAiNamed); null reads the pack's.
    private readonly RebuiltNpcAi? rebuiltAi;

    public static Dictionary<int, NpcMetadata> NpcMetadataById { get; } = new();

    public NpcMapper(M2dReader xmlReader, string language, M2dReader? playedReader = null, IReadOnlySet<int>? shopIds = null,
                     M2dReader? serverReader = null, RebuiltNpcAi? rebuiltAi = null) {
        parser = new NpcParser(xmlReader, language);
        this.xmlReader = xmlReader;
        this.playedReader = playedReader;
        this.serverReader = serverReader;
        this.language = language;
        this.shopIds = shopIds;
        this.rebuiltAi = rebuiltAi;
    }

    // The shops an NPC's shopId can name for the locale (the parser drops the rows of other locales): the normal shops
    // (shop_game_info, ShopManager.Load) and the beauty shops (NpcTalkHandler.BeginTalk). The beauty files are the
    // region's, the same ones ServerTableMapper reads (ServerRegionTables).
    public static HashSet<int> ShopIds(M2dReader serverReader) {
        var parser = new ServerTableParser(serverReader);
        string locale = FeatureLocaleFilter.Locale;
        return parser.ParseShopGameInfo().Select(entry => entry.Item1)
            .Concat(ServerRegionTables.ShopBeauty(serverReader, parser, locale).Select(entry => entry.Item1))
            .Concat(parser.ParseShopBeautyCoupon().Select(entry => entry.Item1))
            .Concat(ServerRegionTables.SpecialHair(serverReader, parser, locale).Select(entry => entry.Item1))
            .ToHashSet();
    }

    // The fields the file parser does not read, taken from the npc xml here: aiInfo's summonNpcIDs, the <combat>
    // block and the <push> row. In the data they are the same in every environment of a file (3 of 531 files differ only in the AI path,
    // 2 only in propertyTags), so the first match is read.
    public record RawFields(int[]? SummonNpcIds, NpcMetadataCombat? Combat, NpcMetadataPush? Push = null, NpcMetadataServerBox? ServerBox = null);

    private Dictionary<int, RawFields> ReadRawFields() {
        var result = new Dictionary<int, RawFields>();
        foreach (PackFileEntry file in xmlReader.Files) {
            if (!file.Name.StartsWith("npc/", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (!int.TryParse(Path.GetFileNameWithoutExtension(file.Name), out int id) || result.ContainsKey(id)) {
                continue;
            }
            result[id] = ParseRawFields(xmlReader.GetString(file));
        }
        return result;
    }

    public static RawFields ParseRawFields(string xml) => new(ParseSummonNpcIds(xml), ParseCombat(xml), ParsePush(xml), ParseServerBox(xml));

    // The first <collision volume offset/> of <nodeServerCollisions> (no row has two); null without one. A missing offset
    // is 0. The parser's NpcData does not read the element.
    public static NpcMetadataServerBox? ParseServerBox(string xml) {
        Match match = Regex.Match(xml, "<nodeServerCollisions>\\s*<collision\\b([^>]*)>");
        if (!match.Success) {
            return null;
        }
        Vector3 volume = RawVector(match.Groups[1].Value, "volume");
        return volume is { X: > 0, Y: > 0, Z: > 0 } ? new NpcMetadataServerBox(volume, RawVector(match.Groups[1].Value, "offset")) : null;
    }

    private static Vector3 RawVector(string attributes, string name) {
        float[] values = (RawAttribute(attributes, name) ?? string.Empty).Split(',')
            .Select(part => float.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float value) ? value : 0)
            .ToArray();
        return values.Length == 3 ? new Vector3(values[0], values[1], values[2]) : Vector3.Zero;
    }

    // <push back up knockback/>; null without it. A missing attribute reads 0, as in the client (npcdata.cpp:1661-1667).
    public static NpcMetadataPush? ParsePush(string xml) {
        Match match = Regex.Match(xml, "<push\\b([^>]*)>");
        if (!match.Success) {
            return null;
        }
        string attributes = match.Groups[1].Value;
        return new NpcMetadataPush(
            Back: RawFloat(attributes, "back"),
            Up: RawFloat(attributes, "up"),
            Knockback: RawFloat(attributes, "knockback"));
    }

    // <combat combatAbandonTick impossibleCombatAbandonTick ignoreExtendLifeTime canShowHideTarget/>; null without it.
    public static NpcMetadataCombat? ParseCombat(string xml) {
        Match match = Regex.Match(xml, "<combat\\b([^>]*)>");
        if (!match.Success) {
            return null;
        }
        string attributes = match.Groups[1].Value;
        return new NpcMetadataCombat(
            AbandonTick: RawInt(attributes, "combatAbandonTick"),
            ImpossibleAbandonTick: RawInt(attributes, "impossibleCombatAbandonTick"),
            IgnoreExtendLifeTime: RawBool(attributes, "ignoreExtendLifeTime"),
            CanShowHideTarget: RawBool(attributes, "canShowHideTarget"));
    }

    private static string? RawAttribute(string attributes, string name) {
        Match match = Regex.Match(attributes, "\\b" + name + "=\"([^\"]*)\"");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static int RawInt(string attributes, string name) =>
        int.TryParse(RawAttribute(attributes, name), out int value) ? value : 0;

    private static float RawFloat(string attributes, string name) =>
        float.TryParse(RawAttribute(attributes, name), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float value) ? value : 0;

    private static bool RawBool(string attributes, string name) =>
        RawAttribute(attributes, name) is { } value && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    // additionalEffect rewardCodes with their rewardLevels, in order; a code with no level listed is level 1. Null
    // when there is none.
    public static NpcMetadataBuff[]? RewardBuffs(int[]? codes, short[]? levels) {
        NpcMetadataBuff[] buffs = (codes ?? []).Select((code, i) => new NpcMetadataBuff(code, i < (levels?.Length ?? 0) ? levels![i] : 1))
            .Where(buff => buff.Id > 0).ToArray();
        return buffs.Length == 0 ? null : buffs;
    }

    public static int[]? ParseSummonNpcIds(string xml) {
        Match match = Regex.Match(xml, "<aiInfo\\b[^>]*\\bsummonNpcIDs=\"([^\"]*)\"");
        if (!match.Success) {
            return null;
        }
        int[] ids = match.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(value => int.TryParse(value, out int npcId) ? npcId : 0)
            .ToArray();
        return ids.Length == 0 ? null : ids;
    }

    protected override IEnumerable<NpcMetadata> Map() {
        return rebuiltAi == null ? MapNpcs() : WithRebuiltAi(rebuiltAi);
    }

    private IEnumerable<NpcMetadata> WithRebuiltAi(RebuiltNpcAi ai) {
        foreach (NpcMetadata npc in ai.Apply(MapNpcs().ToList())) {
            NpcMetadataById[npc.Id] = npc;
            yield return npc;
        }
        Console.WriteLine($"npcs: AI built by the fork: {ai.Count.General} by the general rules ({ai.Count.NoSkill} with nothing to cast), "
            + $"{ai.Count.Recorded} from their recorded fights, {ai.Count.Twins} from those of an npc with the same AI file and skills");
    }

    private IEnumerable<NpcMetadata> MapNpcs() {
        Dictionary<int, RawFields> rawFields = ReadRawFields();
        // The NPCs the played client has NPC data for (PlayedClientNpcs); null without a played client or when its
        // pack has no NPC data, and then no NPC is marked.
        HashSet<int>? known = null;
        // The played client's stat block of each of its NPCs (PlayedNpcStats); empty without a played client.
        Dictionary<int, Stat> playedStats = new();
        // The played client's shop of each of its NPCs (PlayedNpcShops); empty without a played client.
        Dictionary<int, int> playedShops = new();
        if (playedReader != null) {
            List<XmlDocument> npcFiles = playedReader.Files.Where(file => PlayedClientNpcs.IsNpcFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)).ToList();
            known = PlayedClientNpcs.Ids(npcFiles, EnvironmentAvailable);
            if (known.Count == 0) {
                known = null;
            }
            playedStats = PlayedStats(npcFiles, ClientVersion.IsGms2);
            if (shopIds != null) {
                playedShops = PlayedNpcShops.Read(npcFiles, EnvironmentAvailable, feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale);
            }
        }
        // The played client's row of every NPC it has, whose level, skills, additional effects, drop boxes,
        // propertyTags, kind, model, capsule, extendRoomTime and normal actions replace the pack's, its skill levels
        // (those the server skill table has), probs and movearea where it names them, and its AI file when the server
        // pack has it (PlayedNpcFields); empty without a played client.
        Dictionary<int, XmlElement> playedEnvironments = playedReader != null && known != null ? PlayedEnvironments() : new();
        Dictionary<int, short[]>? skillLevels = playedEnvironments.Count > 0 ? ServerSkillLevels.Read(xmlReader, language, playedReader) : null;
        // With the named AI rebuilt a file name only says which npcs fight alike, so the pack need not have the file.
        Func<string, bool>? aiExists = serverReader == null ? null
            : rebuiltAi is { Named: true } ? _ => true
            : path => serverReader.GetEntry($"AI/{path}") != null;
        var playedFields = new PlayedNpcFields.Counts();
        int playedShopTaken = 0;
        int notInPlayed = 0, inPlayed = 0;
        HashSet<int> packIds = [];
        foreach ((int id, string name, NpcData data, List<EffectDummy> _) in parser.Parse()) {
            packIds.Add(id);
            bool notInPlayedClient = known != null && !known.Contains(id);
            if (known != null) {
                if (notInPlayedClient) notInPlayed++;
                else inPlayed++;
            }
            NpcMetadata metadata = Build(id, name, data, notInPlayedClient, rawFields.GetValueOrDefault(id), playedStats.GetValueOrDefault(id));
            if (playedEnvironments.TryGetValue(id, out XmlElement? playedEnvironment)) {
                NpcMetadata client = Build(id, name, PlayedNpcData.Read(playedEnvironment), false,
                    new RawFields(null, null, ServerBox: ParseServerBox(playedEnvironment.OuterXml)), null);
                metadata = PlayedNpcFields.Take(metadata, client, playedEnvironment, aiExists, playedFields, skillLevels);
            }
            if (shopIds != null && playedShops.TryGetValue(id, out int playedShop)) {
                int shopId = PlayedNpcShops.Select(metadata.Basic.ShopId, playedShop, shopIds);
                if (shopId != metadata.Basic.ShopId) {
                    metadata = metadata with { Basic = metadata.Basic with { ShopId = shopId } };
                    playedShopTaken++;
                }
            }
            NpcMetadataById[id] = metadata;
            yield return metadata;
        }

        // The NPCs only the played client has: the data folder's pack (a development pack) lacks them, and the
        // client spawns them (e.g. the MadDoctor01 dungeon's bosses). They are read from the played client's npcdata.
        int playedOnly = 0;
        if (playedReader != null && known != null) {
            Dictionary<int, string> playedNames = new NpcParser(playedReader, PackTables.PlayedStringFolder(PackTables.PlayedNames(playedReader), language, "npcname.xml")).ParseNpcNames();
            foreach ((int id, XmlElement environment) in playedEnvironments.Where(entry => !packIds.Contains(entry.Key)).OrderBy(entry => entry.Key)) {
                NpcData data = PlayedNpcData.Read(environment);
                NpcMetadata metadata = Build(id, playedNames.GetValueOrDefault(id, string.Empty), data, false,
                    ParseRawFields(environment.OuterXml), playedStats.GetValueOrDefault(id));
                NpcMetadataById[id] = metadata;
                playedOnly++;
                yield return metadata;
            }
        }
        if (known != null) {
            Console.WriteLine($"npcs: {notInPlayed} not in the played client's NPC data (the server does not spawn them), {inPlayed} in it");
            Console.WriteLine($"npcs: {playedOnly} only in the played client's NPC data, read from it");
            Console.WriteLine($"npcs: {playedFields.Npcs} both have take the played client's fields; changed: level {playedFields.Level}, "
                + $"skills {playedFields.Skills}, additional effects {playedFields.Buffs}, drop boxes {playedFields.DropBoxes}, "
                + $"property tags {playedFields.PropertyTags}, kind {playedFields.Kind}, model {playedFields.Model}, capsule {playedFields.Capsule}, hit box {playedFields.Collision}, "
                + $"extend room time {playedFields.ExtendRoomTime}, normal actions {playedFields.Actions}; "
                + $"the pack's skill levels kept for {playedFields.LevelsKept}, skill probs for {playedFields.ProbsKept} and movearea for {playedFields.MoveAreaKept} (the played row does not name them)");
            Console.WriteLine($"npcs: skill levels the server skill table lacks: {playedFields.SkillLevelsNotOnServer} "
                + $"({playedFields.SkillLevelsNotOnServer - playedFields.SkillLevelsUnresolved} take the pack's or the highest server level below, "
                + $"{playedFields.SkillLevelsUnresolved} have none and keep the played level)"
                + (playedFields.SkillLevelFallbacks.Count > 0 ? ": " + string.Join(", ", playedFields.SkillLevelFallbacks.Take(30)) : ""));
            Console.WriteLine($"npcs: AI path of those: {playedFields.AiTaken} taken from the played client's row (the server pack has the file), "
                + $"with its summon npc list ({playedFields.SummonIds} lists differ), {playedFields.AiMissing} kept from the pack ({(aiExists == null ? "no server pack read" : "the server pack has no such file")}"
                + (playedFields.AiMissingPaths.Count > 0 ? ": " + string.Join(", ", playedFields.AiMissingPaths.Distinct().Order().Take(10)) : "")
                + $"), {playedFields.AiNone} kept from the pack (the played row names none)");
        }
        if (playedShopTaken > 0) {
            Console.WriteLine($"npcs: {playedShopTaken} shops taken from the played client's NPC data (the pack's shop is in no shop table)");
        }
        if (playedStats.Count > 0) {
            Console.WriteLine($"npcs: {playedStats.Count} stat blocks taken from the played client's NPC data (no hidden stat added)");
        }
    }

    // The <environment> the played client keeps of each of its NPCs. When a file holds an id twice the later one is
    // kept, as NpcDataTableCli::Load does.
    private Dictionary<int, XmlElement> PlayedEnvironments() {
        var result = new Dictionary<int, XmlElement>();
        foreach (PackFileEntry file in playedReader!.Files.Where(file => PlayedClientNpcs.IsNpcFile(file.Name))) {
            XmlNodeList? npcs = playedReader.GetXmlDocument(file).DocumentElement?.SelectNodes("npc");
            if (npcs == null) {
                continue;
            }
            foreach (XmlElement npc in npcs.OfType<XmlElement>()) {
                if (!int.TryParse(npc.GetAttribute("id"), out int id) || id == 0) {
                    continue;
                }
                XmlElement? environment = PlayedNpcStats.SelectEnvironment(npc, EnvironmentAvailable,
                    feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale);
                if (environment != null) {
                    result[id] = environment;
                }
            }
        }
        return result;
    }

    private static NpcMetadata Build(int id, string name, NpcData data, bool notInPlayedClient, RawFields? raw, Stat? playedStat) {
        Debug.Assert(data.collision.shape == "box" || string.IsNullOrWhiteSpace(data.collision.shape));

        var metadata = new NpcMetadata(Id: id,
            Name: name,
            AiPath: data.aiInfo.path,
            Model: new NpcMetadataModel(
                Name: data.model.kfm,
                Scale: data.model.scale,
                AniSpeed: data.model.anispeed
            ),
            Distance: new NpcMetadataDistance(
                Avoid: data.distance.avoid,
                Sight: data.distance.sight,
                SightHeightUp: data.distance.sightHeightUP,
                SightHeightDown: data.distance.sightHeightDown,
                LastSightRadius: data.distance.customLastSightRadius == 0 ? Constant.NpcLastSightRadius : data.distance.customLastSightRadius,
                LastSightHeightUp: data.distance.customLastSightHeightUp == 0 ? Constant.NpcLastSightHeightUp : data.distance.customLastSightHeightUp,
                LastSightHeightDown: data.distance.customLastSightHeightDown == 0 ? Constant.NpcLastSightHeightDown : data.distance.customLastSightHeightDown
            ),
            Skill: new NpcMetadataSkill(
                // A skill with no level listed is level 1 (Unk_NpcSkill::GetSkill, commonfiles/npcdata.cpp:286).
                Entries: data.skill.ids.Select((skillId, i) =>
                    new NpcMetadataSkill.Entry(skillId, i < data.skill.levels.Length ? data.skill.levels[i] : (short) 1,
                        i < data.skill.probs.Length ? data.skill.probs[i] : 0)).ToArray(),
                Cooldown: data.skill.coolDown
            ),
            Stat: new NpcMetadataStat(Stats: MapStats(data.stat, playedStat),
                ScaleStatRate: [
                    data.stat.scaleStatRate_1,
                        data.stat.scaleStatRate_2,
                        data.stat.scaleStatRate_3,
                        data.stat.scaleStatRate_4,
                ],
                ScaleBaseTap: [
                    data.stat.scaleBaseTap_1,
                        data.stat.scaleBaseTap_2,
                        data.stat.scaleBaseTap_3,
                        data.stat.scaleBaseTap_4,
                ],
                ScaleBaseDef: [
                    data.stat.scaleBaseDef_1,
                        data.stat.scaleBaseDef_2,
                        data.stat.scaleBaseDef_3,
                        data.stat.scaleBaseDef_4,
                ],
                ScaleBaseSpaRate: [
                    data.stat.scaleBaseSpaRate_1,
                        data.stat.scaleBaseSpaRate_2,
                        data.stat.scaleBaseSpaRate_3,
                        data.stat.scaleBaseSpaRate_4,
                ]),
            Basic: new NpcMetadataBasic(Friendly: data.basic.friendly,
                AttackGroup: data.basic.npcAttackGroup,
                DefenseGroup: data.basic.npcDefenseGroup,
                Kind: data.basic.kind,
                ShopId: data.basic.shopId,
                HitImmune: data.basic.hitImmune,
                AbnormalImmune: data.basic.abnormalImmune,
                Level: data.basic.level,
                Class: data.basic.@class,
                RotationDisabled: data.basic.rotationDisabled,
                MaxSpawnCount: data.basic.maxSpawnCount,
                GroupSpawnCount: data.basic.groupSpawnCount,
                RareDegree: data.basic.rareDegree,
                MainTags: data.basic.mainTags,
                SubTags: data.basic.subTags,
                Difficulty: data.basic.difficulty,
                CustomExp: data.exp.customExp,
                PropertyTags: data.basic.propertyTags,
                SummonNpcIds: raw?.SummonNpcIds,
                StringId: string.IsNullOrEmpty(data.basic.stringID) ? null : data.basic.stringID,
                NotInPlayedClient: notInPlayedClient,
                RaceStrings: data.basic.raceString),
            Property: new NpcMetadataProperty(
                Buffs: data.additionalEffect.codes.Select((buffId, i) => new NpcMetadataBuff(buffId, data.additionalEffect.levels[i])).ToArray(),
                Capsule: new NpcMetadataCapsule(data.capsule.radius, data.capsule.height),
                Collision: data.collision.shape == "box" ? new NpcMetadataCollision(
                    Dimensions: new Vector3(data.collision.width, data.collision.depth, data.collision.height),
                    Offset: new Vector3(data.collision.widthOffset, data.collision.depthOffset, data.collision.heightOffset),
                    ServerBox: raw?.ServerBox
                ) : null,
                RewardBuffs: RewardBuffs(data.additionalEffect.rewardCodes, data.additionalEffect.rewardLevels)),
            DropInfo: new NpcMetadataDropInfo(
                DropDistanceBase: data.dropiteminfo.dropDistanceBase,
                DropDistanceRandom: data.dropiteminfo.dropDistanceRandom,
                GlobalDropBoxIds: data.dropiteminfo.globalDropBoxId,
                DeadGlobalDropBoxIds: data.dropiteminfo.globalDeadDropBoxId,
                IndividualDropBoxIds: data.dropiteminfo.individualDropBoxId,
                GlobalHitDropBoxIds: data.dropiteminfo.globalHitDropBoxId,
                IndividualHitDropBoxIds: data.dropiteminfo.individualHitDropBoxId),
            Action: new NpcMetadataAction(
                RotateSpeed: data.speed.rotation,
                WalkSpeed: data.speed.walk,
                RunSpeed: data.speed.run,
                Actions: Actions(data.normal.action, data.normal.prob),
                MoveArea: data.normal.movearea,
                MaidExpired: data.normal.maidExpired),
            Dead: new NpcMetadataDead(
                Time: data.dead.time,
                Revival: data.dead.revival,
                Count: data.dead.count,
                LifeTime: data.dead.lifeTime,
                ExtendRoomTime: data.dead.extendRoomTime),
            Corpse: data.corpse.hitAble == 1 ? new NpcMetadataCorpse(
                Width: data.corpse.width,
                Height: data.corpse.height,
                Depth: data.corpse.depth,
                Added: data.corpse.added,
                OffsetNametag: data.corpse.offsetNametag,
                CorpseEffect: data.corpse.corpseEffect,
                HitAble: true,
                Rotation: data.corpse.rotation) : null,
            LookAtTarget: new NpcMetadataLookAtTarget(
                data.lookattarget.targetdummy,
                data.lookattarget.lookAtMyPCWhenTalking == 1,
                data.lookattarget.useTalkMotion == 1),
            Interact: NpcInteractRules.Parse(data.interact?.interactFunction, data.interact?.interactCastingTime ?? 0,
                data.interact?.interactCoolTime ?? 0),
            Combat: raw?.Combat,
            Push: raw?.Push
        );
        return metadata;
    }

    // The npc's actions with their weights. The client keeps every action when `prob` lists fewer weights and logs
    // it (npcdata.cpp:1672-1684: the weight array is resized to the action count, the extra ints never set); a weight
    // the row does not list is 0 here, so the action stays in the list and is never rolled (WeightedSet returns the
    // first action when every weight is 0). Zip would drop the action. No npc row has the shape (KR, NA and the played client checked).
    internal static NpcAction[] Actions(IReadOnlyList<string> actions, IReadOnlyList<int> probs) =>
        actions.Select((action, i) => new NpcAction(action, i < probs.Count ? probs[i] : 0)).ToArray();

    private static bool EnvironmentAvailable(XmlElement node) =>
        FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));

    // The stat blocks taken from the played client as they are. The global client (0x1403fd8a0) adds the hidden stats of
    // its features to its own rows, so there no block is whole and every NPC gets the adds of MapStats.
    public static Dictionary<int, Stat> PlayedStats(IReadOnlyList<XmlDocument> npcFiles, bool global) => global ? new Dictionary<int, Stat>()
        : PlayedNpcStats.Read(npcFiles, EnvironmentAvailable, feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale);

    // The NPC's stats. With the played client's stat block (played) they are that block as it is: the client adds no
    // hidden stat to it, and its data has the adds of its own region baked in (KR npcdata holds base + the
    // HiddenStatAdd01/02 values of the NA pack, and no HiddenStatAdd03/04 one), so adding the ingested pack's adds
    // would stack another region's tuning on top. Without it (no played client given, or an NPC the played client
    // does not have) they are the ingested pack's base plus the hidden adds of the features on for the locale.
    public static IReadOnlyDictionary<BasicAttribute, long> MapStats(Stat stat, StatValue? played = null) {
        if (played != null) {
            return played.ToDictionary();
        }
        Dictionary<BasicAttribute, long> stats = stat.ToDictionary();

        if (FeatureLocaleFilter.FeatureEnabled("HiddenStatAdd01")) {
            stats[BasicAttribute.Health] = stats.GetValueOrDefault(BasicAttribute.Health) + stat.hiddenhpadd;
            stats[BasicAttribute.Defense] = stats.GetValueOrDefault(BasicAttribute.Defense) + stat.hiddennddadd;
        }
        if (FeatureLocaleFilter.FeatureEnabled("HiddenStatAdd02")) {
            stats[BasicAttribute.PhysicalAtk] = stats.GetValueOrDefault(BasicAttribute.PhysicalAtk) + stat.hiddenwapadd;
            stats[BasicAttribute.MagicalAtk] = stats.GetValueOrDefault(BasicAttribute.MagicalAtk) + stat.hiddenwapadd;
        }
        if (FeatureLocaleFilter.FeatureEnabled("HiddenStatAdd03")) {
            stats[BasicAttribute.Health] = stats.GetValueOrDefault(BasicAttribute.Health) + stat.hiddenhpadd03;
            stats[BasicAttribute.Defense] = stats.GetValueOrDefault(BasicAttribute.Defense) + stat.hiddennddadd03;
            stats[BasicAttribute.PhysicalAtk] = stats.GetValueOrDefault(BasicAttribute.PhysicalAtk) + stat.hiddenwapadd03;
            stats[BasicAttribute.MagicalAtk] = stats.GetValueOrDefault(BasicAttribute.MagicalAtk) + stat.hiddenwapadd03;
        }
        if (FeatureLocaleFilter.FeatureEnabled("HiddenStatAdd04")) {
            stats[BasicAttribute.Health] = stats.GetValueOrDefault(BasicAttribute.Health) + stat.hiddenhpadd04;
            stats[BasicAttribute.Defense] = stats.GetValueOrDefault(BasicAttribute.Defense) + stat.hiddennddadd04;
            stats[BasicAttribute.PhysicalAtk] = stats.GetValueOrDefault(BasicAttribute.PhysicalAtk) + stat.hiddenwapadd04;
            stats[BasicAttribute.MagicalAtk] = stats.GetValueOrDefault(BasicAttribute.MagicalAtk) + stat.hiddenwapadd04;
        }

        return stats;
    }
}
