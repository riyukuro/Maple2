using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Tools.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Z.EntityFramework.Plus;
using Club = Maple2.Model.Game.Club.Club;
using ClubMember = Maple2.Model.Game.Club.ClubMember;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        public Club? GetClub(IPlayerInfoProvider provider, long clubId) {
            Club? club = Context.Club.Find(clubId);
            if (club == null) {
                return null;
            }

            List<ClubMember> members = GetClubMembers(provider, clubId);
            // A stored leader who is no member (a club saved before a leader's leave stored the new leader, or one
            // whose leader's deletion did not reach the club) gives the club to its longest member.
            ClubMember? leader = members.FirstOrDefault(member => member.Info.CharacterId == club.LeaderId)
                                 ?? members.MinBy(member => member.JoinTime);
            if (leader == null) {
                return null;
            }
            club.Leader = leader;
            club.LeaderId = leader.Info.CharacterId;
            foreach (ClubMember member in members) {
                club.Members.TryAdd(member.Info.CharacterId, member);
            }
            return club;
        }

        public bool ClubExists(string clubName) {
            return Context.Club.Any(club => club.Name == clubName);
        }

        public bool ClubExists(long clubId) {
            return Context.Club.Any(club => club.Id == clubId);
        }

        public IList<long> ListClubs(long characterId) {
            return Context.ClubMember.Where(member => member.CharacterId == characterId)
                .Select(member => member.ClubId)
                .ToList();
        }

        // The clubs that count against the limit: one still waiting for its members' answers is none yet. A club stored
        // with another state than the two the server writes (0, from before the state was kept) is one that was founded.
        public IList<long> ListEstablishedClubs(long characterId) {
            return Context.ClubMember.Where(member => member.CharacterId == characterId)
                .Join(Context.Club.Where(club => club.State != ClubState.Staged), member => member.ClubId, club => club.Id,
                    (member, club) => club.Id)
                .ToList();
        }

        // The character's clubs whose join was counted already.
        public IList<long> ListCountedClubJoins(long characterId) {
            return Context.ClubMember.Where(member => member.CharacterId == characterId && member.JoinCounted)
                .Select(member => member.ClubId)
                .ToList();
        }

        // Part of the player's save, in its transaction. A club left since has no row and is passed over.
        public void StoreClubJoinCounted(long characterId, IReadOnlyCollection<long> clubIds) => Step(() => {
            StoreJoinCounted(characterId, clubIds);
            return true;
        });

        private void StoreJoinCounted(long characterId, IReadOnlyCollection<long> clubIds) {
            IQueryable<Model.ClubMember> rows = Context.ClubMember
                .Where(member => member.CharacterId == characterId && clubIds.Contains(member.ClubId));
            if (Context.Database.IsRelational()) {
                rows.ExecuteUpdate(update => update.SetProperty(member => member.JoinCounted, true));
                return;
            }
            foreach (Model.ClubMember member in rows.AsTracking()) {
                member.JoinCounted = true;
            }
        }

        // World start: a club still staged can get no answer any more, the World that asked its members is gone.
        public int DeleteStagedClubs() {
            List<long> staged = Context.Club.Where(club => club.State == ClubState.Staged)
                .Select(club => club.Id)
                .ToList();
            int deleted = staged.Count(DeleteClub);
            if (staged.Count > 0) {
                Logger.LogInformation("Deleted {Count} of {Staged} clubs that were never founded.", deleted, staged.Count);
            }
            return deleted;
        }

        public Club? CreateClub(IPlayerInfoProvider provider, string name, long leaderId, List<PlayerInfo> members) {
            BeginTransaction();
            var club = new Model.Club {
                Name = name,
                LeaderId = leaderId,
                // In the server's local time, as every datetime column is read back (ToEpochSeconds).
                CreationTime = DateTime.Now,
                State = ClubState.Staged,
            };
            Context.Club.Add(club);
            if (!SaveChanges()) {
                Rollback();
                return null;
            }

            // A member whose row is not saved fails the whole club: a club stored without some of its members
            // would be loaded so (and the failed row, still pending, failed every later member's save too).
            foreach (PlayerInfo info in members) {
                if (CreateClubMember(club.Id, info) == null) {
                    Rollback();
                    return null;
                }
            }

            return Commit() ? GetClub(provider, club.Id) : null;
        }

        public ClubMember? CreateClubMember(long clubId, PlayerInfo info) {
            var member = new Model.ClubMember {
                ClubId = clubId,
                CharacterId = info.CharacterId,
            };
            Context.ClubMember.Add(member);
            if (!SaveChanges()) {
                return null;
            }

            return new ClubMember {
                ClubId = member.ClubId,
                Info = info,
                JoinTime = member.CreationTime.ToEpochSeconds(),
            };
        }

        public bool DeleteClub(long clubId) {
            BeginTransaction();

            int count = Context.Club.Where(club => club.Id == clubId).Delete();
            if (count == 0) {
                Rollback();
                return false;
            }

            Context.ClubMember.Where(member => member.ClubId == clubId).Delete();

            return Commit();
        }

        public bool DeleteClubMember(long clubId, long characterId) {
            int count = Context.ClubMember.Where(member => member.ClubId == clubId && member.CharacterId == characterId).Delete();
            return SaveChanges() && count > 0;
        }

        private List<ClubMember> GetClubMembers(IPlayerInfoProvider provider, long clubId) {
            return Context.ClubMember.Where(member => member.ClubId == clubId)
                .AsEnumerable()
                .Select(member => {
                    PlayerInfo? info = provider.GetPlayerInfo(member.CharacterId);
                    return info == null ? null : new ClubMember {
                        Info = info,
                        JoinTime = member.CreationTime.ToEpochSeconds(),
                        ClubId = member.ClubId,
                    };
                }).WhereNotNull().ToList();
        }

        public bool SaveClub(Club club) {
            BeginTransaction();
            if (!Context.Club.Any(model => model.Id == club.Id)) {
                Rollback();
                return false;
            }
            Context.Club.Update(club);

            // Update club members
            Dictionary<long, ClubMember> saveMembers = club.Members.Values
                .ToDictionary(member => member.Info.CharacterId, member => member);
            IEnumerable<Model.ClubMember> existingMembers = Context.ClubMember
                .Where(member => member.ClubId == club.Id)
                .Select(member => new Model.ClubMember {
                    // The key is (club, character): a row removed below needs both.
                    ClubId = member.ClubId,
                    CharacterId = member.CharacterId,
                });

            foreach (Model.ClubMember member in existingMembers) {
                if (saveMembers.Remove(member.CharacterId, out ClubMember? gameMember)) {
                    Model.ClubMember model = gameMember;
                    Context.ClubMember.Update(model);
                    Context.Entry(model).Property(row => row.JoinCounted).IsModified = false;
                } else {
                    Context.ClubMember.Remove(member);
                }
            }
            Context.ClubMember.AddRange(saveMembers.Values.Select<ClubMember, Model.ClubMember>(member => member));

            if (!SaveChanges()) {
                Rollback();
                return false;
            }
            return Commit();
        }
    }
}
