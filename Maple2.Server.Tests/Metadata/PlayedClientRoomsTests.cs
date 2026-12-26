using System.Collections.Generic;
using System.Linq;
using System.Xml;
using Maple2.Model.Enum;
using Maple2.File.Ingest.Utils;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Metadata;

// MS2_PLAYED_CLIENT_XML: which dungeon rooms the played client's own room table marks limitEnter, and the rooms'
// extra reward tickets with their coupon rows.
public class PlayedClientRoomsTests {
    private static XmlDocument Table(string rows) {
        var document = new XmlDocument();
        document.LoadXml($"<ms2>{rows}</ms2>");
        return document;
    }

    private static bool Available(XmlElement row) => row.GetAttribute("feature") != "Off";

    [Test]
    public void LimitEnter_IsTheAvailableRowsThatSetIt() {
        XmlDocument table = Table("""
            <dungeonRoom dungeonRoomID="1" limitEnter="1" />
            <dungeonRoom dungeonRoomID="2" limitEnter="0" />
            <dungeonRoom dungeonRoomID="3" />
            <dungeonRoom dungeonRoomID="4" limitEnter="1" feature="Off" />
            <dungeonRoom dungeonRoomID="5" limitEnter="TRUE" />
            <dungeonRoom dungeonRoomID="x" limitEnter="1" />
            <other dungeonRoomID="6" limitEnter="1" />
            """);

        Assert.That(PlayedClientRooms.LimitEnter(table, Available).OrderBy(id => id), Is.EqualTo(new[] { 1, 5 }));
    }

    [Test]
    public void LimitEnter_AnEmptyTableLimitsNothing() {
        Assert.That(PlayedClientRooms.LimitEnter(Table(""), Available), Is.Empty);
    }

    // Shaped like rows of the global client's table: 25008001 and 29001001 limit the entry by their playType.
    [Test]
    public void LimitEnter_ReadsTheGlobalClientsPlayType() {
        XmlDocument table = Table("""
            <dungeonRoom dungeonRoomID="25008001" playType="limitEnter" cooldownType="dayOfWeeks" cooldownValue="6" />
            <dungeonRoom dungeonRoomID="29001001" playType="limitEnter" cooldownType="nextDay" />
            <dungeonRoom dungeonRoomID="21001001" playType="limitReward" />
            <dungeonRoom dungeonRoomID="1001" playType="none" />
            """);

        Assert.That(PlayedClientRooms.LimitEnter(table, Available).OrderBy(id => id), Is.EqualTo(new[] { 25008001, 29001001 }));
    }

    // Shaped like the played client's coupon table (ids, tags and rates only).
    private static XmlDocument CouponTable() => Table("""
        <dungeonRewardCoupon id="1" ticketTag="DungeonRewardTicketA" baseItemID="20300478" maxExtraCount="8"><baseRate v="1" /></dungeonRewardCoupon>
        <dungeonRewardCoupon id="2" ticketTag="DungeonRewardTicketB" baseItemID="20300650"><baseRate v="1" /><baseRate v="2" /><baseRate v="4" /></dungeonRewardCoupon>
        <dungeonRewardCoupon id="3" ticketTag="DungeonRewardTicketC" canBuyInMeratMarket="false"><baseRate v="1" /></dungeonRewardCoupon>
        <dungeonRewardCoupon id="4" ticketTag="NoSuchTag"><baseRate v="1" /></dungeonRewardCoupon>
        <dungeonRewardCoupon id="5" ticketTag="DungeonRewardTicketA" feature="Off"><baseRate v="1" /></dungeonRewardCoupon>
        <dungeonRewardCoupon id="1" ticketTag="DungeonRewardTicketA" baseItemID="20300478" maxExtraCount="4" feature="Off"><baseRate v="9" /></dungeonRewardCoupon>
        """);

    [Test]
    public void Coupons_ReadTheAvailableRows() {
        Dictionary<int, DungeonExtraRewardTicket> coupons = PlayedClientRooms.Coupons(CouponTable(), Available);

        Assert.That(coupons.Keys.OrderBy(id => id), Is.EqualTo(new[] { 1, 2, 3, 4 }));
        Assert.That(coupons[1].TicketTag, Is.EqualTo(ItemTag.DungeonRewardTicketA));
        Assert.That(coupons[1].BaseItemId, Is.EqualTo(20300478));
        Assert.That(coupons[1].MaxExtraCount, Is.EqualTo(8));
        Assert.That(coupons[1].BaseRates, Is.EqualTo(new[] { 1 }));
        Assert.That(coupons[1].CanBuyInMeratMarket, Is.True);
        Assert.That(coupons[2].MaxExtraCount, Is.EqualTo(0));
        Assert.That(coupons[2].BaseRates, Is.EqualTo(new[] { 1, 2, 4 }));
        Assert.That(coupons[3].CanBuyInMeratMarket, Is.False);
        Assert.That(coupons[4].TicketTag, Is.EqualTo(ItemTag.None));
    }

