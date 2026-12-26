using System;

namespace Maple2.Tools;

// The client the server speaks to: the CLIENT_VERSION environment variable, the number that client's version check
// carries. 2525 (unset or empty) is the Korean client, 12 the last global one. Read once at start: one server, one
// version, with a database of its own. LOCALE is something else, the region a client was started with.
// A static readonly bool costs nothing where packets are written: the compiler of the running server drops the
// branch that is not taken.
public static class ClientVersion {
    public const uint KMS2 = 2525;
    public const uint GMS2 = 12;

    public static readonly uint Number = Read();
    public static readonly bool IsGms2 = Number == GMS2;

    public static bool TryRead(string? value, out uint version, out string error) {
        error = string.Empty;
        version = KMS2;
        if (string.IsNullOrWhiteSpace(value)) return true;
        if (uint.TryParse(value.Trim(), out version) && version is KMS2 or GMS2) return true;

        error = $"CLIENT_VERSION '{value}' is not {KMS2} or {GMS2} (unset or empty = {KMS2})";
        return false;
    }

    private static uint Read() {
        if (!TryRead(Environment.GetEnvironmentVariable("CLIENT_VERSION"), out uint version, out string error)) {
            throw new ArgumentException(error);
        }
        return version;
    }
}
