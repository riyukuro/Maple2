using Maple2.Database.Context;
using Maple2.Model.Validators;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Storage;

// The banned words: the static table (ban-word metadata) and the live list GMs keep (banword command,
// DynamicBanWordRules). A live word counts in every check a static one does, whatever its chat type: Block and Mask only
// tell the client what to do with a chat line; a name, title, memo or search text holding the word is refused.
public class BanWordStorage {
    // How long a server may hold the live list before it reads it again. The channels also reload it at once when a GM
    // changes it (ReloadDynamicWords); the login server has no such push and sees a change within this time.
    public static readonly TimeSpan DynamicRefresh = TimeSpan.FromSeconds(10);

    private readonly MetadataContext context;
    private readonly Func<IEnumerable<string>>? loadDynamic;
    private readonly object dynamicLock = new();
    private volatile string[] dynamicWords = [];
    private bool dynamicLoaded;
    private long dynamicLoadedAt;

    private readonly object matcherLock = new();
    private volatile BanTextMatcher? matcher;

    // Static words only.
    public BanWordStorage(MetadataContext context) {
        this.context = context;
    }

    public BanWordStorage(MetadataContext context, GameStorage gameStorage) : this(context, () => {
        using GameStorage.Request db = gameStorage.Context();
        return db.GetDynamicBanWords().Select(word => word.Word).ToList();
    }) { }

    private BanWordStorage(MetadataContext context, Func<IEnumerable<string>> loadDynamic) {
        this.context = context;
        this.loadDynamic = loadDynamic;
    }

    // The live words from loadDynamic instead of the game database (tests).
    public static BanWordStorage WithDynamicWords(MetadataContext context, Func<IEnumerable<string>> loadDynamic) {
        return new BanWordStorage(context, loadDynamic);
    }

    // Reads the static words now instead of at the first text a player sends.
    public void LoadStaticWords() {
        Matcher();
    }

    // Reads the live list now (a GM changed it).
    public void ReloadDynamicWords() {
        if (loadDynamic == null) {
            return;
        }
        lock (dynamicLock) {
            Load();
        }
    }

    private string[] DynamicWords() {
        if (loadDynamic == null) {
            return [];
        }
        if (!DynamicStale()) {
            return dynamicWords;
        }
        // Only the first read waits for the db. A refresh is done by one caller; the others keep the words held
        // meanwhile instead of waiting for a slow read.
        if (!Volatile.Read(ref dynamicLoaded)) {
            lock (dynamicLock) {
                if (DynamicStale()) {
                    Load();
                }
            }
            return dynamicWords;
        }
        if (Monitor.TryEnter(dynamicLock)) {
            try {
                if (DynamicStale()) {
                    Load();
                }
            } finally {
                Monitor.Exit(dynamicLock);
            }
        }
        return dynamicWords;
    }

    private bool DynamicStale() {
        return !Volatile.Read(ref dynamicLoaded) || Environment.TickCount64 - dynamicLoadedAt >= (long) DynamicRefresh.TotalMilliseconds;
    }

    // Under dynamicLock. A failed read keeps the words held and waits a refresh before the next try.
    private void Load() {
        try {
            dynamicWords = loadDynamic!()
                .Where(word => !string.IsNullOrWhiteSpace(word))
                .ToArray();
        } catch (Exception) {
            // keep the words held
        }
        dynamicLoadedAt = Environment.TickCount64;
        Volatile.Write(ref dynamicLoaded, true);
    }

    // The banned word the text holds under the checks, or null (CBanTextChecker::CheckTextOption: each text field
    // passes the tables its client check passes). The live words count in every check, as a word inside the text. The
    // character create answer names the word (s_char_err_ban_any: "Contains a forbidden word ({0}).").
    public string? FindBannedWord(string text, BanTextChecks checks) {
        if (string.IsNullOrEmpty(text)) {
            return null;
        }
        if (Matcher().Find(text, checks) is { } word) {
            return word;
        }
        return BanTextMatcher.Inside(DynamicWords(), text);
    }

    public bool ContainsBannedWord(string text, BanTextChecks checks) => FindBannedWord(text, checks) != null;

    // A check for the rules that take the test as a function.
    public Func<string, bool> Checker(BanTextChecks checks) => text => ContainsBannedWord(text, checks);

    private BanTextMatcher Matcher() {
        if (matcher != null) {
            return matcher;
        }
        lock (matcherLock) {
            if (matcher == null) {
                using MetadataContext words = context.Open();
                matcher = new BanTextMatcher(words.BanWordMetadata.ToList());
            }
            return matcher;
        }
    }
}
