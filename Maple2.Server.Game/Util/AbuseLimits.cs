using System.Collections.Concurrent;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Util;

// Rate limits on a character's chat lines, whispers, trade requests, market searches, home visits and home passwords, on
// top of the client's own spam restriction (ChatRestriction, the constants table's FastChat and SameChat values). Each
// limit is a burst and the time one more use comes back in; a burst or a refill time of 0 turns the limit off. The values come from the
// environment at start (AbuseLimitSetting); every default is chosen here, far above what a player types by hand:
// - chat lines of any type the player types (not whispers): 10 at once, then one a second;
// - whispers: 6 at once, then one each 2 s;
// - trade requests: 3 at once, then one each 10 s;
// - searches of the Meret market and the Black Market (a page, a tab or a text asked for): 30 at once, then two a second;
// - visits to a home (the visit request, a plot's door, a friend-home portal): 15 at once, then one each 2 s;
// - passwords typed for another player's home: 10 at once, then one each 10 s (the client waits 10 s after 5 wrong ones);
// - loads of the home the player stands in, which the client asks for once per map load: 30 at once, then one a second;
// - invites and mail to other players (party, guild, club, group chat, friend, mentor, home, wedding, duet and mini game
//   invites, a guild application, a guild mail): 30 at once, then one each 2 s;
// - lookups that read the database or ask the World server (a player's info, a name, the party finder, guild lists, the
//   meso market, the world map): 60 at once, then four a second;
// - changes of the player's own that are stored or passed on at once (motto, title, home settings, saved layouts, home
//   block list, skill book, guild settings, design lab projects): 60 at once, then two a second.
// A GM (AdminLevel 50 and up) is not limited by these (MS2_ABUSE_GM_EXEMPT=off limits one); the spam restriction holds for everyone.
public static class AbuseLimitSetting {
    public const string ChatBurst = "MS2_CHAT_BURST";
    public const string ChatRefillMs = "MS2_CHAT_REFILL_MS";
    public const string WhisperBurst = "MS2_WHISPER_BURST";
    public const string WhisperRefillMs = "MS2_WHISPER_REFILL_MS";
    public const string TradeBurst = "MS2_TRADE_BURST";
    public const string TradeRefillMs = "MS2_TRADE_REFILL_MS";
    public const string MarketSearchBurst = "MS2_MARKET_SEARCH_BURST";
    public const string MarketSearchRefillMs = "MS2_MARKET_SEARCH_REFILL_MS";
    public const string HomeVisitBurst = "MS2_HOME_VISIT_BURST";
    public const string HomeVisitRefillMs = "MS2_HOME_VISIT_REFILL_MS";
    public const string HomePasswordBurst = "MS2_HOME_PASSWORD_BURST";
    public const string HomePasswordRefillMs = "MS2_HOME_PASSWORD_REFILL_MS";
    public const string HomeLoadBurst = "MS2_HOME_LOAD_BURST";
    public const string HomeLoadRefillMs = "MS2_HOME_LOAD_REFILL_MS";
    public const string InviteBurst = "MS2_INVITE_BURST";
    public const string InviteRefillMs = "MS2_INVITE_REFILL_MS";
    public const string LookupBurst = "MS2_LOOKUP_BURST";
    public const string LookupRefillMs = "MS2_LOOKUP_REFILL_MS";
    public const string SaveBurst = "MS2_SAVE_BURST";
    public const string SaveRefillMs = "MS2_SAVE_REFILL_MS";

