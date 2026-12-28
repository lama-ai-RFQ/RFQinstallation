using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;
using RfqInstaller.Core.Certificates;
using Xunit;

namespace RfqInstaller.Core.Tests;

public sealed class CertificateTrustTests : IDisposable
{
    // A store of its own in the test account, never the computer's trusted certificates.
    private readonly string _storeName = "RfqInstallerTests" + Guid.NewGuid().ToString("N");
    private readonly string _root = Directory.CreateTempSubdirectory("rfq-trust-").FullName;

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\SystemCertificates\" + _storeName, throwOnMissingSubKey: false);
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void TheCertificateSetupMadeIsTrustedOnceAndRemovedAgain()
    {
        SelfSignedCertGenerator.GenerateIfMissing(_root);

        Trust();
        Trust();

        var trusted = Assert.Single(Trusted());
        Assert.Equal(ReadCertificate().Thumbprint, trusted.Thumbprint);
        Assert.False(trusted.HasPrivateKey);
        Assert.False(trusted.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority);

        using (var store = Store())
            CertificateTrust.Remove(_root, store);
        Assert.Empty(Trusted());
    }

    [Fact]
    public void ARenewedCertificateReplacesTheOneItRenewed()
    {
        SelfSignedCertGenerator.GenerateIfMissing(_root);
        Trust();
        using var key = RSA.Create();
        key.ImportFromPem(File.ReadAllText(Path.Combine(_root, "key.pem")));
        WriteCertificate(new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)));

        Trust();

        Assert.Equal(ReadCertificate().Thumbprint, Assert.Single(Trusted()).Thumbprint);
    }

    [Fact]
    public void ACertificateACompanyIssuedIsLeftToTheCompany()
    {
        using var issuerKey = RSA.Create(2048);
        var issuer = new CertificateRequest("CN=Company CA", issuerKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        issuer.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = issuer.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        using var key = RSA.Create(2048);
        WriteCertificate(new CertificateRequest("CN=rfq.example.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .Create(ca, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(20), [1, 2, 3, 4]));

        Trust();

        Assert.Empty(Trusted());
    }

    [Fact]
    public void AnInstallWithoutACertificateHasNothingToTrust()
    {
        Trust();

        Assert.Empty(Trusted());
    }

    private X509Store Store() => new(_storeName, StoreLocation.CurrentUser);

    private void Trust()
    {
        using var store = Store();
        CertificateTrust.Trust(_root, store);
    }

    private X509Certificate2Collection Trusted()
    {
        using var store = Store();
        store.Open(OpenFlags.ReadWrite);
        return store.Certificates;
    }

    private X509Certificate2 ReadCertificate() =>
        X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(_root, "cert.pem")));

    private void WriteCertificate(X509Certificate2 certificate) =>
        File.WriteAllText(Path.Combine(_root, "cert.pem"), certificate.ExportCertificatePem());
}
