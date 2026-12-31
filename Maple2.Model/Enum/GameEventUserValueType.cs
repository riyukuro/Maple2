// ReSharper disable InconsistentNaming

namespace Maple2.Model.Enum;

public enum GameEventUserValueType {
    // Attendance Event
    AttendanceActive = 100, //?? maybe. String is "True"
    AttendanceCompletedTimestamp = 101,
    AttendanceRewardsClaimed = 102, // Also used for Cash Attendance and DT Attendance
    AttendanceEarlyParticipationRemaining = 103,
    AttendanceItemStartEnd = 104, // when an item-started (requirement kind 2) event runs out for the player; the client does not read 104, it gets the time in Attendance 6
    AttendanceNear = 105,
    AttendanceAccumulatedTime = 106,

    // ReturnUser
    ReturnUser = 320, // IsReturnUser

    // DTReward
    DTRewardStartTime = 700, // start time
    DTRewardCurrentTime = 701, // current item accumulated time
    DTRewardRewardIndex = 702, // unk value seen is "1"
    DTRewardTotalTime = 703, // TOTAL accumulated time

    // Blue Marble / Mapleopoly
    MapleopolyTotalSlotCount = 800,
    MapleopolyFreeRollAmount = 801,
    MapleopolyTotalTrips = 802, // unsure

    // Epic quest restart (EpicRestart): 1 once the character has restarted, read by the game menu's restart button
    // (uigamemenudialog.cpp FUN_14193c000, user value 0x44c of the event: s_quest_epic_restart_restarted).
    EpicRestartDone = 1100,

    // Item box (ItemBox): the day (yyyymmdd, server time) the box was last taken; the open box dialog
    // (uiitemeventopenboxdialog.cpp) stays closed while it is today or later.
    ItemBoxReceivedDay = 1400,

    // Time run (TimeRunEvent), read by its dialog (uitimeruneventdialog.cpp)
    TimeRunFinalRewardReceived = 1500, // 1 once the final reward is claimed
    TimeRunStepRewardKey = 1501, // the key (distance) of the last step reward claimed

    // Gallery Event
    GalleryCardFlipCount = 1600,
    GalleryClaimReward = 1601,

    // Snowman Event
    SnowflakeCount = 1700,
    DailyCompleteCount = 1701,
    AccumCompleteCount = 1702,
    AccumCompleteRewardReceived = 1703,

    // Reactor event (flower pots, chocolate): rewards taken today; the client refuses at the event's limit.
    ReactorRewardCount = 1901,

    // Tree watering (TreeWatering): waterings and emotions rewarded today, read by TreeWateringAction
    // (actionkeyobject.cpp, user values 0x777 and 0x778 of the event).
    TreeWateringCount = 1911,
    TreeWateringEmotionCount = 1912,

    // Stamp card (StampEvent), read by its dialog (uistampeventdialog.cpp)
    StampCompleteRewardClaimed = 1200, // 1 once the complete reward is claimed
    StampRewardsClaimed = 1201, // counts of the claimed reward rows, "4,7"
    StampSpecialRewardsClaimed = 1202, // the same for the special rows

    // Rock Paper Scissors Event
    RPSDailyMatches = 1800,
    RPSRewardsClaimed = 1801,

    // Burning levelup (BurningLevelup), account values read by the character list (uicharacterlistdialog.cpp:2041)
    // and the level-up package widget (uileveluppackagewidgetdialog.cpp:459): the picked character's id, 1 once it
    // reached the end level, 1 once the reward was taken; the jumping item's notice and its completion.
    BurningLevelupCharacter = 2000,
    BurningLevelupReached = 2001,
    BurningLevelupRewardTaken = 2002,
    BurningLevelupJumpingNotify = 2003,
    BurningLevelupJumpingDone = 2004,

    // Couple Dance
    CoupleDanceBannerOpen = 2100,
    CoupleDanceRewardState = 2101, // completed/bonus/received flags

    CollectItemGroup = 2200, // Meta Badge event. Serves as a flag for tiers