    public const int DefaultChatBurst = 10;
    public const long DefaultChatRefillMs = 1000;
    public const int DefaultWhisperBurst = 6;
    public const long DefaultWhisperRefillMs = 2000;
    public const int DefaultTradeBurst = 3;
    public const long DefaultTradeRefillMs = 10000;
    public const int DefaultMarketSearchBurst = 30;
    public const long DefaultMarketSearchRefillMs = 500;
    public const int DefaultHomeVisitBurst = 15;
    public const long DefaultHomeVisitRefillMs = 2000;
    public const int DefaultHomePasswordBurst = 10;
    public const long DefaultHomePasswordRefillMs = 10000;
    public const int DefaultHomeLoadBurst = 30;
    public const long DefaultHomeLoadRefillMs = 1000;
    // In recorded play the most in a minute are 8 mails, 3 guild packets and 2 friend packets, any kind of them.
    public const int DefaultInviteBurst = 30;
    public const long DefaultInviteRefillMs = 2000;
    // The most in a second is one of each kind, of the guild's two.
    public const int DefaultLookupBurst = 60;
    public const long DefaultLookupRefillMs = 250;
    public const int DefaultSaveBurst = 60;
    public const long DefaultSaveRefillMs = 500;

    // "off" checks a GM as a player is checked, by these limits and the move check (a test with GM accounts);
    // anything else, or nothing, keeps a GM exempt.
    public const string GmExempt = "MS2_ABUSE_GM_EXEMPT";
    public static readonly bool GmExemptOn = ParseGmExempt(Environment.GetEnvironmentVariable(GmExempt));

    public static bool ParseGmExempt(string? value) => !string.Equals(value?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

    // "on" lets a GM with the Debug permission use the test hook /debug flood (DebugCommand.FloodCommand); anything
    // else, or nothing, keeps it off: a GM is not limited, so on a public server it would let one flood players.
    public const string DebugFlood = "MS2_DEBUG_FLOOD";
    public static readonly bool DebugFloodOn = ParseOn(Environment.GetEnvironmentVariable(DebugFlood));

    public static bool ParseOn(string? value) => string.Equals(value?.Trim(), "on", StringComparison.OrdinalIgnoreCase);

    public static readonly (int Burst, long RefillMs) Chat = Read(ChatBurst, ChatRefillMs, DefaultChatBurst, DefaultChatRefillMs);
    public static readonly (int Burst, long RefillMs) Whisper = Read(WhisperBurst, WhisperRefillMs, DefaultWhisperBurst, DefaultWhisperRefillMs);
    public static readonly (int Burst, long RefillMs) Trade = Read(TradeBurst, TradeRefillMs, DefaultTradeBurst, DefaultTradeRefillMs);
    public static readonly (int Burst, long RefillMs) MarketSearch = Read(MarketSearchBurst, MarketSearchRefillMs, DefaultMarketSearchBurst, DefaultMarketSearchRefillMs);
    public static readonly (int Burst, long RefillMs) HomeVisit = Read(HomeVisitBurst, HomeVisitRefillMs, DefaultHomeVisitBurst, DefaultHomeVisitRefillMs);
    public static readonly (int Burst, long RefillMs) HomePassword = Read(HomePasswordBurst, HomePasswordRefillMs, DefaultHomePasswordBurst, DefaultHomePasswordRefillMs);
    public static readonly (int Burst, long RefillMs) HomeLoad = Read(HomeLoadBurst, HomeLoadRefillMs, DefaultHomeLoadBurst, DefaultHomeLoadRefillMs);
    public static readonly (int Burst, long RefillMs) Invite = Read(InviteBurst, InviteRefillMs, DefaultInviteBurst, DefaultInviteRefillMs);
    public static readonly (int Burst, long RefillMs) Lookup = Read(LookupBurst, LookupRefillMs, DefaultLookupBurst, DefaultLookupRefillMs);
    public static readonly (int Burst, long RefillMs) Save = Read(SaveBurst, SaveRefillMs, DefaultSaveBurst, DefaultSaveRefillMs);

    private static (int, long) Read(string burstName, string refillName, int burst, long refillMs) =>
        (Parse(Environment.GetEnvironmentVariable(burstName), burst), Parse(Environment.GetEnvironmentVariable(refillName), refillMs));

    // A whole number of 0 or more; anything else keeps the default.
    public static int Parse(string? value, int fallback) =>
        int.TryParse(value?.Trim(), out int parsed) && parsed >= 0 ? parsed : fallback;

    public static long Parse(string? value, long fallback) =>
        long.TryParse(value?.Trim(), out long parsed) && parsed >= 0 ? parsed : fallback;
}

// One character's limits. Kept by character id on this Game server, so a new session of the character (a
// relog, a return from another channel) finds the restriction and the buckets it left; another channel's server
// keeps its own.
public sealed class CharacterLimits {
    public readonly ChatRestriction Chat = new();
    public readonly TokenBucket ChatLines;
    public readonly TokenBucket Whispers;
    public readonly TokenBucket TradeRequests;
    public readonly TokenBucket MarketSearches;
    public readonly TokenBucket HomeVisits;
    public readonly TokenBucket HomePasswords;
    public readonly TokenBucket HomeLoads;
    public readonly TokenBucket Invites;
    public readonly TokenBucket Lookups;
    public readonly TokenBucket Saves;
    // The lines on what the limits dropped, at most one in LogGate.EveryMs with the count since the last one.
    public readonly LogGate FloodLog = new();
    public readonly LogGate TradeLog = new();
    public readonly LogGate MarketSearchLog = new();
    public readonly LogGate HomeVisitLog = new();
    public readonly LogGate HomePasswordLog = new();
    public readonly LogGate HomeLoadLog = new();
    public readonly LogGate InviteLog = new();
    public readonly LogGate LookupLog = new();
    public readonly LogGate SaveLog = new();
    internal long LastUsed;

