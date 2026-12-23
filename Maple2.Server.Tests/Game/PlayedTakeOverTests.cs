using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Parser.Xml.AdditionalEffect;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Game;

// A level both data sets have takes the played client's row over the pack's, part by part
// (PlayedAdditionalRows.TakeOver): the client loads only its <additional> rows. The KR rows of the Sticky Monster
// chain, which starts the charge 10600280 of Focused Fire 10600181: the pack's 10600282 lasts 100 ms and cancels the
// mark 10600281, which casts 10600282 every 10 s; the client's 10600282 lasts 10 s and cancels 10600280, and its
// mark casts nothing.
public class PlayedTakeOverTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const string Played = """
        <ms2>
          <additional id="10600281" mainType="2" isDebuff="1" skillGroupType="1">
            <level level="1" feature="JobChange_02">
              <Basic durationTick="10000" intervalTick="10000" dotCondition="1" casterIndividualEffect="1" clearEffectFromPVPZone="1" />
              <Motion abnormalImmuneBreak="5" />
            </level>
          </additional>
          <additional id="10600282" mainType="2" skillGroupType="1">
            <level level="1" feature="JobChange_02">
              <Basic durationTick="10000" intervalTick="10000" dotCondition="1" casterIndividualEffect="1" clearEffectFromPVPZone="1" />
              <CancelEffect cancelCheckSameCaster="1" cancelEffectCodes="10600280" />
            </level>
          </additional>
          <additional id="10800211" mainType="1" skillGroupType="1">
            <level level="1" feature="JobChange_01" stringParam="3">
              <Basic durationTick="60000" clearEffectFromPVPZone="1" />
              <SpecialAbility>
                <v type="offensive_physicaldamage" value="30" />
              </SpecialAbility>
              <UI icon="10800211_buff.png" />
            </level>
          </additional>
          <additional id="10600212" mainType="2" skillGroupType="1">
            <level level="1" feature="JobChange_01" stringParam="30">
              <Basic durationTick="5500" invokeEvent="1" clearEffectFromPVPZone="1" />
              <Motion abnormalImmuneBreak="5" />
              <UI icon="10600211_buff.png" isHideCooltime="1" />
            </level>
          </additional>
          <additional id="10600222" mainType="2" skillGroupType="1">
            <level level="1" feature="JobChange_01" stringParam="30">
              <Basic durationTick="10000" invokeEvent="1" clearEffectFromPVPZone="1" />
              <Shield hpByTargetMaxHP="0.3" />
            </level>
          </additional>
          <additional id="70000154" isDebuff="1">
            <level level="1">
              <Basic durationTick="600" delayTick="1899" resetCondition="1" logoutClearEffect="1" leaveFieldClearEffect="1" />
              <Motion abnormalImmuneBreak="5" />
              <ImmuneEffect immuneEffectCodes="70000151" />
            </level>
          </additional>
          <additional id="70000999" isDebuff="1">
            <level level="1">
              <Basic durationTick="1200" />
              <Condition applyPvPZoneType="1" />
            </level>
          </additional>
          <additional id="10700193" skillGroupType="1">
            <level level="1" feature="JobChange_01">
              <Basic durationTick="800" />
              <Motion abnormalImmuneBreak="5" />
              <Status compulsionEventTypes="2" compulsionEventRate="1" />
            </level>
          </additional>
          <additional id="10800041" skillGroupType="1">
            <level level="1">
              <Basic durationTick="12000" />
              <SpecialAbility>
                <v type="cap_ignore_limit_extra" value="280" />
              </SpecialAbility>
            </level>
          </additional>
          <additional id="10800212" mainType="1">
            <level level="1">
              <Basic durationTick="60000" />
              <SpecialAbility>
                <v type="offensive_physicaldamage" value="30" />
                <v type="noServerStat" value="100" />
                <v type="notInTheTable" value="5" />
              </SpecialAbility>
            </level>
          </additional>
          <additional id="10800213" mainType="1">
            <level level="1">
              <Basic durationTick="60000" />
            </level>
          </additional>
          <additional id="10800214" mainType="1">
            <level level="1">
              <Basic durationTick="60000" />
              <SpecialAbility>
                <v type="fireDamage" value="10" />
              </SpecialAbility>
            </level>
          </additional>
          <additional id="10800215" mainType="1">
            <level level="1">
              <Basic durationTick="60000" />
              <SpecialAbility>
                <v type="improve_stat_wap_u" value="80" />
                <v type="FireDamage" value="10" />
                <v type="firedamage" value="20" />
              </SpecialAbility>
            </level>
          </additional>
          <additional id="10800216" mainType="1">
            <level level="1">
              <Basic durationTick="60000" />
              <SpecialAbility>
                <v type="aevp" value="100" />
              </SpecialAbility>
            </level>
          </additional>
          <additional id="10800217" mainType="1">
            <level level="1">
              <Basic durationTick="60000" />
              <SpecialAbility>
                <v type="noServerStat" value="100" />
              </SpecialAbility>
            </level>
          </additional>
          <additional id="10800283" mainType="2" isDebuff="1" skillGroupType="1">
            <level level="1" feature="JobChange_02" stringParam="45">
              <Basic durationTick="5000" casterIndividualEffect="1" />
              <Motion abnormalImmuneBreak="5" />
              <SpecialAbility>
                <v type="defensive_damageV" value="-45" />
              </SpecialAbility>
            </level>
          </additional>
          <additional id="10600173" mainType="2" skillGroupType="1">
            <level level="1">
              <Basic durationTick="1500" />
              <Offensive hitImmuneBreak="5" />
              <Defensive invincible="2" />
            </level>
          </additional>
          <additional id="10300201">
            <level level="1">
              <Basic durationTick="2000" />
              <Status deathResistanceHP="1" healRecoveryHPRate="0.5" />
            </level>
          </additional>
          <additional id="10300202">
            <level level="1">
              <Basic durationTick="2000" />
              <Status resCadR="0.15" />
            </level>
          </additional>
          <additional id="10300203">
            <level level="1">
              <Basic durationTick="2000" />
            </level>
          </additional>
          <additional id="10700281" skillGroupType="1">
            <level level="1" feature="JobChange_02">
              <Basic durationTick="1500" clearEffectFromPVPZone="1" />
              <Status compulsionEventTypes="2" compulsionEventRate="1" />
            </level>
          </additional>
          <additional id="90001002">
            <level level="1">
              <Basic durationTick="1000" />
              <Status healRecoveryHPRate="-0.9" itemRecoveryHPRate="-0.9" deathResistanceHP="1" />
            </level>
          </additional>
          <additional id="61100120">
            <level level="1">
              <Basic durationTick="1000" />
              <Additional level="1" skillID="61100121" skillTarget="1" ownerHpLess="0.3" />
            </level>
          </additional>
        </ms2>
        """;

    // Ion Cannon's shield, which the client's rows moved from 10600212 to 10600222, is here for the names the
    // played rows write (PlayedAdditionalRows.Written): a pack's name no played row writes is kept.
    // The pack's rows (additionaleffect/<id>.xml); 61100120 made up, with a condition skill the client's row widens;
    // 70000999 made up, an item buff whose client row lasts longer; 10700193's duration made up.
    private static readonly Dictionary<int, string> Pack = new() {
        [10600281] = """
            <level><BasicProperty level="1" buffType="2" buffSubType="4" durationTick="10000" intervalTick="10000" dotCondition="1" casterIndividualEffect="1" clearEffectFromPVPZone="1" />
              <MotionProperty abnormalImmuneBreak="5" />
              <conditionSkill level="1" skillID="10600282" skillTarget="1" skillOwner="3" activeByIntervalTick="1" />
              <splashSkill level="1" skillID="10600290" splash="1" />
            </level>
            """,
        [10600282] = """
            <level><BasicProperty level="1" buffType="2" buffSubType="4" durationTick="100" intervalTick="100" casterIndividualEffect="1" clearEffectFromPVPZone="1" />
              <CancelEffectProperty cancelCheckSameCaster="1" cancelEffectCodes="10600281" />
            </level>
            """,
        [10800211] = """
            <level><BasicProperty level="1" buffSubType="2" durationTick="12000" clearEffectFromPVPZone="1" skillGroupType="1" />
              <StatusProperty><SpecialAbility darkdamagerate="0.1" /></StatusProperty>
              <ShieldProperty hpByTargetMaxHP="0.06" />
            </level>
            """,
        [10600212] = """
            <level><BasicProperty level="1" buffSubType="4" durationTick="10000" invokeEvent="1" clearEffectFromPVPZone="1" skillGroupType="1" />
              <MotionProperty abnormalImmuneBreak="5" />
              <ShieldProperty hpByTargetMaxHP="0.3" />
            </level>
            """,
        [70000154] = """
            <level><BasicProperty level="1" buffType="2" durationTick="600" delayTick="1899" resetCondition="1" logoutClearEffect="1" leaveFieldClearEffect="1" />
              <MotionProperty abnormalImmuneBreak="5" />
              <ImmuneEffectProperty immuneEffectCodes="70000151" />
              <beginCondition allowMapleSurvival="1" />
            </level>
            """,
        [70000999] = """
            <level><BasicProperty level="1" buffType="2" durationTick="600" />
              <beginCondition allowMapleSurvival="1" applyPvPZoneType="1" />
            </level>
            """,
        [10700193] = """
            <level><BasicProperty level="1" durationTick="1000" skillGroupType="1" />
              <MotionProperty abnormalImmuneBreak="5" />
            </level>
            """,
        [10800041] = """
            <level><BasicProperty level="1" buffSubType="2" durationTick="8000" skillGroupType="1" />
              <StatusProperty compulsionEventTypes="1" compulsionEventRate="1.000000" />
            </level>
            """,
        [10800212] = """
            <level><BasicProperty level="1" buffSubType="2" durationTick="12000" />
              <StatusProperty><SpecialAbility darkdamagerate="0.1" /></StatusProperty>
            </level>
            """,
        [10800213] = """
            <level><BasicProperty level="1" buffSubType="2" durationTick="12000" />
              <StatusProperty><SpecialAbility darkdamagerate="0.1" /></StatusProperty>
            </level>
            """,
        [10800214] = """
            <level><BasicProperty level="1" buffSubType="2" durationTick="12000" />
              <StatusProperty><SpecialAbility firedamagerate="0.01" /></StatusProperty>
            </level>
            """,
        [10800283] = """
            <level><BasicProperty level="1" buffType="2" buffSubType="4" durationTick="5000" casterIndividualEffect="1" skillGroupType="1" />
              <MotionProperty abnormalImmuneBreak="5" />
              <DefensiveProperty papDamageV="-60" mapDamageV="-60" />
            </level>
            """,
        [10600173] = """
            <level><BasicProperty level="1" buffType="1" buffSubType="4" durationTick="1500" skillGroupType="1" />
            </level>
            """,
        [10300201] = """
            <level><BasicProperty level="1" durationTick="1000" />
              <StatusProperty deathResistanceHP="true" healRecoveryHPRate="0.5" />
            </level>
            """,
        [10300202] = """
            <level><BasicProperty level="1" durationTick="1000" />
              <StatusProperty resWapR="0.2" resCadR="0.3" />
            </level>
            """,
        [10300203] = """
            <level><BasicProperty level="1" durationTick="1000" />
              <StatusProperty resAspR="0.2" />
            </level>
            """,
        [10700281] = """
            <level><BasicProperty level="1" buffSubType="2" durationTick="1500" clearEffectFromPVPZone="1" skillGroupType="1" />
              <StatusProperty><Stat evpvalue="80" /></StatusProperty>
            </level>
            """,
        [90001002] = """
            <level><BasicProperty level="1" durationTick="1000" />
            </level>
            """,
        [61100120] = """
            <level><BasicProperty level="1" durationTick="1000" />
              <conditionSkill level="1" skillID="61100122" skillTarget="1" />
            </level>
            """,
    };

    // The client's SpecialAbility table (table/specialabilitystringtable.xml), the rows these tests use.
    private static readonly ClientSpecialAbility Table = new(Xml("""
        <ms2>
          <key id="10" option="atpToBap" valueType="2" />
          <key id="19" option="fireDamage" valueType="2" />
          <key id="111" option="strToInt" valueType="2" />
          <key id="171" option="defensive_damageV" valueType="1" />
          <key id="130" option="improve_stat_wap_u" valueType="2" />
          <key id="177" option="offensive_physicaldamage" valueType="2" />
          <key id="204" option="aevp" valueType="2" />
          <key id="205" option="cap_ignore_limit_extra" valueType="2" />
          <key id="998" option="noServerStat" valueType="1" />
          <key id="999" option="noValueType" valueType="0" />
        </ms2>
        """));

    private static XmlDocument Xml(string text) {
        var document = new XmlDocument();
        document.LoadXml(text);
        return document;
    }

    private static Dictionary<string, int> Abilities(int id) {
        Dictionary<int, PlayedClientAdditionalEffects.Entry> played = PlayedClientAdditionalEffects.Read([Xml(Played)], _ => true);
        return played[id].SpecialAbilities.GetValueOrDefault((short) 1) ?? [];
    }

    private static (AdditionalEffectMetadata Pack, AdditionalEffectMetadata Mapped, List<string> Unread) Levels(int id) {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, _, _) = LevelsWithRow(id);
        return (pack, mapped, unread);
    }

    private static (AdditionalEffectMetadata Pack, AdditionalEffectMetadata Mapped, List<string> Unread, XmlElement Row, XmlElement PackRow) LevelsWithRow(int id) {
        var document = new XmlDocument();
        document.LoadXml(Played);
        Dictionary<int, PlayedClientAdditionalEffects.Entry> played = PlayedClientAdditionalEffects.Read([document], _ => true);
        AdditionalEffectMapper mapper = Mapper(played);
        MethodInfo build = typeof(AdditionalEffectMapper).GetMethod("Build", Any)!;
        MethodInfo complete = typeof(AdditionalEffectMapper).GetMethod("Complete", Any, [typeof(XmlElement)])!;

        var row = new XmlDocument();
        row.LoadXml(Pack[id]);
        var packData = (AdditionalEffectData) complete.Invoke(null, [row.DocumentElement!])!;
        var pack = (AdditionalEffectMetadata) build.Invoke(mapper, [id, packData, 0, false, null])!;
        var unread = new List<string>();
        XmlElement packRow = AdditionalEffectMapper.Serialized(packData);
        AdditionalEffectData playedData = AdditionalEffectMapper.PlayedOnly(played[id], 1, unread, packRow);
        var mapped = (AdditionalEffectMetadata) build.Invoke(mapper, [id, playedData, 0, false, pack.Status])!;
        return (pack, mapped, unread, played[id].Rows[1], packRow);
    }

    private static AdditionalEffectMapper Mapper(Dictionary<int, PlayedClientAdditionalEffects.Entry> played) {
        var mapper = (AdditionalEffectMapper) RuntimeHelpers.GetUninitializedObject(typeof(AdditionalEffectMapper));
        typeof(AdditionalEffectMapper).GetField("played", Any)!.SetValue(mapper, played);
        var rates = (CooldownGroupRates) RuntimeHelpers.GetUninitializedObject(typeof(CooldownGroupRates));
        typeof(CooldownGroupRates).GetField("rates", Any)!.SetValue(rates, System.Activator.CreateInstance(typeof(CooldownGroupRates).GetField("rates", Any)!.FieldType));
        typeof(AdditionalEffectMapper).GetField("groupRates", Any)!.SetValue(mapper, rates);
        var specials = (SpecialEffects) RuntimeHelpers.GetUninitializedObject(typeof(SpecialEffects));
        typeof(SpecialEffects).GetField("effects", Any)!.SetValue(specials, System.Activator.CreateInstance(typeof(SpecialEffects).GetField("effects", Any)!.FieldType));
        typeof(AdditionalEffectMapper).GetField("specialEffects", Any)!.SetValue(mapper, specials);
        var hides = (MotionHide) RuntimeHelpers.GetUninitializedObject(typeof(MotionHide));
        typeof(MotionHide).GetField("hidden", Any)!.SetValue(hides, new HashSet<(int, short)>());
        typeof(AdditionalEffectMapper).GetField("hides", Any)!.SetValue(mapper, hides);
        typeof(AdditionalEffectMapper).GetField("keepEffects", Any)!.SetValue(mapper, new MotionKeepEffects());
        var skillSets = (EffectSkillSets) RuntimeHelpers.GetUninitializedObject(typeof(EffectSkillSets));
        typeof(EffectSkillSets).GetField("sets", Any)!.SetValue(skillSets, new Dictionary<(int, short), int>());
        typeof(AdditionalEffectMapper).GetField("skillSets", Any)!.SetValue(mapper, skillSets);
        return mapper;
    }

    // <MotionProperty confusionMove noFly> are read into the property (KR 50002106 has confusionMove, 50001401 noFly);
    // a level without them has neither. The client applies both to its own player (AdditionalCliList::FUN_140972a00).
    [Test]
    public void ReadsConfusionMoveAndNoFly() {
        AdditionalEffectMetadata Map(string motion) {
            var row = new XmlDocument();
            row.LoadXml($"""<level><BasicProperty level="1" buffType="2" buffSubType="8" durationTick="5000" />{motion}</level>""");
            var data = (AdditionalEffectData) typeof(AdditionalEffectMapper).GetMethod("Complete", Any, [typeof(XmlElement)])!.Invoke(null, [row.DocumentElement!])!;
            return (AdditionalEffectMetadata) typeof(AdditionalEffectMapper).GetMethod("Build", Any)!.Invoke(Mapper([]), [1, data, 0, false, null])!;
        }
        Assert.Multiple(() => {
            Assert.That(Map("""<MotionProperty confusionMove="1" />""").Property.ConfusionMove, Is.True);
            Assert.That(Map("""<MotionProperty confusionMove="1" />""").Property.NoFly, Is.False);
            Assert.That(Map("""<MotionProperty noFly="1" />""").Property.NoFly, Is.True);
            Assert.That(Map("""<MotionProperty stun="3" />""").Property.ConfusionMove, Is.False);
        });
    }

    [Test]
    public void TheChargeCasterBuffLastsTenSecondsAndCancelsTheCharge() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread) = Levels(10600282);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, taken);
        Assert.Multiple(() => {
            Assert.That(pack.Property.DurationTick, Is.EqualTo(100));
            Assert.That(taken, Is.EquivalentTo(new[] { "Basic", "CancelEffect" }));
            Assert.That(metadata.Property.DurationTick, Is.EqualTo(10000));
            Assert.That(metadata.Property.IntervalTick, Is.EqualTo(10000));
            Assert.That(metadata.Property.DotCondition, Is.EqualTo(Maple2.Model.Enum.BuffDotCondition.OnInterval));
            Assert.That(metadata.Update.Cancel!.Ids, Is.EqualTo(new[] { 10600280 }));
            Assert.That(metadata.Update.Cancel.CheckSameCaster, Is.True);
        });
    }

    // The mark's condition skill goes, its splash skill (the pack's) stays.
    [Test]
    public void TheMarkCastsNothingEveryTenSeconds() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread) = Levels(10600281);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, taken);
        Assert.Multiple(() => {
            Assert.That(pack.TickSkills.Single().Skills.Single().Id, Is.EqualTo(10600282));
            Assert.That(taken, Is.EqualTo(new[] { "Additional" }));
            Assert.That(metadata.TickSkills, Is.Empty);
            Assert.That(metadata.Skills.Single().Splash, Is.Not.Null);
            Assert.That(metadata.Skills.Single().Skills.Single().Id, Is.EqualTo(10600290));
            Assert.That(metadata.Property, Is.EqualTo(pack.Property));
        });
    }

    // An attribute with no pack name on a part keeps the pack's part: the mapped condition skill would fire wider.
    [Test]
    public void KeepsAPartWithAnAttributeItDoesNotRead() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread) = Levels(61100120);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, taken);
        Assert.Multiple(() => {
            Assert.That(unread, Is.EqualTo(new[] { "Additional.ownerHpLess" }));
            Assert.That(taken, Is.Empty);
            Assert.That(metadata, Is.SameAs(pack));
        });
    }

    // A level whose parts are all the pack's is the pack's metadata itself.
    [Test]
    public void KeepsAnEqualLevelAsItIs() {
        (AdditionalEffectMetadata pack, _, _) = Levels(10600282);
        var taken = new List<string>();
        Assert.That(PlayedAdditionalRows.TakeOver(pack, pack, [], taken), Is.SameAs(pack));
        Assert.That(taken, Is.Empty);
    }

    // Shadow Stance: the client's row trades the pack's 6% shield and 12 s for 60 s and +30 physical damage; without
    // the client's SpecialAbility table, its SpecialAbility is not read, so the level stays the pack's whole.
    [Test]
    public void KeepsALevelWholeWhileAPlayedChildIsNotRead() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, _) = LevelsWithRow(10800211);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding);
        Assert.Multiple(() => {
            Assert.That(holding, Is.EqualTo(new[] { "SpecialAbility" }));
            Assert.That(taken, Is.EquivalentTo(new[] { "Basic", "Shield" }));
            Assert.That(metadata, Is.SameAs(pack));
            Assert.That(metadata.Property.DurationTick, Is.EqualTo(12000));
            Assert.That(metadata.Shield!.HpByTargetMaxHp, Is.EqualTo(0.06f));
        });
    }

    // Ion Cannon: the client's row has only children the ingest reads and no shield, so the shield goes.
    [Test]
    public void TakesALevelWithOnlyReadChildren() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, _) = LevelsWithRow(10600212);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding);
        Assert.Multiple(() => {
            Assert.That(holding, Is.Empty);
            Assert.That(taken, Is.EquivalentTo(new[] { "Basic", "Shield" }));
            Assert.That(metadata.Property.DurationTick, Is.EqualTo(5500));
            Assert.That(metadata.Shield, Is.Null);
        });
    }

    // A potion's debuff: the pack's beginCondition allowMapleSurvival has no attribute in the client's rows, so the
    // played level keeps it, and the level, otherwise the same, stays the pack's.
    [Test]
    public void KeepsWhatNoPlayedRowWrites() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread) = Levels(70000154);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, taken);
        Assert.Multiple(() => {
            Assert.That(pack.Condition!.AllowOnSurvival, Is.True);
            Assert.That(mapped.Condition!.AllowOnSurvival, Is.True);
            Assert.That(taken, Is.Empty);
            Assert.That(metadata, Is.SameAs(pack));
        });
    }

    // A level that takes the client's duration still starts on a Maple Survival map.
    [Test]
    public void ATakenLevelKeepsWhatNoPlayedRowWrites() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread) = Levels(70000999);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, taken);
        Assert.Multiple(() => {
            Assert.That(taken, Is.EqualTo(new[] { "Basic" }));
            Assert.That(metadata.Property.DurationTick, Is.EqualTo(1200));
            Assert.That(metadata.Condition!.AllowOnSurvival, Is.True);
        });
    }

    // The client's <Status> has an evasion compulsion event the pack's StatusProperty lacks: the level takes it with
    // the client's timing (before the status takeover too: held whole on "Status", no compulsion).
    [Test]
    public void TakesThePlayedCompulsion() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, _) = LevelsWithRow(10700193);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding);
        Assert.Multiple(() => {
            Assert.That(holding, Is.Empty);
            Assert.That(taken, Is.EquivalentTo(new[] { "Basic", "Status.Compulsion" }));
            Assert.That(pack.Status.Compulsion, Is.Null);
            Assert.That(metadata.Status.Compulsion!.Type, Is.EqualTo(BuffCompulsionEventType.EvasionChanceOverride));
            Assert.That(metadata.Status.Compulsion.Rate, Is.EqualTo(1f));
            Assert.That(metadata.Status.Compulsion.SkillIds, Is.Empty);
            Assert.That(metadata.Property.DurationTick, Is.EqualTo(800));
        });
    }

    // The client's Assassin buff 10800041 has no compulsion and is cap_ignore_limit_extra 280 only; the pack's has a
    // critical compulsion 1 (every hit critical). The pack's compulsion does not survive the takeover: the level
    // gives +0.28 critical rate past the cap for the client's 12 s (before: held whole on "Status", always critical).
    [Test]
    public void ThePacksCompulsionDoesNotSurviveTheTakeover() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, _) = LevelsWithRow(10800041);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding,
            Table, Abilities(10800041));
        Assert.Multiple(() => {
            Assert.That(holding, Is.Empty);
            Assert.That(taken, Is.EquivalentTo(new[] { "Basic", "Status.SpecialRates", "Status.Compulsion" }));
            Assert.That(pack.Status.Compulsion!.Type, Is.EqualTo(BuffCompulsionEventType.CritChanceOverride));
            Assert.That(pack.Status.Compulsion.Rate, Is.EqualTo(1f));
            Assert.That(metadata.Status.Compulsion, Is.Null);
            Assert.That(metadata.Status.SpecialRates[SpecialAttribute.CriticalRateIgnoreLimitExtra], Is.EqualTo(0.28f).Within(1e-6f));
            Assert.That(metadata.Property.DurationTick, Is.EqualTo(12000));
        });
    }

    // With the table, Shadow Stance takes the client's +3% physical damage in place of the pack's +10% dark damage,
    // with its 60 s and no shield.
    [Test]
    public void TakesTheClientsSpecialAbility() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, _) = LevelsWithRow(10800211);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding,
            Table, Abilities(10800211));
        Assert.Multiple(() => {
            Assert.That(holding, Is.Empty);
            Assert.That(taken, Is.EquivalentTo(new[] { "Basic", "Shield", "Status.SpecialRates" }));
            Assert.That(pack.Status.SpecialRates[Maple2.Model.Enum.SpecialAttribute.DarkDamage], Is.EqualTo(0.1f));
            Assert.That(metadata.Status.SpecialRates.Keys, Is.EqualTo(new[] { Maple2.Model.Enum.SpecialAttribute.OffensivePhysicalDamage }));
            Assert.That(metadata.Status.SpecialRates[Maple2.Model.Enum.SpecialAttribute.OffensivePhysicalDamage], Is.EqualTo(0.03f));
            Assert.That(metadata.Property.DurationTick, Is.EqualTo(60000));
            Assert.That(metadata.Shield, Is.Null);
        });
    }

    // A type the client keeps with no server stat (made up: none of the KR rows has one) holds the level; one the
    // table lacks the client drops.
    [Test]
    public void KeepsALevelWholeWhileASpecialAbilityTypeHasNoStat() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, _) = LevelsWithRow(10800212);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding,
            Table, Abilities(10800212));
        var unmapped = new List<string>();
        PlayedAdditionalRows.SpecialAbilityStats(Table, Abilities(10800212), unmapped);
        Assert.Multiple(() => {
            Assert.That(unmapped, Is.EqualTo(new[] { "noServerStat" }));
            Assert.That(holding, Is.EqualTo(new[] { "SpecialAbility" }));
            Assert.That(metadata, Is.SameAs(pack));
        });
    }

    // The pack's level has stats and the client's none: the stats stay the pack's (kept "Stats", the server's own
    // stats the client has no row for), the rest of the level is the client's (before: held whole on
    // "SpecialAbility.Pack", the pack's 12 s).
    [Test]
    public void KeepsThePacksStatsWhereTheClientHasNone() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, _) = LevelsWithRow(10800213);
        var taken = new List<string>();
        var kept = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding,
            Table, Abilities(10800213), kept);
        Assert.Multiple(() => {
            Assert.That(holding, Is.Empty);
            Assert.That(kept, Is.EqualTo(new[] { "Stats" }));
            Assert.That(taken, Is.EqualTo(new[] { "Basic" }));
            Assert.That(metadata.Status.SpecialRates[SpecialAttribute.DarkDamage], Is.EqualTo(0.1f));
            Assert.That(metadata.Property.DurationTick, Is.EqualTo(60000));
        });
    }

    // Secret Art: Mark's debuff (KR 10800283 level 1): the pack's DefensiveProperty papDamageV and mapDamageV -60,
    // the client's defensive_damageV -45. The level takes the client's -45 physical and magic resistance (before:
    // defensive_damageV had no stat and held the level whole, -60).
    [Test]
    public void TakesTheClientsResistanceDebuff() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, _) = LevelsWithRow(10800283);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding,
            Table, Abilities(10800283));
        Assert.Multiple(() => {
            Assert.That(holding, Is.Empty);
            Assert.That(taken, Is.EqualTo(new[] { "Status.Values" }));
            Assert.That(pack.Status.Values[BasicAttribute.PhysicalRes], Is.EqualTo(-60));
            Assert.That(metadata.Status.Values[BasicAttribute.PhysicalRes], Is.EqualTo(-45));
            Assert.That(metadata.Status.Values[BasicAttribute.MagicalRes], Is.EqualTo(-45));
        });
    }

    // The thief's second job-change buff (KR 10700281 level 5, here as level 1): the client's <Status> is an evade
    // compulsion of 1 (every hit missed) with no stat, the pack's is evasion 80 (16 a level) with no compulsion. The
    // status is held at the pack's (PlayedAdditionalRows.HeldStatus): no compulsion, evasion 80.
    [Test]
    public void TheJobChangeEvasionBuffKeepsThePacksStatus() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, _) = LevelsWithRow(10700281);
        var taken = new List<string>();
        var kept = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding,
            Table, Abilities(10700281), kept);
        Assert.Multiple(() => {
            Assert.That(holding, Is.Empty);
            Assert.That(kept, Is.EqualTo(new[] { "Status" }));
            Assert.That(taken.Where(part => part.StartsWith("Status.")), Is.Empty);
            Assert.That(metadata.Status.Compulsion, Is.Null);
            Assert.That(metadata.Status.Values[BasicAttribute.Evasion], Is.EqualTo(80));
        });
    }

    // A level whose client <Status> writes healRecoveryHPRate, itemRecoveryHPRate and deathResistanceHP on a pack row
    // with none of them: the level takes all three (KR 90001002 has the two recovery rates; deathResistanceHP is added
    // here).
    [Test]
    public void TakesTheClientsRecoveryRatesAndDeathResistance() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, _) = LevelsWithRow(90001002);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding,
            Table, Abilities(90001002));
        Assert.Multiple(() => {
            Assert.That(holding, Is.Empty);
            Assert.That(taken, Is.EquivalentTo(new[] { "Status.HealRecoveryRate", "Status.ItemRecoveryRate", "Status.DeathResistanceHp" }));
            Assert.That(pack.Status.HealRecoveryRate, Is.EqualTo(0f));
            Assert.That(pack.Status.DeathResistanceHp, Is.False);
            Assert.That(metadata.Status.HealRecoveryRate, Is.EqualTo(-0.9f));
            Assert.That(metadata.Status.ItemRecoveryRate, Is.EqualTo(-0.9f));
            Assert.That(metadata.Status.DeathResistanceHp, Is.True);
        });
    }

    // defensive_damageV (valueType 1) is the physical and magic resistance value, as the pack's papDamageV and
    // mapDamageV (AdditionalEffectMapper.Convert); before, it had no server stat.
    [Test]
    public void TheDefensiveDamageTypeIsTheResistances() {
        var unmapped = new List<string>();
        ClientSpecialAbility.Stats stats = PlayedAdditionalRows.SpecialAbilityStats(Table, new Dictionary<string, int> { ["defensive_damageV"] = -45 }, unmapped);
        Assert.Multiple(() => {
            Assert.That(unmapped, Is.Empty);
            Assert.That(stats.Values[BasicAttribute.PhysicalRes], Is.EqualTo(-45));
            Assert.That(stats.Values[BasicAttribute.MagicalRes], Is.EqualTo(-45));
            Assert.That(stats.Rates, Is.Empty);
        });
    }

    // The client's <Offensive hitImmuneBreak> and <Defensive invincible> (made up on a level whose pack row has
    // neither): the level takes both, invincible 2 with its reflect (before: held whole on "Defensive" and
    // "Offensive").
    [Test]
    public void TakesTheClientsImmuneBreakAndInvincible() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, _) = LevelsWithRow(10600173);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding,
            Table, Abilities(10600173));
        Assert.Multiple(() => {
            Assert.That(holding, Is.Empty);
            Assert.That(taken, Is.EquivalentTo(new[] { "Status.ImmuneBreak", "Status.Invincible", "Status.InvincibleReflect" }));
            Assert.That(pack.Status.Invincible, Is.False);
            Assert.That(metadata.Status.ImmuneBreak, Is.EqualTo(5));
            Assert.That(metadata.Status.Invincible, Is.True);
            Assert.That(metadata.Status.InvincibleReflect, Is.True);
        });
    }

    // The client's fireDamage 10 is the pack's firedamagerate 0.01: the stats stay the pack's, the duration is taken.
    [Test]
    public void KeepsTheStatsWhereTheyAreTheSame() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, _) = LevelsWithRow(10800214);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding,
            Table, Abilities(10800214));
        Assert.Multiple(() => {
            Assert.That(holding, Is.Empty);
            Assert.That(taken, Is.EqualTo(new[] { "Basic" }));
            Assert.That(metadata.Status, Is.SameAs(pack.Status));
            Assert.That(metadata.Property.DurationTick, Is.EqualTo(60000));
        });
    }

    // A level both have keeps the pack's StatusProperty whole: the client's <Status> (evasion compulsion type 2, which
    // the pack's level lacks) is not written over it, as Build takes the pack's status and TakeOver puts the client's
    // fields on it (ClientStatus).
    // A guard of ToPack's StatusProperty with FromPack: before both, ToPack wrote no StatusProperty and Keep copied the
    // pack's (pack-only), so the old code gives the same row and this test passes on it.
    [Test]
    public void ALevelBothHaveKeepsThePacksStatus() {
        (_, _, _, _, XmlElement packRow) = LevelsWithRow(10700193);
        Dictionary<int, PlayedClientAdditionalEffects.Entry> played = PlayedClientAdditionalEffects.Read([Xml(Played)], _ => true);
        XmlElement row = AdditionalEffectMapper.Serialized(AdditionalEffectMapper.PlayedOnly(played[10700193], 1, new List<string>(), packRow));
        Assert.Multiple(() => {
            Assert.That(packRow["StatusProperty"]!.GetAttribute("compulsionEventTypes"), Is.Empty);
            Assert.That(row["StatusProperty"]!.OuterXml, Is.EqualTo(packRow["StatusProperty"]!.OuterXml));
        });
    }

    // A <Status> the same as the pack's (a flag written 1 by the client and true by the pack's serializer) does not hold.
    [Test]
    public void TakesALevelWhoseStatusIsThePacks() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, XmlElement packRow) = LevelsWithRow(10300201);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding);
        Assert.Multiple(() => {
            Assert.That(packRow["StatusProperty"]!.GetAttribute("deathResistanceHP"), Is.EqualTo("true"));
            Assert.That(holding, Is.Empty);
            Assert.That(taken, Is.EqualTo(new[] { "Basic" }));
            Assert.That(metadata.Property.DurationTick, Is.EqualTo(2000));
            Assert.That(metadata.Status.DeathResistanceHp, Is.True);
        });
    }

    // The client's <Status> resistances in place of the pack's: the client's resCadR 0.15 for the pack's 0.3, and the
    // pack's resWapR, which the client's level lacks, gone (before: held whole on "Status"). One the client does not
    // read (resAspR) stays the pack's (kept "Resistances.AttackSpeed").
    [Test]
    public void TakesTheClientsResistances() {
        (AdditionalEffectMetadata pack, AdditionalEffectMetadata mapped, List<string> unread, XmlElement row, _) = LevelsWithRow(10300202);
        var taken = new List<string>();
        AdditionalEffectMetadata metadata = PlayedAdditionalRows.TakeOver(pack, mapped, unread, row, taken, out IReadOnlyList<string> holding);
        (AdditionalEffectMetadata aspPack, AdditionalEffectMetadata aspMapped, List<string> aspUnread, XmlElement aspRow, _) = LevelsWithRow(10300203);
        var aspTaken = new List<string>();
        var aspKept = new List<string>();
        AdditionalEffectMetadata asp = PlayedAdditionalRows.TakeOver(aspPack, aspMapped, aspUnread, aspRow, aspTaken, out IReadOnlyList<string> aspHolding,
            kept: aspKept);
        Assert.Multiple(() => {
            Assert.That(holding, Is.Empty);
            Assert.That(taken, Is.EquivalentTo(new[] { "Basic", "Status.Resistances" }));
            Assert.That(pack.Status.Resistances.Keys, Is.EquivalentTo(new[] { BasicAttribute.MaxWeaponAtk, BasicAttribute.CriticalDamage }));
            Assert.That(metadata.Status.Resistances.Keys, Is.EqualTo(new[] { BasicAttribute.CriticalDamage }));
            Assert.That(metadata.Status.Resistances[BasicAttribute.CriticalDamage], Is.EqualTo(0.15f));
            Assert.That(aspHolding, Is.Empty);
            Assert.That(aspTaken, Is.EqualTo(new[] { "Basic" }));
            Assert.That(aspKept, Is.EqualTo(new[] { "Resistances.AttackSpeed" }));
            Assert.That(asp.Property.DurationTick, Is.EqualTo(2000));
            Assert.That(asp.Status.Resistances[BasicAttribute.AttackSpeed], Is.EqualTo(0.2f));
        });
    }

    // improve_stat_wap_u is the max weapon attack rate the server reads (the pack's Rates.MaxWeaponAtk), not the
    // MaxWeaponAttack special no server calc reads.
    [Test]
    public void TheMaxWeaponAttackTypeIsTheBasicRate() {
        ClientSpecialAbility.Stats stats = PlayedAdditionalRows.SpecialAbilityStats(Table, new Dictionary<string, int> { ["improve_stat_wap_u"] = 160 }, new List<string>());
        Assert.Multiple(() => {
            Assert.That(stats.Rates[Maple2.Model.Enum.BasicAttribute.MaxWeaponAtk], Is.EqualTo(0.16f));
            Assert.That(stats.Rates.ContainsKey(Maple2.Model.Enum.BasicAttribute.MinWeaponAtk), Is.False);
            Assert.That(stats.SpecialRates, Is.Empty);
        });
    }

    // The client matches type names case-insensitively: FireDamage and firedamage are one type, the later row kept.
    [Test]
    public void TypesDifferingInCaseAreOne() {
        Dictionary<string, int> rows = Abilities(10800215);
        Assert.Multiple(() => {
            Assert.That(rows, Has.Count.EqualTo(2));
            Assert.That(rows["fireDamage"], Is.EqualTo(20));
        });
    }

    // A type whose table row has valueType 0 the client drops (SpecialAbilityInfo's m_nValueType): no stat, and it
    // holds no level.
    [Test]
    public void SkipsATypeWithValueTypeZero() {
        var unmapped = new List<string>();
        ClientSpecialAbility.Stats stats = PlayedAdditionalRows.SpecialAbilityStats(Table, new Dictionary<string, int> { ["noValueType"] = 50 }, unmapped);
        Assert.Multiple(() => {
            Assert.That(Table.Rate("noValueType"), Is.Null);
            Assert.That(unmapped, Is.Empty);
            Assert.That(stats.Rates, Is.Empty);
            Assert.That(stats.Values, Is.Empty);
            Assert.That(stats.SpecialRates, Is.Empty);
            Assert.That(stats.SpecialValues, Is.Empty);
        });
    }

    // atpToBap and strToInt are the stat conversion (Accuracy to BonusAtk, Strength to Intelligence at the rate);
    // a level holds one, a second type is unmapped.
    [Test]
    public void TheConversionTypesAreTheStatConversion() {
        var unmapped = new List<string>();
        ClientSpecialAbility.Stats stats = PlayedAdditionalRows.SpecialAbilityStats(Table, new Dictionary<string, int> { ["atpToBap"] = 2200 }, unmapped);
        var both = new List<string>();
        ClientSpecialAbility.Stats two = PlayedAdditionalRows.SpecialAbilityStats(Table, new Dictionary<string, int> { ["atpToBap"] = 2200, ["strToInt"] = 700 }, both);
        Assert.Multiple(() => {
            Assert.That(unmapped, Is.Empty);
            Assert.That(stats.Conversion, Is.EqualTo(new AdditionalEffectMetadataStatus.StatConversion(Maple2.Model.Enum.BasicAttribute.Accuracy, Maple2.Model.Enum.BasicAttribute.BonusAtk, 2.2f)));
            Assert.That(stats.Rates, Is.Empty);
            Assert.That(both, Has.Count.EqualTo(1));
            Assert.That(two.Conversion, Is.Not.Null);
        });
    }

    // A conversion the pack has too changes no field and holds nothing; one the pack lacks is taken.
    [Test]
    public void AConversionLikeThePacksHoldsNothing() {
        AdditionalEffectMetadataStatus status = PlayedAdditionalRows.WithStats(Levels(10800213).Pack.Status, new ClientSpecialAbility.Stats());
        AdditionalEffectMetadataStatus pack = status with {
            Conversion = new AdditionalEffectMetadataStatus.StatConversion(Maple2.Model.Enum.BasicAttribute.Strength, Maple2.Model.Enum.BasicAttribute.Intelligence, 0.7f),
        };
        var abilities = new Dictionary<string, int> { ["strToInt"] = 700 };
        XmlElement row = Xml("<level />").DocumentElement!;
        var holding = new List<string>();
        AdditionalEffectMetadataStatus unchanged = PlayedAdditionalRows.ClientStatus(pack, row, Table, abilities, holding, new List<string>());
        AdditionalEffectMetadataStatus converted = PlayedAdditionalRows.ClientStatus(status, row, Table, abilities, holding, new List<string>());
        Assert.Multiple(() => {
            Assert.That(holding, Is.Empty);
            Assert.That(PlayedAdditionalRows.StatusFields(pack, unchanged), Is.Empty);
            Assert.That(PlayedAdditionalRows.StatusFields(status, converted), Is.EqualTo(new[] { "Conversion" }));
            Assert.That(converted.Conversion, Is.EqualTo(pack.Conversion));
        });
    }

    private static (List<AdditionalEffectMetadata>? Levels, List<string> Unread) Own(int id) {
        Dictionary<int, PlayedClientAdditionalEffects.Entry> played = PlayedClientAdditionalEffects.Read([Xml(Played)], _ => true);
        var mapper = (AdditionalEffectMapper) RuntimeHelpers.GetUninitializedObject(typeof(AdditionalEffectMapper));
        typeof(AdditionalEffectMapper).GetField("played", Any)!.SetValue(mapper, played);
        typeof(AdditionalEffectMapper).GetField("abilities", Any)!.SetValue(mapper, Table);
        var rates = (CooldownGroupRates) RuntimeHelpers.GetUninitializedObject(typeof(CooldownGroupRates));
        typeof(CooldownGroupRates).GetField("rates", Any)!.SetValue(rates, System.Activator.CreateInstance(typeof(CooldownGroupRates).GetField("rates", Any)!.FieldType));
        typeof(AdditionalEffectMapper).GetField("groupRates", Any)!.SetValue(mapper, rates);
        var specials = (SpecialEffects) RuntimeHelpers.GetUninitializedObject(typeof(SpecialEffects));
        typeof(SpecialEffects).GetField("effects", Any)!.SetValue(specials, System.Activator.CreateInstance(typeof(SpecialEffects).GetField("effects", Any)!.FieldType));
        typeof(AdditionalEffectMapper).GetField("specialEffects", Any)!.SetValue(mapper, specials);
        typeof(AdditionalEffectMapper).GetField("keepEffects", Any)!.SetValue(mapper, new MotionKeepEffects());
        var unread = new List<string>();
        object?[] args = [id, played[id], unread, null];
        var levels = (List<AdditionalEffectMetadata>?) typeof(AdditionalEffectMapper).GetMethod("Own", Any)!.Invoke(mapper, args);
        return (levels, unread);
    }

    // An effect only the played client has takes its <SpecialAbility> where every type has a server stat.
    [Test]
    public void APlayedOnlyEffectTakesItsSpecialAbility() {
        (List<AdditionalEffectMetadata>? levels, List<string> unread) = Own(10800215);
        Assert.Multiple(() => {
            Assert.That(unread, Is.Empty);
            Assert.That(levels, Has.Count.EqualTo(1));
            Assert.That(levels![0].Property.DurationTick, Is.EqualTo(60000));
            Assert.That(levels[0].Status.Rates[Maple2.Model.Enum.BasicAttribute.MaxWeaponAtk], Is.EqualTo(0.08f));
            Assert.That(levels[0].Status.SpecialRates[Maple2.Model.Enum.SpecialAttribute.FireDamage], Is.EqualTo(0.02f));
        });
    }

    // One whose only type is aevp is taken over with it as the TrueEvasion rate (aevp 100: 10%).
    [Test]
    public void APlayedOnlyEffectWithTrueEvasionIsTakenOver() {
        (List<AdditionalEffectMetadata>? levels, List<string> unread) = Own(10800216);
        Assert.Multiple(() => {
            Assert.That(unread, Is.Empty);
            Assert.That(levels, Has.Count.EqualTo(1));
            Assert.That(levels![0].Property.DurationTick, Is.EqualTo(60000));
            Assert.That(levels[0].Status.Values, Is.Empty);
            Assert.That(levels[0].Status.Rates, Is.Empty);
            Assert.That(levels[0].Status.SpecialRates.Keys, Is.EqualTo(new[] { SpecialAttribute.TrueEvasion }));
            Assert.That(levels[0].Status.SpecialRates[SpecialAttribute.TrueEvasion], Is.EqualTo(0.1f).Within(1e-6f));
        });
    }

    // One whose only type is defensive_damageV is taken over with it as the resistances (before: left out on
    // "SpecialAbility", as the type had no server stat).
    [Test]
    public void APlayedOnlyEffectWithTheDefensiveDamageTypeIsTakenOver() {
        (List<AdditionalEffectMetadata>? levels, List<string> unread) = Own(10800283);
        Assert.Multiple(() => {
            Assert.That(unread, Is.Empty);
            Assert.That(levels, Has.Count.EqualTo(1));
            Assert.That(levels![0].Status.Values[BasicAttribute.PhysicalRes], Is.EqualTo(-45));
            Assert.That(levels[0].Status.Values[BasicAttribute.MagicalRes], Is.EqualTo(-45));
        });
    }

    // One with another type that has no server stat (made up) is left out.
    [Test]
    public void APlayedOnlyEffectWithATypeWithoutAStatIsLeftOut() {
        (List<AdditionalEffectMetadata>? levels, List<string> unread) = Own(10800217);
        Assert.Multiple(() => {
            Assert.That(levels, Is.Null);
            Assert.That(unread, Is.EqualTo(new[] { "SpecialAbility" }));
        });
    }

    // The skill ingest keeps a use of a played-only effect the effect ingest takes over with its <SpecialAbility>
    // (10800215, KR 10800211's row) and still drops one of an effect left out (10800217, a type with no stat); before,
    // "SpecialAbility" stayed unread there and the use of 10800215 was dropped.
    [Test]
    public void TheSkillIngestKeepsAPlayedOnlyEffectWithItsSpecialAbility() {
        Dictionary<int, PlayedClientAdditionalEffects.Entry> played = PlayedClientAdditionalEffects.Read([Xml(Played)], _ => true);
        Assert.Multiple(() => {
            Assert.That(SkillMapper.PlayedOnlyTakenOver(10800215, played[10800215], Table, null), Is.True);
            Assert.That(SkillMapper.PlayedOnlyTakenOver(10800216, played[10800216], Table, null), Is.True);
            Assert.That(SkillMapper.PlayedOnlyTakenOver(10800217, played[10800217], Table, null), Is.False);
        });
    }

    // The client's levels past the pack's of an effect both have are made from the client's rows and gated on them
    // alone: a type without a stat on the level the pack has does not leave out the next (made up).
    [Test]
    public void TheClientsLevelsThePackLacksAreGatedAlone() {
        PlayedClientAdditionalEffects.Entry whole = PlayedClientAdditionalEffects.Read([Xml(Played)], _ => true)[10800217];
        XmlDocument document = Xml("""
            <ms2><additional id="10800217" mainType="1"><level level="2"><Basic durationTick="36000" /></level></additional></ms2>
            """);
        PlayedClientAdditionalEffects.Entry next = PlayedClientAdditionalEffects.Read([document], _ => true)[10800217];
        whole = whole with { Rows = whole.Rows.Concat(next.Rows).ToDictionary(row => row.Key, row => row.Value) };

        PlayedClientAdditionalEffects.Entry entry = AdditionalEffectMapper.ClientOnly(whole, level => level == 1);

        Assert.That(entry.Rows.Keys, Is.EqualTo(new short[] { 2 }));
        Assert.That(AdditionalEffectMapper.LeftOut(10800217, whole, Table, null, out _), Is.EqualTo(new[] { "SpecialAbility" }));
        Assert.That(AdditionalEffectMapper.LeftOut(10800217, entry, Table, null, out _), Is.Empty);
        Assert.That(AdditionalEffectMapper.ClientOnly(whole, _ => true).Rows, Is.Empty);
    }

    // Every name on the pack-only list is one no played row of these tests writes.
    [Test]
    public void ThePackOnlyNamesAreNotWritten() {
        Dictionary<int, PlayedClientAdditionalEffects.Entry> played = PlayedClientAdditionalEffects.Read([Xml(Played)], _ => true);
        IReadOnlySet<string> written = PlayedAdditionalRows.Written(played.Values);
        Assert.That(PlayedAdditionalRows.PackOnly.Where(written.Contains), Is.Empty);
    }
}
