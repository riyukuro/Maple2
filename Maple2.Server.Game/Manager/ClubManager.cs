using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Club;
using Maple2.Model.Validators;
using Maple2.Server.Core.Sync;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Tools.Extensions;
using Serilog;

namespace Maple2.Server.Game.Manager;

public class ClubManager : IDisposable {
    private readonly GameSession session;

    public Club Club { get; init; }
    public long Id => Club.Id;

    private readonly CancellationTokenSource tokenSource;

    private readonly ILogger logger = Log.Logger.ForContext<ClubManager>();

    // The member's join (club_join), counted by the first that takes it: the login's club list and the message that
    // the club is founded can come at the same moment. A club left and joined again has a manager of its own.
    private int joinTaken;
    public bool TakeJoin() => Interlocked.Exchange(ref joinTaken, 1) == 0;
    // Counted in this session, and not stored so yet (GameSession.SaveRows).
    public volatile bool JoinToStore;

    private ClubManager(GameSession session, Club club) {
        this.session = session;
        tokenSource = new CancellationTokenSource();
        Club = club;
    }

    public static ClubManager? Create(ClubInfo clubInfo, GameSession session) {
        Club? club = SetClub(session, clubInfo);
        if (club == null) {
            Log.Error("Failed to set club for {Session}", session);
            return null;
        }

        return new ClubManager(session, club);
    }

    public void Dispose() {
        session.Dispose();
        tokenSource.Dispose();

        foreach (ClubMember member in Club.Members.Values) {
            member.Dispose();
        }
    }

