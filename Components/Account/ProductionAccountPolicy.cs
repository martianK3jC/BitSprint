using System.Net;
using Microsoft.AspNetCore.Identity;

namespace BitSprint.Components.Account;

internal sealed class ProductionAccountPolicy
{
    private static readonly UpperInvariantLookupNormalizer Normalizer = new();
    private readonly HashSet<string> recipients = new(StringComparer.Ordinal);

    public ProductionAccountPolicy(IHostEnvironment environment, IConfiguration configuration)
    {
        IsProduction = environment.IsProduction();
        CandidateEnabled = IsProduction && configuration.GetValue<bool>("CandidateAccess:Enabled");
        CandidateGmailEnabled = CandidateEnabled && configuration.GetValue<bool>("Gmail:CandidateTransportEnabled");
        CandidatePasswordEnabled = CandidateEnabled && configuration.GetValue<bool>("CandidateAccess:UsernamePasswordOnly");
        if (CandidatePasswordEnabled && CandidateGmailEnabled)
        {
            throw new InvalidOperationException("Temporary username registration requires Gmail transport to be disabled.");
        }
        if (!IsProduction)
        {
            return;
        }

        HttpsMode = configuration["ProductionHosting:HttpsMode"] ?? "Direct";
        var peers = configuration.GetSection("ProductionHosting:TrustedProxies").Get<string[]>() ?? [];
        var edgeVerified = configuration.GetValue<bool>("ProductionHosting:EdgeHttpsVerified");
        if (configuration.GetValue<bool>("ForwardedHeaders_Enabled")
            || string.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_FORWARDEDHEADERS_ENABLED"), "true",
                StringComparison.OrdinalIgnoreCase)
            || HttpsMode is not ("Direct" or "TrustedProxy" or "EdgeOnly")
            || (HttpsMode == "TrustedProxy") != (peers.Length != 0)
            || (HttpsMode == "EdgeOnly") != edgeVerified)
        {
            throw new InvalidOperationException("Production hosting requires an explicit, consistent HTTPS trust configuration.");
        }

        foreach (var peer in peers)
        {
            if (!IPAddress.TryParse(peer, out var address) || address.Equals(IPAddress.Any)
                || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None)
                || address.IsIPv6Multicast)
            {
                throw new InvalidOperationException("ProductionHosting:TrustedProxies must contain exact proxy addresses.");
            }

            TrustedProxies.Add(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
        }

        if (!CandidateEnabled)
        {
            return;
        }

        var secret = configuration["CandidateAccess:Secret"];
        if (string.IsNullOrWhiteSpace(secret) || secret.Length is < 32 or > 256)
        {
            throw new InvalidOperationException("Candidate access requires a strong tester secret.");
        }

        CandidateSecretDigest = CandidateAccessGate.Digest(secret);
        foreach (var address in configuration.GetSection("CandidateAccess:Recipients").Get<string[]>() ?? [])
        {
            if (!AccountEmailAddress.TryParseBareMailbox(address, out var mailbox))
            {
                throw new InvalidOperationException("Candidate recipient entries must be bare mailboxes.");
            }

            recipients.Add(Normalizer.NormalizeEmail(mailbox.Address)!);
        }

        if (recipients.Count == 0)
        {
            throw new InvalidOperationException("Candidate access requires at least one approved recipient.");
        }
    }

    public bool IsProduction { get; }
    public bool CandidateEnabled { get; }
    public bool CandidateGmailEnabled { get; }
    public bool CandidatePasswordEnabled { get; }
    public string HttpsMode { get; } = "Direct";
    public List<IPAddress> TrustedProxies { get; } = [];
    public byte[] CandidateSecretDigest { get; } = [];

    public bool CanDeliver(string mailbox) =>
        !CandidatePasswordAccount.IsTemporary(mailbox)
        && (!CandidateEnabled || recipients.Contains(Normalizer.NormalizeEmail(mailbox)!));

    public bool CanUseCandidatePassword(HttpContext? context) =>
        CandidatePasswordEnabled && context?.Features.Get<CandidateAccessGate.Admission>() is not null;

    public bool CanRegister(HttpContext? context) =>
        !IsProduction || (CandidateEnabled && context?.Features.Get<CandidateAccessGate.Admission>() is not null);
}
