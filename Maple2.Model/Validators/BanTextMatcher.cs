using Maple2.Model.Metadata;

namespace Maple2.Model.Validators;

// The tables a text field checks (the client's CheckerOption types, CBanTextChecker::CheckTextOption). The client's
// length bit (1) is not here: the server's own length rules cover it.
[Flags]
public enum BanTextChecks : uint {
    None = 0,
    ReserveIdAll = 0x02,
    ReserveIdAny = 0x04,
    ReserveWord = 0x08,
    BanWord = 0x10,
    UgcBanWord = 0x20,
    StartWith = 0x40,
    BanWordAll = 0x80,

    // Mail title and text, buddy memo, club name, player motto, billboard title and description, home name, home block
    // memo, guild, guild grade and maid names, skill and wardrobe tab names, party recruit title (client mask 0xd8,
    // 0xd9 with the length bit).
    Text = ReserveWord | BanWord | StartWith | BanWordAll,
    // Character name and party search text (client mask 0xdf).
    CharacterName = Text | ReserveIdAll | ReserveIdAny,
    // Pet name (client mask 0x91).
    PetName = BanWord | BanWordAll,
    // Item name and the market's search text, description and product name (client mask 0xf9 and 0xf8).
    Market = Text | UgcBanWord,
    // Music title (client mask 0xd1).
    MusicTitle = BanWord | StartWith | BanWordAll,
}

// The banned words by kind and the text checks of CBanTextChecker::CheckTextOption: the tables are looked at in the
// client's order and a text is refused by the first table that holds a word of it. Words are compared without case.
public sealed class BanTextMatcher {
    private readonly HashSet<string> reserveIdAll = new(StringComparer.OrdinalIgnoreCase);
    private readonly string[] reserveIdAny;
    private readonly string[] reserveWord;
    private readonly string[] banWord;
    private readonly string[] ugcBanWord;
    private readonly string[] startWith;
    private readonly HashSet<string> banWordAll = new(StringComparer.OrdinalIgnoreCase);

    public BanTextMatcher(IEnumerable<BanWordMetadata> words) {
        var any = new List<string>();
        var reserve = new List<string>();
        var ban = new List<string>();
        var ugc = new List<string>();
        var start = new List<string>();
        foreach (BanWordMetadata word in words) {
            if (string.IsNullOrEmpty(word.Value)) {
                continue;
            }
            switch (word.Kind) {
                case BanWordKind.ReserveIdAll:
                    reserveIdAll.Add(word.Value);
                    break;
                case BanWordKind.ReserveIdAny:
                    any.Add(word.Value);
                    break;
                case BanWordKind.ReserveWord:
                    reserve.Add(word.Value);
                    break;
                case BanWordKind.BanWord:
                    ban.Add(word.Value);
                    break;
                case BanWordKind.Ugc:
                    ugc.Add(word.Value);
                    break;
                case BanWordKind.StartWith:
                    start.Add(word.Value);
                    break;
                case BanWordKind.BanWordAll:
                    banWordAll.Add(word.Value);
                    break;
            }
        }
        reserveIdAny = any.ToArray();
        reserveWord = reserve.ToArray();
        banWord = ban.ToArray();
        ugcBanWord = ugc.ToArray();
        startWith = start.ToArray();
    }

    // The banned word that refuses the text under the checks, or null. The word is the one the text holds (the
    // character create answer names it).
    public string? Find(string text, BanTextChecks checks) {
        if (string.IsNullOrEmpty(text) || checks == BanTextChecks.None) {
            return null;
        }
        // The client skips tags (<...> and a link up to </A>) while it looks for a word, so a word is not read out of
        // one; blanking them with a separator no word holds does the same here.
        string plain = BlankTags(text);
        if (checks.HasFlag(BanTextChecks.ReserveIdAll) && reserveIdAll.TryGetValue(text, out string? reserved)) {
            return reserved;
        }
        if (checks.HasFlag(BanTextChecks.ReserveIdAny) && Inside(reserveIdAny, plain) is { } any) {
            return any;
        }
        if (checks.HasFlag(BanTextChecks.ReserveWord) && Inside(reserveWord, plain) is { } reserve) {
            return reserve;
        }
        if (checks.HasFlag(BanTextChecks.BanWord) && Inside(banWord, plain) is { } ban) {
            return ban;
        }
        if (checks.HasFlag(BanTextChecks.UgcBanWord) && Inside(ugcBanWord, plain) is { } ugc) {
            return ugc;
        }
        if (checks.HasFlag(BanTextChecks.StartWith) && StartingWord(plain) is { } start) {
            return start;
        }
        if (checks.HasFlag(BanTextChecks.BanWordAll) && WholeWord(plain) is { } whole) {
            return whole;
        }
        return null;
    }

    // FindStartWithWord: a word of the text (the text start, or after a space) begins with a table word.
    private string? StartingWord(string text) {
        if (startWith.Length == 0) {
            return null;
        }
        ReadOnlySpan<char> rest = text;
        while (true) {
            int space = rest.IndexOf(' ');
            ReadOnlySpan<char> token = space < 0 ? rest : rest[..space];
            string? longest = null;
            foreach (string word in startWith) {
                if (token.StartsWith(word, StringComparison.OrdinalIgnoreCase) && (longest == null || word.Length > longest.Length)) {
                    longest = word;
                }
            }
            if (longest != null) {
                return longest;
            }
            if (space < 0) {
                return null;
            }
            rest = rest[(space + 1)..];
        }
    }

    // FindBanWordAll: a table word that is a whole space-separated word of the text, not a part of a longer one.
    private string? WholeWord(string text) {
        if (banWordAll.Count == 0) {
            return null;
        }
        if (text.IndexOf(' ') < 0) {
            return banWordAll.TryGetValue(text, out string? single) ? single : null;
        }
        foreach (string token in text.Split(' ')) {
            if (token.Length > 0 && banWordAll.TryGetValue(token, out string? word)) {
                return word;
            }
        }
        return null;
    }

    // The word of the table the text holds, the first in the text (the longest of those at one place).
    public static string? Inside(ReadOnlySpan<string> words, string text) {
        string? found = null;
        int foundAt = int.MaxValue;
        foreach (string word in words) {
            int at = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (at < 0) {
                continue;
            }
            if (at < foundAt || (at == foundAt && word.Length > found!.Length)) {
                found = word;
                foundAt = at;
            }
        }
        return found;
    }

    // TextFilterUnit::Find skips a tag from '<' to '>' and a link (<A ...) up to its </A>.
    private static string BlankTags(string text) {
        if (!text.Contains('<')) {
            return text;
        }
        char[] chars = text.ToCharArray();
        for (int i = 0; i < chars.Length; i++) {
            if (chars[i] != '<') {
                continue;
            }
            int end;
            if (i + 1 < chars.Length && chars[i + 1] == 'A') {
                int close = text.IndexOf("</A>", i, StringComparison.Ordinal);
                end = close > 0 ? close + 3 : i;
            } else {
                int gt = text.IndexOf('>', i);
                end = gt > 0 ? gt : i;
            }
            for (int j = i; j <= end; j++) {
                chars[j] = '\u0001';
            }
            i = end;
        }
        return new string(chars);
    }
}
