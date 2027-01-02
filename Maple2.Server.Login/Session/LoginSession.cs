using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Global.Service;
using Maple2.Server.World.Service;
using static Maple2.Model.Error.CharacterCreateError;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Login.Session;

public class LoginSession : Core.Network.Session {
    protected override PatchType Type => PatchType.Delete;

    // A login connection also offers web login when the ticket endpoint is set, and the making of accounts when the
    // server takes that and one of the two logins is there to use them, the server's own data when it has some, and its
    // words for the server list when its owner wrote any.
    protected override ExtensionSet Offer {
        get {
            ExtensionSet offer = ExtensionSet.Implemented;
            if (Target.LoginTicketUrl.Length > 0) {
                offer = offer.Union(ExtensionSet.Of(ServerExtension.WebLogin));
            }
            if (Target.Register != RegisterMode.Off && (Target.PasswordLogin || Target.LoginTicketUrl.Length > 0)) {
                offer = offer.Union(ExtensionSet.Of(ServerExtension.Register));
            }
            if (ServerData.Current != null) {
                offer = offer.Union(ExtensionSet.Of(ServerExtension.ServerData));
            }
            if (ServerInfo.Current != null) {
                offer = offer.Union(ExtensionSet.Of(ServerExtension.ServerInfo));
            }
            return offer;
        }
    }

    // The pack the client said it runs with (ExtensionCommand.ServerData); null until it did.
    public byte[]? DataLaid { get; set; }

    // The return after a planned restart (ExtensionCommand.ServerRestart): this connection's two numbers, then the note.
    public ReturnLogin? Return { get; set; }

    // True when this server's players need its data and a client that agreed on the extension runs without it, or with
    // another pack. Our client asks its player before it logs in, so this is for one that logs in all the same. A client without the
    // extension is never held: the original one can not have the pack.
    public bool LacksServerData => Extensions.Has(ServerExtension.ServerData) && ServerData.Current is { Needed: true } data && !data.Is(DataLaid);

    // The server list's asks this connection had answered (ExtensionCommand.ServerInfo): each once.
    public bool InfoSent { get; set; }
    public bool PictureSent { get; set; }

    private bool disposed;
    public readonly LoginServer Server;

    public new long AccountId { get; private set; }
    public new long CharacterId { get; private set; } // Used only as a temporary variable
    public Guid MachineId { get; private set; }
    protected override bool LoggedIn => AccountId != 0;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required WorldClient World { private get; init; }
    public required GameStorage GameStorage { private get; init; }
    // ReSharper restore All
    #endregion

    // Set by ListCharacters; null until the character list was sent.
    private Account account = null!;
    // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
    public bool HasAccount => account != null;
    public int MaxCharacters => account.MaxCharacters;

    // When the connection was opened (Environment.TickCount64).
    public readonly long OpenedMs = Environment.TickCount64;

    public int ServerTick;
    public int ClientTick;

    public LoginSession(TcpClient tcpClient, LoginServer server) : base(tcpClient) {
        Server = server;
        State = SessionState.ChangeMap;
    }

    // Set when the client left the character list (RequestServerList): after a LoginToGame that succeeded or on the
    // back-to-server-list button. The account's entry is released then, so another login of the account may get in
    // while this socket stays open (the client keeps it on the server list until it picks a server); this session
    // no longer acts for the account (LeftCharacterListRefuses), else it could delete or create next to that login.
    public bool LeftCharacterList { get; private set; }

    public void LeaveCharacterList() {
        LeftCharacterList = true;
        Server.Release(this);
    }

    // True, and the session is cut, when a packet that acts for the account comes after the client left the character
    // list. The client sends none of them from the server list (it logs in anew on a new connection first).
    public bool LeftCharacterListRefuses(string what) {
        if (!LeftCharacterList) {
            return false;
        }
        Logger.Warning("{What} from account {AccountId} after it left the character list: cut", what, AccountId);
        Cut();
        return true;
    }

    // True, and the session is cut, when a login or a move key comes on a socket that already holds an account. The
    // client logs in once per connection; the entry of the account it holds is released first, so the cut never
    // leaves it behind (an entry naming a closed socket answers every later login of that account AlreadyLogin).
    public bool ReauthRefuses(string what) {
        if (AccountId == 0) {
            return false;
        }
        Logger.Warning("{What} on a socket that holds account {AccountId}: cut", what, AccountId);
        Server.Release(this);
        Cut();
        return true;
    }

