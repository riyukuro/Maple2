using System.Globalization;
using System.Text;

namespace Maple2.Server.Core.Packets;

// What the client takes as a text of a window (the client's docs/server-windows.md, "Limits"). It does not open a window
// with a text that is not valid, so a server tests what an operator or a player wrote before it goes into one.
public static class ServerWindowText {
    public const int Short = 40; // a title, tab, column or button
    public const int Long = 500;
    public const long Most = 9007199254740991; // the largest number
    private const int MostMarks = 4; // combining marks in a row

    // A name in the game's string tables or in a pack's.
    public static bool IsKey(string name) => name.Length is > 0 and <= 64 && name.All(c => IsLetter(c) || char.IsAsciiLetterUpper(c));

    // A picture of a pack: names with single slashes between them, none of them starting with a dot.
    public static bool IsPath(string path) => path.Length <= 200 && path.Split('/').All(name => name.Length > 0 && name[0] != '.' && name.All(IsLetter));

    private static bool IsLetter(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-' or '.';

    // Nothing of it can be seen: spaces, characters without a width, and the letters that are drawn as nothing.
    public static bool IsBlank(string text) => text.EnumerateRunes().All(rune => Rune.IsWhiteSpace(rune) || rune.Value is 0x115F or 0x1160 or 0x2800 or 0x3164 or 0xFFA0
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.Control or UnicodeCategory.NonSpacingMark or UnicodeCategory.OtherNotAssigned);

    // Characters outside the basic plane count as one.
    public static int Length(string text) => text.Length - text.Where((c, i) => char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(text[i - 1])).Count();

    public static bool IsValid(string text) {
        int marks = 0;
        for (int i = 0; i < text.Length;) {
            if (Rune.DecodeFromUtf16(text.AsSpan(i), out Rune rune, out int used) != System.Buffers.OperationStatus.Done) {
                return false;
            }
            i += used;
            UnicodeCategory kind = Rune.GetUnicodeCategory(rune);
            // The numbers turn the direction of writing.
            if (kind is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator || kind is UnicodeCategory.Control && rune.Value != '\n'
                || rune.Value is 0x061C or 0x200E or 0x200F or >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069) {
                return false;
            }
            marks = kind is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark ? marks + 1 : 0;
            if (marks > MostMarks) {
                return false;
            }
        }
        return true;
    }
}
