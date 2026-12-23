using System.Collections.Concurrent;
using Grpc.Core;
using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Packets;
using Maple2.Server.Core.Sync;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.World.Service;
using Maple2.Tools.Extensions;
using Serilog;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Game.Manager;

public class PartyManager : IDisposable {
    private readonly GameSession session;
    private readonly WorldClient world;

    public Party? Party { get; private set; }
    public int Id => Party?.Id ?? 0;

    private readonly CancellationTokenSource tokenSource;

    private readonly ILogger logger = Log.Logger.ForContext<PartyManager>();

    public PartyManager(WorldClient world, GameSession session) {
        this.session = session;
        this.world = world;
        tokenSource = new CancellationTokenSource();

        Load(new PartyInfoRequest { CharacterId = session.CharacterId }, joinNotify: false, "at login");
    }

    // A party the World holds and this session could not read, or not whole, is asked for again after these times. A
    // World that was just restarted answers its first calls late or not at all, and nothing else asks again: the player
    // stayed out of a party the World kept him in, or without one of its members, until the next login. (Chosen here.)
    private static readonly TimeSpan[] ReloadDelays = [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60),
    ];

    // The invites shown to this player and not answered yet, by party, with the time World stops taking the answer
    // (30 seconds, World's PartyManager.Invite). The client answers each, also one that runs out (reply 12).
    private readonly ConcurrentDictionary<int, DateTime> invites = [];

    internal void Invited(int partyId, int seconds = 30) {
        DateTime now = DateTime.UtcNow;
        // An invite whose answer never came (a client that ended its box without one) goes with the next one.
        foreach ((int id, DateTime until) in invites) {
            if (until <= now) {
                invites.TryRemove(new KeyValuePair<int, DateTime>(id, until));
            }
        }
        invites[partyId] = now.AddSeconds(seconds);
    }

    internal int InviteCount => invites.Count;

    internal void InviteAnswered(int partyId) => invites.TryRemove(partyId, out _);

    internal bool HasInvite => invites.Values.Any(until => until > DateTime.UtcNow);

    // The finder search the client pages through and the listings it was given for it: it adds each page to the ones
    // before, until a first page starts anew. The World leaves these out of the next page (PartySearchLookup.FetchEntries).
    private (string Text, byte Sort) finderSearch = ("", 0);
    private readonly HashSet<long> finderShown = [];

    // For a page of this search, before it is asked for.
    internal IReadOnlyCollection<long> ShownListings(string text, byte sort, int page) {
        if (page <= 1 || finderSearch != (text, sort)) {
            finderShown.Clear();
            finderSearch = (text, sort);
        }
        return finderShown;
    }

    internal void ListingsShown(IEnumerable<long> listingIds) => finderShown.UnionWith(listingIds);

    // The reload that waits, null for none. A party that is set or left in the meantime drops it.
    private Action? pendingReload;

    internal bool ReloadPending => Volatile.Read(ref pendingReload) != null;

    internal void RunPendingReload() => Interlocked.Exchange(ref pendingReload, null)?.Invoke();

    // The party as this session sets, changes and shows it is one step: a member told of between the party's set and
    // its Load would stand in the server's copy and not in the client's. No World call is made under it.
    private readonly object partyLock = new();

    // Whether the session is in this party, asked by every change the World tells of one. A change of a party it is not
    // in is dropped, but noted: the session may be about to set that party from an answer read before the change (a
    // join or an invite's accept is answered, and the leader leaves or a second player joins, before the session has
    // it; or the session still logs in and has no PartyManager). CatchUp then reads the party again. The note is made
    // before the second look, and CatchUp looks for it after the party is set, so one of the two sees the other.
    public static bool IsIn(GameSession session, int partyId) {
        if (session.Party?.Party?.Id == partyId) {
            return true;
        }
        Interlocked.Exchange(ref session.PartyChangeMissed, 1);
        return session.Party?.Party?.Id == partyId;
    }

    // Reads the party again when a change was dropped (IsIn) before it was set here. One that is not what the World
    // holds is set anew: the client's Load replaces all it had (OnPartyInfo). One the World has no more goes.
    internal void CatchUp() {
        while (Interlocked.Exchange(ref session.PartyChangeMissed, 0) != 0) {
            PartyInfo? info;
            try {
                info = world.PartyInfo(new PartyInfoRequest { CharacterId = session.CharacterId }).Party;
            } catch (RpcException ex) {
                logger.Error(ex, "Party of {CharacterId}: a change was missed and the World server did not answer", session.CharacterId);
                Interlocked.Exchange(ref session.PartyChangeMissed, 1);
                ReloadLater(joinNotify: false, 0);
                return;
            }
            if (info == null) {
                Disband(notify: true);
                return;
            }
            if (Party is { } party && IsAsHeld(party, info)) {
                continue;
            }
            logger.Information("Party {PartyId} of {CharacterId} changed before it was set, loaded again", info.Id, session.CharacterId);
            RemoveParty();
            SetParty(info, joinNotify: false, notifyFailure: false);
        }
    }

    private static bool IsAsHeld(Party party, PartyInfo info) {
        return party.Id == info.Id
               && party.LeaderCharacterId == info.LeaderCharacterId
               && party.DungeonSet == info.DungeonSet
               && party.DungeonId == info.DungeonId
               && party.DungeonLobbyRoomId == info.DungeonRoomId
               && party.DungeonMatchKind == info.DungeonMatchKind
               && party.Search?.Id == info.PartySearch?.Id
               && party.Members.Count == info.Members.Count
               && info.Members.All(member => party.Members.ContainsKey(member.CharacterId));
    }

    private void Load(PartyInfoRequest request, bool joinNotify, string when) {
        try {
            PartyInfoResponse response = world.PartyInfo(request);
            if (response.Party != null) {
                SetParty(response.Party, joinNotify, notifyFailure: false);
            }
        } catch (RpcException ex) {
            // LoadMoved runs in the World server's own call to this channel, which a throw would fail for the other
            // members too; at login a throw refused the whole login.
            logger.Error(ex, "Failed to load the party of {CharacterId} {When}", session.CharacterId, when);
            ReloadLater(joinNotify, 0);
        }
    }

    private void ReloadLater(bool joinNotify, int attempt) {
        if (attempt >= ReloadDelays.Length) {
            logger.Error("Party of {CharacterId} not read whole from the World server after {Attempts} more tries", session.CharacterId, attempt);
            if (Party == null) {
                session.Send(WorldDown());
            }
            return;
        }

        Action reload = () => Reload(joinNotify, attempt);
        Volatile.Write(ref pendingReload, reload);
        session.Scheduler.Schedule(() => {
            if (Interlocked.CompareExchange(ref pendingReload, null, reload) == reload) {
                reload();
            }
        }, ReloadDelays[attempt]);
    }

    private void Reload(bool joinNotify, int attempt) {
        PartyInfo? info;
        try {
            info = world.PartyInfo(new PartyInfoRequest { CharacterId = session.CharacterId }).Party;
        } catch (RpcException ex) {
            logger.Warning("Party of {CharacterId}: no answer from the World server to try {Attempt} ({Status})", session.CharacterId, attempt + 1, ex.StatusCode);
            ReloadLater(joinNotify, attempt + 1);
            return;
        }
        if (Party == null) {
            if (info != null) {
                SetParty(info, joinNotify, notifyFailure: false, attempt: attempt + 1);
            }
            return; // else the World has no party of this player (any more).
        }
        if (Volatile.Read(ref session.PartyChangeMissed) != 0) {
            // A change was missed and its read failed (CatchUp): the party may be another or gone.
            CatchUp();
            return;
        }
        if (info == null || Party.Id != info.Id) {
            return;
        }
        bool whole = true;
        foreach (PartyInfo.Types.Member member in info.Members) {
            if (Party.Members.ContainsKey(member.CharacterId)) {
                continue;
            }
            if (ReadMember(info.Id, member) is { } read) {
                AddMember(read);
            } else {
                whole = false;
            }
        }
        if (!whole) {
            ReloadLater(joinNotify, attempt + 1);
        }
    }

    private PartyMember? ReadMember(int partyId, PartyInfo.Types.Member member) {
        if (!session.PlayerInfo.GetOrFetch(member.CharacterId, out PlayerInfo? playerInfo)) {
            return null;
        }
        return new PartyMember {
            PartyId = partyId,
            Info = playerInfo.Clone(),
            JoinTime = member.JoinTime,
        };
    }

    // Fallback when ConstantsTable.RecallPartyPortalKeepTime is missing or 0 (Server.m2d sets 180s).
    public const int DefaultRecallKeepSeconds = 180;

    public static int RecallKeepSeconds(int configured) => configured > 0 ? configured : DefaultRecallKeepSeconds;

    /// <summary>
    /// The members a party recall calls, as the client counts them before it offers one
    /// (UIPartyDialog::FUN_141a77eb0, CPartyManager::CountOnlineMembersOutsideTutorial): the online members in a
    /// field the client knows that is not a tutorial, less one for the caller.
    /// </summary>
    public static int CountRecallable(IEnumerable<PartyMember> members, Func<int, bool> isCountedField) {
        return members.Count(member => member.Info.Online && isCountedField(member.Info.MapId)) - 1;
    }

    /// <summary>
    /// Whether the called members fit in the caller's field: with a capacity (the field's "capacity", above 0) the
    /// players there and the called members may not pass it (the client refuses with its text 0xb5f).
    /// The client also adds the members still due through recall portals of the field; the server does not track
    /// those, so it can only be less strict.
    /// </summary>
    public static bool RecallFits(int capacity, int playersInField, int recallable) {
        return capacity <= 0 || playersInField + recallable <= capacity;
    }

    /// <summary>
    /// Offers a party recall to the other members (s2c RecallScroll on their channels).
    /// False when there is no one to call, the caller is dead, the field forbids recalls or has no room for them,
    /// or the World refuses. The client asks all of these before it sends the recall (UIPartyDialog::FUN_141a77eb0).
    /// </summary>
    public bool Recall() {
        if (Party == null || session.Field == null || session.Player.IsDead) {
            return false;
        }
        if (!session.Field.Metadata.CashCall.Recall) {
            return false;
        }
        // Before, any second member counted, also offline or in a tutorial: the scroll (or the merets) went on an
        // offer nobody got.
        bool IsCountedField(int mapId) => session.MapMetadata.TryGet(mapId, out MapMetadata? map) && map.Property.TutorialType == 0;
        int recallable = CountRecallable(Party.Members.Values, IsCountedField);
        if (recallable <= 0 || !RecallFits(session.Field.Metadata.Limit.Capacity, session.Field.Players.Count, recallable)) {
            return false;
        }

        int keepSeconds = RecallKeepSeconds(session.ServerTableMetadata.ConstantsTable.RecallPartyPortalKeepTime);
        try {
            PartyResponse response = world.Party(new PartyRequest {
                RequestorId = session.CharacterId,
                Recall = new PartyRequest.Types.Recall {
                    PartyId = Party.Id,
                    MapId = session.Field.MapId,
                    EndTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + keepSeconds,
                },
            });
            return response.Error == (int) PartyError.none;
        } catch (Grpc.Core.RpcException ex) {
            logger.Error(ex, "Party recall by {CharacterId} failed", session.CharacterId);
            return false;
        }
    }

    public void Dispose() {
        Volatile.Write(ref pendingReload, null);
        session.Dispose();
        tokenSource.Dispose();

        if (Party == null) {
            return;
        }

        foreach (PartyMember member in Party.Members.Values) {
            member.Dispose();
        }

        // A voter who logs out answers no to the vote it has, under its number.
        if (Party.Vote != null && Party.Vote.Voters.Contains(session.CharacterId)) {
            if (!Party.Vote.Approvals.Contains(session.CharacterId) && !Party.Vote.Disapprovals.Contains(session.CharacterId)) {
                try {
                    world.Party(new PartyRequest {
                        RequestorId = session.CharacterId,
                        VoteReply = new PartyRequest.Types.VoteReply {
                            PartyId = Party.Id,
                            VoteId = Party.Vote.Id,
                            Reply = false,
                        },
                    });
                } catch (RpcException ex) {
                    logger.Error(ex, "Party {Id}: the vote's no at logout failed for {CharacterId}", Party.Id, session.CharacterId);
                }
            }
        }
    }

    // What a player sees when a party request does not reach the World server: the client's "Server not found." (in each
    // of its languages). "Party not found." is World's answer about a party, and told a player whose party was fine
    // that it was gone; no party error of the client (0-49) speaks of the server.
    public static ByteWriter WorldDown() => NoticePacket.Message(new InterfaceText(StringCode.s_move_err_no_server));

    // One Load per party: KMS2 sends a single Load, with the join byte set, to a player who makes or joins a party.
    public bool SetParty(PartyInfo info, bool joinNotify = false) => SetParty(info, joinNotify, notifyFailure: true);

    // attempt: how many reloads of this party were made (ReloadLater).
    private bool SetParty(PartyInfo info, bool joinNotify, bool notifyFailure, int attempt = 0) {
        if (Party != null) {
            return false;
        }

        PartyMember[] members = info.Members.Select(member => ReadMember(info.Id, member)).WhereNotNull().ToArray();

        PartyMember? leader = members.SingleOrDefault(member => member.CharacterId == info.LeaderCharacterId);
        if (leader == null) {
            if (info.Members.Any(member => member.CharacterId == info.LeaderCharacterId)) {
                // The leader is in the party, but World gave no information on it.
                logger.Error("Party {PartyId} not set for {CharacterId}: no answer from the World server on its leader {LeaderId}",
                    info.Id, session.CharacterId, info.LeaderCharacterId);
                if (notifyFailure) {
                    session.Send(WorldDown());
                }
                ReloadLater(joinNotify, attempt);
                return false;
            }
            logger.Error("Party {PartyId} does not have a valid leader", info.Id);
            session.Send(PartyPacket.Error(PartyError.s_party_err_not_found));
            return false;
        }

        var party = new Party(info.Id, leader) {
            CreationTime = info.CreationTime,
        };
        ApplyInfo(party, info);
        foreach (PartyMember member in members) {
            party.Members.TryAdd(member.CharacterId, member);
        }

        // The listing is the Load's last row and the client's own listing (OnPartyInfo, partymanager.cpp:1131-1135),
        // so it is set before the Load goes.
        if (info.PartySearch != null) {
            party.Search = new PartySearch(info.PartySearch.Id, info.PartySearch.Name, info.PartySearch.Size) {
                PartyId = party.Id,
                CreationTime = info.PartySearch.CreationTime,
                NoApproval = info.PartySearch.NoApproval,
                LeaderAccountId = info.PartySearch.LeaderAccountId,
                LeaderCharacterId = info.PartySearch.LeaderCharacterId,
                LeaderName = info.PartySearch.LeaderName,
                MemberCount = info.PartySearch.MemberCount,
            };
        }

        lock (partyLock) {
            if (Party != null) {
                return false; // set by the World's own call (LoadMoved) while the members were read
            }
            Party = party;
            session.Send(PartyPacket.Load(party, joinNotify));
        }

        session.Dungeon.SetDungeon(party.DungeonId, party.DungeonLobbyRoomId, party.DungeonSet);

        // Listening happens after loading the party
        foreach (PartyMember member in party.Members.Values) {
            BeginListen(member);
        }

        session.Player.Value.Character.PartyId = party.Id;

        // A member the World gave no information on is not in the Load: it joins once the World has it.
        if (members.Length < info.Members.Count) {
            ReloadLater(joinNotify: false, attempt);
        } else {
            Volatile.Write(ref pendingReload, null);
        }

        CatchUp();
        return true;
    }

    // The party state World sends with the party: the dungeon set and the dungeon match search, so a member who
    // loads the party (relog, channel change, invite) during a search sees it in the Load bits.
    public static void ApplyInfo(Party party, PartyInfo info) {
        party.DungeonSet = info.DungeonSet;
        party.DungeonId = info.DungeonId;
        party.DungeonLobbyRoomId = info.DungeonRoomId;
        party.DungeonMatchKind = (byte) info.DungeonMatchKind;
    }

    // The members' info listeners end with the party (a self leave and an invite's replaced party of one too).
    public void RemoveParty() {
        Volatile.Write(ref pendingReload, null);
        lock (partyLock) {
            if (Party == null) {
                return;
            }

            foreach (PartyMember member in Party.Members.Values) {
                EndListen(member);
            }
            Party = null;
        }
        session.Player.Value.Character.PartyId = 0;
        // A party recall can no longer be answered out of the party.
        session.CloseRecall(RecallScrollType.Party);
    }

    public bool AddMember(PartyMember member) {
        lock (partyLock) {
            if (Party == null || Party.Id != member.PartyId) {
                return false;
            }
            if (!Party.Members.TryAdd(member.CharacterId, member)) {
                return false;
            }

            BeginListen(member);
            session.Send(PartyPacket.Joined(member));
            return true;
        }
    }

    public bool RemoveMember(long characterId, bool isKick, bool isSelf) {
        lock (partyLock) {
            return RemoveMemberLocked(characterId, isKick, isSelf);
        }
    }

    private bool RemoveMemberLocked(long characterId, bool isKick, bool isSelf) {
        if (Party == null) {
            return false;
        }
        if (!Party.Members.TryRemove(characterId, out PartyMember? member)) {
            return false;
        }
        EndListen(member);

        // A kick vote on the departing member ends; a departing voter is taken off the vote, so an answer of theirs
        // no longer counts when the vote ends (World's DropFromVote does the same).
        if (Party.Vote != null) {
            if (Party.Vote.TargetMember?.CharacterId == characterId) {
                EndVote();
            } else {
                Party.Vote.Voters.Remove(characterId);
                Party.Vote.Approvals.Remove(characterId);
                Party.Vote.Disapprovals.Remove(characterId);
            }
        }

        session.Send(isKick ? PartyPacket.Kicked(member.CharacterId) : PartyPacket.Leave(member.CharacterId, isSelf));
        // Nor one from a caller who left the party.
        session.CloseRecall(RecallScrollType.Party, characterId);
        return true;
    }

    public bool UpdateLeader(long newLeaderCharacterId) {
        lock (partyLock) {
            return UpdateLeaderLocked(newLeaderCharacterId);
        }
    }

    private bool UpdateLeaderLocked(long newLeaderCharacterId) {
        if (Party == null) {
            return false;
        }

        PartyMember? leader = Party.Members.Values.SingleOrDefault(member => member.CharacterId == newLeaderCharacterId);
        if (leader == null) {
            logger.Error("Party {PartyId} does not have a valid leader", Party.Id);
            session.Send(PartyPacket.Error(PartyError.s_party_err_not_found));
            return false;
        }

        Party.LeaderCharacterId = leader.CharacterId;
        Party.LeaderAccountId = leader.Info.AccountId;
        Party.LeaderName = leader.Info.Name;

        session.Send(PartyPacket.NotifyUpdateLeader(newLeaderCharacterId));
        return true;
    }

    // notify: tell the client even for a party of one (World's dungeon match party of one whose search ended).
    public bool Disband(bool notify = false) {
        lock (partyLock) {
            if (Party == null) {
                return false;
            }

            if (Party.Members.Count > 1 || notify) {
                session.Send(PartyPacket.Disband());
            }
            RemoveParty();
            return true;
        }
    }

    // World moved this player into a party (a dungeon match join or merge, or the party of one made for a solo
    // searcher): the old party goes without a packet (the client's Load replaces it) and the new one is loaded.
    public void LoadMoved(int partyId) {
        RemoveParty();
        Load(new PartyInfoRequest { PartyId = partyId }, joinNotify: true, "after a move");
        // An answer the session still waits for may name the party it was moved out of (CatchUp).
        Interlocked.Exchange(ref session.PartyChangeMissed, 1);
    }

    public void CheckDisband() {
        if (Party == null) {
            return;
        }

        // Sent at logout, after the session is saved: an unreachable World is only logged, so the logout still ends.
        try {
            world.Party(new PartyRequest {
                Disband = new PartyRequest.Types.Disband {
                    PartyId = Id,
                },
                RequestorId = session.CharacterId,
            });
        } catch (RpcException ex) {
            logger.Error(ex, "Party {Id}: the disband at logout failed for {CharacterId}", Id, session.CharacterId);
        }
    }

    public void StartReadyCheck(long characterId, int voteId) {
        if (Party == null) {
            return;
        }

        Party.LastVoteTime = DateTime.Now.ToEpochSeconds();
        // The online members, as World counts them.
        long[] voters = Party.Members.Values
            .Where(member => member.Info.Online || member.CharacterId == characterId)
            .Select(member => member.CharacterId)
            .ToArray();
        Party.Vote = new PartyVote(PartyVoteType.ReadyCheck, voters, characterId) {
            Id = voteId,
            EndTime = VoteEndTime(Party.LastVoteTime),
        };
        session.Send(PartyPacket.StartVote(Party.Vote));
    }

    public void ReadyCheckReply(long characterId, bool ready) {
        if (Party?.Vote == null) {
            return;
        }

        if (!Party.Members.TryGetValue(characterId, out PartyMember? member)) {
            return;
        }

        if (Party.Vote.Approvals.Contains(characterId) ||
            Party.Vote.Disapprovals.Contains(characterId)) {
            return;
        }

        if (ready) {
            Party.Vote.Approvals.Add(characterId);
        } else {
            Party.Vote.Disapprovals.Add(characterId);
        }

        session.Send(PartyPacket.ReadyCheck(characterId, ready));
    }

    public void EndVote() {
        if (Party?.Vote == null) {
            return;
        }

        if (Party.Vote.Type == PartyVoteType.Kick &&
            Party.Vote.VotesNeeded > Party.Vote.Approvals.Count) {
            session.Send(PartyPacket.PartyNotice(PartyMessage.s_party_vote_rejected_kick_user));
        }

        session.Send(PartyPacket.EndVote());
        Party.Vote = null;
    }

    public void ExpiredVote() {
        if (Party?.Vote == null) {
            return;
        }

        // The expired notice only: a kick vote that ran out was not rejected.
        session.Send(PartyPacket.PartyNotice(PartyMessage.s_party_vote_expired));
        session.Send(PartyPacket.EndVote());
        Party.Vote = null;
    }

    public void StartVoteKick(long requestorId, long targetId, ICollection<long> receiverIds, int voteId) {
        if (Party == null) {
            return;
        }

        if (!Party.Members.TryGetValue(targetId, out PartyMember? target)) {
            return;
        }

        Party.LastVoteTime = DateTime.Now.ToEpochSeconds();
        Party.Vote = new PartyVote(PartyVoteType.Kick, receiverIds, requestorId) {
            Id = voteId,
            TargetMember = target,
            EndTime = VoteEndTime(Party.LastVoteTime),
        };
        session.Send(PartyPacket.StartVote(Party.Vote));
    }

    // World ends both kinds of vote after PartyVoteReadyDurationSeconds.
    private long VoteEndTime(long startTime) =>
        startTime + session.ServerTableMetadata.ConstantsTable.PartyVoteReadyDurationSeconds;

    public void SetDungeon(int dungeonId, int dungeonRoomId, bool set, bool matched = false, bool runEnded = false) {
        if (Party == null) {
            return;
        }
        Party.DungeonId = dungeonId;
        Party.DungeonLobbyRoomId = dungeonRoomId;
        Party.DungeonSet = set;
        session.Dungeon.SetDungeon(dungeonId, dungeonRoomId, set);

        session.Send(PartyPacket.DungeonReset(set, dungeonId));
        if (set && dungeonId != 0 && matched) {
            // The dungeon matchmaker made the room: every member, the leader too, gets the match box, whose OK
            // enters the party's room (RoomDungeon 3).
            session.Send(PartyPacket.PartySearchDungeon());
        } else if (set && dungeonId != 0 && Party.LeaderCharacterId != session.CharacterId) {
            // The leader made a dungeon room: the client asks this member whether to enter it.
            session.Send(PartyPacket.DungeonRoomCreate(dungeonId));
        }
        // A room cleared because its run ended was not reset by the leader: no reset notice (chosen here).
        if (Party.DungeonId == 0 && !runEnded) {
            session.Send(PartyPacket.PartyNotice(PartyMessage.s_field_enteracne_party_notify_reset_dungeon, "Field_Enterance_Reset_Dungeon"));
        }
    }

    // The party's dungeon match search started or ended (World DungeonMatch).
    public void SetDungeonMatch(byte kind, bool registered) {
        if (Party == null) {
            return;
        }
        Party.DungeonMatchKind = registered ? kind : (byte) 0;
        session.Send(PartyPacket.PartySearch(kind, registered));
    }

    // The party members of the player's guild (the player among them), for a condition's guildPartyCount. A player
    // in no guild has none: guildless members (guild id 0) are not one guild.
    public int GuildMemberCount() {
        long guildId = session.Player.Value.Character.GuildId;
        if (guildId == 0) {
            return 0;
        }
        return Party?.Members.Values.Count(member => member.Info.GuildId == guildId) ?? 0;
    }

    public void SetPartySearch(PartySearch? partySearch) {
        if (Party == null) {
            return;
        }

        if (partySearch != null && Party.Id != partySearch.PartyId) {
            logger.Error("Party {PartyId} does not match search info {SearchPartyId}", Party.Id, partySearch.PartyId);
            session.Send(PartyPacket.Error(PartyError.s_party_err_not_found));
            return;
        }

        Party.Search = partySearch;
        session.Send(PartyPacket.LoadPartySearchListing(Party));
    }

    public PartyMember? GetMember(string name) {
        return Party?.Members.Values.FirstOrDefault(member => member.Name == name);
    }

    public PartyMember? GetMember(long characterId) {
        if (Party?.Members.TryGetValue(characterId, out PartyMember? member) == true) {
            return member;
        }

        return null;
    }

    #region PlayerInfo Events
    private void BeginListen(PartyMember member) {
        // Clean up previous token if necessary
        if (member.TokenSource != null) {
            logger.Warning("BeginListen called on Member {Id} that was already listening", member.CharacterId);
            EndListen(member);
        }

        member.TokenSource = CancellationTokenSource.CreateLinkedTokenSource(tokenSource.Token);
        CancellationToken token = member.TokenSource.Token;
        var listener = new PlayerInfoListener(UpdateField.Party, (type, info) => SyncUpdate(token, member.CharacterId, type, info));
        session.PlayerInfo.Listen(member.Info.CharacterId, listener);
    }

    private void EndListen(PartyMember member) {
        member.TokenSource?.Cancel();
        member.TokenSource?.Dispose();
        member.TokenSource = null;
    }

    // Two dungeon limit tables with the same dungeons and the same limit for each.
    internal static bool SameLimits(IReadOnlyDictionary<int, DungeonEnterLimit> before, IReadOnlyDictionary<int, DungeonEnterLimit> after) {
        if (before.Count != after.Count) {
            return false;
        }
        foreach ((int dungeonId, DungeonEnterLimit limit) in before) {
            if (!after.TryGetValue(dungeonId, out DungeonEnterLimit other) || other != limit) {
                return false;
            }
        }
        return true;
    }

    // The party is told once that a member is under a tombstone: when the member goes from alive to dead.
    internal static bool DiedNow(DeathState before, DeathState after) {
        return before == DeathState.Alive && after != DeathState.Alive;
    }

    // Updates of one player reach the listeners from whichever thread delivers them. The compare with the state
    // before an update and the update itself run as one step, or two updates that overlap both see the change and
    // send it.
    private readonly object syncLock = new();

    private bool SyncUpdate(CancellationToken cancel, long id, UpdateField type, IPlayerInfo info) {
        lock (syncLock) {
            return SyncUpdateLocked(cancel, id, type, info);
        }
    }

    private bool SyncUpdateLocked(CancellationToken cancel, long id, UpdateField type, IPlayerInfo info) {
        if (cancel.IsCancellationRequested || Party == null || !Party.Members.TryGetValue(id, out PartyMember? member)) {
            return true;
        }

        bool wasOnline = member.Info.Online;
        var previousDungeonLimits = new Dictionary<int, DungeonEnterLimit>(member.Info.DungeonEnterLimits);
        DeathState previousDeathState = member.Info.DeathState;

        member.Info.Update(type, info);

        // Only the fields the party displays pick the member packet: Health/Death alone send UpdateStats (mode 0x13,
        // CPartyManager::FUN_14162dfc0), and any other party field (GearScore, Level, Job, Map, ...) sends Update. The
        // dungeon limits have a packet of their own, UpdateDungeonInfo (mode 0x0e, OnPartyMemberCounters) below, so they
        // pick no member packet, alone or in one update with the health.
        UpdateField memberType = type & UpdateField.Party & ~UpdateField.Dungeon;
        if (memberType != UpdateField.None) {
            bool statsOnly = (memberType & ~(UpdateField.Health | UpdateField.Death)) == UpdateField.None;
            session.Send(statsOnly ? PartyPacket.UpdateStats(member) : PartyPacket.Update(member));
        }

        if (DiedNow(previousDeathState, member.Info.DeathState)) {
            session.Send(PartyPacket.Tombstone(member.CharacterId, member.Info.DeathState == DeathState.Metal));
            logger.Information("Party {PartyId}: member {MemberId} is down, notice sent to {CharacterId}", Party.Id, member.CharacterId, session.CharacterId);
        }

        if (!SameLimits(previousDungeonLimits, member.Info.DungeonEnterLimits)) {
            session.Send(PartyPacket.UpdateDungeonInfo(member));
        }

        if (session.CharacterId != member.CharacterId && member.Info.Online != wasOnline) {
            session.Send(member.Info.Online
                ? PartyPacket.NotifyLogin(member)
                : PartyPacket.NotifyLogout(member.CharacterId));
        }
        return false;
    }
    #endregion
}
