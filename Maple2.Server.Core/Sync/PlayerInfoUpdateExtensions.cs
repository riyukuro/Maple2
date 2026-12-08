using Google.Protobuf.WellKnownTypes;
using Maple2.Model.Enum;
using Maple2.Model.Game;

namespace Maple2.Server.Core.Sync;

public static class PlayerInfoUpdateExtensions {
    // Every change of a World record goes through Apply or ApplyIfOn, under the record's lock, so that the
    // compare of ApplyIfOn and its write are one step against a login on another channel.
    public static void Apply(this IPlayerInfo info, PlayerInfoUpdateEvent update) {
        lock (info) {
            info.Update(update);
        }
    }

    // Compares `request` with the record as it is now and applies what differs, in one step. Returns the applied
    // event, or null when nothing would change. A queued request is compared when it is applied, not when it is
    // queued: two requests queued in one sync window (dead, then alive again) would both be compared with the
    // record from before the first, so the second was dropped as "no change" and the record kept the first.
    public static PlayerInfoUpdateEvent? ApplyChanged(this IPlayerInfo info, PlayerUpdateRequest request) {
        lock (info) {
            var update = new PlayerInfoUpdateEvent(info, request);
            if (update.Type == UpdateField.None) {
                return null;
            }

            info.Update(update);
            return update;
        }
    }

    // Applies `request` only while the record still names `expectedChannel`. Returns the applied event, or null
    // when the record names another channel by now (the player has logged in there) or nothing would change.
    public static PlayerInfoUpdateEvent? ApplyIfOn(this IPlayerInfo info, int expectedChannel, PlayerUpdateRequest request) {
        lock (info) {
            if (info.Channel != expectedChannel) {
                return null;
            }

            var update = new PlayerInfoUpdateEvent(info, request);
            if (update.Type == UpdateField.None) {
                return null;
            }

            info.Update(update);
            return update;
        }
    }