    // A limit was asked (a line, a whisper, a trade request, a market search, a home visit and so on): the entry is kept ForgetAfterMs from now.
    public void Used(long now) => Interlocked.Exchange(ref LastUsed, now);

    public CharacterLimits() : this(AbuseLimitSetting.Chat, AbuseLimitSetting.Whisper, AbuseLimitSetting.Trade, AbuseLimitSetting.MarketSearch,
        AbuseLimitSetting.HomeVisit, AbuseLimitSetting.HomePassword, AbuseLimitSetting.HomeLoad,
        AbuseLimitSetting.Invite, AbuseLimitSetting.Lookup, AbuseLimitSetting.Save) { }

    public CharacterLimits((int Burst, long RefillMs) chat, (int Burst, long RefillMs) whisper, (int Burst, long RefillMs) trade,
                           (int Burst, long RefillMs) marketSearch, (int Burst, long RefillMs) homeVisit, (int Burst, long RefillMs) homePassword,
                           (int Burst, long RefillMs) homeLoad, (int Burst, long RefillMs) invite, (int Burst, long RefillMs) lookup,
                           (int Burst, long RefillMs) save) {
        ChatLines = new TokenBucket(chat.Burst, chat.RefillMs);
        Whispers = new TokenBucket(whisper.Burst, whisper.RefillMs);
        TradeRequests = new TokenBucket(trade.Burst, trade.RefillMs);
        MarketSearches = new TokenBucket(marketSearch.Burst, marketSearch.RefillMs);
        HomeVisits = new TokenBucket(homeVisit.Burst, homeVisit.RefillMs);
        HomePasswords = new TokenBucket(homePassword.Burst, homePassword.RefillMs);
        HomeLoads = new TokenBucket(homeLoad.Burst, homeLoad.RefillMs);
        Invites = new TokenBucket(invite.Burst, invite.RefillMs);
        Lookups = new TokenBucket(lookup.Burst, lookup.RefillMs);
        Saves = new TokenBucket(save.Burst, save.RefillMs);
    }

    // The rate limit on market searches (MarketSearches), which read the whole list of listings each: true when this
    // one is past it, and the handler answers without a search. A GM is not limited.
    public static bool RefuseMarketSearch(GameSession session, long now) =>
        Refuse(session, now, session.Limits.MarketSearches, session.Limits.MarketSearchLog, "Market search");

    // The rate limit on visits to a home (HomeVisits), which load the whole home each: true when this one is past it, and
    // the home is not loaded. A GM is not limited.
    public static bool RefuseHomeVisit(GameSession session, long now) =>
        Refuse(session, now, session.Limits.HomeVisits, session.Limits.HomeVisitLog, "Home visit");

    // The rate limit on passwords typed for another player's home (HomePasswords): true when this one is past it, and it
    // is answered as a wrong one, right or not. A GM is not limited.
    public static bool RefuseHomePassword(GameSession session, long now) =>
        Refuse(session, now, session.Limits.HomePasswords, session.Limits.HomePasswordLog, "Home password");

