using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RfqInstaller.Core.Certificates;

/// <summary>
/// Makes this computer trust the certificate Setup made for the app, so the browser opens
/// https://localhost:8000 (and the email sign-in pages) without "Your connection isn't private".
/// Only a self-signed certificate is added: it is good for this server's names only and can't issue others.
/// One a company CA issued is trusted, or not, by that company's own rules. The app trusts the
/// certificate it renews in the same way (rfq_auth/tls_renewal.py).
/// </summary>
public static class CertificateTrust
{
    /// <summary>Null when the certificate is trusted or isn't ours to trust; otherwise a warning for the Finish page.</summary>
    public static string? TryTrust(string installPath)
    {
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
            Trust(installPath, store);
            return null;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return "Windows did not let Setup trust the app's security certificate, so your browser will warn that the " +
                   $"connection isn't private the first time you open it. ({ex.Message})";
        }
    }

    public static void TryRemove(string installPath)
    {
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
            Remove(installPath, store);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // It stays trusted, for this server's names only, until it expires.
        }
    }

    internal static void Trust(string installPath, X509Store store)
    {
        using var certificate = OwnCertificate(installPath);
        if (certificate is null)
            return;
        store.Open(OpenFlags.ReadWrite);
        RemoveSameKey(certificate, store, except: certificate.Thumbprint);
        certificate.FriendlyName = "RFQ Application";
        store.Add(certificate);
    }

    internal static void Remove(string installPath, X509Store store)
    {
        using var certificate = OwnCertificate(installPath);
        if (certificate is null)
            return;
        store.Open(OpenFlags.ReadWrite);
        RemoveSameKey(certificate, store, except: null);
    }

    /// <summary>The install's certificate when it signed itself; null when it is missing or someone else issued it.</summary>
    private static X509Certificate2? OwnCertificate(string installPath)
    {
        var path = Path.Combine(installPath, "cert.pem");
        if (!File.Exists(path))
            return null;
        var certificate = X509Certificate2.CreateFromPem(File.ReadAllText(path));
        if (certificate.IssuerName.RawData.AsSpan().SequenceEqual(certificate.SubjectName.RawData))
            return certificate;
        certificate.Dispose();
        return null;
    }

    /// <summary>A renewed certificate keeps its key, so the key finds the ones it replaced as well.</summary>
    private static void RemoveSameKey(X509Certificate2 certificate, X509Store store, string? except)
    {
        var key = certificate.GetPublicKey();
        foreach (var trusted in store.Certificates)
        {
            using (trusted)
            {
                if (trusted.Thumbprint != except && trusted.GetPublicKey().AsSpan().SequenceEqual(key))
                    store.Remove(trusted);
            }
        }
    }
}
