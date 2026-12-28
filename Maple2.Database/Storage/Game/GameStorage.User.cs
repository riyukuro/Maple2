using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maple2.Database.Extensions;
using Maple2.Database.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager.Config;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Account = Maple2.Model.Game.Account;
using Character = Maple2.Model.Game.Character;
using SkillMacro = Maple2.Model.Game.SkillMacro;
using SkillBook = Maple2.Model.Game.SkillBook;
using SkillTab = Maple2.Model.Game.SkillTab;
using SkillPoint = Maple2.Model.Game.SkillPoint;
using Wardrobe = Maple2.Model.Game.Wardrobe;
using Mail = Maple2.Model.Game.Mail;
using Home = Maple2.Model.Game.Home;
using HomeLayout = Maple2.Database.Model.HomeLayout;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request : IPlayerInfoProvider {
        public Account? GetAccount(long accountId) {
            return Context.Account.Find(accountId);
        }

        // The account birthday (Account.Birthday), written at once: only this column, so the session's next save
        // writes the same value and nothing else of the account changes here. False when there is no such account.
        public bool SetAccountBirthday(long accountId, long birthday) {
            try {
                if (Context.Database.IsRelational()) {
                    return Context.Account.Where(account => account.Id == accountId)
                        .ExecuteUpdate(update => update.SetProperty(account => account.Birthday, birthday)) == 1;
                }
                Model.Account? model = Context.Account.AsTracking().FirstOrDefault(account => account.Id == accountId);
                if (model == null) {
                    return false;
                }
                model.Birthday = birthday;
                return Context.TrySaveChanges();
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to set the birthday of account {AccountId}", accountId);
                return false;
            }
        }

        public Account? GetAccount(string username) {
            return Context.Account
                .FirstOrDefault(account => account.Username == username);
        }

        public Account? GetAccountByCharacterName(string name) {
            long accountId = Context.Character.Where(character => character.Name.ToLower() == name.ToLower())
                .Select(character => character.AccountId)
                .FirstOrDefault();

            return accountId == 0 ? null : GetAccount(accountId);
        }

        public bool VerifyPassword(long accountId, string password) {
            return PasswordMatches(password, GetPasswordHash(accountId));
        }

        // For a check with PasswordMatches once the database connection is given back: the check is slow.
        public string? GetPasswordHash(long accountId) {
            return Context.Account.Find(accountId)?.Password;
        }

        // An account row with no password (made by hand) takes any password on a test server (TestAccounts) and none
        // otherwise.
        public static bool PasswordMatches(string password, string? hash) {
            if (string.IsNullOrEmpty(hash)) {
                return TestAccounts.Enabled;
            }
            return BCrypt.Net.BCrypt.Verify(password, hash);
        }

        // A refusal with no account to check (an unknown id) takes the time of a password check, so the answer time does
        // not tell an unknown id from a wrong password. The check is against a hash of the cost CreateAccount uses.
        public static void VerifyNoAccount(string password) {
            BCrypt.Net.BCrypt.Verify(password, NoAccountHash.Value);
        }

        private static readonly Lazy<string> NoAccountHash = new(() => HashPassword(Guid.NewGuid().ToString("N")));

        public bool UpdateMachineId(long accountId, Guid machineId) {
            Model.Account? account = Context.Account.Find(accountId);
            if (account == null) {
                return false;
            }
            account.MachineId = machineId;
            Context.Account.Update(account);

            return Context.TrySaveChanges();
        }

        public (Account?, IList<Character>?) ListCharacters(long accountId) {
            Model.Account? model = Context.Account
                .Include(account => account.Characters)
                .FirstOrDefault(account => account.Id == accountId);
            if (model == null) {
                return (null, null);
            }

            // In creation order: the client lists the characters as sent, and appends a new one at the end
            // (UICharacterListDialog::OnCharacterListPacket, modes 0 and 1).
            IList<Character>? characters = model.Characters?.OrderBy(c => c.Id).Select<Model.Character, Character>(c => c).ToList();
            if (characters != null) {
                foreach (Character character in characters) {
                    character.AchievementInfo = GetAchievementInfo(accountId, character.Id);
                }
            }

            return (model, characters);
        }

        // The highest level stored for the account's characters, 0 without one.
        public short GetHighestLevel(long accountId) {
            return Context.Character.Where(character => character.AccountId == accountId)
                .Max(character => (short?) character.Level) ?? 0;
        }

        public int CountCharacters(long accountId) {
            return Context.Character.Count(character => character.AccountId == accountId);
        }

        // An outdoor plot (a bought ugc map, not the home) is the account's: BuyPlot writes the account id as owner.
        public bool OwnsOutdoorPlot(long accountId) {
            // A plot past its expiry is no longer owned, even before World takes it back (FieldPlotExpiryCheck).
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return Context.UgcMap.Any(map => map.OwnerId == accountId && !map.Indoor && map.ExpiryTime >= now);
        }

        // LastModified is the row version (ON UPDATE CURRENT_TIMESTAMP): assigning it to itself keeps its value, so an
        // online character's next save still matches it instead of hitting a concurrency conflict, and the last-online
        // time read from it is not moved to the World's start.
        public void SetAllCharacterToOffline() {
            Context.Database.ExecuteSqlRaw("UPDATE `character` SET Channel = -1, LastModified = LastModified WHERE Channel <> -1");
        }

        // A character that left this channel without a save that says so (a client that is gone in the middle of a move,
        // the return to the character list). A row that names another channel is a login there since and stays; the row
        // version is kept as above.
        public void SetCharacterOffline(long characterId, short channel) {
            if (Context.Database.IsRelational()) {
                Context.Database.ExecuteSqlRaw("UPDATE `character` SET Channel = -1, LastModified = LastModified WHERE Id = {0} AND Channel = {1}",
                    characterId, channel);
                return;
            }

            Model.Character? row = Context.Character.AsTracking().FirstOrDefault(row => row.Id == characterId && row.Channel == channel);
            if (row != null) {
                row.Channel = -1;
                Context.SaveChanges();
            }
        }

        //  If accountId is specified, only characters for the account will be returned.
        public Character? GetCharacter(long characterId, long accountId = -1) {
            if (accountId < 0) {
                Character? characterFind = Context.Character.Find(characterId);
                if (characterFind != null) {
                    characterFind.AchievementInfo = GetAchievementInfo(accountId, characterId);
                    characterFind.MarriageInfo = GetMarriageInfo(characterId);
                }
                return characterFind;
            }

            // Limit character fetching to those owned by account.
            Character? character = Context.Character.FirstOrDefault(character =>
                character.Id == characterId && character.AccountId == accountId);
            if (character != null) {
                character.AchievementInfo = GetAchievementInfo(accountId, characterId);
                character.MarriageInfo = GetMarriageInfo(characterId);
                Account? accountFind = Context.Account.Find(accountId);
                character.PremiumTime = accountFind?.PremiumTime ?? 0;
            }
            return character;
        }

        // The account id of each of the ids that is a character.
        public Dictionary<long, long> GetCharacterAccounts(ICollection<long> characterIds) {
            return Context.Character.Where(character => characterIds.Contains(character.Id))
                .Select(character => new { character.Id, character.AccountId })
                .ToDictionary(character => character.Id, character => character.AccountId);
        }

        // skipPendingDelete: a character whose deletion has begun (a delete time is set) is not found.
        public (long AccountId, long CharacterId, string Name)? FindCharacterByName(string name, bool skipPendingDelete = false) {
            var found = Context.Character.Where(character => character.Name.ToLower() == name.ToLower())
                .Select(character => new { character.Id, character.AccountId, character.Name, character.DeleteTime })
                .FirstOrDefault();
            if (found == null || skipPendingDelete && found.DeleteTime.ToEpochSeconds() > 0) {
                return null;
            }
            return (found.AccountId, found.Id, found.Name);
        }

        public long GetCharacterId(string name) {
            return Context.Character.Where(character => character.Name.ToLower() == name.ToLower())
                .Select(character => character.Id)
                .FirstOrDefault();
        }

        public PlayerInfo? GetPlayerInfo(long characterId) {
            var result = (from character in Context.Character where character.Id == characterId
                          join account in Context.Account on character.AccountId equals account.Id
                          join indoor in Context.UgcMap on
                              new {
                                  OwnerId = character.AccountId,
                                  Indoor = true,
                              } equals new {
                                  indoor.OwnerId,
                                  indoor.Indoor,
                              } into homes
                          // An account without a home row is a player like any other, with a home that has no name.
                          from indoor in homes.DefaultIfEmpty()
                          join outdoor in Context.UgcMap on
                              new {
                                  OwnerId = character.AccountId,
                                  Indoor = false,
                              } equals new {
                                  outdoor.OwnerId,
                                  outdoor.Indoor,
                              } into plot
                          from outdoor in plot.DefaultIfEmpty()
                          select new {
                              character,
                              indoor,
                              outdoor,
                              account.PremiumTime,
                              account.Permissions,
                          })
                .FirstOrDefault();
            if (result == null) {
                return null;
            }

            Tuple<long, string> guild = Context.GuildMember
                .Where(member => member.CharacterId == characterId)
                .Join(Context.Guild, member => member.GuildId, guild => guild.Id,
                    (member, guild) => new Tuple<long, string>(guild.Id, guild.Name))
                .FirstOrDefault() ?? new Tuple<long, string>(0, string.Empty);

            AchievementInfo achievementInfo = GetAchievementInfo(result.character.AccountId, result.character.Id);
            IList<long> clubs = ListEstablishedClubs(result.character.Id);
            return BuildPlayerInfo(result.character, result.Permissions, result.indoor, result.outdoor, achievementInfo, guild.Item1, guild.Item2, result.PremiumTime, clubs);
        }

        public Home? GetHome(long ownerId) {
            Model.Home? model = Context.Home.Find(ownerId);
            if (model == null) {
                return null;
            }

            Home home = model;
            UgcMap[] ugcMaps = Context.UgcMap
                .Where(map => map.OwnerId == ownerId)
                .ToArray();
            PlotInfo? indoor = ToPlotInfo(ugcMaps.FirstOrDefault(map => map.Indoor));
            if (indoor == null) {
                Logger.LogError("Home does not have a indoor entry: {OwnerId}", ownerId);
                return null;
            }

            foreach (long layoutUid in model.Layouts) {
                HomeLayout? layout = GetHomeLayout(layoutUid);
                if (layout is null) {
                    Logger.LogError("Home layout not found: {LayoutUid}", layoutUid);
                    continue;
                }

                Maple2.Model.Game.HomeLayout? homeLayoutModel = ToHomeLayout(layout);
                if (homeLayoutModel == null) {
                    Logger.LogError("Failed to convert HomeLayout: {LayoutUid}", layoutUid);
                    continue;
                }

                home.Layouts.Add(homeLayoutModel);
            }

            foreach (long layoutUid in model.Blueprints) {
                HomeLayout? layout = GetHomeLayout(layoutUid);
                if (layout is null) {
                    Logger.LogError("Home layout not found: {LayoutUid}", layoutUid);
                    continue;
                }

                Maple2.Model.Game.HomeLayout? homeLayoutModel = ToHomeLayout(layout);
                if (homeLayoutModel == null) {
                    Logger.LogError("Failed to convert HomeLayout: {LayoutUid}", layoutUid);
                    continue;
                }

                home.Blueprints.Add(homeLayoutModel);
            }

            home.Indoor = indoor;
            home.Outdoor = ToPlotInfo(ugcMaps.FirstOrDefault(map => !map.Indoor));
            // The architect scores are the home's commendations of this month and of all time.
            (long monthBegin, long monthEnd) = HomeCommendRules.MonthSpan(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), TimeZoneInfo.Local);
            (home.CurrentArchitectScore, home.ArchitectScore) = GetHomeCommendScore(ownerId, monthBegin, monthEnd);
            return home;
        }

        public (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? GetLastModifiedTimestamps(long characterId) {
            var result = Context.Character.Where(character => character.Id == characterId)
                .Join(Context.Account, character => character.AccountId, account => account.Id, (character, account) => new {
                    character,
                    account,
                })
                .Join(Context.CharacterUnlock, @t => @t.character.Id, unlock => unlock.CharacterId, (@t, unlock) => new {
                    CharacterLastModified = @t.character.LastModified,
                    AccountLastModified = @t.account.LastModified,
                    UnlockLastModified = unlock.LastModified,
                })
                .AsNoTracking()
                .FirstOrDefault();
            if (result == null) {
                return null;
            }
            return (result.CharacterLastModified, result.AccountLastModified, result.UnlockLastModified);
        }

        // An entry's claim of the account, in its load's transaction before the load reads anything (the old
        // channel's save that holds the row, see HoldsSession, is waited for, and the load then reads what it
        // stored). The generation it answers is the session's: its saves write only while the account's is still
        // that one, so no save of an earlier session writes the account's or character's rows after this load.
        // 0 when the account is not found.
        public long ClaimSession(long accountId) {
            if (Context.Database.IsRelational()) {
                Context.Database.ExecuteSqlRaw("UPDATE `account` SET `SessionGen` = `SessionGen` + 1 WHERE `Id` = {0}", accountId);
                return Context.Database.SqlQueryRaw<long>("SELECT `SessionGen` AS `Value` FROM `account` WHERE `Id` = {0}", accountId)
                    .ToList().FirstOrDefault();
            }
            Model.Account? account = Context.Account.Find(accountId);
            if (account == null) {
                return 0;
            }
            account.SessionGen++;
            Context.Account.Update(account);
            Context.SaveChanges();
            // Not left tracked: the load that follows in this request reads the account as the relational path does.
            Context.Entry(account).State = EntityState.Detached;
            return account.SessionGen;
        }

        // A save's check, first in its transaction (before it writes): the account's generation is still the
        // session's. The read locks the row until the save ends, so a later entry's claim waits for the save and its
        // load reads what the save stored; a save after that claim finds another generation and writes nothing.
        public bool HoldsSession(long accountId, long session) {
            long current = Context.Database.IsRelational()
                ? Context.Database.SqlQueryRaw<long>("SELECT `SessionGen` AS `Value` FROM `account` WHERE `Id` = {0} FOR UPDATE", accountId)
                    .ToList().FirstOrDefault()
                : Context.Account.AsNoTracking().Where(account => account.Id == accountId)
                    .Select(account => account.SessionGen).FirstOrDefault();
            return current == session;
        }

        // A purchase save's mark (StoreMark), written in its open transaction: read again after a commit that threw,
        // it tells whether that commit was kept. False where there is no transaction to lose (the in-memory store).
        public bool WriteStoreMark(long accountId, long mark) {
            if (!Context.Database.IsRelational()) {
                return false;
            }
            Context.Database.ExecuteSqlRaw(
                "INSERT INTO `store-mark` (`AccountId`, `Mark`) VALUES ({0}, {1}) ON DUPLICATE KEY UPDATE `Mark` = {1}", accountId, mark);
            return true;
        }

        // The account's stored mark (0 when none was ever stored), on this request's own connection and outside any
        // transaction. The read locks the row, so a transaction that still holds it (a commit whose connection is
        // ending) is waited for, up to lockWaitSeconds, and the value read is the one it left; a longer wait throws.
        public long ReadStoreMark(long accountId, int lockWaitSeconds) {
            Context.Database.OpenConnection();
            try {
                Context.Database.ExecuteSqlRaw($"SET SESSION innodb_lock_wait_timeout = {lockWaitSeconds}");
                using IDbContextTransaction read = Context.Database.BeginTransaction();
                long mark = Context.Database
                    .SqlQueryRaw<long>("SELECT `Mark` AS `Value` FROM `store-mark` WHERE `AccountId` = {0} FOR UPDATE", accountId)
                    .ToList().FirstOrDefault();
                read.Commit();
                return mark;
            } finally {
                Context.Database.CloseConnection();
            }
        }

        // A new token for the account's upload address (UploadToken), random and in place of the one of its last login.
        public string NewUploadToken(long accountId) {
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            if (Context.Database.IsRelational()) {
                Context.Database.ExecuteSqlRaw(
                    "INSERT INTO `upload-token` (`AccountId`, `Token`) VALUES ({0}, {1}) ON DUPLICATE KEY UPDATE `Token` = {1}", accountId, token);
                return token;
            }
            Model.UploadToken? row = Context.UploadToken.Find(accountId);
            if (row == null) {
                Context.UploadToken.Add(new Model.UploadToken { AccountId = accountId, Token = token });
            } else {
                row.Token = token;
                Context.UploadToken.Update(row);
            }
            Context.SaveChanges();
            return token;
        }

        // Whether the token is the one of the account's last login.
        public bool IsUploadToken(long accountId, string token) {
            string? stored = Context.UploadToken.AsNoTracking().Where(row => row.AccountId == accountId).Select(row => row.Token).FirstOrDefault();
            return stored != null
                && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(stored), Encoding.UTF8.GetBytes(token));
        }

        // A character of the account that is in a game channel now: the game entry stamps the account online and the
        // character's channel (LoadPlayer), the logout clears both (-1).
        public bool InGame(long accountId, long characterId) {
            return accountId > 0 && characterId > 0
                && Context.Character.Any(character => character.Id == characterId && character.AccountId == accountId && character.Channel >= 0)
                && Context.Account.Any(account => account.Id == accountId && account.Online);
        }

        // A character row of the account, wherever it is.
        public bool IsAccountCharacter(long accountId, long characterId) {
            return accountId > 0 && characterId > 0
                && Context.Character.Any(character => character.Id == characterId && character.AccountId == accountId);
        }

        // The character and the others of its account.
        public long[] CharactersOfItsAccount(long characterId) {
            return Context.Character.Where(character => character.Id == characterId)
                .SelectMany(own => Context.Character.Where(character => character.AccountId == own.AccountId))
                .Select(character => character.Id).ToArray();
        }

        // The profile picture path stored for the character (Ugc 11 writes it at once, in game and in the lobby), or
        // null for no character. The web server keeps that file when a new picture is uploaded.
        public string? GetCharacterPicture(long characterId) {
            return characterId > 0 ? Context.Character.Find(characterId)?.Profile.Picture : null;
        }

        // We pass in objectId only for Player initialization.
        // entryMails gets the time of the character's last save (its row version before this entry stamps it, epoch
        // seconds) and gives the mails the entry sends; they are stored in the same save as the entry's stamp, so a
        // failed entry stores neither and a stored mail always comes with the stamp that stops it next time.
        public Player? LoadPlayer(long accountId, long characterId, int objectId, short channel,
                                  Func<long, IEnumerable<Mail>>? entryMails = null) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Account? account = Context.Account.Find(accountId);
            if (account == null) {
                return null;
            }

            Model.Character? character = Context.Character.FirstOrDefault(character =>
                character.Id == characterId && character.AccountId == accountId);
            if (character == null) {
                return null;
            }

            long lastSave = character.LastModified.ToEpochSeconds();
            account.Online = true;
            character.Channel = channel;

            Context.Account.Update(account);
            Context.Character.Update(character);
            if (entryMails != null) {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                foreach (Mail mail in entryMails(lastSave)) {
                    mail.SetDefaultExpiry(game.serverTableMetadata.ConstantsTable.MailExpiryDays, now);
                    Model.Mail model = mail;
                    model.Id = 0;
                    Context.Mail.Add(model);
                }
            }
            Context.SaveChanges();

            Tuple<long, string> guild = Context.GuildMember
                .Where(member => member.CharacterId == characterId)
                .Join(Context.Guild, member => member.GuildId, guild => guild.Id,
                    (member, guild) => new Tuple<long, string>(guild.Id, guild.Name))
                .FirstOrDefault() ?? new Tuple<long, string>(0, string.Empty);

            Home? home = GetHome(accountId);
            if (home == null) {
                return null;
            }

            var player = new Player(account, character, objectId) {
                Currency = new Currency {
                    Meret = account.Currency.Meret,
                    GameMeret = account.Currency.GameMeret,
                    Meso = character.Currency.Meso,
                    EventMeret = character.Currency.EventMeret,
                    ValorToken = character.Currency.ValorToken,
                    Treva = character.Currency.Treva,
                    Rue = character.Currency.Rue,
                    HaviFruit = character.Currency.HaviFruit,
                    ReverseCoin = character.Currency.ReverseCoin,
                    MentorToken = character.Currency.MentorToken,
                    MenteeToken = character.Currency.MenteeToken,
                    StarPoint = character.Currency.StarPoint,
                    MesoToken = account.Currency.MesoToken,
                },
                Unlock = Context.CharacterUnlock.Find(characterId),
                Home = home,
                Character = {
                    GuildId = guild.Item1,
                    GuildName = guild.Item2,
                    ClubIds = ListEstablishedClubs(characterId).ToList(),
                    AchievementInfo = GetAchievementInfo(accountId, characterId),
                    MarriageInfo = GetMarriageInfo(characterId),
                    PremiumTime = account.PremiumTime,
                },
            };

            return player;
        }

        public bool SavePlayer(Player player) {
            // One copy of the wallets, so the account's and the character's currency come from the same moment.
            Currency wallets = player.Currency.Stored(Constant.MaxMeso);
            Model.Account account = player.Account;
            account.Currency = ToAccountCurrency(wallets);

            Model.Character character = player.Character;
            character.Currency = ToCharacterCurrency(wallets);

            CharacterUnlock unlock = player.Unlock;
            unlock.CharacterId = character.Id;

            var stored = new RowTimes();
            if (Copying) {
                RowTimesAfterCommit(() => stored.SetOn(player));
            }
            return Step(() => {
                if (!WritePlayer(account, character, unlock, stored)) {
                    return false;
                }
                if (!IsCopy) {
                    stored.SetOn(player);
                }
                return true;
            }, required: true);
        }

        // The row versions a player's save left on its rows; the next save of the player needs them.
        private sealed class RowTimes {
            public (DateTime Character, DateTime Account, DateTime Unlock) Times;

            public void SetOn(Player player) {
                player.Account.LastModified = Times.Account;
                player.Character.LastModified = Times.Character;
                player.Unlock.LastModified = Times.Unlock;
            }
        }

        private bool WritePlayer(Model.Account account, Model.Character character, CharacterUnlock unlock, RowTimes stored) {
            Logger.LogInformation("> Begin Save... {ContextId}:{CharacterId}", Context.ContextId, character.Id);

            Model.Account? dbAccount = Context.Account.Find(account.Id);
            if (dbAccount == null) {
                return false;
            }
            account.Password = dbAccount.Password;
            account.SessionGen = dbAccount.SessionGen; // not in the game model (ClaimSession)

            // A request that already tracks these rows (SaveCurrency reads them tracked, and the Find above tracks
            // too from then on) would refuse a second instance with the same key in Update.
            foreach (EntityEntry tracked in Context.ChangeTracker.Entries().ToList()) {
                if (tracked.Entity is Model.Account trackedAccount && trackedAccount.Id == account.Id
                    || tracked.Entity is Model.Character trackedCharacter && trackedCharacter.Id == character.Id
                    || tracked.Entity is CharacterUnlock trackedUnlock && trackedUnlock.CharacterId == character.Id) {
                    tracked.State = EntityState.Detached;
                }
            }

            Context.Update(account);
            Context.Update(character);
            Context.Update(unlock);

            bool saved = false;
            int attempt = 0;
            const int maxAttempts = 5;

            while (!saved && attempt < maxAttempts) {
                try {
                    attempt++;
                    Context.SaveChanges();
                    saved = true;
                } catch (DbUpdateConcurrencyException ex) {
                    Logger.LogWarning("> Concurrency conflict (attempt {Attempt}) for CharacterId={CharacterId}", attempt, character.Id);
                    foreach (EntityEntry entry in ex.Entries) {
                        string entityName = entry.Metadata.ClrType.Name;
                        if (entry.Entity is not Model.Account && entry.Entity is not Model.Character && entry.Entity is not CharacterUnlock) {
                            // Intentionally re-throw for unsupported entity types as fail-fast behavior during development.
                            // SavePlayer only handles concurrency conflicts for Account, Character, and CharacterUnlock.
                            // If other entities are unexpectedly involved, this indicates a logic error that should be caught immediately.
                            Logger.LogInformation("  Unsupported concurrency entity {EntityName}, rethrowing.", entityName);
                            throw;
                        }

                        PropertyValues? databaseValues = entry.GetDatabaseValues();
                        if (databaseValues == null) {
                            Logger.LogInformation("  Entity {EntityName} appears deleted in DB. Aborting save.", entityName);
                            return false;
                        }
                        PropertyValues proposedValues = entry.CurrentValues;

                        Logger.LogWarning("  Diff for {EntityName}:", entityName);
                        foreach (IProperty property in proposedValues.Properties) {
                            if (property.IsConcurrencyToken) {
                                object? originalValue = entry.OriginalValues[property];
                                object? currentValue = proposedValues[property];
                                object? databaseValue2 = databaseValues[property];
                                // The token of a row another writer saved (the World marking the account online or offline): the retry
                                // below saves over it, and a save that still fails after the last attempt is the error.
                                Logger.LogWarning("    {PropertyName}: original='{S}' current='{FormatValue1}' db='{S1}' <concurrency token>", property.Name, FormatValue(originalValue), FormatValue(currentValue), FormatValue(databaseValue2));
                                continue;
                            }
                            if (property.Name.Equals("Password", StringComparison.OrdinalIgnoreCase)) {
                                continue;
                            }

                            object? proposedValue = proposedValues[property];
                            object? databaseValue = databaseValues[property];

                            // Handle CreationTime as immutable: always trust database value and suppress logging
                            if (property.Name.Equals("CreationTime", StringComparison.OrdinalIgnoreCase)) {
                                if (proposedValue is DateTime propCt && databaseValue is DateTime dbCt) {
                                    // If they differ only by fractional seconds / timezone, normalize by taking db value
                                    if (propCt != dbCt) {
                                        proposedValues[property] = dbCt;
                                    }
                                } else if (databaseValue != null) {
                                    proposedValues[property] = databaseValue; // non-DateTime edge case
                                }
                                continue; // don't log CreationTime differences
                            }

                            if (property.Name.Contains("CreationTime", StringComparison.OrdinalIgnoreCase) &&
                                proposedValue is DateTime pvDt && pvDt == default &&
                                databaseValue is DateTime dbDt && dbDt != default) {
                                proposedValues[property] = databaseValue;
                                continue;
                            }

                            if (IsJsonStructurallyEqual(property.Name, proposedValue, databaseValue)) {
                                // Logger.LogWarning($"    {property.Name}: proposed and db are structurally equal JSON. proposed='{FormatValue(proposedValue)}' db='{FormatValue(databaseValue)}'");
                                continue;
                            }

                            if (!Equals(proposedValue, databaseValue)) {
                                Logger.LogInformation("    {PropertyName}: proposed='{S}' db='{FormatValue1}'", property.Name, FormatValue(proposedValue), FormatValue(databaseValue));
                            }
                        }

                        entry.OriginalValues.SetValues(databaseValues);
                    }
                } catch (Exception ex) {
                    Logger.LogError("> Save failed (non-concurrency) CharacterId={CharacterId} attempt={Attempt}\n{Exception}", character.Id, attempt, ex);
                    return false;
                }
            }
            if (!saved) {
                Logger.LogError("> Save failed after {MaxAttempts} attempts CharacterId={CharacterId}", maxAttempts, character.Id);
                return false;
            }

            // get updated values after save
            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? newPlayer = GetLastModifiedTimestamps(character.Id);
            if (newPlayer == null) {
                Logger.LogError("> Save succeeded but failed to fetch updated timestamps CharacterId={CharacterId}", character.Id);
                return false;
            }
            stored.Times = newPlayer.Value;

            Logger.LogInformation("> Save complete {ContextId}:{CharacterId}", Context.ContextId, character.Id);
            return true;
        }

        /// <summary>
        /// Writes only the account and character currency of the player, for example right after a purchase,
        /// so a paid price is stored without a full player save. Callers hold the account lock.
        /// mesoGain: mesos written on top of the player's (the caller adds them to the player once they are stored).
        /// offerPaid: offered mesos (Currency.OfferedMeso) that this store pays, so they are not the player's any more.
        /// </summary>
        public bool SaveCurrency(Player player, long mesoGain = 0, long offerPaid = 0) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Account? account = Context.Account.Find(player.Account.Id);
            Model.Character? character = Context.Character.Find(player.Character.Id);
            if (account == null || character == null) {
                return false;
            }

            Currency wallets = player.Currency.Stored(Constant.MaxMeso, mesoGain, offerPaid);
            account.Currency = ToAccountCurrency(wallets);
            character.Currency = ToCharacterCurrency(wallets);
            if (!Context.TrySaveChanges()) {
                return false;
            }

            // The row versions moved; keep the player's copies current so the next full save does not conflict.
            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(character.Id);
            if (updated != null) {
                player.Account.LastModified = updated.Value.AccountLastModified;
                player.Character.LastModified = updated.Value.CharacterLastModified;
            }
            return true;
        }

        /// <summary>
        /// Adds what a completion gives to the stored character, in the transaction that stores the completion: the exp
        /// (with the rest exp it used), the fame of an alliance and the job. The gain goes on top of the stored values,
        /// not of the player's: the stored character stays its last save plus what is stored with completions, and a kill
        /// or a level since that save is not written ahead of what it brought. The level is not touched: stored exp past
        /// the next level is taken when the character enters (ExperienceManager.TakeStoredLevels), with all a level
        /// brings. The caller adds the gain to the player when it is committed. Callers hold the account lock.
        /// </summary>
        public bool SaveProgress(Player player, ProgressGain gain) {
            if (gain.IsEmpty) {
                return true;
            }
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            if (gain.Exp > 0 || gain.RestExp > 0 || gain.Job != null) {
                Model.Character? character = Context.Character.Find(player.Character.Id);
                if (character == null) {
                    return false;
                }
                character.Experience = new Model.Experience {
                    Exp = character.Experience.Exp + Math.Max(0, gain.Exp),
                    RestExp = Math.Max(0, character.Experience.RestExp - gain.RestExp),
                    Abilities = character.Experience.Abilities,
                };
                character.Job = gain.Job ?? character.Job;
            }
            if (gain.Fame != 0) {
                CharacterUnlock? unlock = Context.CharacterUnlock.Find(player.Character.Id);
                if (unlock == null) {
                    return false;
                }
                // Null in rows from before the column.
                var famePoints = new Dictionary<AllianceType, int>(unlock.FamePoints ?? new Dictionary<AllianceType, int>());
                famePoints[gain.Alliance] = (int) Math.Clamp((long) famePoints.GetValueOrDefault(gain.Alliance) + gain.Fame, 0, int.MaxValue);
                unlock.FamePoints = famePoints;
            }
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Account.LastModified = updated.Value.AccountLastModified;
                player.Character.LastModified = updated.Value.CharacterLastModified;
                player.Unlock.LastModified = updated.Value.UnlockLastModified;
            }
            return true;
        }

        /// <summary>
        /// Writes only the character's cooldowns and daily counts (a daily capped reward's count), so the count is
        /// stored before the reward it allows is given. Callers hold the account lock.
        /// </summary>
        public bool SaveCooldown(Player player) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Character? character = Context.Character.Find(player.Character.Id);
            if (character == null) {
                return false;
            }

            character.Cooldown = Model.Character.CooldownOf(player.Character);
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(character.Id);
            if (updated != null) {
                player.Account.LastModified = updated.Value.AccountLastModified;
                player.Character.LastModified = updated.Value.CharacterLastModified;
            }
            return true;
        }

        /// <summary>
        /// Writes only the account's meso market counts (the listings of the day, the purchases of the month), together
        /// with the listing or the sale that counts. Callers hold the account lock.
        /// </summary>
        public bool SaveMarketLimits(Player player) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Account? account = Context.Account.Find(player.Account.Id);
            if (account == null) {
                return false;
            }

            account.MarketLimits = new Model.MarketLimits {
                MesoListed = player.Account.MesoMarketListed,
                MesoPurchased = player.Account.MesoMarketPurchased,
            };
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Account.LastModified = updated.Value.AccountLastModified;
                player.Character.LastModified = updated.Value.CharacterLastModified;
            }
            return true;
        }

        /// <summary>
        /// Writes only the account's payback month (the merat spent on the payback product this month and the
        /// adventure level it started at), together with a purchase or a payback mail. Callers hold the account lock.
        /// </summary>
        public bool SavePayback(Player player) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Account? account = Context.Account.Find(player.Account.Id);
            if (account == null) {
                return false;
            }

            PaybackRecord? payback = player.Account.Payback;
            account.Payback = payback == null ? null : new Model.PaybackMonth {
                Month = payback.Month,
                Spent = payback.Spent,
                StartLevel = payback.StartLevel,
            };
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Account.LastModified = updated.Value.AccountLastModified;
                player.Character.LastModified = updated.Value.CharacterLastModified;
            }
            return true;
        }

        /// <summary>
        /// Writes only the account's PC bang day (the play counted, the claimed rows, the gifts received), before the
        /// claimed item is given, so a claim is stored before its item exists. Callers hold the account lock.
        /// </summary>
        public bool SavePcBang(Player player) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Account? account = Context.Account.Find(player.Account.Id);
            if (account == null) {
                return false;
            }

            PcBangRecord? pcBang = player.Account.PcBang;
            account.PcBang = pcBang == null ? null : new Model.PcBangDay {
                Day = pcBang.Day,
                PlayMs = pcBang.PlayMs,
                Claimed = pcBang.Claimed,
                Gifts = pcBang.Gifts.ToList(),
            };
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Account.LastModified = updated.Value.AccountLastModified;
                player.Character.LastModified = updated.Value.CharacterLastModified;
            }
            return true;
        }

        /// <summary>
        /// Writes only the account's united reward reset (the character and the end of its reward week), with the
        /// reset record in the same request (DungeonManager.ResetUnitedReward). Callers hold the account lock.
        /// </summary>
        public bool SaveUnitedRewardReset(Player player) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Account? account = Context.Account.Find(player.Account.Id);
            if (account == null) {
                return false;
            }

            account.UnitedRewardResetCharacterId = player.Account.UnitedRewardResetCharacterId;
            account.UnitedRewardResetExpiry = player.Account.UnitedRewardResetExpiry;
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Account.LastModified = updated.Value.AccountLastModified;
                player.Character.LastModified = updated.Value.CharacterLastModified;
            }
            return true;
        }

        /// <summary>
        /// Writes only the account's premium club benefits claimed today, before the claimed item is given, so a claim
        /// is stored before its item exists (PremiumClubHandler). Callers hold the account lock.
        /// </summary>
        public bool SavePremiumRewardsClaimed(Player player) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Account? account = Context.Account.Find(player.Account.Id);
            if (account == null) {
                return false;
            }

            account.PremiumRewardsClaimed = player.Account.PremiumRewardsClaimed.ToList();
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Account.LastModified = updated.Value.AccountLastModified;
                player.Character.LastModified = updated.Value.CharacterLastModified;
            }
            return true;
        }

        /// <summary>
        /// Writes only the character's dungeon season rank rewards given (the unlock row's DungeonRankRewards), with the
        /// rewards' mails in the same request (DungeonManager.GiveRankRewards). Callers hold the account lock.
        /// </summary>
        public bool SaveDungeonRankRewards(Player player) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            CharacterUnlock? unlock = Context.CharacterUnlock.Find(player.Character.Id);
            if (unlock == null) {
                return false;
            }

            unlock.DungeonRankRewards = player.Unlock.DungeonRankRewards.Values
                .Select<Maple2.Model.Game.Dungeon.DungeonRankReward, DungeonRankReward>(reward => reward)
                .ToDictionary(reward => reward.Id);
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Unlock.LastModified = updated.Value.UnlockLastModified;
            }
            return true;
        }

        // The skill book's paid tab count (the config row's MaxSkillTabs), as given, in the transaction that stores the
        // tab's price (merets or a coupon). Callers hold the account lock.
        public bool SaveSkillTabRoom(long characterId, int maxSkillTabs) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            CharacterConfig? config = Context.CharacterConfig.Find(characterId);
            if (config == null) {
                return false;
            }
            config.SkillBook = new Model.SkillBook {
                MaxSkillTabs = maxSkillTabs,
                ActiveSkillTabId = config.SkillBook?.ActiveSkillTabId ?? 0,
            };
            return Context.TrySaveChanges();
        }

        // The character's saved style slot extensions (the unlock row's HairSlotExpand), as given, in the transaction
        // that stores their merets (Beauty 17 and 19). Callers hold the account lock.
        public bool SaveHairSlotExpand(Player player, short expand) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            CharacterUnlock? unlock = Context.CharacterUnlock.Find(player.Character.Id);
            if (unlock == null) {
                return false;
            }

            unlock.HairSlotExpand = expand;
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Unlock.LastModified = updated.Value.UnlockLastModified;
            }
            return true;
        }

        // Adds the bought slots of one bag tab to the stored ones (the unlock row's Expand), in the transaction that
        // stores their merets or the coupon used for them. Callers hold the account lock.
        public bool SaveInventoryExpand(Player player, InventoryType type, short bought) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            CharacterUnlock? unlock = Context.CharacterUnlock.Find(player.Character.Id);
            if (unlock == null) {
                return false;
            }

            Dictionary<InventoryType, short> stored = CharacterUnlock.FromExpand(unlock.Expand);
            stored[type] = (short) (stored.GetValueOrDefault(type) + bought);
            unlock.Expand = CharacterUnlock.ToExpand(stored);
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Unlock.LastModified = updated.Value.UnlockLastModified;
            }
            return true;
        }

        // The character's skin color, as given, in the transaction that stores its fee (Beauty 6). Callers hold the
        // account lock.
        public bool SaveSkinColor(Player player, Maple2.Model.Common.SkinColor color) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Character? character = Context.Character.Find(player.Character.Id);
            if (character == null) {
                return false;
            }

            character.SkinColor = color;
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Character.LastModified = updated.Value.CharacterLastModified;
            }
            return true;
        }

        // The account's claimed prestige rank rewards and its prestige missions, stored at a claim before its item is
        // given (as SavePcBang).
        public bool SavePrestigeClaims(Player player) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Account? account = Context.Account.Find(player.Account.Id);
            if (account == null) {
                return false;
            }

            account.PrestigeRewardsClaimed = player.Account.PrestigeRewardsClaimed.ToList();
            account.PrestigeMissions = player.Account.PrestigeMissions.Select(mission => new Model.PrestigeMission {
                Id = mission.Id,
                GainedLevels = mission.GainedLevels,
                Awarded = mission.Awarded,
            }).ToList();
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Account.LastModified = updated.Value.AccountLastModified;
                player.Character.LastModified = updated.Value.CharacterLastModified;
            }
            return true;
        }

        // The account's prestige level, its exp and the missions' gained levels, stored on their own so a level is in the
        // database before its item is given.
        public bool SavePrestigeProgress(Player player) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Account? account = Context.Account.Find(player.Account.Id);
            if (account == null) {
                return false;
            }

            account.PrestigeLevel = player.Account.PrestigeLevel;
            account.PrestigeLevelsGained = player.Account.PrestigeLevelsGained;
            account.PrestigeExp = player.Account.PrestigeExp;
            account.PrestigeCurrentExp = player.Account.PrestigeCurrentExp;
            account.PrestigeMissions = player.Account.PrestigeMissions.Select(mission => new Model.PrestigeMission {
                Id = mission.Id,
                GainedLevels = mission.GainedLevels,
                Awarded = mission.Awarded,
            }).ToList();
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Account.LastModified = updated.Value.AccountLastModified;
                player.Character.LastModified = updated.Value.CharacterLastModified;
            }
            return true;
        }

        // The character's claimed mastery reward boxes (the unlock row's MasteryRewardsClaimed), stored on their own
        // so a claim is in the database before its box is given.
        public bool SaveMasteryRewardsClaimed(Player player) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            CharacterUnlock? unlock = Context.CharacterUnlock.Find(player.Character.Id);
            if (unlock == null) {
                return false;
            }

            unlock.MasteryRewardsClaimed = new Dictionary<int, bool>(player.Unlock.MasteryRewardsClaimed);
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Unlock.LastModified = updated.Value.UnlockLastModified;
            }
            return true;
        }

        /// <summary>
        /// Writes only the account's survival level, exp and pass levels claimed, as given (not from memory), in the
        /// transaction that stores the rewards they give (MapleSurvivalProgress). Callers hold the account lock.
        /// </summary>
        public bool SaveSurvivalProgress(Player player, int level, long exp, int silverClaimed, int goldClaimed) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Account? account = Context.Account.Find(player.Account.Id);
            if (account == null) {
                return false;
            }

            account.SurvivalLevel = level;
            account.SurvivalExp = exp;
            account.SurvivalSilverLevelRewardClaimed = silverClaimed;
            account.SurvivalGoldLevelRewardClaimed = goldClaimed;
            if (!Context.TrySaveChanges()) {
                return false;
            }

            (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(player.Character.Id);
            if (updated != null) {
                player.Account.LastModified = updated.Value.AccountLastModified;
                player.Character.LastModified = updated.Value.CharacterLastModified;
            }
            return true;
        }

        private static AccountCurrency ToAccountCurrency(Currency currency) {
            return new AccountCurrency {
                Meret = currency.Meret,
                GameMeret = currency.GameMeret,
                MesoToken = currency.MesoToken,
            };
        }

        private static CharacterCurrency ToCharacterCurrency(Currency currency) {
            return new CharacterCurrency {
                Meso = currency.Meso,
                EventMeret = currency.EventMeret,
                ValorToken = currency.ValorToken,
                Treva = currency.Treva,
                Rue = currency.Rue,
                HaviFruit = currency.HaviFruit,
                ReverseCoin = currency.ReverseCoin,
                MentorToken = currency.MentorToken,
                MenteeToken = currency.MenteeToken,
                StarPoint = currency.StarPoint,
            };
        }

        // Added helper methods for JSON diff suppression & formatting
        private static readonly HashSet<string> JsonNoiseProperties = new(StringComparer.OrdinalIgnoreCase) {
            "Cooldown",
            "Currency",
            "Experience",
            "Mastery",
            "Profile",
        };

        private static bool IsJsonStructurallyEqual(string propertyName, object? proposed, object? database) {
            if (!JsonNoiseProperties.Contains(propertyName)) return false;
            if (proposed == null && database == null) return true;
            if (proposed == null || database == null) return false;
            try {
                string p = JsonSerializer.Serialize(proposed);
                string d = JsonSerializer.Serialize(database);
                return string.Equals(p, d, StringComparison.Ordinal);
            } catch { return false; }
        }

        private static string FormatValue(object? value) {
            if (value == null) return "<null>";
            if (value is DateTime dt) return dt.ToString("O");
            Type t = value.GetType();
            if (t.IsPrimitive || value is string) return value.ToString() ?? string.Empty;
            return t.Name;
        }

        // The game character has no currency: the row converted from it carries an empty one, which is not written
        // (the character's mesos and event merets are kept).
        public bool SaveCharacter(Character character) {
            Context.Character.Update(character).Property(row => row.Currency).IsModified = false;
            return Context.TrySaveChanges();
        }

        // Writes only the return channel of a character of the account: the channel a move out of an instance field
        // (a home entered at login) leads back to. For a character no game session holds (the login ended it first).
        public bool SetReturnChannel(long characterId, long accountId, short channel) {
            Model.Character? row = Context.Character.AsTracking()
                .FirstOrDefault(character => character.Id == characterId && character.AccountId == accountId);
            if (row == null) {
                return false;
            }
            row.ReturnChannel = channel;
            return Context.TrySaveChanges();
        }

        // Writes only the profile's picture of a character of the account, from the row as stored. A session's own
        // character is passed as well: its row version moves with the write, and the next full save must not find it
        // stale (as RenameCharacter).
        public bool SetCharacterPicture(long characterId, long accountId, string picture, Character? character = null) {
            Model.Character? row = Context.Character.AsTracking()
                .FirstOrDefault(character => character.Id == characterId && character.AccountId == accountId);
            if (row == null) {
                return false;
            }
            row.Profile = row.Profile.WithPicture(picture);
            if (!Context.TrySaveChanges()) {
                return false;
            }
            if (character != null) {
                (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(characterId);
                if (updated != null) {
                    character.LastModified = updated.Value.CharacterLastModified;
                }
            }
            return true;
        }

        public (IList<KeyBind>? KeyBinds, IList<QuickSlot[]>? HotBars, List<SkillMacro>?, List<Wardrobe>?, List<int>? FavoriteStickers, List<long>? FavoriteDesigners,
            IDictionary<LapenshardSlot, int>? Lapenshards, int InstantRevivalCount, int ExplorationProgress, IDictionary<AttributePointSource, int>?,
            IDictionary<BasicAttribute, int>?, SkillPoint? SkillPoint, IDictionary<int, int>? GatheringCounts, IDictionary<int, int>? GuideRecords, SkillBook?) LoadCharacterConfig(long characterId) {
            CharacterConfig? config = Context.CharacterConfig.Find(characterId);
            if (config == null) {
                return (null, null, null, null, null, null, null, 0, 0, null, null, null, null, null, null);
            }

            SkillBook? skillBook = config.SkillBook == null ? null : new SkillBook {
                MaxSkillTabs = config.SkillBook.MaxSkillTabs,
                ActiveSkillTabId = config.SkillBook.ActiveSkillTabId,
                SkillTabs = Context.SkillTab.Where(tab => tab.CharacterId == characterId)
                    .Select<Model.SkillTab, SkillTab>(tab => tab)
                    .ToList(),
                ExtraSkills = config.ExtraSkills == null ? [] : new Dictionary<int, short>(config.ExtraSkills),
            };

            var skillPoint = new SkillPoint();
            if (config.SkillPoint != null) {
                foreach (Model.SkillPoint point in config.SkillPoint) {
                    skillPoint[point.Source][point.Rank] = point.Points;
                }
            }

            return (
                config.KeyBinds,
                config.HotBars,
                config.SkillMacros?.Select<Model.SkillMacro, SkillMacro>(macro => macro).ToList(),
                config.Wardrobes?.Select<Model.Wardrobe, Wardrobe>(wardrobe => wardrobe).ToList(),
                config.FavoriteStickers?.Select(stickers => stickers).ToList(),
                config.FavoriteDesigners?.Select(designer => designer).ToList(),
                config.Lapenshards,
                config.InstantRevivalCount,
                config.ExplorationProgress,
                config.StatPoints,
                config.StatAllocation,
                skillPoint,
                config.GatheringCounts,
                config.GuideRecords,
                skillBook
            );
        }

        public bool SaveCharacterConfig(
            long characterId,
            IList<KeyBind> keyBinds,
            IList<QuickSlot[]> hotBars,
            IEnumerable<SkillMacro> skillMacros,
            IEnumerable<Wardrobe> wardrobes,
            IList<int> favoriteStickers,
            IList<long> favoriteDesigners,
            IDictionary<LapenshardSlot, int> lapenshards,
            int instantRevivalCount,
            int explorationProgress,
            StatAttributes.PointAllocation allocation,
            StatAttributes.PointSources statSources,
            SkillPoint skillPoint,
            IDictionary<int, int> gatheringCounts,
            IDictionary<int, int> guideRecords,
            SkillBook skillBook) {
            // The columns are made at once (a copy is written later, on another thread, while the settings go on
            // changing), then set on the stored row.
            var macros = skillMacros.Select<SkillMacro, Model.SkillMacro>(macro => macro).ToList();
            var outfits = wardrobes.Select<Wardrobe, Model.Wardrobe>(wardrobe => wardrobe).ToList();
            var binds = keyBinds.ToList();
            var bars = hotBars.Select(slots => slots.ToArray()).ToList();
            var stickers = favoriteStickers.ToList();
            var designers = favoriteDesigners.ToList();
            var shards = new Dictionary<LapenshardSlot, int>(lapenshards);
            var statAllocation = allocation.Attributes.ToDictionary(
                attribute => attribute,
                attribute => allocation[attribute]);
            var statPoints = new Dictionary<AttributePointSource, int>(statSources.Points);
            var skillPoints = skillPoint.Points.SelectMany(point => point.Value.Ranks.Select(rankPoint => new Model.SkillPoint {
                Source = point.Key,
                Rank = rankPoint.Key,
                Points = rankPoint.Value,
            }))
                .ToList();
            var gathering = new Dictionary<int, int>(gatheringCounts);
            var guides = new Dictionary<int, int>(guideRecords);
            var book = new Model.SkillBook {
                MaxSkillTabs = skillBook.MaxSkillTabs,
                ActiveSkillTabId = skillBook.ActiveSkillTabId,
            };
            var extraSkills = new Dictionary<int, short>(skillBook.ExtraSkills);
            var skillTabs = new List<Model.SkillTab>(skillBook.SkillTabs.Count);
            foreach (SkillTab skillTab in skillBook.SkillTabs) {
                Model.SkillTab model = skillTab;
                model.CharacterId = characterId;
                skillTabs.Add(model);
            }

            return Step(() => {
                Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

                CharacterConfig? config = Context.CharacterConfig.Find(characterId);
                if (config == null) {
                    return false;
                }

                config.KeyBinds = binds;
                config.HotBars = bars;
                config.SkillMacros = macros;
                config.Wardrobes = outfits;
                config.FavoriteStickers = stickers;
                config.FavoriteDesigners = designers;
                config.Lapenshards = shards;
                config.InstantRevivalCount = instantRevivalCount;
                config.ExplorationProgress = explorationProgress;
                config.StatAllocation = statAllocation;
                config.StatPoints = statPoints;
                config.SkillPoint = skillPoints;
                config.GatheringCounts = gathering;
                config.GuideRecords = guides;
                config.SkillBook = book;
                config.ExtraSkills = extraSkills;
                Context.CharacterConfig.Update(config);
                Context.SkillTab.UpdateRange(skillTabs);

                return Context.TrySaveChanges();
            });
        }

        #region Create
        public Account CreateAccount(Account account, string password) {
            return CreateAccountWithHash(account, HashPassword(password));
        }

        public static string HashPassword(string password) => BCrypt.Net.BCrypt.HashPassword(password, 13);

        // With the hash made before (HashPassword, slow), so no transaction or lock is held for it.
        public Account CreateAccountWithHash(Account account, string passwordHash) {
            Model.Account model = account;
            model.Id = 0;
            model.Password = passwordHash;
            if (TestAccounts.Enabled) {
                model.Currency = new AccountCurrency {
                    Meret = 9_999_999,
                };
                model.Permissions = AdminPermissions.Admin.ToString();
            }
            Context.Account.Add(model);
            Context.SaveChanges(); // Exception if failed.

            Context.Home.Add(new Home {
                AccountId = model.Id,
            });
            Context.UgcMap.Add(new UgcMap {
                OwnerId = model.Id,
                MapId = Constant.DefaultHomeMapId,
                Indoor = true,
                Number = Constant.DefaultHomeNumber,
            });
            Context.SaveChanges(); // Exception if failed.

            return model;
        }

        public Character? CreateCharacter(Character character) {
            Model.Character model = character;
            model.Id = 0;
            model.Channel = -1;
            if (TestAccounts.Enabled) {
                model.Currency = new CharacterCurrency {
                    Meso = 999999999,
                };
            }
            Context.Character.Add(model);
            return Context.TrySaveChanges() ? model : null;
        }

        public bool InitNewCharacter(long characterId, Unlock unlock) {
            CharacterUnlock model = unlock;
            model.CharacterId = characterId;
            Context.CharacterUnlock.Add(model);

            SkillTab? defaultTab = CreateSkillTab(characterId, new SkillTab("Build 1") {
                Id = characterId,
            });
            if (defaultTab == null) {
                return false;
            }

            var config = new CharacterConfig {
                CharacterId = characterId,
                SkillBook = new Model.SkillBook {
                    MaxSkillTabs = 1,
                    ActiveSkillTabId = defaultTab.Id,
                },
            };
            Context.CharacterConfig.Add(config);

            return Context.TrySaveChanges();
        }

        public SkillTab? CreateSkillTab(long characterId, SkillTab skillTab) {
            Model.SkillTab model = skillTab;
            model.CharacterId = characterId;
            Context.SkillTab.Add(model);
            return Context.TrySaveChanges() ? model : null;
        }
        #endregion

        // A new name for a character of the account, written at once. Taken when another character holds the name
        // (the name's unique index decides between two writers), Invalid when the character is not the account's
        // or the write failed for another reason. A session's own character is passed as well: its row version
        // moves with the write, and the next full save must not find it stale.
        public NameChangeRules.Refusal RenameCharacter(long accountId, long characterId, string name, Character? character = null) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Character? model = Context.Character.FirstOrDefault(row =>
                row.Id == characterId && row.AccountId == accountId);
            if (model == null) {
                return NameChangeRules.Refusal.Invalid;
            }
            if (IsNameOfAnother(characterId, name)) {
                return NameChangeRules.Refusal.Taken;
            }

            model.Name = name;
            if (!Context.TrySaveChanges()) {
                Context.Entry(model).State = EntityState.Detached;
                try {
                    return IsNameOfAnother(characterId, name) ? NameChangeRules.Refusal.Taken : NameChangeRules.Refusal.Invalid;
                } catch (Exception) {
                    return NameChangeRules.Refusal.Invalid;
                }
            }

            if (character != null) {
                (DateTime CharacterLastModified, DateTime AccountLastModified, DateTime UnlockLastModified)? updated = GetLastModifiedTimestamps(characterId);
                if (updated != null) {
                    character.LastModified = updated.Value.CharacterLastModified;
                }
            }
            return NameChangeRules.Refusal.None;
        }

        private bool IsNameOfAnother(long characterId, string name) {
            return Context.Character.Any(row => row.Id != characterId && row.Name.ToLower() == name.ToLower());
        }

        #region Delete
        public bool UpdateDelete(long accountId, long characterId, long time) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Character? model = Context.Character.FirstOrDefault(character =>
                character.Id == characterId && character.AccountId == accountId);
            if (model == null) {
                return false;
            }

            model.DeleteTime = time.FromEpochSeconds();
            Context.Update(model);
            return Context.TrySaveChanges();
        }

        public bool DeleteCharacter(long accountId, long characterId) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Character? character = Context.Character.FirstOrDefault(character =>
                character.Id == characterId && character.AccountId == accountId);
            if (character == null) {
                return false;
            }

            Context.Remove(character);
            MoveHomeBlocksOf(accountId, characterId);
            return Context.TrySaveChanges();
        }
        #endregion
    }

}