    // A later available row of an id replaces the earlier one (map operator[]).
    [Test]
    public void Coupons_ALaterRowOfAnIdWins() {
        XmlDocument table = Table("""
            <dungeonRewardCoupon id="1" ticketTag="DungeonRewardTicketA" maxExtraCount="8"><baseRate v="1" /></dungeonRewardCoupon>
            <dungeonRewardCoupon id="1" ticketTag="DungeonRewardTicketB" maxExtraCount="4"><baseRate v="2" /></dungeonRewardCoupon>
            """);

        DungeonExtraRewardTicket coupon = PlayedClientRooms.Coupons(table, Available)[1];
        Assert.That(coupon.TicketTag, Is.EqualTo(ItemTag.DungeonRewardTicketB));
        Assert.That(coupon.MaxExtraCount, Is.EqualTo(4));
    }

    [Test]
    public void ExtraRewardTickets_AreTheRoomsWithAKnownCoupon() {
        Dictionary<int, DungeonExtraRewardTicket> coupons = PlayedClientRooms.Coupons(CouponTable(), Available);
        XmlDocument rooms = Table("""
            <dungeonRoom dungeonRoomID="10" extraRewardTicketTableID="1" extraRewardTicketBaseCount="10" />
            <dungeonRoom dungeonRoomID="11" extraRewardTicketTableID="2" extraRewardTicketBaseCount="1" />
            <dungeonRoom dungeonRoomID="12" extraRewardTicketTableID="0" extraRewardTicketBaseCount="10" />
            <dungeonRoom dungeonRoomID="13" extraRewardTicketTableID="9" extraRewardTicketBaseCount="10" />
            <dungeonRoom dungeonRoomID="14" extraRewardTicketTableID="1" feature="Off" />
            <dungeonRoom dungeonRoomID="15" />
            <dungeonRoom dungeonRoomID="16" extraRewardTicketTableID="1" extraRewardTicketBaseCount="10" />
            <dungeonRoom dungeonRoomID="16" />
            """);

        Dictionary<int, DungeonExtraRewardTicket> tickets = PlayedClientRooms.ExtraRewardTickets(rooms, coupons, Available);

        Assert.That(tickets.Keys.OrderBy(id => id), Is.EqualTo(new[] { 10, 11 }));
        Assert.That(tickets[10].CouponId, Is.EqualTo(1));
        Assert.That(tickets[10].BaseCount, Is.EqualTo(10));
        Assert.That(tickets[11].BaseCount, Is.EqualTo(1));
        Assert.That(tickets[11].BaseRates, Is.EqualTo(new[] { 1, 2, 4 }));
    }

