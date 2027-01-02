using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Maple2.Server.Web;

namespace Maple2.Server.Tests.Web;

// A full chain PEM (the certificate, then its intermediate) loads as the certificate with its key, and the intermediate
// as the chain the listener sends with it.
public class HttpsCertificateTests {
    private string dir = "";

    [SetUp]
    public void SetUp() {
        dir = Directory.CreateTempSubdirectory("https-certificate-test").FullName;
    }

    [TearDown]
    public void TearDown() {
        Directory.Delete(dir, true);
    }

    private static X509Certificate2 Make(string name, X509Certificate2? issuer, out ECDsa key) {
        key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(issuer == null || name.Contains("Intermediate"), false, 0, true));
        if (issuer == null) {
            DateTimeOffset from = DateTimeOffset.UtcNow.AddMinutes(-1);
            return request.CreateSelfSigned(from, from.AddDays(1));
        }
        // The issuer's own dates: a second look at the clock may be a second later, and a certificate must not outlive its issuer.
        return request.Create(issuer, issuer.NotBefore, issuer.NotAfter, Guid.NewGuid().ToByteArray()[..8]);
    }

    [Test]
    public void AFullChain_LoadsTheCertificateWithItsKey_AndTheIntermediateAsTheChain() {
        using X509Certificate2 root = Make("CN=Test Root", null, out ECDsa rootKey);
        using X509Certificate2 intermediate = Make("CN=Test Intermediate", root, out ECDsa intermediateKey);
        using X509Certificate2 signer = intermediate.CopyWithPrivateKey(intermediateKey);
        using X509Certificate2 leaf = Make("CN=localhost", signer, out ECDsa leafKey);
        string certPath = Path.Combine(dir, "fullchain.pem");
        string keyPath = Path.Combine(dir, "key.pem");
        System.IO.File.WriteAllText(certPath, leaf.ExportCertificatePem() + "\n" + intermediate.ExportCertificatePem() + "\n");
        System.IO.File.WriteAllText(keyPath, leafKey.ExportPkcs8PrivateKeyPem());

        (X509Certificate2 certificate, X509Certificate2Collection chain) = HttpsCertificate.Load(certPath, keyPath);

        Assert.Multiple(() => {
            Assert.That(certificate.Thumbprint, Is.EqualTo(leaf.Thumbprint));
            Assert.That(certificate.HasPrivateKey, Is.True);
            Assert.That(chain.Select(c => c.Thumbprint), Is.EqualTo(new[] { intermediate.Thumbprint }));
        });
        rootKey.Dispose();
        intermediateKey.Dispose();
        leafKey.Dispose();
    }

    [Test]
    public void ACertificateAlone_HasAnEmptyChain() {
        using X509Certificate2 leaf = Make("CN=localhost", null, out ECDsa leafKey);
        string certPath = Path.Combine(dir, "cert.pem");
        string keyPath = Path.Combine(dir, "key.pem");
        System.IO.File.WriteAllText(certPath, leaf.ExportCertificatePem());
        System.IO.File.WriteAllText(keyPath, leafKey.ExportPkcs8PrivateKeyPem());

        (X509Certificate2 certificate, X509Certificate2Collection chain) = HttpsCertificate.Load(certPath, keyPath);

        Assert.Multiple(() => {
            Assert.That(certificate.Thumbprint, Is.EqualTo(leaf.Thumbprint));
            Assert.That(chain, Is.Empty);
        });
        leafKey.Dispose();
    }
}
