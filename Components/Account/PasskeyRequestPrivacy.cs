using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace BitSprint.Components.Account;

internal static class PasskeyRequestPrivacy
{
    internal const int MaxPasskeysPerAccount = 100;
    // Chromium accepts at most 64 descriptors per request. Larger existing lists
    // are kept intact here and requested in batches by the browser client.
    private const int DirectedCredentialPaddingCount = 64;

    // Keep decoys stable across requests in this process without storing them per email.
    private static readonly byte[] PaddingKey = RandomNumberGenerator.GetBytes(32);
    private static readonly int[] DecoyByteLengths = [16, 20, 32, 48, 64, 80, 96, 128, 200, 256];

    internal static string PadDirectedOptions(string optionsJson, string normalizedEmail)
    {
        var options = JsonNode.Parse(optionsJson)!.AsObject();
        var credentialIds = options["allowCredentials"]!.AsArray()
            .Select(credential => credential!["id"]!.GetValue<string>())
            .ToList();

        var paddingLengths = new List<int>(DirectedCredentialPaddingCount);
        for (var index = 0; index < DirectedCredentialPaddingCount; index++)
        {
            paddingLengths.Add(DecoyByteLengths[index % DecoyByteLengths.Length]);
        }

        // A real credential takes the place of a decoy with the same length when possible.
        foreach (var credentialId in credentialIds)
        {
            if (paddingLengths.Count == 0)
            {
                break;
            }

            if (!paddingLengths.Remove(Base64Url.DecodeFromChars(credentialId).Length))
            {
                paddingLengths.RemoveAt(paddingLengths.Count - 1);
            }
        }

        var paddingIndex = 0;
        foreach (var length in paddingLengths)
        {
            var decoy = SP800108HmacCounterKdf.DeriveBytes(
                PaddingKey, HashAlgorithmName.SHA256, "BitSprint passkey options",
                $"{normalizedEmail}:{length}:{paddingIndex++}", length);
            credentialIds.Add(Base64Url.EncodeToString(decoy));
        }

        // Apply one descriptor shape and ordering to real credentials and decoys.
        credentialIds.Sort(StringComparer.Ordinal);
        options["allowCredentials"] = new JsonArray(credentialIds.Select(id => (JsonNode)new JsonObject
        {
            ["type"] = "public-key",
            ["id"] = id,
        }).ToArray());

        return options.ToJsonString();
    }
}
