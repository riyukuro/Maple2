namespace Maple2.Database.Storage;

// TEST_ACCOUNTS=true makes this a test server: every new account is a GameMaster with 9,999,999 merets, every new
// character starts with 999,999,999 mesos, an account row with no password takes any password, and the login takes an
// empty id or password. Off by default in every build, and never for a server other people can reach. The World makes
// the accounts and checks the passwords, the Login server makes the characters: both read it.
public static class TestAccounts {
    public const string Variable = "TEST_ACCOUNTS";

    public const string Warning =
        "############ " + Variable + " IS ON: every new account is a GameMaster with free merets and mesos, and an account "
        + "without a password lets anyone in. This is for a test server only; unset it on a server other people can reach. "
        + "############";

    // Set in tests only.
    public static bool Enabled { get; set; } = Parse(Environment.GetEnvironmentVariable(Variable));

    // Only "true" (any case) turns it on.
    public static bool Parse(string? value) => bool.TryParse(value, out bool on) && on;
}