    [Test]
    public void HelperRewardDropBoxes_ReadEachAvailableRow() {
        XmlDocument rooms = Table("""
            <dungeonRoom dungeonRoomID="1" findHelperRewardDropBoxIds="330002188" />
            <dungeonRoom dungeonRoomID="2" findHelperRewardDropBoxIds="5, 6,,x" />
            <dungeonRoom dungeonRoomID="3" />
            <dungeonRoom dungeonRoomID="4" findHelperRewardDropBoxIds="7" feature="Off" />
            <dungeonRoom dungeonRoomID="3" findHelperRewardDropBoxIds="8" />
            """);

        Dictionary<int, int[]> boxes = PlayedClientRooms.HelperRewardDropBoxes(rooms, Available);

        Assert.That(boxes.Keys.OrderBy(id => id), Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(boxes[1], Is.EqualTo(new[] { 330002188 }));
        Assert.That(boxes[2], Is.EqualTo(new[] { 5, 6 }));
        Assert.That(boxes[3], Is.EqualTo(new[] { 8 }));
    }

    // KMS2 rows 23006003 (a chaos raid whose NA row names the NA-only union row 230060031 and season rank reward 10016;
    // the KR row names neither), 24096001 (the Colosseum: NA gives 685000 exp and 14000 meso a clear, KR nothing) and
    // 21001001 (union 1006, exp 600, meso 3200). The reward values are the client row's; an attribute it leaves out is 0.
    [Test]
    public void Rules_RewardValuesAreTheClientRows() {
        XmlDocument rooms = Table("""
            <dungeonRoom dungeonRoomID="23006003" groupType="3" rewardCount="4" subRewardCount="4" rewardExp="750400" rewardMeso="10000" rewardLimitedDropBoxIds="23200007" />
            <dungeonRoom dungeonRoomID="24096001" groupType="13" rewardCount="13" />
            <dungeonRoom dungeonRoomID="21001001" rewardCount="10" unionRewardID="1006" rewardExp="600" rewardExpRate="1.5" rewardMeso="3200" isAccountReward="1" scoreBonusId="2" seasonRankRewardID="10001" />
            """);

        Dictionary<int, PlayedRoomRules> rules = PlayedClientRooms.Rules(rooms, Available,
            (a, b) => PlayedNpcStats.SelectFeatureElement(a, b, _ => 0, "KR"));

        Assert.That(rules[23006003].Reward, Is.EqualTo(new PlayedRoomReward(SubRewardCount: 4, AccountWide: false, UnionRewardId: 0,
            Exp: 750400, ExpRate: 0f, Meso: 10000, ScoreBonusId: 0, SeasonRankRewardId: 0)));
        Assert.That(rules[24096001].Reward, Is.EqualTo(new PlayedRoomReward(SubRewardCount: 0, AccountWide: false, UnionRewardId: 0,
            Exp: 0, ExpRate: 0f, Meso: 0, ScoreBonusId: 0, SeasonRankRewardId: 0)));
        Assert.That(rules[21001001].Reward, Is.EqualTo(new PlayedRoomReward(SubRewardCount: 0, AccountWide: true, UnionRewardId: 1006,
            Exp: 600, ExpRate: 1.5f, Meso: 3200, ScoreBonusId: 2, SeasonRankRewardId: 10001)));
    }

    // Shaped like KMS2 rows 26001001 (party only, 4 to 10 users, gear score 2630, level 50, no revival flags, where
    // the NA row closes both revives) and 27003001 (the meso revival flag only, where the NA row also closes the
    // meret revive; three revivals). An attribute the client row leaves out reads 0, not the NA row's value.
    [Test]
    public void Rules_ReadTheClientsRow() {
        XmlDocument rooms = Table("""
            <dungeonRoom dungeonRoomID="26001001" cooldownValue="6" rewardCount="1" minUserCount="4" maxUserCount="10" gearScore="2630" limitPlayerLevel="50" isPartyOnly="1" defaultRevivalLimitCount="3" />
            <dungeonRoom dungeonRoomID="27003001" cooldownValue="6" rewardCount="4" maxUserCount="10" gearScore="14000" limitPlayerLevel="60" limitMesoRevival="1" defaultRevivalLimitCount="3" />
            <dungeonRoom dungeonRoomID="3" rewardCount="9" feature="Off" />
            <dungeonRoom dungeonRoomID="4" rewardCount="2" />
            <dungeonRoom dungeonRoomID="4" rewardCount="5" limitMesoRevival="true" />
            <dungeonRoom dungeonRoomID="5" rewardCount="2" locale="NA" />
            <dungeonRoom dungeonRoomID="5" rewardCount="7" locale="KR" />
            """);

        Dictionary<int, PlayedRoomRules> rules = PlayedClientRooms.Rules(rooms, Available,
            (a, b) => PlayedNpcStats.SelectFeatureElement(a, b, _ => 0, "KR"));

        Assert.That(rules.Keys.OrderBy(id => id), Is.EqualTo(new[] { 4, 5, 26001001, 27003001 }));
        Assert.That(rules[26001001] with { LimitedDropBoxIds2 = null, Reward = null }, Is.EqualTo(new PlayedRoomRules(RewardCount: 1, CooldownValue: 6, MinUserCount: 4, MaxUserCount: 10,
            GearScore: 2630, MinLevel: 50, PartyOnly: true, DisableMesoRevival: false, DisableMeretRevival: false, MaxRevivalCount: 3)));
        Assert.That(rules[27003001] with { LimitedDropBoxIds2 = null, Reward = null }, Is.EqualTo(new PlayedRoomRules(RewardCount: 4, CooldownValue: 6, MinUserCount: 0, MaxUserCount: 10,
            GearScore: 14000, MinLevel: 60, PartyOnly: false, DisableMesoRevival: true, DisableMeretRevival: false, MaxRevivalCount: 3)));
        // Of two rows of a room the client keeps the one SelectFeatureElement picks: with one feature and one locale
        // the first, otherwise the one of the client's locale.
        Assert.That(rules[4].RewardCount, Is.EqualTo(2));
        Assert.That(rules[4].DisableMesoRevival, Is.False);
        Assert.That(rules[5].RewardCount, Is.EqualTo(7));
    }

    // Shaped like KMS2 rows 24090004 (isUseRandomMatch="1", one of the two KMS2 rows with it) and 26001001 (none):
    // the room dialog's Party 33 button (uidungeonroomdialog.cpp:1200); a row without it is false.
    [Test]
    public void Rules_ReadUseRandomMatch() {
        XmlDocument rooms = Table("""
            <dungeonRoom dungeonRoomID="24090004" groupType="8" maxUserCount="10" isUseRandomMatch="1" />
            <dungeonRoom dungeonRoomID="26001001" maxUserCount="10" />
            <dungeonRoom dungeonRoomID="4" isUseRandomMatch="true" />
            """);

        Dictionary<int, PlayedRoomRules> rules = PlayedClientRooms.Rules(rooms, Available, (a, _) => a);

        Assert.Multiple(() => {
            Assert.That(rules[24090004].UseRandomMatch, Is.True);
            Assert.That(rules[26001001].UseRandomMatch, Is.False);
            Assert.That(rules[4].UseRandomMatch, Is.True);
        });
    }

    // Shaped like rows of the global client's table: the room's time is durationTick in ms, and the row names its own
    // cooldown type, also a weekly one without a day (the raids that count on their union room).
    [Test]
    public void Rules_ReadTheGlobalClientsTimeAndCooldownType() {
        XmlDocument rooms = Table("""
            <dungeonRoom dungeonRoomID="21001001" cooldownType="nextDay" durationTick="900000" />
            <dungeonRoom dungeonRoomID="23031002" cooldownType="dayOfWeeks" unionRewardID="1006" />
            <dungeonRoom dungeonRoomID="1006" cooldownType="dayOfWeeks" cooldownValue="6" durationTick="-1" />
            <dungeonRoom dungeonRoomID="4" cooldownValue="6" durationSeconds="900" />
            """);

        Dictionary<int, PlayedRoomRules> rules = PlayedClientRooms.Rules(rooms, Available, (a, _) => a);

        Assert.Multiple(() => {
            Assert.That(rules[21001001].DurationTick, Is.EqualTo(900000));
            Assert.That(rules[21001001].CooldownType, Is.EqualTo(DungeonCooldownType.nextDay));
            Assert.That(rules[23031002].CooldownType, Is.EqualTo(DungeonCooldownType.dayOfWeeks));
            Assert.That(rules[23031002].CooldownValue, Is.EqualTo(0));
            Assert.That(rules[1006].DurationTick, Is.EqualTo(0));
            // A row of the Korean table has no type: it is told from the value.
            Assert.That(rules[4].CooldownType, Is.Null);
            Assert.That(rules[4].DurationTick, Is.EqualTo(900000));
        });
    }

    // Shaped like KMS2 rows 23006003 (1200 s, box 20001002 after its own) and 26001001 (no time, box 390000081):
    // durationSeconds is the room's time in ms, rewardLimitedDropBoxIds2 its second box list; a row without them
    // has neither.
    [Test]
    public void Rules_ReadTheRoomTimeAndTheSecondBoxList() {
        XmlDocument rooms = Table("""
            <dungeonRoom dungeonRoomID="23006003" durationSeconds="1200" timerType="clock" rewardLimitedDropBoxIds="23200007" rewardLimitedDropBoxIds2="20001002" />
            <dungeonRoom dungeonRoomID="26001001" rewardLimitedDropBoxIds="390000071" rewardLimitedDropBoxIds2="390000081, 0,x" />
            <dungeonRoom dungeonRoomID="3" />
            <dungeonRoom dungeonRoomID="4" durationSeconds="-5" />
            """);

        Dictionary<int, PlayedRoomRules> rules = PlayedClientRooms.Rules(rooms, Available, (a, _) => a);

        Assert.That(rules[23006003].DurationTick, Is.EqualTo(1200000));
        Assert.That(rules[23006003].LimitedDropBoxIds2, Is.EqualTo(new[] { 20001002 }));
        Assert.That(rules[26001001].DurationTick, Is.EqualTo(0));
        Assert.That(rules[26001001].LimitedDropBoxIds2, Is.EqualTo(new[] { 390000081 }));
        Assert.That(rules[3].DurationTick, Is.EqualTo(0));
        Assert.That(rules[3].LimitedDropBoxIds2, Is.Empty);
        Assert.That(rules[4].DurationTick, Is.EqualTo(0));

        // The ingest's reward list: the room's own boxes, then the second list.
        Assert.That(PlayedClientRooms.LimitedDropBoxIds([23200007], rules[23006003].LimitedDropBoxIds2), Is.EqualTo(new[] { 23200007, 20001002 }));
        Assert.That(PlayedClientRooms.LimitedDropBoxIds([23200007], null), Is.EqualTo(new[] { 23200007 }));
    }
}
