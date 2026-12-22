using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game.Club;
using Serilog;

namespace Maple2.Server.World.Containers;

public class ClubLookup : IDisposable {
    private readonly ILogger logger = Log.ForContext<ClubLookup>();
    private readonly GameStorage gameStorage;
    private readonly ChannelClientLookup channelClients;
    private readonly PlayerInfoLookup playerLookup;
    private readonly PartyLookup partyLookup;

    private readonly ConcurrentDictionary<long, ClubManager> clubs;

    public ClubLookup(ChannelClientLookup channelClients, PlayerInfoLookup playerLookup, GameStorage gameStorage, PartyLookup partyLookup) {
        this.gameStorage = gameStorage;
        this.channelClients = channelClients;
        this.playerLookup = playerLookup;
        this.partyLookup = partyLookup;

        clubs = new ConcurrentDictionary<long, ClubManager>();
    }

    public void Dispose() {
        // We must dispose all ClubManager to save state.
        foreach (ClubManager manager in clubs.Values) {
            manager.Dispose();
        }
    }

    public bool TryGet(long clubId, [NotNullWhen(true)] out ClubManager? club) {
        if (clubs.TryGetValue(clubId, out club)) {
            return true;
        }

        club = FetchClub(clubId);
        return club != null;
    }

    // A logout ends the invites still open to that player; each club that sent one tells its members (code 2). A club
    // still being created with the player ends too: the player's answer can no longer come.
    public void InviteeLoggedOut(long characterId, string name) {
        foreach (ClubManager manager in clubs.Values) {
            manager.InviteeLoggedOut(characterId, name);
            if (manager.Club.State == ClubState.Staged && manager.Club.Members.ContainsKey(characterId)) {
                EndStaged(manager);
            }
        }
    }

    // Ends the clubs still being created whose members' time to answer is over (a lost connection, a channel that
    // stopped): the name is free again and no member keeps a club it cannot see.
    public void ExpireStaged(DateTime now) {
        foreach (ClubManager manager in clubs.Values) {
            if (manager.StagedExpired(now)) {
                EndStaged(manager);
            }
        }
    }

    private void EndStaged(ClubManager manager) {
        try {
            ClubError error = manager.EndStaged(() => Disband(manager));
            if (error != ClubError.none) {
                logger.Warning("Staged club {ClubId} was not removed ({Error})", manager.Club.Id, error);
            }
        } catch (Exception ex) {
            logger.Warning(ex, "Staged club {ClubId} was not removed", manager.Club.Id);
        }
    }

    public List<ClubManager> TryGetByCharacterId(long characterId) {
        List<ClubManager> clubManagers = [];
        using GameStorage.Request db = gameStorage.Context();
        IList<long> clubIds = db.ListClubs(characterId);
        foreach (long clubId in clubIds) {
            if (TryGet(clubId, out ClubManager? club)) {
                // A staged club is no club yet: it is not listed, and one whose time to answer is over goes.
                if (club.Club.State == ClubState.Staged) {
                    if (club.StagedExpired(DateTime.Now)) {
                        EndStaged(club);
                    }
                    continue;
                }
                clubManagers.Add(club);
            }
        }
        return clubManagers;
    }

    private ClubManager? FetchClub(long clubId) {
        using GameStorage.Request db = gameStorage.Context();
        Club? club = db.GetClub(playerLookup, clubId);
        if (club == null) {
            return null;
        }

        var manager = new ClubManager(club) {
            GameStorage = gameStorage,
            ChannelClients = channelClients,
        };

        // Two first lookups of one club at once both read it; both take the one that is cached.
        ClubManager cached = clubs.GetOrAdd(clubId, manager);
        // A disband between the read above and here found no entry to remove: the row is asked for again now that
        // there is one. A disband after this answer deletes the row first and removes the entry itself.
        bool exists = false;
        try {
            exists = db.ClubExists(clubId);
        } finally {
            // No row, or no answer: a copy that may be of a disbanded club is not kept, the next lookup reads again.
            if (!exists) {
                clubs.TryRemove(clubId, out _);
            }
        }
        return exists ? cached : null;
    }

