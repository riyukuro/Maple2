using System;
using System.Linq;
using System.Security.Cryptography.X509Certificates;

namespace Maple2.Server.Web;

// The web login's HTTPS certificate from PEM files: the first certificate of the chain file with its key, and the rest of
// the chain file (the intermediates of a full chain), which the listener sends with it. Without them a client that
// does not fetch missing intermediates itself (most browsers, for a later launcher page) cannot check the certificate.
public static class HttpsCertificate {
    public static (X509Certificate2 Certificate, X509Certificate2Collection Chain) Load(string certPath, string keyPath) {
        X509Certificate2 certificate = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        if (OperatingSystem.IsWindows()) {
            // Windows TLS cannot use the ephemeral key a PEM load gives: a PKCS#12 copy holds it as a stored key.
            using X509Certificate2 ephemeral = certificate;
            certificate = new X509Certificate2(ephemeral.Export(X509ContentType.Pkcs12));
        }
        var chain = new X509Certificate2Collection();
        chain.ImportFromPemFile(certPath);
        foreach (X509Certificate2 leaf in chain.Where(c => c.Thumbprint == certificate.Thumbprint).ToList()) {
            chain.Remove(leaf);
            leaf.Dispose();
        }
        return (certificate, chain);
    }
}
