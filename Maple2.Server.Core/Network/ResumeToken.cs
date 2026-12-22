using System.Security.Cryptography;

namespace Maple2.Server.Core.Network;

/// <summary>
/// The proof that a new connection is the client of a held session (extension SessionResume): random, good for one
/// resume, and known to the client only. Here it is kept as its hash, in the memory of the session it belongs to, so it
/// ends with the session. A used token stays good until the client has shown that it got the next one: a connection
/// that is lost again in between would otherwise leave the client with a token that no longer works.
/// </summary>
public sealed class ResumeToken {
    public const int SIZE = 32;

    private readonly object gate = new();
    private byte[]? current;
    private byte[]? used;

    /// <summary>A new token.</summary>
    /// <param name="presented">The token the client came with, which stays good until Confirm; none at the login.</param>
    public byte[] Next(ReadOnlySpan<byte> presented = default) {
        byte[] token = RandomNumberGenerator.GetBytes(SIZE);
        lock (gate) {
            used = presented.Length == SIZE ? SHA256.HashData(presented) : null;
            current = SHA256.HashData(token);
        }
        return token;
    }

    /// <summary>The client has the current token.</summary>
    public void Confirm() {
        lock (gate) {
            used = null;
        }
    }

    /// <summary>Takes the same time for every token of the right size.</summary>
    public bool Matches(ReadOnlySpan<byte> token) {
        if (token.Length != SIZE) {
            return false;
        }
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(token, hash);
        lock (gate) {
            return Is(current, hash) | Is(used, hash);
        }
    }

    private static bool Is(byte[]? known, ReadOnlySpan<byte> hash) => known != null && CryptographicOperations.FixedTimeEquals(known, hash);
}
