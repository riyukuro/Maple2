using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Maple2.Server.Core.Network;

/// <summary>
/// The signatures of a login without a password after a planned restart (extension ServerRestart; who sends what, and
/// what each part is worth to somebody else, is in the MS2Godot client's docs/planned-restarts.md). Three keys, ECDSA
/// on P-256 with SHA-256: the World's note key signs which client key belongs to which account with which password (the
/// digest of its stored hash, which is not in the note: a changed password ends the note), the World's server
/// key proves to the client that it is the server it waits for, and the client's own key proves that the note is its
/// own.
/// </summary>
public static class ReturnProof {
    /// <summary>A public key on the wire: X and Y, 32 bytes each, big endian.</summary>
    public const int KEY_SIZE = 64;
    /// <summary>A signature on the wire: r and s, 32 bytes each, big endian.</summary>
    public const int SIGNATURE_SIZE = 64;
    public const int PLAN_SIZE = 16;
    public const int NONCE_SIZE = 32;
    public const int PRIVATE_SIZE = 32;
    public const byte NOTE_VERSION = 1;
    /// <summary>Version, plan, account, the client's key, the World's signature over the four.</summary>
    public const int NOTE_SIZE = 1 + PLAN_SIZE + sizeof(long) + KEY_SIZE + SIGNATURE_SIZE;

    private static ReadOnlySpan<byte> PasswordLabel => "M2EX return password"u8;
    private static ReadOnlySpan<byte> NoteLabel => "M2EX return note"u8;
    private static ReadOnlySpan<byte> ServerLabel => "M2EX return server"u8;
    private static ReadOnlySpan<byte> ClientLabel => "M2EX return client"u8;

    public static ECDsa NewKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public static byte[] PublicKey(ECDsa key) => ResumeProof.Write(key.ExportParameters(false).Q);

    public static byte[] PrivateKey(ECDsa key) {
        byte[] d = key.ExportParameters(true).D!;
        return [.. new byte[PRIVATE_SIZE - d.Length], .. d];
    }

    public static ECDsa FromPrivate(ReadOnlySpan<byte> d) => ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = d.ToArray() });

    /// <summary>A key of the curve; anything else gives none.</summary>
    public static ECDsa? FromPublic(ReadOnlySpan<byte> key) {
        if (key.Length != KEY_SIZE) {
            return null;
        }
        try {
            return ECDsa.Create(new ECParameters {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = key[..(KEY_SIZE / 2)].ToArray(), Y = key[(KEY_SIZE / 2)..].ToArray() },
            });
        } catch (Exception ex) when (ex is CryptographicException or ArgumentException) {
            return null;
        }
    }

    /// <summary>passwordHash: as it is stored with the account; null for an account without one.</summary>
    public static byte[] Note(ECDsa noteKey, ReadOnlySpan<byte> plan, long accountId, ReadOnlySpan<byte> clientKey, string? passwordHash) {
        if (plan.Length != PLAN_SIZE || clientKey.Length != KEY_SIZE) {
            throw new ArgumentException("Not a plan and a key");
        }
        byte[] note = new byte[NOTE_SIZE];
        note[0] = NOTE_VERSION;
        plan.CopyTo(note.AsSpan(1));
        BinaryPrimitives.WriteInt64LittleEndian(note.AsSpan(1 + PLAN_SIZE), accountId);
        clientKey.CopyTo(note.AsSpan(1 + PLAN_SIZE + sizeof(long)));
        Sign(noteKey, NoteLabel, [.. note.AsSpan(0, NOTE_SIZE - SIGNATURE_SIZE), .. Digest(passwordHash)]).CopyTo(note, NOTE_SIZE - SIGNATURE_SIZE);
        return note;
    }

    /// <summary>What a note says, whoever made it: IsNote says whether the World did.</summary>
    public static bool TryRead(ReadOnlySpan<byte> note, out byte[] plan, out long accountId, out byte[] clientKey) {
        if (note.Length != NOTE_SIZE || note[0] != NOTE_VERSION) {
            (plan, accountId, clientKey) = ([], 0, []);
            return false;
        }
        plan = note.Slice(1, PLAN_SIZE).ToArray();
        accountId = BinaryPrimitives.ReadInt64LittleEndian(note[(1 + PLAN_SIZE)..]);
        clientKey = note.Slice(1 + PLAN_SIZE + sizeof(long), KEY_SIZE).ToArray();
        return true;
    }

    /// <summary>Whether the note key signed this note, for an account with this password.</summary>
    public static bool IsNote(ReadOnlySpan<byte> noteKey, ReadOnlySpan<byte> note, string? passwordHash) {
        if (note.Length != NOTE_SIZE) {
            return false;
        }
        using ECDsa? key = FromPublic(noteKey);
        return key != null && Verify(key, NoteLabel, [.. note[..^SIGNATURE_SIZE], .. Digest(passwordHash)], note[^SIGNATURE_SIZE..]);
    }

    private static byte[] Digest(string? passwordHash) =>
        SHA256.HashData([.. PasswordLabel, (byte) (passwordHash == null ? 0 : 1), .. Encoding.UTF8.GetBytes(passwordHash ?? string.Empty)]);

    public static byte[] SignServer(ECDsa serverKey, ReadOnlySpan<byte> plan, ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce) =>
        Sign(serverKey, ServerLabel, [.. plan, .. clientNonce, .. serverNonce]);

    public static bool IsServer(ReadOnlySpan<byte> serverKey, ReadOnlySpan<byte> plan, ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce, ReadOnlySpan<byte> signature) {
        using ECDsa? key = FromPublic(serverKey);
        return key != null && Verify(key, ServerLabel, [.. plan, .. clientNonce, .. serverNonce], signature);
    }

    /// <summary>Over what the login is for, the plan, both nonces and the server's key: good on this connection only.</summary>
    public static byte[] SignClient(ECDsa clientKey, byte purpose, ReadOnlySpan<byte> plan, ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce, ReadOnlySpan<byte> serverKey) =>
        Sign(clientKey, ClientLabel, [purpose, .. plan, .. clientNonce, .. serverNonce, .. serverKey]);

    public static bool IsClient(ReadOnlySpan<byte> clientKey, byte purpose, ReadOnlySpan<byte> plan, ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce, ReadOnlySpan<byte> serverKey, ReadOnlySpan<byte> signature) {
        using ECDsa? key = FromPublic(clientKey);
        return key != null && Verify(key, ClientLabel, [purpose, .. plan, .. clientNonce, .. serverNonce, .. serverKey], signature);
    }

    private static byte[] Sign(ECDsa key, ReadOnlySpan<byte> label, ReadOnlySpan<byte> text) =>
        key.SignData([.. label, .. text], HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    private static bool Verify(ECDsa key, ReadOnlySpan<byte> label, ReadOnlySpan<byte> text, ReadOnlySpan<byte> signature) =>
        signature.Length == SIGNATURE_SIZE
        && key.VerifyData([.. label, .. text], signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
}