    public static void Update(this IPlayerInfo info, PlayerInfoUpdateEvent update) {
        if (update.Type.HasFlag(UpdateField.Profile)) {
            if (update.Request.HasName) {
                info.Name = update.Request.Name;
            }
            if (update.Request.HasMotto) {
                info.Motto = update.Request.Motto;
            }
            if (update.Request.HasPicture) {
                info.Picture = update.Request.Picture;
            }
            if (update.Request.HasGuildId) {
                info.GuildId = update.Request.GuildId;
            }
            if (update.Request.HasGuildName) {
                info.GuildName = update.Request.GuildName;
            }
            if (update.Request.HasMentorRole) {
                info.MentorRole = (MentorRole) update.Request.MentorRole;
            }
            if (update.Request.HasAdminPermissions) {
                info.AccountAdminPermissions = (AdminPermissions) update.Request.AdminPermissions;
            }
        }
        if (update.Type.HasFlag(UpdateField.PremiumTime) && update.Request.HasPremiumTime) {
            info.PremiumTime = update.Request.PremiumTime;
        }
        if (update.Type.HasFlag(UpdateField.Job) && update.Request.HasJob) {
            info.Job = (Job) update.Request.Job;
        }
        if (update.Type.HasFlag(UpdateField.Level)) {
            if (update.Request.HasLevel) {
                info.Level = (short) update.Request.Level;
            }
        }
        if (update.Type.HasFlag(UpdateField.GearScore) && update.Request.HasGearScore) {
            info.GearScore = update.Request.GearScore;
        }
        if (update.Type.HasFlag(UpdateField.Map) && update.Request.HasMapId) {
            info.MapId = update.Request.MapId;
            if (update.Request.HasRoomId) {
                info.RoomId = update.Request.RoomId;
            }
            if (update.Request.HasDungeonId) {
                info.DungeonId = update.Request.DungeonId;
            }
        }
        if (update.Type.HasFlag(UpdateField.Channel) && update.Request.HasChannel) {
            info.Channel = (short) update.Request.Channel;
            info.LastOnlineTime = update.Request.LastOnlineTime;
        }
        if (update.Type.HasFlag(UpdateField.Health) && update.Request.Health != null) {
            info.CurrentHp = update.Request.Health.CurrentHp;
            info.TotalHp = update.Request.Health.TotalHp;
        }
        if (update.Type.HasFlag(UpdateField.Death) && update.Request.HasDeathState) {
            info.DeathState = (DeathState) update.Request.DeathState;
        }
        if (update.Type.HasFlag(UpdateField.Home) && update.Request.Home != null) {
            info.HomeName = update.Request.Home.Name;
            info.PlotMapId = update.Request.Home.MapId;
            info.PlotNumber = update.Request.Home.PlotNumber;
            info.ApartmentNumber = update.Request.Home.ApartmentNumber;
            info.PlotExpiryTime = update.Request.Home.ExpiryTime.Seconds;
        }
        if (update.Type.HasFlag(UpdateField.Trophy) && update.Request.Trophy != null) {
            info.AchievementInfo = new AchievementInfo {
                Combat = update.Request.Trophy.Combat,
                Adventure = update.Request.Trophy.Adventure,
                Lifestyle = update.Request.Trophy.Lifestyle,
            };
        }
        if (update.Type.HasFlag(UpdateField.Clubs) && update.Request.Clubs != null) {
            info.ClubIds = new List<long>(update.Request.Clubs.Select(club => club.Id).ToList());
        }
        if (update.Type.HasFlag(UpdateField.Dungeon) && update.Request.DungeonEnterLimits != null) {
            foreach (DungeonEnterLimitUpdate dungeonLimit in update.Request.DungeonEnterLimits) {
                info.DungeonEnterLimits[dungeonLimit.DungeonId] = (DungeonEnterLimit) dungeonLimit.Limit;
            }
        }

        info.UpdateTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    public static void Update(this IPlayerInfo self, UpdateField type, IPlayerInfo other) {
        List<long>? clubIds = null;
        Dictionary<int, DungeonEnterLimit>? dungeonLimits = null;
        lock (other) {
            if (type.HasFlag(UpdateField.Profile)) {
                self.Name = other.Name;
                self.Motto = other.Motto;
                self.Picture = other.Picture;
                self.GuildId = other.GuildId;
                self.GuildName = other.GuildName;
                self.MentorRole = other.MentorRole;
                self.AccountAdminPermissions = other.AccountAdminPermissions;
            }
            if (type.HasFlag(UpdateField.Job)) {
                self.Job = other.Job;
            }
            if (type.HasFlag(UpdateField.Level)) {
                self.Level = other.Level;
            }
            if (type.HasFlag(UpdateField.GearScore)) {
                self.GearScore = other.GearScore;
            }
            if (type.HasFlag(UpdateField.Map)) {
                self.MapId = other.MapId;
                self.RoomId = other.RoomId;
                self.DungeonId = other.DungeonId;
            }
            if (type.HasFlag(UpdateField.Channel)) {
                self.Channel = other.Channel;
                self.LastOnlineTime = other.LastOnlineTime;
            }
            if (type.HasFlag(UpdateField.Health)) {
                self.CurrentHp = other.CurrentHp;
                self.TotalHp = other.TotalHp;
            }
            if (type.HasFlag(UpdateField.Death)) {
                self.DeathState = other.DeathState;
            }
            if (type.HasFlag(UpdateField.Home)) {
                self.HomeName = other.HomeName;
                self.PlotMapId = other.PlotMapId;
                self.PlotNumber = other.PlotNumber;
                self.ApartmentNumber = other.ApartmentNumber;
                self.PlotExpiryTime = other.PlotExpiryTime;
            }
            if (type.HasFlag(UpdateField.Trophy)) {
                self.AchievementInfo = other.AchievementInfo;
            }
            if (type.HasFlag(UpdateField.PremiumTime)) {
                self.PremiumTime = other.PremiumTime;
            }
            if (type.HasFlag(UpdateField.Clubs)) {
                clubIds = new List<long>(other.ClubIds);
            }
            if (type.HasFlag(UpdateField.Dungeon)) {
                // A copy: the source table is merged in place by later updates.
                dungeonLimits = new Dictionary<int, DungeonEnterLimit>(other.DungeonEnterLimits);
            }

            self.UpdateTime = other.UpdateTime;
        }
        if (clubIds != null) {
            self.ClubIds = clubIds;
        }
        if (dungeonLimits != null) {
            self.DungeonEnterLimits = dungeonLimits;
        }
    }

    public static void SetFields(this PlayerUpdateRequest request, UpdateField type, PlayerInfo info) {
        lock (info) {
            if (type.HasFlag(UpdateField.Profile)) {
                request.Name = info.Name;
                request.Motto = info.Motto;
                request.Picture = info.Picture;
                request.LastOnlineTime = info.LastOnlineTime;
                request.GuildId = info.GuildId;
                request.GuildName = info.GuildName;
                request.MentorRole = (int) info.MentorRole;
                request.AdminPermissions = (int) info.AccountAdminPermissions;
            }
            if (type.HasFlag(UpdateField.Job)) {
                request.Job = (int) info.Job;
            }
            if (type.HasFlag(UpdateField.Level)) {
                request.Level = info.Level;
            }
            if (type.HasFlag(UpdateField.GearScore)) {
                request.GearScore = info.GearScore;
            }
            if (type.HasFlag(UpdateField.Map)) {
                request.MapId = info.MapId;
                request.RoomId = info.RoomId;
                request.DungeonId = info.DungeonId;
            }
            if (type.HasFlag(UpdateField.Channel)) {
                request.Channel = info.Channel;
                request.LastOnlineTime = info.LastOnlineTime;
            }
            if (type.HasFlag(UpdateField.Health)) {
                request.Health = new HealthUpdate {
                    CurrentHp = info.CurrentHp,
                    TotalHp = info.TotalHp,
                };
            }
            if (type.HasFlag(UpdateField.Death)) {
                request.DeathState = (int) info.DeathState;
            }
            if (type.HasFlag(UpdateField.Home)) {
                request.Home = new HomeUpdate {
                    Name = info.HomeName,
                    MapId = info.PlotMapId,
                    PlotNumber = info.PlotNumber,
                    ApartmentNumber = info.ApartmentNumber,
                    ExpiryTime = new Timestamp { Seconds = info.PlotExpiryTime },
                };
            }
            if (type.HasFlag(UpdateField.Trophy)) {
                request.Trophy = new TrophyUpdate {
                    Combat = info.AchievementInfo.Combat,
                    Adventure = info.AchievementInfo.Adventure,
                    Lifestyle = info.AchievementInfo.Lifestyle,
                };
            }
            if (type.HasFlag(UpdateField.PremiumTime)) {
                request.PremiumTime = info.PremiumTime;
            }
            if (type.HasFlag(UpdateField.Clubs)) {
                request.Clubs.AddRange(info.ClubIds.Select(id => new ClubUpdate { Id = id }));
            }
            if (type.HasFlag(UpdateField.Dungeon)) {
                request.DungeonEnterLimits.AddRange(info.DungeonEnterLimits.Select(dungeon => new DungeonEnterLimitUpdate {
                    DungeonId = dungeon.Key,
                    Limit = (int) dungeon.Value,
                }));
            }
        }
    }
}
