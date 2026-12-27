using Maple2.Server.Global.Service;

namespace Maple2.Server.Core.Helpers;

// What an id and a password must be for a request for an account (the Register extension). A first login with a new id
// keeps no such rule, as before.
public static class RegisterRules {
    public const int MinId = 3;
    public const int MaxId = 20;
    public const int MinPassword = 8;
    // The hash reads 72 bytes; the characters allowed are one byte each.
    public const int MaxPassword = 64;
    private const int RegionLength = 2;

    // The account's name: what the login makes of the id and region it gets as one text.
    public static string AccountName(string id, string region) => (id + region).Trim().ToLower();

    // The answer when a rule is broken, null when the id and the password are good.
    public static RegisterResponse? Check(string id, string region, string password) {
        if (id.Length is < MinId or > MaxId) {
            return NotAllowed(RegisterResponse.Types.Rule.IdLength, MinId, MaxId);
        }
        if (!id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            || !(region.Length is 0 or RegionLength && region.All(char.IsAsciiLetter))) {
            return NotAllowed(RegisterResponse.Types.Rule.IdCharacters);
        }
        if (password.Length is < MinPassword or > MaxPassword) {
            return NotAllowed(RegisterResponse.Types.Rule.PasswordLength, MinPassword, MaxPassword);
        }
        // The login cuts spaces off both ends.
        if (!password.All(c => c is >= ' ' and <= '~') || password[0] == ' ' || password[^1] == ' ') {
            return NotAllowed(RegisterResponse.Types.Rule.PasswordCharacters);
        }
        if (password.Equals(id, StringComparison.OrdinalIgnoreCase)) {
            return NotAllowed(RegisterResponse.Types.Rule.PasswordIsId);
        }
        return null;
    }

    private static RegisterResponse NotAllowed(RegisterResponse.Types.Rule rule, int min = 0, int max = 0) => new() {
        Answer = RegisterResponse.Types.Answer.NotAllowed,
        Rule = rule,
        Min = min,
        Max = max,
    };
}