    public void Init(long accountId, Guid machineId) {
        // The table entry follows the account: an entry of the account this socket held before goes first.
        if (AccountId != 0 && AccountId != accountId) {
            Server.Release(this);
        }
        AccountId = accountId;
        MachineId = machineId;

        State = SessionState.Connected;
        Server.OnConnected(this);
    }

    // True when this caller took the lock (and gives it back); a lock not taken may be another holder's.
    // token: the take's, which the release passes back (0 when not taken).
    private bool AcquireLock(long accountId, out long token, int maxRetries = 3) {
        token = 0;
        long mine = AccountLockToken.New();
        int retryCount = 0;
        const int backoffMs = 500;

        while (retryCount < maxRetries) {
            LockResponse? response;
            try {
                response = World.AcquireLock(new LockRequest {
                    AccountId = accountId,
                    Token = mine,
                });
            } catch (RpcException ex) when (ChannelRegisterRules.WorldGone(ex.StatusCode)) {
                // A world that is down (stopped before this server) holds no locks and grants none, one that does not
                // answer in time is not asked again. The character list is read without the lock, as after the
                // retries below; a throw here would end the login.
                Logger.Warning("World unavailable ({Status}); lock for account {AccountId} not taken", ex.StatusCode, accountId);
                // It may still carry the ask out once it goes on, or has done so before the connection went, and nobody
                // would give that lock back.
                AccountLockToken.GiveBack(World, accountId, mine);
                return false;
            }

            if (string.IsNullOrEmpty(response.Error)) {
                token = response.Token;
                return true;
            }

            retryCount++;
            Thread.Sleep(backoffMs);
        }

        Logger.Error("Failed to acquire lock for account {AccountId} after {MaxRetries} retries", accountId, maxRetries);
        return false;
    }

    private void ReleaseLock(long accountId, long token) {
        try {
            LockResponse response = World.ReleaseLock(new LockRequest {
                AccountId = accountId,
                Token = token,
            });
            if (!string.IsNullOrEmpty(response.Error)) {
                Logger.Warning("Failed to release lock for account {AccountId}: {ErrorMessage}", accountId, response.Error);
            }
        } catch (RpcException ex) when (ex.StatusCode == StatusCode.Unavailable) {
            // The world keeps its locks in memory: a world that is down (stopped before this server) holds none.
            Logger.Warning("World unavailable; lock for account {AccountId} not released", accountId);
        } catch (RpcException ex) when (ex.StatusCode == StatusCode.DeadlineExceeded) {
            Logger.Warning("World not answering; lock for account {AccountId} given back later", accountId);
            AccountLockToken.GiveBack(World, accountId, token);
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to release lock for account {AccountId}", accountId);
        }
    }

    // The login's game events: the table's active ones the login screens read, and a LoginNotice while the GM notice
    // config has the login notice on and the table has none (NoticeRules).
    public void SendEvents() {
        List<GameEvent> events = Server.GetEvents().Where(SentAtLogin).ToList();
        if (!events.Any(gameEvent => gameEvent.Metadata.Data is LoginNotice) && LoginNoticeOn()) {
            events.Add(NoticeRules.LoginNoticeEvent(DateTime.Now));
        }
        Send(GameEventPacket.Load(events.ToArray()));
    }

    // The character select loads a lobby map, so the client counts the world as loaded there
    // (WorldService::FUN_141bcfbd0 @0x141bcfbd0): an event whose OnStart opens its widget once the world is loaded
    // (GameEventSnowmanCli @0x140ce5470, GameEventDTRewardCli @0x140ce2de0) would open it over the character list. The
    // login screens read only the lobby map (CSceneStateMulti::GetLobbyMap @0x14174ff70), the login notice and the
    // burning levelup rows (UICharacterListDialog::IsBurningLevelupEventRunning @0x1418ed650, AttachBurningLevelupIcons
    // @0x1418ef700); the others start when the game server sends them at field entry.
    public static bool SentAtLogin(GameEvent gameEvent) =>
        gameEvent.Metadata.Type is GameEventType.LobbyMap or GameEventType.LoginNotice or GameEventType.BurningLevelup;

