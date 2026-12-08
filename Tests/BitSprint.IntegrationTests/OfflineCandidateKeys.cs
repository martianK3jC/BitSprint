using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using BitSprint.Data;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BitSprint.IntegrationTests;

internal static class OfflineCandidateKeys
{
    internal const string TesterSecret = "offline-only-candidate-test-secret-1234";
    private const string PfxPassword = "offline-generated-pfx";
    private static readonly Lazy<string> Certificate = new(CreateCertificate);

    internal static Dictionary<string, string?> LegacyFixtureSettings()
    {
        var settings = new Dictionary<string, string?>
        {
            ["CandidateAccess:Enabled"] = "true",
            ["CandidateAccess:Secret"] = TesterSecret,
            ["ProductionHosting:HttpsMode"] = "EdgeOnly",
            ["ProductionHosting:EdgeHttpsVerified"] = "true"
        };
        string[] addresses =
        [
            "a", "alternate", "available", "b", "cross", "known", "missing", "new-student", "new", "newstudent",
            "other", "outage-student", "recipient", "renamed", "replacement+test", "review+replacement",
            "review-new", "review-replacement", "seeded", "sender", "student", "tampered"
        ];
        for (var i = 0; i < addresses.Length; i++)
        {
            settings[$"CandidateAccess:Recipients:{i}"] = $"{addresses[i]}@example.invalid";
        }
        return settings;
    }

    internal static void Configure(IServiceCollection services, MemoryRepository repository, string? current = null,
        string? previous = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Current:Pfx"] = current ?? Certificate.Value,
            ["Current:Password"] = PfxPassword
        };
        if (previous is not null)
        {
            values["Previous:0:Pfx"] = previous;
            values["Previous:0:Password"] = PfxPassword;
        }

        IdentityKeyRing.AddEncryptedStore(services, new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        // Keep the real certificate encryption and replace only the PostgreSQL I/O.
        services.PostConfigure<KeyManagementOptions>(options => options.XmlRepository = repository);
    }

    internal static string CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Offline BitSprint Keys", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        return Convert.ToBase64String(certificate.Export(X509ContentType.Pfx, PfxPassword));
    }

    internal sealed class MemoryRepository : IXmlRepository
    {
        private readonly List<XElement> entries = [];
        public IReadOnlyCollection<XElement> GetAllElements()
        {
            lock (entries)
            {
                return entries.Select(entry => new XElement(entry)).ToArray();
            }
        }

        public void StoreElement(XElement element, string friendlyName)
        {
            lock (entries)
            {
                entries.Add(new XElement(element));
            }
        }
    }
}