    public void Load() {
        if (Club.State == ClubState.Staged) {
            return;
        }

        foreach (ClubMember member in Club.Members.Values) {
            BeginListen(member);
        }

        // The login load has already listed this character's clubs; a club joined or established later is new here.
        session.Player.Value.Character.AddClubId(Id);
        session.PlayerInfo.SendUpdateAsync(new PlayerUpdateRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            Async = true,
            Clubs = { session.Player.Value.Character.ClubIds.Select(id => new ClubUpdate { Id = id }) },
        });
        session.Send(ClubPacket.Update(Club));
    }

    public static IEnumerable<(int EffectId, int EffectLevel)> BuffRows(GameSession session) {
        return session.TableMetadata.ClubBuffTable.Entries.Values.Select(entry => (entry.AdditionalEffectId, entry.AdditionalEffectLevel));
    }

    private static Club? SetClub(GameSession session, ClubInfo info) {
        List<ClubMember> clubMembers = info.Members.Select(member => {
            if (!session.PlayerInfo.GetOrFetch(member.CharacterId, out PlayerInfo? playerInfo)) {
                Log.Error("Failed to get player info for character {CharacterId}", member.CharacterId);
                return null;
            }

            return new ClubMember {
                Info = playerInfo.Clone(),
                JoinTime = member.JoinTime,
                ClubId = info.Id,
            };
        }).WhereNotNull().ToList();

        ClubMember? leader = clubMembers.SingleOrDefault(member => member.CharacterId == info.LeaderId);
        if (leader == null) {
            Log.Error("Club {ClubId} does not have a valid leader", info.Id);
            session.Send(ClubPacket.Error(ClubError.s_club_err_unknown));
            return null;
        }

        (int buffId, int buffLevel) = ClubRules.StoredBuff(BuffRows(session), info.BuffId);
        var club = new Club(info.Id, info.Name, leader) {
            CreationTime = info.CreationTime,
            State = (ClubState) info.State,
            BuffId = buffId,
            BuffLevel = buffLevel,
        };

        foreach (ClubMember member in clubMembers) {
            club.Members.TryAdd(member.Info.CharacterId, member);
        }

        return club;
    }

    public void UpdateLeader(long characterId) {
        string oldLeader = Club.Leader.Name;
        if (!Club.Members.TryGetValue(characterId, out ClubMember? newLeader)) {
            logger.Error("Failed to find new leader for club {ClubId}", Club.Id);
            session.Send(ClubPacket.Error(ClubError.s_club_err_unknown));
            return;
        }

        Club.Leader = newLeader;
        Club.LeaderId = newLeader.CharacterId;
        session.Send(ClubPacket.UpdateLeader(Id, oldLeader, newLeader.Name));
    }

    public void Rename(string newName, long changedTime) {
        Club.Name = newName;
        Club.NameChangeCooldown = changedTime;
        session.Send(ClubPacket.Rename(Id, newName, changedTime));
    }

    public void UpdateBuff(int buffId, int buffLevel) {
        Club.BuffId = buffId;
        Club.BuffLevel = buffLevel;
        session.Send(ClubPacket.ChangeBuff(Id, buffId, buffLevel));
    }

    public void Disband() {
        foreach (ClubMember member in Club.Members.Values) {
            EndListen(member);
        }

        session.Send(ClubPacket.Disband(Club.Id, Club.Leader.Name));

        RemoveClub();
    }

    // The player is out of the club: the other members are no longer followed (their listeners would keep this
    // manager, which logout no longer disposes, and send their updates to the player).
    public void RemoveClub() {
        foreach (ClubMember member in Club.Members.Values) {
            EndListen(member);
        }
        tokenSource.Cancel();
        session.Clubs.TryRemove(Id, out _);
        session.Player.Value.Character.ClubIds.Remove(Id);
        session.PlayerInfo.SendUpdateAsync(new PlayerUpdateRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            Async = true,
            Clubs = { session.Player.Value.Character.ClubIds.Select(id => new ClubUpdate { Id = id }) },
        });
    }

    public bool AddMember(string requestorName, ClubMember member) {
        if (!Club.Members.TryAdd(member.CharacterId, member)) {
            return false;
        }

        BeginListen(member);
        session.Send(ClubPacket.NotifyAcceptInvite(member, requestorName));
        return true;
    }

    // A deleted character (deleted) leaves without a notice: Club 0x1c drops the row, where 0x12 also prints one.
    public bool RemoveMember(long characterId, bool deleted = false) {
        if (!Club.Members.TryRemove(characterId, out ClubMember? member)) {
            return false;
        }

        EndListen(member);

        if (session.CharacterId == characterId) {
            session.Send(ClubPacket.Leave(Id));
            RemoveClub();
        } else if (deleted) {
            session.Send(ClubPacket.DeletedMember(Id, member.Name));
        } else {
            session.Send(ClubPacket.LeaveNotice(Id, member.Name));
        }
        return true;
    }

    #region PlayerInfo Events
    private void BeginListen(ClubMember member) {
        // Clean up previous token if necessary
        if (member.TokenSource != null) {
            logger.Warning("BeginListen called on Member {Id} that was already listening", member.Info.CharacterId);
            EndListen(member);
        }

        member.TokenSource = CancellationTokenSource.CreateLinkedTokenSource(tokenSource.Token);
        CancellationToken token = member.TokenSource.Token;
        var listener = new PlayerInfoListener(UpdateField.Club, (type, info) => SyncUpdate(token, member.Info.CharacterId, type, info));
        session.PlayerInfo.Listen(member.Info.CharacterId, listener);
    }

    private void EndListen(ClubMember member) {
        member.TokenSource?.Cancel();
        member.TokenSource?.Dispose();
        member.TokenSource = null;
    }

    private bool SyncUpdate(CancellationToken cancel, long id, UpdateField type, IPlayerInfo info) {
        if (cancel.IsCancellationRequested || !Club.Members.TryGetValue(id, out ClubMember? member)) {
            return true;
        }

        bool wasOnline = member.Info.Online;
        string name = member.Info.Name;
        member.Info.Update(type, info);

        if (name != member.Info.Name) {
            session.Send(ClubPacket.UpdateMemberName(Club.Id, name, member.Name));
        }

        type &= UpdateField.Club;
        if (type == UpdateField.Map) {
            session.Send(ClubPacket.UpdateMemberMap(Id, member.Name, member.Info.MapId));
        } else {
            session.Send(ClubPacket.UpdateMember(member));
        }

        if (session.CharacterId != member.CharacterId && member.Info.Online != wasOnline) {
            session.Send(member.Info.Online
                ? ClubPacket.NotifyLogin(Id, member.Name)
                : ClubPacket.NotifyLogout(Id, member.Name, member.Info.LastOnlineTime));
        }
        return false;
    }
    #endregion
}
