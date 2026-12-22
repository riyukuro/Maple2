using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Maple2.Server.Core.Network;

/// <summary>
/// The proof that a new connection is the client of a held session (extension SessionResume). At the entry the server
/// and the client each send a public key (ECDH on P-256) and both compute the same secret from them, which never goes
/// over the connection: whoever only reads the game's connection does not have it. A resume request carries a code
/// made with the secret over the request and over the two numbers the server drew for the new connection's hello, so a
/// copied request is worth nothing on any other connection. The secret is in the memory of its session and ends with it.
/// </summary>
public sealed class ResumeProof {
    /// <summary>A public key on the wire: X and Y, 32 bytes each, big endian.</summary>
    public const int KEY_SIZE = 64;
    public const int SIZE = HMACSHA256.HashSizeInBytes;
    private const int COORDINATE = KEY_SIZE / 2;

    private static ReadOnlySpan<byte> SecretLabel => "M2EX resume secret"u8;
    private static ReadOnlySpan<byte> RequestLabel => "M2EX resume request"u8;

    private readonly object gate = new();
    private ECDiffieHellman? own;
    private byte[]? ownKey;
    private byte[]? secret;

    /// <summary>The client's key came: the session can be resumed.</summary>
    public bool Ready => Volatile.Read(ref secret) != null;

    /// <summary>The server's public key, made at the first call.</summary>
    public byte[] PublicKey() {
        lock (gate) {
            if (ownKey == null) {
                own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                ownKey = Write(own.ExportParameters(false).Q);
            }
            return ownKey;
        }
    }

    /// <summary>Takes the client's public key, once: a later one changes nothing.</summary>
    /// <returns>False when it is not taken: a second one, no key of the curve, or none was asked for.</returns>
    public bool Take(ReadOnlySpan<byte> clientKey) {
        lock (gate) {
            if (own == null || ownKey == null || secret != null) {
                return false;
            }
            try {
                Volatile.Write(ref secret, Secret(own, clientKey, ownKey, clientKey));
            } catch (Exception ex) when (ex is CryptographicException or ArgumentException) {
                return false;
            }
            own.Dispose();
            own = null;
            return true;
        }
    }

    /// <summary>Whether the code is this client's, for this request on the connection with these hello numbers.</summary>
    public bool Matches(ReadOnlySpan<byte> code, uint riv, uint siv, long accountId, long characterId, int sequence) {
        byte[]? key = Volatile.Read(ref secret);
        return key != null && code.Length == SIZE
            && CryptographicOperations.FixedTimeEquals(Code(key, riv, siv, accountId, characterId, sequence), code);
    }

    /// <summary>The secret of the two keys, the same from either side.</summary>
    public static byte[] Secret(ECDiffieHellman own, ReadOnlySpan<byte> other, ReadOnlySpan<byte> serverKey, ReadOnlySpan<byte> clientKey) {
        if (other.Length != KEY_SIZE) {
            throw new ArgumentException("not a key", nameof(other));
        }
        using ECDiffieHellman peer = ECDiffieHellman.Create(new ECParameters { // refuses a point that is not on the curve
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = other[..COORDINATE].ToArray(), Y = other[COORDINATE..].ToArray() },
        });
        using ECDiffieHellmanPublicKey key = peer.PublicKey;
        return own.DeriveKeyFromHash(key, HashAlgorithmName.SHA256, SecretLabel.ToArray(), [.. serverKey, .. clientKey]);
    }

    /// <summary>The code of a request: over the label, then little endian riv, siv, account, character and sequence.</summary>
    public static byte[] Code(byte[] secret, uint riv, uint siv, long accountId, long characterId, int sequence) {
        Span<byte> text = stackalloc byte[RequestLabel.Length + 28];
        RequestLabel.CopyTo(text);
        Span<byte> values = text[RequestLabel.Length..];
        BinaryPrimitives.WriteUInt32LittleEndian(values, riv);
        BinaryPrimitives.WriteUInt32LittleEndian(values[4..], siv);
        BinaryPrimitives.WriteInt64LittleEndian(values[8..], accountId);
        BinaryPrimitives.WriteInt64LittleEndian(values[16..], characterId);
        BinaryPrimitives.WriteInt32LittleEndian(values[24..], sequence);
        return HMACSHA256.HashData(secret, text);
    }

    public static byte[] Write(ECPoint point) => [.. point.X!, .. point.Y!];
}