    // Event arcade (ArcadeOpen): rewards taken today. Not a KMS2 value; the client keeps any type in its list
    // (GameEventUserValue::ReadVariable) and reads this one nowhere.
    ArcadeOpenRewardCount = 2400,

    // Mentee attend reward (ReturnUser season): the streak level and the next claim time, sent as Mentor 10. Not
    // KMS2 values; the client keeps any type in its list and reads these nowhere.
    MentoringAttendLevel = 2410,
    MentoringAttendNext = 2411,
    // The mentee coins of the mentoring rewards today, until the next midnight (Mentor 11). Not a KMS2 value.
    MentoringMenteeCoinToday = 2412,
    // The mentoring season (ReturnUser value3) a character entered as a returning user for: kept on the ReturnUser
    // row until it ends, or on a ReturnUserCandidate row until its value4 date (the next season's end). Not a KMS2
    // value.
    MentoringReturnUser = 2413,
    // The account's registered mentoring character of the season (on the season's ReturnUser row, until it ends):
    // "role,character id", role 2 (mentee) or 5 (mentor). An account value: the client's register texts allow one
    // mentor or one returning character per account for the season (s_mentoring_mentor_accept_warn), and its menu names
    // that character to the account's others (Mentor 12, roles 3 and 6). Not a KMS2 value.
    MentoringRegistration = 2414,
    // The mentor coins a mentor took today, until the next midnight (Mentor 11). Not a KMS2 value.
    MentoringMentorCoinToday = 2415,

    // Daily login mail (DailyLoginReward): 1 once today's mail is sent. Not a KMS2 value; the client keeps any
    // type in its list and reads this one nowhere.
    DailyLoginRewardGiven = 2420,

    // User condition event (UserCondition): the table rows already given (a comma list of row ids) and the row last
    // noticed, whose preview row the login's UserConditionEvent 0 sends. Not KMS2 values; the client keeps any type
    // in its list and reads these nowhere.
    UserConditionDone = 2430,
    UserConditionNotice = 2431,

    // Play-time gifts (PlayGift): the gifts mailed today and the play seconds since the last one. Not KMS2 values;
    // the client gets them with the other user values (Set, the login's Load) but has no GameEventPlayGift class and
    // reads them nowhere.
    PlayGiftIndex = 2440,
    PlayGiftSeconds = 2441,

    // Returner gift (ReturnUserYearRound): when the account got the event's gift, unix seconds, kept until the
    // row's wait is over. Not a KMS2 value; the client keeps any type in its list and reads this one nowhere.
    ReturnUserGiftTime = 2450,

    // Design lab clear reward (DesignLabRewardRules): when the character was last paid, unix seconds, kept until the
    // next local midnight. Not a KMS2 value; the client keeps any type in its list and reads this one nowhere.
    DesignLabClearReward = 2460,

    // Mapleopoly: 1 while the last roll's result is not paid yet, else 0. Not a KMS2 value; the client keeps any type in
    // its list and reads this one nowhere.
    MapleopolyResultPending = 2470,

    // The event boards of SERVER_WINDOWS (EventBoardManager): today's progress, "board/goal:12,...", and the rewards taken
    // today, "board/goal,...". Not KMS2 values; the server never sends them (GameEventManager.ServerOnly).
    EventBoardCounts = 2480,
    EventBoardClaims = 2481,

    // Long-term attendance (LongTermAttendGift), read by its dialog (uilongtermattendgiftdialog.cpp)
    LongTermAttendClaimedDays = 2700, // claimed reward days, "5,11,20"
    LongTermAttendPoints = 2701,
    LongTermAttendDays = 2702, // days attended
    LongTermAttendPointTime = 2703, // when the last attend point was given, unix seconds; KMS2 sends it, the client does not read it

    // Bingo - TODO: These are not the actual confirmed values. Just using it as a way to store this data for now.
    BingoUid = 4000,
    BingoRewardsClaimed = 4001,
    BingoNumbersChecked = 4002,
}
