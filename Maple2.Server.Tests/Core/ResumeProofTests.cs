using System;
using System.Linq;
using System.Security.Cryptography;
using Maple2.Server.Core.Network;

namespace Maple2.Server.Tests.Core;

public class ResumeProofTests {
    // Worked out apart from this code, from the text in the client's docs/server-extensions.md; its tests have the same.
    private const string SERVER_KEY = "515C3D6EB9E396B904D3FECA7F54FDCD0CC1E997BF375DCA515AD0A6C3B4035F4536BE3A50F318FBF9A5475902A221502BEF0D57E08C53B2CC0A56F17D9F9354"; // gitleaks:allow
    private const string CLIENT_KEY = "1F140146BFB1B251F84F4DDBE0D4CDCFD77AFD984A9520E35794021F8312BB9EEC995A08B1FA7704DF3DCC0B50A9665263FB7711F95F9F8A449C5096E47C892B"; // gitleaks:allow
    private const string SECRET = "98E5BDF1B5E8C88394A75270FC25A3E9DE97F99853DFF572FE1FDD5A6314784A"; // gitleaks:allow
    private const string CODE = "0D421F4D79C47834B511A729C677C510339CFA8001B90D1AE3C63EA86DC33B73";

    private static ECDiffieHellman Key(byte from) => ECDiffieHellman.Create(new ECParameters {
        Curve = ECCurve.NamedCurves.nistP256,
        D = Enumerable.Range(from, 32).Select(value => (byte) value).ToArray(),
    });

    private static ECDiffieHellman NewKey(out byte[] key) {
        ECDiffieHellman pair = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        key = ResumeProof.Write(pair.ExportParameters(false).Q);
        return pair;
    }

    [Test]
    public void TheSecretAndTheCode_AreThoseOfTheProtocol() {
        using ECDiffieHellman server = Key(1);
        using ECDiffieHellman client = Key(33);
        byte[] serverKey = ResumeProof.Write(server.ExportParameters(false).Q);
        byte[] clientKey = ResumeProof.Write(client.ExportParameters(false).Q);
        byte[] secret = ResumeProof.Secret(server, clientKey, serverKey, clientKey);
        Assert.Multiple(() => {
            Assert.That(Convert.ToHexString(serverKey), Is.EqualTo(SERVER_KEY));
            Assert.That(Convert.ToHexString(clientKey), Is.EqualTo(CLIENT_KEY));
            Assert.That(Convert.ToHexString(secret), Is.EqualTo(SECRET));
            Assert.That(ResumeProof.Secret(client, serverKey, serverKey, clientKey), Is.EqualTo(secret));
            Assert.That(Convert.ToHexString(ResumeProof.Code(secret, 0x11223344, 0x55667788, 11, 22, 33)), Is.EqualTo(CODE));
        });
    }

    [Test]
    public void ACode_IsGoodForItsRequestAndConnectionAlone() {
        var proof = new ResumeProof();
        byte[] serverKey = proof.PublicKey();
        using ECDiffieHellman client = NewKey(out byte[] clientKey);
        byte[] code = ResumeProof.Code(ResumeProof.Secret(client, serverKey, serverKey, clientKey), 1, 2, 3, 4, 5);
        Assert.That(proof.Matches(code, 1, 2, 3, 4, 5), Is.False, "the client's key has not come");
        Assert.That(proof.Take(clientKey), Is.True);
        Assert.Multiple(() => {
            Assert.That(proof.Matches(code, 1, 2, 3, 4, 5), Is.True);
            Assert.That(proof.Matches(code, 9, 2, 3, 4, 5), Is.False);
            Assert.That(proof.Matches(code, 1, 9, 3, 4, 5), Is.False);
            Assert.That(proof.Matches(code, 1, 2, 9, 4, 5), Is.False);
            Assert.That(proof.Matches(code, 1, 2, 3, 9, 5), Is.False);
            Assert.That(proof.Matches(code, 1, 2, 3, 4, 9), Is.False);
            Assert.That(proof.Matches(code.AsSpan(1), 1, 2, 3, 4, 5), Is.False);
            Assert.That(proof.Matches([], 1, 2, 3, 4, 5), Is.False);
        });
    }

    [Test]
    public void OnlyTheFirstKeyOfTheClient_IsTaken() {
        var proof = new ResumeProof();
        using ECDiffieHellman client = NewKey(out byte[] clientKey);
        Assert.That(proof.Take(clientKey), Is.False, "none was asked for");
        byte[] serverKey = proof.PublicKey();
        Assert.That(proof.Take(clientKey), Is.True);
        using ECDiffieHellman other = NewKey(out byte[] otherKey);
        Assert.That(proof.Take(otherKey), Is.False);
        byte[] code = ResumeProof.Code(ResumeProof.Secret(other, serverKey, serverKey, otherKey), 1, 2, 3, 4, 5);
        Assert.That(proof.Matches(code, 1, 2, 3, 4, 5), Is.False);
        Assert.That(proof.PublicKey(), Is.EqualTo(serverKey));
    }

    [Test]
    public void ABadKey_IsNotTaken_AndAGoodOneStillIs() {
        var proof = new ResumeProof();
        proof.PublicKey();
        Assert.That(proof.Take(new byte[ResumeProof.KEY_SIZE]), Is.False, "no point of the curve");
        Assert.That(proof.Take(Enumerable.Repeat((byte) 0xFF, ResumeProof.KEY_SIZE).ToArray()), Is.False);
        Assert.That(proof.Take(new byte[3]), Is.False);
        Assert.That(proof.Ready, Is.False);
        using ECDiffieHellman client = NewKey(out byte[] clientKey);
        Assert.That(proof.Take(clientKey), Is.True);
    }
}
