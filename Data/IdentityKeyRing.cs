using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BitSprint.Components.Account;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace BitSprint.Data;

internal static class IdentityKeyRing
{
    public static void AddProductionIdentityKeyRing(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDataProtection();
        services.AddOptions<DataProtectionOptions>().Configure<ProductionAccountPolicy>((options, policy) =>
            // Continue using the deployed key ring and cookie discriminator when opening the candidate to the public.
            options.ApplicationDiscriminator = policy.CandidateEnabled || policy.PublicPasswordEnabled
                ? "BitSprint.Production.Candidate" : "BitSprint.Production");

        var settings = configuration.GetSection("IdentityKeyRing");
        if (settings.Exists())
        {
            AddEncryptedStore(services, settings);
        }
    }

    internal static void AddEncryptedStore(IServiceCollection services, IConfiguration settings)
    {
        var certificates = new List<X509Certificate2>();
        try
        {
            certificates.Add(Load(settings.GetSection("Current"), requireActive: true));
            foreach (var certificate in settings.GetSection("Previous").GetChildren())
            {
                certificates.Add(Load(certificate, requireActive: false));
            }
        }
        catch
        {
            foreach (var certificate in certificates)
            {
                certificate.Dispose();
            }
            throw;
        }

        services.AddDbContext<IdentityKeyDbContext>((provider, options) =>
            options.UseNpgsql(provider.GetRequiredService<NpgsqlDataSource>()).EnableSensitiveDataLogging(false));
        services.AddDataProtection()
            .PersistKeysToDbContext<IdentityKeyDbContext>()
            .ProtectKeysWithCertificate(certificates[0])
            .UnprotectKeysWithAnyCertificate(certificates.ToArray());
    }

    public static void Validate(IServiceProvider services, ProductionAccountPolicy policy)
    {
        var options = services.GetRequiredService<IOptions<KeyManagementOptions>>().Value;
        if (options.XmlRepository is null && !policy.CandidateEnabled && !policy.PublicPasswordEnabled && policy.HttpsMode == "Direct")
        {
            return;
        }

        if (options.XmlRepository is null || options.XmlEncryptor is null)
        {
            throw new InvalidOperationException("Production hosting requires an encrypted durable Identity key ring.");
        }

        // Read access must work before the service accepts traffic. ASP.NET Core generates
        // and persists keys on demand. Startup does not create or migrate the table.
        try
        {
            foreach (var key in services.GetRequiredService<IKeyManager>().GetAllKeys())
            {
                // Expired keys can still protect existing Identity links and cookies.
                if (!key.IsRevoked && key.CreateEncryptor() is null)
                {
                    throw new CryptographicException();
                }
            }
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or CryptographicException or System.Xml.XmlException)
        {
            throw new InvalidOperationException("The encrypted Identity key ring is unavailable.");
        }
    }

    private static X509Certificate2 Load(IConfiguration settings, bool requireActive)
    {
        var value = settings["Pfx"];
        var password = settings["Password"];
        if (!string.IsNullOrWhiteSpace(value) && !string.IsNullOrEmpty(password))
        {
            try
            {
                var bytes = Convert.FromBase64String(value);
                try
                {
                    var certificate = X509CertificateLoader.LoadPkcs12(bytes, password, X509KeyStorageFlags.EphemeralKeySet);
                    var now = DateTime.UtcNow;
                    using var rsa = certificate.GetRSAPrivateKey();
                    if (rsa is { KeySize: >= 2048 }
                        && (!requireActive || (certificate.NotBefore.ToUniversalTime() <= now
                            && now < certificate.NotAfter.ToUniversalTime())))
                    {
                        return certificate;
                    }
                    certificate.Dispose();
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bytes);
                }
            }
            catch (Exception error) when (error is FormatException or CryptographicException)
            {
                // Do not include private material or parser diagnostics in startup errors.
            }
        }

        throw new InvalidOperationException("Identity key ring certificates require a password-protected RSA PFX and private key.");
    }
}