    private bool LoginNoticeOn() {
        try {
            return World.Admin(new AdminRequest {
                Notice = new AdminRequest.Types.Notice {
                    Kind = NoticeRules.Login,
                    Action = NoticeRules.Status,
                },
            }).NoticeLogin;
        } catch (RpcException ex) {
            Logger.Warning(ex, "World unavailable; no login notice");
            return false;
        }
    }

    // sendChannelLoad: the list of the server list login (LoginHandler's ServerList), where a client that agreed on the
    // channel load reads it. The list at ServerEnter (back to the character list) has no channel to pick, so none is sent,
    // and a World that does not answer leaves its channels out: the characters still follow.
    public void ListServers(long accountId, bool sendChannelLoad = false) {
        ChannelsResponse response;
        try {
            response = World.Channels(new ChannelsRequest());
        } catch (RpcException ex) when (!sendChannelLoad) {
            Logger.Warning("Server list sent without channels: {Status}", ex.StatusCode);
            response = new ChannelsResponse();
        }
        int characters;
        using (GameStorage.Request db = GameStorage.Context()) {
            characters = db.CountCharacters(accountId);
        }
        Send(BannerListPacket.Load(Server.GetSystemBanners()));
        Send(ServerListPacket.Load(Target.SERVER_NAME, [new IPEndPoint(Target.LoginIp, Target.LoginPort)], response.Channels, characters, response.Online));
        // A client that agreed on the channel load gets it with the list it draws the channels from.
        if (sendChannelLoad) {
            ExtensionHandler<LoginSession>.SendChannelLoad(this, response);
        }
    }

    // The World's channel list for the channel load extension, or null when the World does not answer.
    public ChannelsResponse? ChannelsForLoad() {
        try {
            return World.Channels(new ChannelsRequest(), deadline: DateTime.UtcNow.Add(ExtensionHandler<LoginSession>.ChannelsDeadline));
        } catch (RpcException ex) {
            Logger.Warning("No channel load or player count: the world did not answer ({Status})", ex.StatusCode);
            return null;
        }
    }

    public void ListCharacters() {
        using GameStorage.Request db = GameStorage.Context();
        // The read goes on without the lock (it only reads); only a lock this read took is given back.
        bool locked = AcquireLock(AccountId, out long lockToken);
        Account? readAccount;
        IList<Character>? characters;
        try {
            (readAccount, characters) = db.ListCharacters(AccountId);
        } finally {
            if (locked) {
                ReleaseLock(AccountId, lockToken);
            }
        }
        if (readAccount == null || characters == null) {
            throw new InvalidOperationException($"Failed to load characters for account: {AccountId}");
        }

        account = readAccount;
        var entries = new List<(Character, IDictionary<ItemGroup, List<Item>>)>();
        foreach (Character character in characters) {
            IDictionary<ItemGroup, List<Item>> equips =
                db.GetItemGroups(character.Id, ItemGroup.Gear, ItemGroup.Outfit, ItemGroup.Outfit2, ItemGroup.Badge);
            entries.Add((character, equips));
        }

        // The character list reads the account's burning levelup values (GameEventUserValue in CSceneStateMulti):
        // its popup and icons test 2000 and 2001. Sent only while such an event runs.
        List<GameEventUserValue> burningValues = BurningLevelupValues(db);
        if (burningValues.Count > 0) {
            Send(GameEventUserValuePacket.Load(burningValues));
        }
        Send(CharacterListPacket.SetMax(account.MaxCharacters, Constant.ServerMaxCharacters));
        Send(CharacterListPacket.StartList());
        // Send each character data
        Send(CharacterListPacket.AddEntries(account, entries));
        Send(CharacterListPacket.EndList(characters.Any(character => IsRenameDue(character.Name))));
    }

    // The token of this login's upload address (GameStorage.NewUploadToken); null when it could not be stored: the
    // login goes on with the plain address.
    public string? NewUploadToken() {
        try {
            using GameStorage.Request db = GameStorage.Context();
            return db.NewUploadToken(AccountId);
        } catch (Exception ex) {
            Logger.Error(ex, "No upload token stored for account {AccountId}", AccountId);
            return null;
        }
    }

