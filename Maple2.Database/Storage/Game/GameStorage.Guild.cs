using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.Tools.Extensions;
using Microsoft.EntityFrameworkCore;
using Z.EntityFramework.Plus;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        public Guild? GetGuild(long guildId) {
            return LoadGuild(guildId, string.Empty);
        }

        public Guild? GetGuild(string guildName) {
            return LoadGuild(0, guildName);
        }

        // The guild search: listed guilds that share a focus bit with the request (focusMask 0 = any focus),
        // and whose name holds the given text (empty = any name).
        public IList<GuildSearchEntry> SearchGuilds(int focusMask, string name, int limit) {
            IQueryable<Model.Guild> query = Context.Guild.Where(guild => guild.Listed);
            if (focusMask != 0) {
                query = query.Where(guild => ((int) guild.Focus & focusMask) != 0);
            }
            if (name.Length > 0) {
                query = query.Where(guild => guild.Name.Contains(name));
            }

            return query.OrderBy(guild => guild.Id)
                .Take(limit)
                .Join(Context.Character, guild => guild.LeaderId, character => character.Id,
                    (guild, character) => new {
                        guild.Id,
                        guild.Name,
                        guild.Emblem,
                        MemberCount = Context.GuildMember.Count(member => member.GuildId == guild.Id),
                        guild.Experience,
                        character.AccountId,
                        CharacterId = character.Id,
                        LeaderName = character.Name,
                    })
                .AsEnumerable()
                .Select(row => new GuildSearchEntry(row.Id, row.Name, row.Emblem, row.MemberCount, row.Experience,
                    row.AccountId, row.CharacterId, row.LeaderName))
                .ToList();
        }

        // The guild championship board of a season (GameRanking 0x35/0x36): the guilds that fought in it, by score, then
        // by fewer losses, then by id; a closed season from its season rows. Each row: id, name, emblem, leader, score.
        public IList<GuildPvpStanding> GetGuildPvpStandings(int seasonId) {
            return Context.Guild.Where(guild => guild.Pvp != null)
                .Join(Context.Character, guild => guild.LeaderId, character => character.Id,
                    (guild, character) => new { guild.Id, guild.Name, guild.Emblem, guild.Pvp, LeaderName = character.Name })
                .AsEnumerable()
                .Select(row => {
                    if (row.Pvp!.SeasonId == seasonId && row.Pvp.Wins + row.Pvp.Losses > 0) {
                        return new GuildPvpStanding(row.Id, row.Name, row.Emblem, row.LeaderName, row.Pvp.Score, row.Pvp.Losses);
                    }
                    GuildPvpSeason? closed = row.Pvp.Seasons.LastOrDefault(season => season.SeasonId == seasonId);
                    return closed == null ? null : new GuildPvpStanding(row.Id, row.Name, row.Emblem, row.LeaderName, closed.Score, closed.Losses);
                })
                .WhereNotNull()
                .OrderByDescending(row => row.Score)
                .ThenBy(row => row.Losses)
                .ThenBy(row => row.GuildId)
                .ToList();
        }

        public bool GuildExists(long guildId = 0, string guildName = "") {
            return Context.Guild.Any(guild => guild.Id == guildId || guild.Name == guildName);
        }

        public IList<GuildMember> GetGuildMembers(IPlayerInfoProvider provider, long guildId) {
            return Context.GuildMember.Where(member => member.GuildId == guildId)
                .AsEnumerable()
                .Select(member => {
                    PlayerInfo? info = provider.GetPlayerInfo(member.CharacterId);
                    if (info == null) {
                        return null;
                    }
                    var result = new GuildMember {
                        GuildId = member.GuildId,
                        Info = info,
                        Message = member.Message,
                        Rank = member.Rank,
                        WeeklyContribution = member.WeeklyContribution,
                        TotalContribution = member.TotalContribution,
                        DailyDonationCount = member.DailyDonationCount,
                        PvpSeasonCount = member.PvpSeasonCount,
                        PvpTotalCount = member.PvpTotalCount,
                        JoinTime = member.CreationTime.ToEpochSeconds(),
                        CheckinTime = member.CheckinTime.ToEpochSeconds(),
                        DonationTime = member.DonationTime.ToEpochSeconds(),
                    };
                    foreach ((int raidId, int value) in member.Raids ?? new Dictionary<int, int>()) {
                        result.Raids[raidId] = value;
                    }
                    return result;
                })
                .WhereNotNull()
                .ToList();
        }

        // rankNames: the six rank names, master first (GuildRules.DefaultRankNames for the region); the English
        // defaults when not given.
        // paid: the leader's stored price (PendingItemKind.GuildPrice) is used up in the same transaction, and without one
        // there is no guild: it was given back meanwhile. Last, after the leader's character is locked by its member row, as
        // the give-back locks the character first too.
        public Guild? CreateGuild(string name, long leaderId, IReadOnlyList<string>? rankNames = null, bool paid = false) {
            rankNames ??= GuildRules.DefaultRankNames("NA");
            BeginTransaction();

            var guild = new Model.Guild {
                Name = name,
                LeaderId = leaderId,
                HouseRank = 1,
                HouseTheme = 1,
                Ranks = [
                    new Model.GuildRank {Name = rankNames[0], Permission = GuildPermission.All},
                    new Model.GuildRank {Name = rankNames[1], Permission = GuildPermission.Default},
                    new Model.GuildRank {Name = rankNames[2], Permission = GuildPermission.Default},
                    new Model.GuildRank {Name = rankNames[3], Permission = GuildPermission.Default},
                    new Model.GuildRank {Name = rankNames[4], Permission = GuildPermission.Default},
                    new Model.GuildRank {Name = rankNames[5], Permission = GuildPermission.Default},
                ],
                Buffs = [
                    new Model.GuildBuff {Id = 1, Level = 1},
                    new Model.GuildBuff {Id = 2, Level = 1},
                    new Model.GuildBuff {Id = 3, Level = 1},
                    new Model.GuildBuff {Id = 4, Level = 1},
                    new Model.GuildBuff {Id = 10001, Level = 1},
                    new Model.GuildBuff {Id = 10002, Level = 1},
                    new Model.GuildBuff {Id = 10003, Level = 1},
                    new Model.GuildBuff {Id = 10004, Level = 1},
                    new Model.GuildBuff {Id = 10005, Level = 1},
                ],
                Posters = [],
                Npcs = [],
            };
            Context.Guild.Add(guild);
            if (!SaveChanges()) {
                Rollback();
                return null;
            }

            var guildLeader = new Model.GuildMember {
                GuildId = guild.Id,
                CharacterId = leaderId,
                Rank = 0,
                // The join time is set here, in the server's local time as the check-in and donation times are.
                // The column default is in the database's time zone (UTC in the MySQL container) and reads back as
                // local time, so a member who had just joined showed a join time ahead by the UTC offset.
                CreationTime = DateTime.Now,
            };
            Context.GuildMember.Add(guildLeader);
            RemoveGuildApplicationsOf(leaderId);
            if (!SaveChanges() || paid && !TakePendingItemResult(leaderId, PendingItemKind.GuildPrice)) {
                Rollback();
                return null;
            }

            return Commit() ? LoadGuild(guild.Id, string.Empty) : null;
        }

        // A character who becomes a member has no open join request left. The rows are removed by the save that
        // inserts the member, so both happen or neither.
        private void RemoveGuildApplicationsOf(long characterId) {
            Context.GuildApplication.RemoveRange(Context.GuildApplication.Where(app => app.ApplicantId == characterId));
        }

        public GuildMember? CreateGuildMember(long guildId, PlayerInfo info) {
            var member = new Model.GuildMember {
                GuildId = guildId,
                CharacterId = info.CharacterId,
                Rank = 5,
                // In the server's local time, as for the leader (CreateGuild).
                CreationTime = DateTime.Now,
            };
            Context.GuildMember.Add(member);
            RemoveGuildApplicationsOf(info.CharacterId);
            if (!SaveChanges()) {
                return null;
            }

            return new GuildMember {
                GuildId = member.GuildId,
                Info = info,
                Rank = member.Rank,
                JoinTime = member.CreationTime.ToEpochSeconds(),
            };
        }

        // The day's donations of a member as they are stored: the count and the time of the last.
        public (int Count, long Time)? GetGuildDonations(long guildId, long characterId) {
            var row = Context.GuildMember.Where(member => member.GuildId == guildId && member.CharacterId == characterId)
                .Select(member => new { member.DailyDonationCount, member.DonationTime })
                .FirstOrDefault();
            return row == null ? null : (row.DailyDonationCount, row.DonationTime.ToEpochSeconds());
        }

        // alsoSave: rows stored in the same transaction, last, as what was paid for the change (a donation's mesos, a
        // rename ticket); when it answers false (given back by now), nothing is stored.
        public bool SaveGuild(Guild guild, Func<Request, bool>? alsoSave = null) {
            // Don't save guild if it was disbanded.
            if (!Context.Guild.Any(model => model.Id == guild.Id)) {
                return false;
            }

            BeginTransaction();

            Context.Guild.Update(guild);
            // The guild row and its members are written by the one save in SaveGuildMembers: when it fails, the
            // caller gets false (and undoes what it spent), not the result of a commit with nothing in it.
            if (!SaveGuildMembers(guild.Id, guild.Members.Values)) {
                Rollback();
                return false;
            }
            if (alsoSave != null && !alsoSave(this)) {
                Rollback();
                return false;
            }

            return Commit();
        }

        // A guild storage gift (Guild 109): the guild row with the storage taken and the log row, the system mail and its
        // item, in one transaction; nothing is stored when one write fails. The item row is made (owner 0) for its uid
        // and moved to the mail by SaveItems. Returns the mail with its item, or null.
        public Mail? GiftGuildStorageItem(Guild guild, Mail mail, Item item) {
            if (!Context.Guild.Any(model => model.Id == guild.Id)) {
                return null;
            }

            mail.SetDefaultExpiry(game.serverTableMetadata.ConstantsTable.MailExpiryDays, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            BeginTransaction();
            Context.Guild.Update(guild);
            Item? created = CreateItem(0, item);
            if (created == null) {
                Rollback();
                return null;
            }

            Model.Mail model = mail;
            model.Id = 0;
            Context.Mail.Add(model);
            if (!SaveChanges()) {
                Rollback();
                return null;
            }
            if (!SaveItems(model.Id, created) || !Commit()) {
                Rollback();
                return null;
            }

            Mail sent = model;
            sent.Items.Add(created);
            return sent;
        }

        public bool DeleteGuild(long guildId) {
            BeginTransaction();

            int count = Context.Guild.Where(guild => guild.Id == guildId).Delete();
            if (count == 0) {
                Rollback();
                return false;
            }

            Context.GuildMember.Where(member => member.GuildId == guildId).Delete();
            Context.GuildApplication.Where(app => app.GuildId == guildId).Delete();

            return Commit();
        }

        public bool DeleteGuildMember(long guildId, long characterId) {
            int count = Context.GuildMember.Where(member => member.GuildId == guildId && member.CharacterId == characterId).Delete();
            return SaveChanges() && count > 0;
        }

        public bool CreateGuildExpelNotice(long ownerId, GuildExpelNotice notice) {
            Context.GuildExpelNotice.Add(new Model.GuildExpelNotice {
                OwnerId = ownerId,
                Name = notice.Name,
                Time = notice.Time,
            });
            return Context.TrySaveChanges();
        }

        // The character's kept guild expels in the order they were kept; they are deleted as they are read.
        public IList<GuildExpelNotice> TakeGuildExpelNotices(long ownerId) {
            List<Model.GuildExpelNotice> rows = Context.GuildExpelNotice
                .Where(notice => notice.OwnerId == ownerId)
                .OrderBy(notice => notice.Id)
                .ToList();
            if (rows.Count == 0) {
                return Array.Empty<GuildExpelNotice>();
            }

            Context.GuildExpelNotice.RemoveRange(rows);
            if (!Context.TrySaveChanges()) {
                return Array.Empty<GuildExpelNotice>();
            }
            return rows.Select(row => new GuildExpelNotice(row.Name, row.Time)).ToList();
        }

        // The guild a character is a member of, 0 for none.
        public long GetGuildId(long characterId) {
            return Context.GuildMember.Where(member => member.CharacterId == characterId)
                .Select(member => member.GuildId)
                .FirstOrDefault();
        }

        // The member's join of this guild is counted for guild_join, and the count is stored.
        public bool GuildJoinCounted(long guildId, long characterId) {
            return Context.GuildMember.Any(member => member.GuildId == guildId && member.CharacterId == characterId && member.JoinCounted);
        }

        // Part of the player's save, in its transaction. A guild left since has no row and is passed over.
        public void StoreGuildJoinCounted(long guildId, long characterId) => Step(() => {
            StoreJoinCounted(guildId, characterId);
            return true;
        });

        private void StoreJoinCounted(long guildId, long characterId) {
            IQueryable<Model.GuildMember> rows = Context.GuildMember
                .Where(member => member.GuildId == guildId && member.CharacterId == characterId);
            if (Context.Database.IsRelational()) {
                rows.ExecuteUpdate(update => update.SetProperty(member => member.JoinCounted, true));
                return;
            }
            foreach (Model.GuildMember member in rows.AsTracking()) {
                member.JoinCounted = true;
            }
        }

        public int GetGuildMemberCount(long guildId) {
            return Context.GuildMember.Count(member => member.GuildId == guildId);
        }

        public GuildApplicationRow? CreateGuildApplication(long guildId, long applicantId) {
            var application = new Model.GuildApplication {
                GuildId = guildId,
                ApplicantId = applicantId,
            };
            Context.GuildApplication.Add(application);
            if (!SaveChanges()) {
                return null;
            }

            return ToRow(application);
        }

        // The open join requests sent to a guild, oldest first.
        public IList<GuildApplicationRow> GetGuildApplications(long guildId) {
            return Context.GuildApplication.Where(app => app.GuildId == guildId)
                .OrderBy(app => app.Id)
                .AsEnumerable()
                .Select(ToRow)
                .ToList();
        }

        // The open join requests of a character, oldest first.
        public IList<GuildApplicationRow> GetGuildApplicationsOf(long characterId) {
            return Context.GuildApplication.Where(app => app.ApplicantId == characterId)
                .OrderBy(app => app.Id)
                .AsEnumerable()
                .Select(ToRow)
                .ToList();
        }

        public GuildApplicationRow? GetGuildApplication(long guildId, long characterId) {
            Model.GuildApplication? application = Context.GuildApplication
                .FirstOrDefault(app => app.GuildId == guildId && app.ApplicantId == characterId);
            return application == null ? null : ToRow(application);
        }

        private static GuildApplicationRow ToRow(Model.GuildApplication application) {
            return new GuildApplicationRow(application.Id, application.GuildId, application.ApplicantId,
                application.CreationTime.ToEpochSeconds());
        }

        public bool DeleteGuildApplication(long applicationId) {
            int count = Context.GuildApplication.Where(app => app.Id == applicationId).Delete();
            return SaveChanges() && count > 0;
        }

        public bool DeleteGuildApplications(long characterId) {
            int count = Context.GuildApplication.Where(app => app.ApplicantId == characterId).Delete();
            return SaveChanges() && count > 0;
        }

        // Stores the members given. A stored member that is not among them stays: a leave and an expel delete their own
        // row (DeleteGuildMember), so a row missing here is one that could not be loaded, and the guild was not left.
        public bool SaveGuildMembers(long guildId, ICollection<GuildMember> members) {
            Dictionary<long, GuildMember> saveMembers = members
                .ToDictionary(member => member.CharacterId, member => member);
            IEnumerable<Model.GuildMember> existingMembers = Context.GuildMember
                .Where(member => member.GuildId == guildId)
                .Select(member => new Model.GuildMember {
                    CharacterId = member.CharacterId,
                });

            foreach (Model.GuildMember member in existingMembers) {
                if (saveMembers.Remove(member.CharacterId, out GuildMember? gameMember)) {
                    UpdateGuildMember(gameMember);
                }
            }
            // A member with no row yet gets its join time here too, in local time (not the column default's zone).
            Context.GuildMember.AddRange(saveMembers.Values.Select(member => {
                Model.GuildMember model = member;
                model.CreationTime = member.JoinTime > 0 ? member.JoinTime.FromEpochSeconds() : DateTime.Now;
                return model;
            }));

            return SaveChanges();
        }

        public bool SaveGuildMember(GuildMember member) {
            // Not Find: that would track the stored row next to the one Update attaches, under the same key.
            if (!Context.GuildMember.Any(row => row.GuildId == member.GuildId && row.CharacterId == member.CharacterId)) {
                return false;
            }

            UpdateGuildMember(member);
            return SaveChanges();
        }

        // The World knows nothing of the join's mark: its writes leave the one the player's save stored.
        private void UpdateGuildMember(Model.GuildMember member) {
            Context.GuildMember.Update(member).Property(row => row.JoinCounted).IsModified = false;
        }

        // Note: GuildMembers must be loaded separately.
        private Guild? LoadGuild(long guildId, string guildName) {
            IQueryable<Model.Guild> query = guildId > 0
                ? Context.Guild.Where(guild => guild.Id == guildId)
                : Context.Guild.Where(guild => guild.Name == guildName);
            return query
                .Join(Context.Character, guild => guild.LeaderId, character => character.Id,
                    (guild, character) => new Tuple<Model.Guild, Model.Character>(guild, character))
                .AsEnumerable()
                .Select(entry => {
                    Model.Guild guild = entry.Item1;
                    Character character = entry.Item2;
                    return new Guild(guild.Id, guild.Name, character.AccountId, character.Id, character.Name) {
                        Emblem = guild.Emblem,
                        Notice = guild.Notice,
                        CreationTime = guild.CreationTime.ToEpochSeconds(),
                        Focus = guild.Focus,
                        Listed = guild.Listed,
                        Experience = guild.Experience,
                        Funds = guild.Funds,
                        HouseRank = guild.HouseRank,
                        HouseTheme = guild.HouseTheme,
                        Ranks = guild.Ranks.Select((rank, i) => new GuildRank {
                            Id = (byte) i,
                            Name = rank.Name,
                            Permission = rank.Permission,
                        }).ToArray(),
                        Buffs = guild.Buffs.Select(skill => new GuildBuff {
                            Id = skill.Id,
                            Level = skill.Level,
                            ExpiryTime = skill.ExpiryTime,
                        }).ToList(),
                        Posters = guild.Posters.Select(poster => new GuildPoster {
                            Id = poster.Id,
                            Picture = poster.Picture,
                            OwnerId = poster.OwnerId,
                            OwnerName = poster.OwnerName,
                        }).ToList(),
                        Npcs = guild.Npcs.Select(npc => new GuildNpc {
                            Type = npc.Type,
                            Level = npc.Level,
                        }).ToList(),
                        Storage = (guild.Storage ?? []).Select(item => new RewardItem(item.ItemId, item.Rarity, item.Amount)).ToList(),
                        StorageLog = (guild.StorageLog ?? []).Select(entry => new GuildStorageLog(entry.GiverAccountId,
                            entry.GiverCharacterId, entry.GiverName, entry.ReceiverAccountId, entry.ReceiverCharacterId,
                            entry.ReceiverName, entry.ItemId, entry.Rarity, entry.Amount, entry.Time)).ToList(),
                        Pvp = guild.Pvp ?? new GuildPvp(),
                    };
                })
                .FirstOrDefault();
        }
    }
}
