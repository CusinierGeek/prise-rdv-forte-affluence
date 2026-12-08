using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Rentree.Core.Security;

/// <summary>What the link sent to the candidate contains: no account, no session, no database round trip to validate it.</summary>
public sealed record CandidateLink(Guid TenantId, Guid CampaignId, string CandidateId, string Email, DateTimeOffset ExpiresAt);

public sealed class LinkOptions
{
    /// <summary>Base64 HMAC key (Azure Key Vault in production). The version prefix enables rotation.</summary>
    public string SigningKey { get; set; } = "";
    public string KeyVersion { get; set; } = "v1";
}

/// <summary>Compact "version.payload.signature" token, signed with HMAC-SHA256.</summary>
public sealed class LinkSigner
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly byte[] _key;
    private readonly string _version;

    public LinkSigner(IOptions<LinkOptions> options)
    {
        if (string.IsNullOrWhiteSpace(options.Value.SigningKey))
            throw new InvalidOperationException("Links:SigningKey is required.");
        _key = Convert.FromBase64String(options.Value.SigningKey);
        if (_key.Length < 32) throw new InvalidOperationException("Links:SigningKey doit faire au moins 256 bits.");
        _version = options.Value.KeyVersion;
    }

    public string Create(CandidateLink link)
    {
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(
            new Payload(link.TenantId, link.CampaignId, link.CandidateId, link.Email, link.ExpiresAt.ToUnixTimeSeconds()), Json));
        return $"{_version}.{payload}.{Sign(payload)}";
    }

    public bool TryRead(string? token, out CandidateLink link)
    {
        link = default!;
        var parts = token?.Split('.');
        if (parts is not { Length: 3 } || parts[0] != _version) return false;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(parts[1])), Encoding.ASCII.GetBytes(parts[2])))
            return false;
        try
        {
            var p = JsonSerializer.Deserialize<Payload>(FromBase64Url(parts[1]), Json);
            if (p is null) return false;
            var expires = DateTimeOffset.FromUnixTimeSeconds(p.X);
            if (expires < DateTimeOffset.UtcNow) return false;
            link = new CandidateLink(p.T, p.C, p.K, p.E, expires);
            return true;
        }
        catch (Exception e) when (e is FormatException or JsonException) { return false; }
    }

    private string Sign(string payload) => Base64Url(HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(payload)));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    private sealed record Payload(Guid T, Guid C, string K, string E, long X);
}
