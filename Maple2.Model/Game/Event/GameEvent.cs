using System.Globalization;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Tools;

namespace Maple2.Model.Game.Event;

public class GameEvent : IByteSerializable {
    public GameEventMetadata Metadata { get; init; }
    public int Id => Metadata.Id;
    // The table's type is "reactor"; the client's class is GameEventReactor.
    public string Name => Metadata.Type == GameEventType.reactor ? "Reactor" : Metadata.Type.ToString();
    public long StartTime => (long) (Metadata.StartTime.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds;
    public long EndTime => (long) (Metadata.EndTime.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds;

    public GameEvent(GameEventMetadata metadata) {
        Metadata = metadata;
    }

    // The client builds each event by class name (GameEventManagerCli::Create looks up "GameEvent{name}Cli", then
    // "GameEvent{name}") and drops the rest of the list when the name is unknown. These types have no client class;
    // the Maple Survival switches and the pass bundle have one only in the restored client (maplesurvival.cpp
    // registers them), so they go out only when the server serves it.
    public bool SentToClient => Metadata.Data is not (NewUser or ReturnUserCandidate or ActiveUser
        or MapleSurvivalOpenPeriod or MiniGameBonusReward or SpawnNpcEvent or NpcShopShowItem
        or CharacterFirstConnectMail or SendMailEvent or ReturnUserYearRound or DailyLoginReward or RankDuelRewardRate or PlayGift
        or ReverseRaidDungeonOpen or ReverseOxQuiz)
        && (RestoredSurvivalClient || Metadata.Data is not (ShutdownMapleSurvival or ShutdownMapleSurvivalSquad
            or ShutdownMapleSurvivalPass or ShutdownSurvivalObserver or MapleSurvivalPassBundle))
        // The global client has no class for these four, and an unknown name ends its reading of the packet.
        && !(ClientVersion.IsGms2 && (Metadata.Data is LongTermAttendGift or ShutdownSkillItem
            || Metadata.Type is GameEventType.GuildEventFund or GameEventType.SaleLapenshardUpgradeRGB));

    // The server serves the restored client's Maple Survival unless MS2_SURVIVAL_CLIENT=0 (an operator with stock clients).
    public static bool RestoredSurvivalClient => Environment.GetEnvironmentVariable("MS2_SURVIVAL_CLIENT") != "0";

    public bool IsActive() => IsActive(DateTime.Now);

    // The day of the week and the time of day are the server's local ones, the clock the start and end are on
    // (their times carry no zone and are compared as local time).
    public bool IsActive(DateTime localNow) {
        DateTimeOffset now = localNow;
        if (Metadata.StartTime > now) {
            return false;
        }

        if (Metadata.EndTime < now) {
            return false;
        }

        if (Metadata.ActiveDays.Length > 0 && !Metadata.ActiveDays.Contains(localNow.DayOfWeek)) {
            return false;
        }

        if (Metadata.PartTimes is { Length: > 0 } windows) {
            TimeSpan time = localNow.TimeOfDay;
            return windows.Any(window => window.Start <= time && time <= window.End);
        }

        if (Metadata.StartPartTime != TimeSpan.Zero && Metadata.StartPartTime > localNow.TimeOfDay) {
            return false;
        }

        if (Metadata.EndPartTime != TimeSpan.Zero && Metadata.EndPartTime < localNow.TimeOfDay) {
            return false;
        }

        return true;
    }

    public void WriteTo(IByteWriter writer) {
        writer.WriteUnicodeString(Name);
        switch (Metadata.Data) {
            case StringBoard stringBoard:
                writer.WriteInt(Id);
                writer.WriteInt(stringBoard.StringId);
                writer.WriteUnicodeString(stringBoard.Text);
                break;
            case StringBoardLink stringBoardLink:
                writer.WriteInt(Id);
                writer.WriteUnicodeString(stringBoardLink.Link);
                break;
            case SaleChat saleChat:
                writer.WriteInt(Id);
                writer.WriteInt(saleChat.WorldChatDiscount);
                writer.WriteInt(saleChat.ChannelChatDiscount);
                break;
            case EventFieldPopup eventFieldPopup:
                writer.WriteInt(Id);
                writer.WriteInt(eventFieldPopup.MapId);
                break;
            case TrafficOptimizer trafficOptimizer:
                writer.WriteInt(Id);
                writer.WriteInt(trafficOptimizer.GuideObjectSyncInterval); // guide objects
                writer.WriteInt(trafficOptimizer.RideSyncInterval); // mount standing
                writer.WriteInt(100); // mount moving
                writer.WriteInt(); // map type part, limited map types
                writer.WriteInt(trafficOptimizer.LinearMovementInterval); // map type part, other map types
                writer.WriteInt(trafficOptimizer.UserSyncInterval); // player standing
                writer.WriteInt(100); // player moving
                break;
            case BlueMarble blueMarble:
                writer.WriteInt(Id);
                writer.WriteInt(blueMarble.Rounds.Length);
                foreach (BlueMarble.Round round in blueMarble.Rounds) {
                    writer.WriteInt(round.RoundCount);
                    writer.WriteInt(round.Item.ItemId);
                    writer.WriteByte(RarityByte(round.Item.Rarity));
                    writer.WriteInt(round.Item.Amount);
                }
                break;
            case AttendGift attendGift:
                writer.WriteInt(Id);
                writer.WriteLong(StartTime);
                writer.WriteLong(EndTime);
                writer.WriteUnicodeString(attendGift.Name);
                writer.WriteString(attendGift.Link);
                writer.WriteByte();
                writer.WriteBool(true); // disable claim button
                writer.WriteInt(attendGift.RequiredPlaySeconds);
                writer.WriteByte(AttendanceRules.RequireKind(attendGift.Requirement));
                writer.WriteInt(AttendanceRules.RequireValue(attendGift.Requirement));

                // Pay type, then (when set) the paid-day limit, the price and the coupon item id
                // (client gameeventcontext.cpp:435-441).
                AttendGiftCurrencyType currencyType = AttendanceRules.PayType(attendGift.Pay);
                writer.WriteByte((byte) currencyType);
                if (currencyType != AttendGiftCurrencyType.None) {
                    writer.WriteInt(attendGift.Pay!.MaxCount);
                    writer.WriteLong(attendGift.Pay.Price);
                    writer.WriteInt(attendGift.Pay.CouponItemId);
                }

                writer.WriteInt(attendGift.Items.Length);
                foreach (RewardItem item in attendGift.Items) {
                    writer.Write<RewardItem>(item);
                }
                break;
            case MeretMarketNotice notice:
                writer.WriteUnicodeString(notice.Text);
                break;
            case Rps rps:
                writer.WriteInt(Id);
                writer.WriteUnicodeString(rps.ActionsHtml);
                writer.WriteInt(rps.Rewards.Length);
                foreach (Rps.RewardData reward in rps.Rewards) {
                    writer.WriteInt(reward.PlayCount);
                    writer.WriteInt(reward.Rewards.Length); // RpsContext::Read (gameeventcontext.cpp) reads a count per reward
                    foreach (RewardItem item in reward.Rewards) {
                        writer.Write<RewardItem>(item);
                    }
                }
                writer.WriteInt(rps.GameTicketId);
                writer.WriteInt(Id);
                writer.WriteLong(EndTime);
                break;
            case CoupleDance coupleDance:
                // GameEvent::vfunc_4 reads the id, then CoupleDanceContext::Read (gameeventcontext.cpp) the context.
                writer.WriteInt(Id);
                writer.WriteInt(Id);
                writer.WriteLong(StartTime);
                writer.WriteLong(EndTime);
                writer.WriteInt(coupleDance.DailyRewards.Length);
                foreach (RewardItem[] items in coupleDance.DailyRewards) {
                    WriteItemEntities(writer, items);
                }
                writer.WriteShort((short) coupleDance.GoodEndCount);
                WriteItemEntities(writer, coupleDance.GoodEndRewards);
                writer.WriteByte((byte) coupleDance.MaxRound);
                writer.WriteInt(coupleDance.Dances.Length);
                foreach (string dance in coupleDance.Dances) {
                    writer.WriteUnicodeString(dance);
                }
                writer.WriteInt(coupleDance.Steps.Length);
                foreach (CoupleDance.Step step in coupleDance.Steps) {
                    writer.WriteUnicodeString(step.Action);
                    writer.WriteUnicodeString(step.Message);
                }
                writer.WriteInt(coupleDance.FieldId);
                break;
            case LobbyMap lobbyMap:
                writer.WriteInt(Id);
                writer.WriteInt(lobbyMap.MapId);
                break;
            case ReturnUser returnUser:
                writer.WriteInt(Id);
                writer.WriteInt(returnUser.SeasonId); // season?
                writer.WriteLong(StartTime);
                writer.WriteLong(EndTime);
                writer.WriteInt(returnUser.QuestIds.Length);
                foreach (int questId in returnUser.QuestIds) {
                    writer.WriteInt(questId);
                }
                break;
            case CustomTriggerString customTriggerString:
                // GameEventCustomTriggerString::vfunc_4 reads the id (GameEvent::vfunc_4), then its CRBMap<CStringW,
                // CStringW>: a count and each key and value (gameevent.cpp:473). The keys go in the map's own order.
                writer.WriteInt(Id);
                writer.WriteInt(customTriggerString.Strings.Count);
                foreach ((string key, string value) in customTriggerString.Strings.OrderBy(entry => entry.Key, StringComparer.Ordinal)) {
                    writer.WriteUnicodeString(key);
                    writer.WriteUnicodeString(value);
                }
                break;
            case LoginNotice:
            case FinishPayback:
            case NpcEventDrop:
            case ShutdownMapleSurvival:
            case ShutdownMapleSurvivalSquad:
            case ShutdownMapleSurvivalPass:
            case ShutdownSurvivalObserver:
                // GameEventLoginNotice, GameEventFinishPayback, GameEventNpcEventDrop and the restored client's Maple
                // Survival switches have no reader of their own: GameEvent::vfunc_4 reads the id.
                writer.WriteInt(Id);
                break;
            case MapleSurvivalPassBundle passBundle:
                // The restored client's GameEventMapleSurvivalPassBundle::vfunc_4 (maplesurvival.cpp): id, both prices, the item.
                writer.WriteInt(Id);
                writer.WriteLong(passBundle.DefaultPrice);
                writer.WriteLong(passBundle.BundlePrice);
                writer.WriteInt(passBundle.ItemId);
                break;
            case ItemBox itemBox:
                // GameEvent::vfunc_4 reads the id, then ItemBoxEventContext::Read (gameeventcontext.cpp) the box; its
                // last int is the event id (GameEventItemBox::vfunc_2 sets it), the key of the user value 1400 the
                // dialog reads.
                writer.WriteInt(Id);
                writer.WriteInt(itemBox.FieldId);
                writer.WriteInt(itemBox.BoxItemId);
                writer.WriteUnicodeString(itemBox.Title);
                writer.WriteUnicodeString(itemBox.Desc);
                writer.WriteUnicodeString(itemBox.BannerPath);
                writer.WriteInt(Id);
                break;
            case Snowman snowman:
                // GameEvent::vfunc_4 reads the id, SnowmanContext::Read (gameeventcontext.cpp) the event id, the
                // thema, a short count of snowmen (goal, daily and accum limits, then a short count of items each for
                // the daily and the accum rewards) and the end; GameEventSnowman::vfunc_4 then the layout (value2).
                writer.WriteInt(Id);
                writer.WriteInt(Id);
                writer.WriteUnicodeString(snowman.Theme);
                writer.WriteShort((short) snowman.Snowmen.Length);
                foreach (Snowman.Entry entry in snowman.Snowmen) {
                    writer.WriteInt(entry.Goal);
                    writer.WriteInt(entry.DailyMax);
                    writer.WriteInt(entry.AccumMax);
                    writer.WriteShort((short) entry.Rewards.Length);
                    foreach (RewardItem item in entry.Rewards) {
                        WriteItemEntity(writer, item);
                    }
                    writer.WriteShort((short) entry.AccumRewards.Length);
                    foreach (RewardItem item in entry.AccumRewards) {
                        WriteItemEntity(writer, item);
                    }
                }
                writer.WriteLong(EndTime);
                writer.WriteUnicodeString(snowman.Layout);
                break;
            case UserCondition userCondition:
                // GameEvent::vfunc_4 reads the id, then GameEventUserCondition::vfunc_4 the group and the page.
                writer.WriteInt(Id);
                writer.WriteInt(userCondition.Group);
                writer.WriteUnicodeString(userCondition.Url);
                break;
            case GuildVsGameOpen:
                // GameEventGuildVsGameOpen reads only the base event's id.
                writer.WriteInt(Id);
                break;
            case GuildChampionship:
                // GameEventGuildChampionship has no vfunc_4 of its own: the base reads the id.
                writer.WriteInt(Id);
                break;
            case TransferItemBound transferItemBound:
                // GameEventTransferItemBound::vfunc_4: the flag after the id.
                writer.WriteInt(Id);
                writer.WriteBool(transferItemBound.Enabled);
                break;
            case MesoRevival mesoRevival:
                // GameEventMesoRevival::vfunc_4: the flag after the id.
                writer.WriteInt(Id);
                writer.WriteBool(mesoRevival.PcBangOnly);
                break;
            case MasteryRewardEvent masteryReward:
                // GameEventMasteryReward::vfunc_4: the type and the field list after the id.
                writer.WriteInt(Id);
                writer.WriteInt(masteryReward.Type);
                writer.WriteUnicodeString(masteryReward.Fields);
                break;
            case FreeAirTaxi:
                // GameEventFreeAirTaxi reads only the base event's id (gameeventbase.cpp:196).
                writer.WriteInt(Id);
                break;
            case Festival festival:
                // GameEvent::vfunc_4 reads the id, then FestivalContext::Read two bytes.
                writer.WriteInt(Id);
                writer.WriteByte((byte) festival.Value1);
                writer.WriteByte((byte) festival.UseType);
                break;
            case FieldEffect fieldEffect:
                writer.WriteInt(Id);
                writer.WriteByte((byte) fieldEffect.MapIds.Length);
                foreach (int mapId in fieldEffect.MapIds) {
                    writer.WriteInt(mapId);
                }
                // FieldEffectContext::Read reads the effect after the map ids.
                writer.WriteUnicodeString(fieldEffect.Effect);
                break;
            case Reactor reactor:
                // GameEvent::vfunc_4 reads the id, then ReactorContext::Read the same id, the count, the end
                // time and the fields.
                writer.WriteInt(Id);
                writer.WriteInt(Id);
                writer.WriteInt(reactor.DailyCount);
                writer.WriteLong(EndTime);
                writer.WriteInt(reactor.MapIds.Length);
                foreach (int mapId in reactor.MapIds) {
                    writer.WriteInt(mapId);
                }
                break;
            case EpicRestart epicRestart:
                // GameEventEpicRestart::vfunc_4 (commonfiles/gameevent.cpp): the id, the end time, then the three
                // values as wide strings. Its reads are input stream slot 6, ReadUnicodeStringA (stream.h), which
                // CInPacket decodes wide and then narrows (packet.cpp); narrow strings here made the client fail the
                // whole Load.
                writer.WriteInt(Id);
                writer.WriteLong(EndTime);
                writer.WriteUnicodeString(epicRestart.ExceptTable);
                writer.WriteUnicodeString(epicRestart.Destination);
                writer.WriteUnicodeString(epicRestart.BarredFields);
                break;
            case WorldmapIcon worldmapIcon:
                writer.WriteInt(Id);
                writer.WriteUnicodeString(worldmapIcon.Xml);
                break;
            case DungeonExtraReward extraReward:
                // GameEventDungeonExtraReward::vfunc_4: the id, then its map by room id; each value is the room, the
                // event id and the count.
                writer.WriteInt(Id);
                writer.WriteInt(extraReward.Entries.Length);
                foreach (DungeonExtraReward.Entry entry in extraReward.Entries) {
                    writer.WriteInt(entry.DungeonId);
                    writer.WriteInt(entry.DungeonId);
                    writer.WriteInt(Id);
                    writer.WriteInt(entry.Count);
                }
                break;
            case QuestTag questTag:
                writer.WriteInt(Id);
                writer.WriteUnicodeString(questTag.Tag);
                writer.WriteLong(StartTime);
                writer.WriteLong(EndTime);
                break;
            case DTReward dtReward:
                writer.WriteInt(Id);
                writer.WriteUnicodeString(Metadata.Value1);
                writer.WriteUnicodeString(Metadata.Value2);
                writer.WriteUnicodeString(Metadata.Value3);
                writer.WriteUnicodeString(Metadata.Value4);
                break;
            case ConstructShowItem constructShowItem:
                writer.WriteInt(Id);
                writer.WriteInt(constructShowItem.CategoryId);
                writer.WriteUnicodeString(constructShowItem.CategoryName);
                writer.WriteShort(); // likely value3 but unknown what it means
                writer.WriteShort((short) constructShowItem.ItemIds.Length);
                foreach (int itemId in constructShowItem.ItemIds) {
                    writer.WriteInt(itemId);
                }
                break;
            case MassiveConstructionEvent massiveConstructionEvent:
                writer.WriteInt(Id);
                writer.WriteInt(massiveConstructionEvent.MapIds.Length);
                foreach (int mapId in massiveConstructionEvent.MapIds) {
                    writer.WriteInt(mapId);
                }
                // The channel the maps build on, then the accounts it is limited to (none: every account). The client
                // keys the maps by (map, channel) and checks the account list before them.
                writer.WriteInt(massiveConstructionEvent.Channel);
                long[] accountIds = massiveConstructionEvent.AccountIds ?? [];
                writer.WriteInt(accountIds.Length);
                foreach (long accountId in accountIds) {
                    writer.WriteLong(accountId);
                }
                break;
            case UGCMapContractSale ugcMapContractSale:
                writer.WriteInt(Id);
                writer.WriteInt(ugcMapContractSale.DiscountAmount);
                break;
            case UGCMapExtensionSale ugcMapExtensionSale:
                writer.WriteInt(Id);
                writer.WriteInt(ugcMapExtensionSale.DiscountAmount);
                break;
            case Gallery gallery:
                writer.WriteInt(Id);
                writer.WriteShort((short) gallery.QuestIds.Length);
                foreach (int questId in gallery.QuestIds) {
                    writer.WriteInt(questId);
                }
                writer.WriteShort((short) gallery.RewardItems.Length);
                foreach (RewardItem rewardItem in gallery.RewardItems) {
                    writer.Write<RewardItem>(rewardItem);
                }
                writer.WriteInt(gallery.RevealDayLimit);
                writer.WriteUnicodeString(gallery.Image);
                writer.WriteLong(EndTime);
                break;
            case BingoEvent bingo:
                writer.WriteInt(Id);
                writer.WriteInt(bingo.Rewards.Length);
                foreach (BingoEvent.BingoReward bingoReward in bingo.Rewards) {
                    writer.WriteInt(bingoReward.Items.Length);
                    foreach (RewardItem rewardItem in bingoReward.Items) {
                        writer.Write<RewardItem>(rewardItem);
                    }
                }
                writer.WriteInt(bingo.PencilItemId);
                writer.WriteInt(bingo.PencilPlusItemId);
                break;
            case TimeRunEvent timeRun:
                writer.WriteInt(Id);
                writer.WriteInt(timeRun.StartItemId); // Guess

                writer.WriteInt(timeRun.Quests.Sum(q => q.Distance));
                writer.WriteInt(timeRun.Quests.Length);
                foreach (TimeRunEvent.Quest quest in timeRun.Quests) {
                    writer.WriteInt(quest.Id);
                    writer.WriteInt(quest.Distance);
                    writer.WriteShort((short) quest.OpeningDay);
                }

                writer.Write<RewardItem>(timeRun.FinalReward);
                writer.WriteInt(timeRun.StepRewards.Count);
                foreach ((int steps, RewardItem rewardItem) in timeRun.StepRewards) {
                    writer.WriteInt(steps);
                    writer.Write<RewardItem>(rewardItem);
                }
                break;
            case StampEvent stampEvent:
                // StampEventContext::Read (gameeventcontext.cpp): the tag, the end time, the stamp count, the key,
                // a flag (true: the dialog reads the account's user values), the stamps, the reward rows and the
                // complete reward.
                writer.WriteInt(Id);
                writer.WriteUnicodeString(stampEvent.EventTag);
                writer.WriteLong(EndTime);
                writer.WriteInt(stampEvent.Stamps.Length);
                writer.WriteInt(stampEvent.Key);
                writer.WriteBool(true);
                foreach (StampEvent.Stamp stamp in stampEvent.Stamps) {
                    writer.WriteInt(stamp.QuestId);
                    writer.WriteBool(stamp.Special);
                    writer.WriteInt(stamp.X);
                    writer.WriteInt(stamp.Y);
                }
                writer.WriteInt(stampEvent.Rewards.Length);
                foreach (StampEvent.Reward reward in stampEvent.Rewards) {
                    writer.WriteInt(reward.Count);
                    writer.WriteBool(reward.Special);
                    WriteItemEntity(writer, reward.Item01);
                    WriteItemEntity(writer, reward.Item02);
                }
                WriteItemEntity(writer, stampEvent.CompleteReward);
                break;
            case LongTermAttendGift longTermAttend:
                // LongTermAttendGiftContext::Read (gameeventcontext.cpp): the tag, the end time, an int and a flag
                // (0 and true in KMS2), the reward rows, then begin, end, title, merat and maxattendance.
                writer.WriteInt(Id);
                writer.WriteUnicodeString(longTermAttend.EventTag);
                writer.WriteLong(EndTime);
                writer.WriteInt();
                writer.WriteBool(true);
                writer.WriteInt(longTermAttend.Rewards.Length);
                foreach (LongTermAttendGift.Reward reward in longTermAttend.Rewards) {
                    writer.WriteInt(reward.Day);
                    writer.WriteByte();
                    WriteItemEntity(writer, reward.Item01);
                    WriteItemEntity(writer, reward.Item02);
                }
                writer.WriteLong(StartTime);
                writer.WriteLong(EndTime);
                writer.WriteUnicodeString(longTermAttend.Title);
                writer.WriteInt(longTermAttend.Merat);
                writer.WriteInt(longTermAttend.MaxAttendance);
                break;
            case SaleAutoFishing fishing:
                writer.WriteInt(Id);
                writer.WriteInt(fishing.Discount);
                writer.WriteUnicodeString(fishing.ContentType);
                break;
            case EventRate eventRate:
                writer.WriteInt(Id);
                writer.WriteInt(eventRate.Rate);
                break;
            case MeratMarketOpenTab openTab:
                // GameEventMeratMarketOpenTab::vfunc_4: the tab name.
                writer.WriteInt(Id);
                writer.WriteUnicodeString(openTab.Tab);
                break;
            case StarShop starShop:
                // GameEventStarShop::vfunc_4: the npc id.
                writer.WriteInt(Id);
                writer.WriteInt(starShop.NpcId);
                break;
            case PetMastery petMastery:
                // GameEventPetMastery::vfunc_4: the capture rate, then the other rate.
                writer.WriteInt(Id);
                writer.WriteInt(petMastery.CaptureRate);
                writer.WriteInt(petMastery.OtherRate);
                break;
            case ShutdownSkillItem shutdownSkillItem:
                // GameEventShutdownSkillItem::vfunc_4: the id, then the count and each item id, in the set's order.
                writer.WriteInt(Id);
                writer.WriteInt(shutdownSkillItem.ItemIds.Length);
                foreach (int itemId in shutdownSkillItem.ItemIds) {
                    writer.WriteInt(itemId);
                }
                break;
            case EnchantRate enchantRate:
                // GameEventEnchantRate::vfunc_4: the enchant level, then the raise.
                writer.WriteInt(Id);
                writer.WriteInt(enchantRate.EnchantLevel);
                writer.WriteInt(enchantRate.Rate);
                break;
            case BlackMarketFeeDiscount feeDiscount:
                // GameEventBlackMarketFeeDiscount::vfunc_4: the rate, then the start and end time the fee notice shows.
                writer.WriteInt(Id);
                writer.WriteInt(feeDiscount.Rate);
                writer.WriteLong(StartTime);
                writer.WriteLong(EndTime);
                break;
            case LevelUpPackage levelUpPackage:
                writer.WriteInt(Id);
                writer.WriteInt(levelUpPackage.ItemId);
                writer.WriteUnicodeString(levelUpPackage.QuestIds);
                break;
            case DungeonEnterTimeLimit enterTimeLimit:
                // A count, then EventTimeLimitDungeonContext per range: the event's id again, the room and its
                // start and end as seconds of the day.
                writer.WriteInt(Id);
                writer.WriteInt(enterTimeLimit.Times.Length);
                foreach (DungeonEnterTime time in enterTimeLimit.Times) {
                    writer.WriteInt(Id);
                    writer.WriteInt(time.DungeonId);
                    writer.WriteInt(time.StartSeconds);
                    writer.WriteInt(time.EndSeconds);
                }
                break;
            case DungeonOpenPeriod openPeriod:
                // The tag, then the event's start and end: the client keeps the period by tag and its room page
                // shows the two dates.
                writer.WriteInt(Id);
                writer.WriteUnicodeString(openPeriod.Tag);
                writer.WriteLong(StartTime);
                writer.WriteLong(EndTime);
                break;
            case SaleUgcDesign saleUgcDesign:
                writer.WriteInt(Id);
                writer.WriteInt(saleUgcDesign.Rate);
                break;
            case SaleHousing saleHousing:
                writer.WriteInt(Id);
                writer.WriteInt(saleHousing.Cubes.Length);
                foreach (SaleHousingCube cube in saleHousing.Cubes) {
                    writer.WriteShort(cube.Filter);
                    writer.WriteShort(cube.MoneyType);
                    writer.WriteInt(cube.Rate);
                }
                break;
            case FindDungeonHelperBonus helperBonus:
                writer.WriteInt(Id);
                writer.WriteInt(helperBonus.Bonus);
                break;
            case SaleRemake saleRemake:
                writer.WriteInt(Id);
                writer.WriteInt(saleRemake.Rate);
                writer.WriteByte(saleRemake.ItemType);
                break;
            case ExchangeScrollSale exchangeSale:
                // GameEventExchangeScrollSale::vfunc_4 (gameevent.cpp:6349): the rate, the count, the row ids.
                writer.WriteInt(Id);
                writer.WriteInt(exchangeSale.Rate);
                writer.WriteInt(exchangeSale.ExchangeIds.Length);
                foreach (int exchangeId in exchangeSale.ExchangeIds) {
                    writer.WriteInt(exchangeId);
                }
                break;
            case PremiumMarketSale premiumSale:
                // GameEventPremiumMarketSale::vfunc_4 (gameevent.cpp:1427): the rate, the count, the categories,
                // the currency.
                writer.WriteInt(Id);
                writer.WriteInt(premiumSale.Rate);
                writer.WriteInt(premiumSale.CategoryIds.Length);
                foreach (int categoryId in premiumSale.CategoryIds) {
                    writer.WriteInt(categoryId);
                }
                writer.WriteInt(premiumSale.Currency);
                break;
            case SaleBeautyShop saleBeautyShop:
                writer.WriteInt(Id);
                writer.WriteInt(saleBeautyShop.ShopId);
                writer.WriteInt(saleBeautyShop.Rate);
                writer.WriteBool(saleBeautyShop.Flag);
                break;
            case NpcShopResetPriceSale shopResetSale:
                // GameEventNpcShopResetPriceSale::vfunc_4 (gameevent.cpp:5425): the shop, the rate.
                writer.WriteInt(Id);
                writer.WriteInt(shopResetSale.ShopId);
                writer.WriteInt(shopResetSale.Rate);
                break;
            case SAHotTime hotTime when ClientVersion.IsGms2:
                WriteGlobalHotTime(writer, hotTime);
                break;
            case SAHotTime:
                // The client reads the two lists and the tooltip text itself; value3 is read and not used.
                writer.WriteInt(Id);
                writer.WriteUnicodeString(Metadata.Value1);
                writer.WriteUnicodeString(Metadata.Value2);
                writer.WriteUnicodeString(Metadata.Value3);
                writer.WriteUnicodeString(Metadata.Value4);
                break;
            case DungeonBonusReward dungeonBonus:
                // DungeonBonusRewardCtx::Read (gameeventcontext.cpp:774): the room, the group, the two rates,
                // the rolls and the boxes.
                writer.WriteInt(Id);
                writer.WriteInt(dungeonBonus.DungeonId);
                writer.WriteByte((byte) dungeonBonus.GroupType);
                writer.WriteFloat(dungeonBonus.MesoRate);
                writer.WriteFloat(dungeonBonus.ExpRate);
                writer.WriteInt(dungeonBonus.ItemRolls);
                writer.WriteInt(dungeonBonus.DropBoxIds.Length);
                foreach (int boxId in dungeonBonus.DropBoxIds) {
                    writer.WriteInt(boxId);
                }
                break;
            case QuestAdditionalReward questReward:
                // GameEventQuestAdditionalReward::vfunc_4 (gameevent.cpp:3170): the id, the quest type and the repeat type
                // as shorts, then QuestAdditionalRewardContext::Read (gameeventcontext.cpp:984): the eight rates and the
                // item rates.
                writer.WriteInt(Id);
                writer.WriteShort((short) questReward.QuestType);
                writer.WriteShort((short) questReward.Repeat);
                for (int i = 0; i < QuestRewardEventRules.Kinds.Length; i++) {
                    writer.WriteInt(QuestRewardEventRules.Rate(questReward, i));
                }
                writer.WriteInt(questReward.Items.Length);
                foreach (QuestAdditionalReward.ItemRate item in questReward.Items) {
                    writer.WriteInt(item.ItemId);
                    writer.WriteInt(item.Rate);
                }
                break;
            case CollectItemGroup collect:
                // CollectItemGroupContext::Read (gameeventcontext.cpp:2180): the id again, the name, begin and
                // end, the condition items and the result.
                writer.WriteInt(Id);
                writer.WriteInt(Id);
                writer.WriteUnicodeString(collect.Name);
                writer.WriteLong(StartTime);
                writer.WriteLong(EndTime);
                WriteItemEntities(writer, collect.Conditions);
                WriteItemEntity(writer, collect.Result);
                break;
            case BurningLevelup burning:
                // GameEvent::vfunc_4 reads the id, then BurningLevelupContext::Read (gameeventcontext.cpp:2022) the
                // event id, the end, the level range, the bonus, the effect, four string keys, the name tag, the
                // target jobs, the rewards and the optional jumping item with its target level, tutorial end field
                // and three string keys.
                writer.WriteInt(Id);
                writer.WriteInt(Id);
                writer.WriteLong(EndTime);
                writer.WriteInt(burning.BeginLevel);
                writer.WriteInt(burning.EndLevel);
                writer.WriteInt(burning.Bonus);
                writer.WriteInt(burning.AdditionalEffectId);
                writer.WriteUnicodeString(burning.SetCharacterPopupStringKey);
                writer.WriteUnicodeString(burning.SetCharacterPopupBottomStringKey);
                writer.WriteUnicodeString(burning.DescPopupStringKey);
                writer.WriteUnicodeString(burning.RewardUiTitleStringKey);
                writer.WriteShort(burning.NametagSymbolId);
                writer.WriteShort((short) burning.Targets.Length);
                foreach (int target in burning.Targets) {
                    writer.WriteInt(target);
                }
                WriteItemEntities(writer, burning.Rewards);
                writer.WriteBool(burning.Jumping != null);
                if (burning.Jumping != null) {
                    WriteItemEntity(writer, burning.Jumping.Item);
                    writer.WriteInt(burning.Jumping.TargetLevel);
                    writer.WriteInt(burning.Jumping.TutorialEndFieldId);
                    writer.WriteUnicodeString(burning.Jumping.DescPopupStringKey);
                    writer.WriteUnicodeString(burning.Jumping.NotifyStringKey);
                    writer.WriteUnicodeString(burning.Jumping.CompleteStringKey);
                }
                break;
            case ArcadeOpen arcadeOpen:
                // ArcadeOpenContext::Read (gameeventcontext.cpp:2225): the arcade id only.
                writer.WriteInt(Id);
                writer.WriteInt(arcadeOpen.ArcadeId);
                break;
            case TreeWatering tree:
                // GameEvent::vfunc_4 reads the id, then TreeWateringContext::Read (gameeventcontext.cpp) the same id,
                // the steps, the emotion days, both rewards with their daily limits, the step resources and the
                // tree's field, name tag, water pot and animations. Its strings are one-byte (ReadString).
                writer.WriteInt(Id);
                writer.WriteInt(Id);
                writer.WriteInt(tree.Steps.Length);
                foreach (TreeWatering.Step step in tree.Steps) {
                    writer.WriteInt(step.Id);
                    writer.WriteLong(EpochSeconds(step.Begin));
                    writer.WriteLong(EpochSeconds(step.End));
                }
                writer.WriteInt(tree.EmotionDays.Length);
                foreach (TreeWatering.Period day in tree.EmotionDays) {
                    writer.WriteLong(EpochSeconds(day.Begin));
                    writer.WriteLong(EpochSeconds(day.End));
                }
                writer.WriteInt(tree.WaterLimit);
                writer.WriteInt(tree.WaterReward.ItemId);
                writer.WriteByte(RarityByte(tree.WaterReward.Rarity));
                writer.WriteInt(tree.WaterReward.Amount);
                writer.WriteInt(tree.EmotionLimit);
                writer.WriteInt(tree.EmotionReward.ItemId);
                writer.WriteByte(RarityByte(tree.EmotionReward.Rarity));
                writer.WriteInt(tree.EmotionReward.Amount);
                writer.WriteInt(tree.Resources.Length);
                foreach (TreeWatering.Resource resource in tree.Resources) {
                    writer.WriteInt(resource.Step);
                    writer.WriteString(resource.Nif);
                }
                writer.WriteInt(tree.FieldId);
                writer.WriteString(tree.TreeName);
                writer.WriteInt(tree.WaterPotItemId);
                writer.WriteString(tree.WaterAnimation);
                writer.WriteString(tree.EmotionAnimation);
                writer.WriteString(tree.EmotionDayEffect);
                break;
            case SaleAutoPlayInstrument instrument:
                // GameEventSaleAutoPlayInstrument::vfunc_4 (commonfiles/gameevent.cpp): the discount the client keeps
                // (CGameRule m_700), then the auto action content the event's packages come from.
                writer.WriteInt(Id);
                writer.WriteInt(instrument.Discount);
                writer.WriteUnicodeString(instrument.ContentType);
                break;
        }
    }

    // The abilities the global client has room for: two arrays of 0xb4 floats, its reader does not check the id.
    private const int GlobalAbilities = 0xb4;

    // The global client (0x1402bb170) takes three lists of one length, else nothing, the notice neither: the ability
    // ids, their rates and their plain values. The server's rows have the ids and one mixed list.
    private void WriteGlobalHotTime(IByteWriter writer, SAHotTime hotTime) {
        SAHotTimeBonus[] bonus = hotTime.Bonus.Where(entry => (int) entry.Attribute < GlobalAbilities).ToArray();
        writer.WriteInt(Id);
        writer.WriteUnicodeString(string.Join(',', bonus.Select(entry => (int) entry.Attribute)));
        writer.WriteUnicodeString(string.Join(',', bonus.Select(entry => entry.IsRate
            ? (entry.Value / 1000m).ToString("0.###", CultureInfo.InvariantCulture) : "0")));
        writer.WriteUnicodeString(string.Join(',', bonus.Select(entry => entry.IsRate ? 0 : entry.Value)));
        writer.WriteUnicodeString(Metadata.Value4);
    }

    // The rank byte of a reward the event lists carry (GameEventBlueMarble::vfunc_4 reads it into the reward's
    // ItemEntity, whose rank starts at 1: commonfiles/commonstruct_wa.cpp:41). A rarity of -1 is the table's "the
    // item's own rank"; the ingest writes the item's rank in its place, so a row of an older ingest is the only one
    // that reaches here with it, and it goes out as the entity's default. (A cast of -1 threw in a build that checks
    // overflow and wrote 255 in one that does not.)
    public static byte RarityByte(int rarity) => rarity < 0 ? (byte) 1 : (byte) Math.Min(rarity, byte.MaxValue);

    // A table time as the client's unix seconds, like StartTime and EndTime.
    public static long EpochSeconds(DateTime time) {
        return (long) (time.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds;
    }

    // A count, then ItemEntity::Read (commonstruct_wa.cpp) per item: id, rank, count and four flags.
    private static void WriteItemEntities(IByteWriter writer, RewardItem[] items) {
        writer.WriteInt(items.Length);
        foreach (RewardItem item in items) {
            WriteItemEntity(writer, item);
        }
    }

    private static void WriteItemEntity(IByteWriter writer, RewardItem item) {
        writer.WriteInt(item.ItemId);
        writer.WriteShort(item.Rarity);
        writer.WriteInt(item.Amount);
        writer.WriteBool(false);
        writer.WriteBool(false);
        writer.WriteBool(false);
        writer.WriteBool(false);
    }
}