    // The rate limit on loads of the home the player stands in (HomeLoads), which read the home from the database each:
    // true when this one is past it, and it goes without an answer; the client has the home of its first load. A GM is
    // not limited.
    public static bool RefuseHomeLoad(GameSession session, long now) =>
        Refuse(session, now, session.Limits.HomeLoads, session.Limits.HomeLoadLog, "Home load");

    // The rate limit on what reaches another player (Invites): true when this one is past it, and nothing is sent to the
    // other player; the sender gets the error its window knows. A GM is not limited.
    public static bool RefuseInvite(GameSession session, long now) =>
        Refuse(session, now, session.Limits.Invites, session.Limits.InviteLog, "Invite or mail");

    // The rate limit on lookups (Lookups), which read the database or ask the World server each: true when this one is
    // past it, and it is answered as one that found nothing. A GM is not limited.
    public static bool RefuseLookup(GameSession session, long now) =>
        Refuse(session, now, session.Limits.Lookups, session.Limits.LookupLog, "Lookup");

    // The rate limit on the player's own changes that are stored or passed on at once (Saves): true when this one is past
    // it, and nothing changes. A GM is not limited.
    public static bool RefuseSave(GameSession session, long now) =>
        Refuse(session, now, session.Limits.Saves, session.Limits.SaveLog, "Save");

    private static bool Refuse(GameSession session, long now, TokenBucket bucket, LogGate log, string what) {
        if (Exempt(session.Player.AdminPermissions)) {
            return false;
        }
        session.Limits.Used(now);
        if (bucket.TryTake(now, out _)) {
            return false;
        }
        if (log.Count(now) is > 0 and int count) {
            Serilog.Log.Logger.ForContext<CharacterLimits>().Information("{What:l} dropped by the rate limit: {Player} ({CharacterId}) ({Count} since the last line)",
                what, session.PlayerName, session.CharacterId, count);
        }
        return true;
    }

    // The bucket a chat line of this type takes from: whispers their own, every other line the player types the
    // chat one. null for a line the client builds itself (the whisper reject, a mini game's line) and for a type
    // the server does not pass on.
    public TokenBucket? For(ChatType type) {
        return type switch {
            ChatType.WhisperTo => Whispers,
            ChatType.Normal or ChatType.Party or ChatType.Guild or ChatType.GuildNotice or ChatType.World or ChatType.Channel
                or ChatType.Super or ChatType.Club or ChatType.Wedding or ChatType.UgcEvent => ChatLines,
            _ => null,
        };
    }

    // A GM is not limited, unless MS2_ABUSE_GM_EXEMPT is off.
    public static bool Exempt(AdminPermissions permissions) => Exempt(permissions, AbuseLimitSetting.GmExemptOn);

    public static bool Exempt(AdminPermissions permissions, bool gmExempt) => gmExempt && AdminLevel.IsGm(permissions);

    private static readonly ConcurrentDictionary<long, CharacterLimits> ByCharacter = new();
    // Entries neither used (Used) nor asked for by a map entry in this long are dropped when the table is pruned
    // (every restriction and bucket has run out by then). The remove drops only the entry it looked at, never one
    // made for the character since.
    public const long ForgetAfterMs = 30 * 60 * 1000;
    private static long nextPrune;

    public static CharacterLimits Of(long characterId, long now) {
        if (now >= Interlocked.Read(ref nextPrune)) {
            Interlocked.Exchange(ref nextPrune, now + ForgetAfterMs);
            foreach ((long id, CharacterLimits limits) in ByCharacter) {
                if (now - Interlocked.Read(ref limits.LastUsed) > ForgetAfterMs) {
                    ByCharacter.TryRemove(new KeyValuePair<long, CharacterLimits>(id, limits));
                }
            }
        }
        CharacterLimits entry = ByCharacter.GetOrAdd(characterId, _ => new CharacterLimits());
        entry.Used(now);
        return entry;
    }
}
