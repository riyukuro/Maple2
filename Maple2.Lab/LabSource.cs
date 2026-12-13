namespace Maple2.Lab;

// Source checks done before Lua compiles a chunk.
internal static class LabSource {
    /// <summary>
    /// Returns the line of the first "&lt; close &gt;" attribute, or 0 when there is none. To-be-closed
    /// variables are refused: a coroutine that dies inside a hook keeps hooks off, and closing it later
    /// (coroutine.close, or coroutine.wrap after an error) runs __close with no instruction budget.
    /// Comments and strings are skipped the way the Lua lexer skips them, so a comment between the
    /// tokens does not hide the attribute.
    /// </summary>
    public static int FindCloseAttribute(string src) {
        int line = 1;
        int i = 0;
        int n = src.Length;
        // The last two tokens: '<' then the name "close".
        int state = 0;
        int closeLine = 0;
        while (i < n) {
            char c = src[i];
            if (c == '\n') {
                line++;
                i++;
                continue;
            }
            if (c is ' ' or '\t' or '\r' or '\f' or '\v') {
                i++;
                continue;
            }
            if (c == '-' && i + 1 < n && src[i + 1] == '-') {
                i += 2;
                int level = LongBracketLevel(src, i);
                if (level >= 0) {
                    i = SkipLongBracket(src, i, level, ref line);
                } else {
                    while (i < n && src[i] != '\n') {
                        i++;
                    }
                }
                continue;
            }
            if (c == '[') {
                int level = LongBracketLevel(src, i);
                if (level >= 0) {
                    i = SkipLongBracket(src, i, level, ref line);
                    state = 0;
                    continue;
                }
            }
            if (c is '"' or '\'') {
                i++;
                while (i < n && src[i] != c) {
                    if (src[i] == '\\' && i + 1 < n) {
                        i++;
                    }
                    if (src[i] == '\n') {
                        line++;
                    }
                    i++;
                }
                i++;
                state = 0;
                continue;
            }
            if (char.IsAsciiLetter(c) || c == '_') {
                int start = i;
                while (i < n && (char.IsAsciiLetterOrDigit(src[i]) || src[i] == '_')) {
                    i++;
                }
                bool isClose = i - start == 5 && string.CompareOrdinal(src, start, "close", 0, 5) == 0;
                if (state == 1 && isClose) {
                    state = 2;
                    closeLine = line;
                } else {
                    state = 0;
                }
                continue;
            }
            if (c == '<') {
                bool single = i + 1 >= n || (src[i + 1] != '<' && src[i + 1] != '=');
                state = single ? 1 : 0;
                i += single ? 1 : 2;
                continue;
            }
            if (c == '>' && state == 2) {
                return closeLine;
            }
            state = 0;
            i++;
        }
        return 0;
    }

    // At src[i] == '[': the level of a long bracket "[==[" (number of '='), or -1.
    private static int LongBracketLevel(string src, int i) {
        if (i >= src.Length || src[i] != '[') {
            return -1;
        }
        int j = i + 1;
        while (j < src.Length && src[j] == '=') {
            j++;
        }
        return j < src.Length && src[j] == '[' ? j - i - 1 : -1;
    }

    private static int SkipLongBracket(string src, int i, int level, ref int line) {
        i += level + 2;
        while (i < src.Length) {
            char c = src[i];
            if (c == '\n') {
                line++;
            } else if (c == ']') {
                int j = i + 1;
                while (j < src.Length && src[j] == '=') {
                    j++;
                }
                if (j - i - 1 == level && j < src.Length && src[j] == ']') {
                    return j + 1;
                }
            }
            i++;
        }
        return i;
    }
}