    public ClubError Create(string name, long leaderId, out long clubId) {
        clubId = 0;
        using GameStorage.Request db = gameStorage.Context();
        if (db.ClubExists(name)) {
            return ClubError.s_club_err_name_exist;
        }

        if (!partyLookup.TryGetByCharacter(leaderId, out PartyManager? party)) {
            return ClubError.s_club_err_unknown;
        }

        Club? club = db.CreateClub(playerLookup, name, leaderId, party.Party.Members.Values.Select(member => member.Info).ToList());
        if (club == null) {
            return ClubError.s_club_err_unknown;
        }

        clubId = club.Id;
        clubs.TryAdd(clubId, new ClubManager(club) {
            GameStorage = gameStorage,
            ChannelClients = channelClients,
        });

        return ClubError.none;
    }

    // Club 6: the member leaves, or the club of two is disbanded (ClubManager.LeaveOrDisband).
    public ClubError Leave(long clubId, long characterId) {
        if (!TryGet(clubId, out ClubManager? manager)) {
            return ClubError.s_club_err_null_club;
        }
        return manager.LeaveOrDisband(characterId, deleted: false, () => Disband(manager));
    }

    // The database first: a failed delete leaves the club in memory and on every channel as it was.
    public ClubError Disband(long clubId) {
        if (!TryGet(clubId, out ClubManager? manager)) {
            return ClubError.s_club_err_null_club;
        }
        return Disband(manager);
    }

    // The manager the caller holds (and may have locked): a leave disbands that one, not another copy fetched again
    // after its entry was dropped, so the one that refuses later joins and leaves is the one disbanded.
    private ClubError Disband(ClubManager manager) {
        long clubId = manager.Club.Id;
        bool deleted;
        using (GameStorage.Request db = gameStorage.Context()) {
            try {
                deleted = db.DeleteClub(clubId);
            } catch (Exception ex) {
                // A commit whose answer was lost may have been kept: the row tells.
                deleted = db.SettleCommit(() => !db.ClubExists(clubId)) == true;
                logger.Warning(ex, "Disband of club {ClubId} threw, its row is {Row}", clubId, deleted ? "gone" : "kept");
            }
            if (!deleted) {
                // No row: a copy still in memory is forgotten. The disband that took the row tells the members.
                if (!db.ClubExists(clubId)) {
                    clubs.TryRemove(clubId, out _);
                }
                return ClubError.s_club_err_unknown;
            }
        }

        // Any copy: the row is gone, and a lookup may have cached one of its own (FetchClub).
        clubs.TryRemove(clubId, out _);
        manager.Disband();
        return ClubError.none;
    }

    // The character is about to be deleted: it leaves each of its clubs as a member who leaves would (a club of two
    // is disbanded, a leader hands the club to another member) and the other members get Club 0x1c instead of 0x12.
    // A staged club is disbanded, as a declined invite disbands it: it could never reach all its members' accepts.
    // No club blocks the deletion: a club that fails to load or to change is logged and forgotten here, so it loads
    // again from the database as the deletion leaves it (its member rows go with the character, and a club the
    // character still leads goes too). A club whose stored leader is no member loads with another member leading.
    public void RemoveCharacter(long characterId) {
        IList<long> clubIds;
        using (GameStorage.Request db = gameStorage.Context()) {
            clubIds = db.ListClubs(characterId);
        }

        foreach (long clubId in clubIds) {
            ClubError error;
            try {
                if (!TryGet(clubId, out ClubManager? manager)) {
                    logger.Warning("Delete of character {CharacterId}: club {ClubId} did not load", characterId, clubId);
                    continue;
                }

                error = manager.LeaveOrDisband(characterId, deleted: true, () => Disband(manager));
            } catch (Exception ex) {
                logger.Warning(ex, "Delete of character {CharacterId}: club {ClubId} failed", characterId, clubId);
                error = ClubError.s_club_err_unknown;
            }

            if (error != ClubError.none) {
                logger.Warning("Delete of character {CharacterId}: club {ClubId} kept it ({Error})", characterId, clubId, error);
                clubs.TryRemove(clubId, out _);
            }
        }
    }

}