    private List<GameEvent> BurningLevelupEvents() {
        return Server.GetEvents().Where(gameEvent => gameEvent.Metadata.Data is BurningLevelup).ToList();
    }

    // The account's 2000-2004 values of the running burning levelup events, unexpired once moved to the event's
    // current end (EventValueRules.FollowEventEnd, as the game server loads them): a re-ingest that moved a replayed
    // event's end keeps the pick of that run.
    private List<GameEventUserValue> BurningLevelupValues(GameStorage.Request db) {
        return BurningLevelupRules.LoginValues(db.GetAccountEventValues(AccountId), BurningLevelupEvents(),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    // EventReward 16 (Login EventRewardHandler): the character picked in the popup after a create. The event is
    // the one the popup offers (BurningLevelupRules.CheckPick); the pick is the account's 2000 value of it, kept
    // until the event's end. The Update of 2000, then the reply with the id: the client attaches the burning icon.
    // A refusal (no such event, another account's or a deleted character, a level at or past the end) sends
    // nothing: the client has no refusal reply.
    public void PickBurningLevelup(long characterId) {
        using GameStorage.Request db = GameStorage.Context();
        Character? character = db.GetCharacter(characterId, AccountId);
        bool owned = character != null && character.DeleteTime == default;
        List<GameEventUserValue> values = BurningLevelupValues(db);
        (BurningLevelupRules.Pick result, GameEvent? gameEvent) = BurningLevelupRules.CheckPick(BurningLevelupEvents(), owned,
            character?.Level ?? 0, character == null ? 0 : (int) character.Job.Code(),
            eventId => values.FirstOrDefault(value => value.EventId == eventId && value.Type == GameEventUserValueType.BurningLevelupCharacter)?.Long() ?? 0,
            (eventId, type) => values.Any(value => value.EventId == eventId && value.Type == type && BurningLevelupRules.IsSet(value.Value)));
        if (result != BurningLevelupRules.Pick.Ok || gameEvent == null) {
            Logger.Debug("Burning levelup pick of {CharacterId} by account {AccountId} refused: {Result}", characterId, AccountId, result);
            return;
        }

        var picked = new GameEventUserValue(GameEventUserValueType.BurningLevelupCharacter, gameEvent.EndTime, gameEvent.Id);
        picked.SetValue(characterId.ToString());
        if (!db.SaveAccountEventValues(AccountId, [picked])) {
            Logger.Error("Failed to store the burning levelup pick of {CharacterId} by account {AccountId}", characterId, AccountId);
            return;
        }
        Send(GameEventUserValuePacket.Update(picked));
        Send(BurningLevelupPacket.Picked(characterId));
    }

    // The set-character popup's text (setCharacterPopupStringKey): one burning character per account, changed only
    // when it is deleted. The delete of the picked character frees the pick (2000) of each running event it was
    // picked for, unless the event is completed (2001) or its jumping is done (2004: the jumping item's text, no
    // other pick after the jump even after a delete), and the jumping item notice (2003), so the next character
    // gets the item. The Updates go to the client, whose popup then offers the event again.
    public void ReleaseBurningLevelup(GameStorage.Request db, long characterId) {
        List<GameEventUserValue> values = BurningLevelupValues(db);
        bool Flag(int eventId, GameEventUserValueType type) =>
            values.Any(value => value.EventId == eventId && value.Type == type && BurningLevelupRules.IsSet(value.Value));
        foreach (GameEvent gameEvent in BurningLevelupEvents()) {
            long picked = values.FirstOrDefault(value => value.EventId == gameEvent.Id && value.Type == GameEventUserValueType.BurningLevelupCharacter)?.Long() ?? 0;
            if (!BurningLevelupRules.ReleasesPick((BurningLevelup) gameEvent.Metadata.Data, picked, characterId,
                    Flag(gameEvent.Id, GameEventUserValueType.BurningLevelupReached), Flag(gameEvent.Id, GameEventUserValueType.BurningLevelupJumpingDone))) {
                continue;
            }
            var released = new List<GameEventUserValue>();
            foreach (GameEventUserValueType type in new[] { GameEventUserValueType.BurningLevelupCharacter, GameEventUserValueType.BurningLevelupJumpingNotify }) {
                var value = new GameEventUserValue(type, gameEvent.EndTime, gameEvent.Id);
                value.SetValue("0");
                released.Add(value);
            }
            if (!db.SaveAccountEventValues(AccountId, released)) {
                Logger.Error("Failed to free the burning levelup pick of deleted {CharacterId} by account {AccountId}", characterId, AccountId);
                continue;
            }
            foreach (GameEventUserValue value in released) {
                Send(GameEventUserValuePacket.Update(value));
            }
        }
    }

    // No server path stores a name longer than the limit; a row that has one (written by hand, or kept from another
    // region's limit) must be renamed before it enters. The client's test counts the length first, so a long name
    // with a character the region does not allow is due as well.
    public static bool IsRenameDue(string name) {
        return NameChangeRules.IsRenameDue(NameValidator.CharacterNameScanWidth(name, Target.LOCALE), Constant.CharacterNameLengthMax);
    }

    public void CreateCharacter(Character createCharacter, List<Item> createOutfits) {
        using GameStorage.Request db = GameStorage.Context();
        db.BeginTransaction();
        // A step that fails sends the create error and returns; the request's dispose rolls back what was written.
        Character? character = db.CreateCharacter(createCharacter);
        if (character == null) {
            // The name check passed before the save; a create of the same name that saved in between makes this save
            // hit the unique name index. The client gets the taken-name answer of the check, not the system error.
            if (IsNameTaken(createCharacter.Name)) {
                Send(CharacterListPacket.CreateError(s_char_err_already_taken));
                return;
            }
            Logger.Error("Failed to create character {Name} of account {AccountId}", createCharacter.Name, AccountId);
            Send(CharacterListPacket.CreateError(s_char_err_system));
            return;
        }
        CharacterId = character.Id;

        var unlock = new Unlock();

        foreach (int emoteId in Constant.DefaultEmotes) {
            unlock.Emotes.Add(emoteId);
        }
        character.AchievementInfo = db.GetAchievementInfo(AccountId, character.Id);
        character.PremiumTime = account.PremiumTime;

        // The unlocks, the first skill tab and the config: a character without them is half made.
        if (!db.InitNewCharacter(character.Id, unlock)) {
            Logger.Error("Failed to set up new character {CharacterId}", character.Id);
            Send(CharacterListPacket.CreateError(s_char_err_system));
            return;
        }

        foreach (Item item in createOutfits) {
            item.Transfer?.Bind(character);
        }
        List<Item>? outfits = db.CreateItems(character.Id, createOutfits.ToArray());
        // The running CharacterFirstConnect rows mail the new character (KR 110000: the beginner guide).
        bool mailed = true;
        foreach (Mail mail in EventMailRules.FirstConnect(Server.GetEvents().Select(gameEvent => gameEvent.Metadata), character.Id)) {
            mailed &= db.CreateMail(mail) != null;
        }

        if (outfits == null || !mailed || !db.Commit()) {
            Send(CharacterListPacket.CreateError(s_char_err_system));
            return;
        }

        // The character is stored: a failure from here on is logged, not answered with the create error.
        try {
            Send(CharacterListPacket.SetMax(account.MaxCharacters, Constant.ServerMaxCharacters));
            Send(CharacterListPacket.AppendEntry(account, character,
                new Dictionary<ItemGroup, List<Item>> {
                    { ItemGroup.Outfit, outfits },
                }));
        } catch (Exception ex) {
            Logger.Error(ex, "Created character {CharacterId}: its entry was not sent", character.Id);
        }
    }

    // Read on a new context: the failed save leaves its own context with the refused row tracked.
    private bool IsNameTaken(string name) {
        using GameStorage.Request db = GameStorage.Context();
        return db.GetCharacterId(name) != 0;
    }

    #region Dispose
    ~LoginSession() => Dispose(false);

    protected override void Dispose(bool disposing) {
        if (disposed) return;
        disposed = true;

        try {
            Server.OnDisconnected(this);
        } catch (Exception ex) {
            Logger.Debug(ex, "Error during LoginSession.OnDisconnected");
        }

        State = SessionState.Disconnected;

        try {
            base.Dispose(disposing);
        } catch (Exception ex) {
            Logger.Debug(ex, "Error during LoginSession base disposal");
        }
    }
    #endregion
}
