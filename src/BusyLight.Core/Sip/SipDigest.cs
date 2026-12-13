using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BusyLight.Core.Sip;

/// <summary>HTTP Digest authentication as used by SIP (RFC 2617 / RFC 3261 section 22).</summary>
public static class SipDigest
{
    /// <summary>Parses a WWW-Authenticate / Proxy-Authenticate value into its parameters (realm, nonce, qop...).</summary>
    public static Dictionary<string, string> ParseChallenge(string header)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var text = header.Trim();
        if (text.StartsWith("Digest", StringComparison.OrdinalIgnoreCase)) text = text[6..];
        foreach (Match match in Regex.Matches(text, "([A-Za-z0-9_-]+)\\s*=\\s*(\"([^\"]*)\"|[^,\\s]+)"))
        {
            parameters[match.Groups[1].Value] = match.Groups[3].Success ? match.Groups[3].Value : match.Groups[2].Value;
        }
        return parameters;
    }

    /// <summary>Builds the Authorization / Proxy-Authorization header value answering a challenge.</summary>
    public static string BuildAuthorization(IReadOnlyDictionary<string, string> challenge, string method, string uri,
        string username, string password, string cnonce, int nonceCount = 1)
    {
        var realm = challenge.GetValueOrDefault("realm", "");
        var nonce = challenge.GetValueOrDefault("nonce", "");
        var algorithm = challenge.GetValueOrDefault("algorithm", "MD5");
        var qopOffered = challenge.GetValueOrDefault("qop", "");
        var useQop = qopOffered.Split(',').Any(q => q.Trim().Equals("auth", StringComparison.OrdinalIgnoreCase));

        string Hash(string input)
        {
            var bytes = Encoding.UTF8.GetBytes(input);
            var hash = algorithm.StartsWith("SHA-256", StringComparison.OrdinalIgnoreCase) ? SHA256.HashData(bytes) : MD5.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        var ha1 = Hash($"{username}:{realm}:{password}");
        var ha2 = Hash($"{method}:{uri}");
        var nc = nonceCount.ToString("x8");
        var response = useQop ? Hash($"{ha1}:{nonce}:{nc}:{cnonce}:auth:{ha2}") : Hash($"{ha1}:{nonce}:{ha2}");

        var value = new StringBuilder()
            .Append($"Digest username=\"{username}\", realm=\"{realm}\", nonce=\"{nonce}\", uri=\"{uri}\", response=\"{response}\"")
            .Append($", algorithm={algorithm}");
        if (useQop) value.Append($", qop=auth, nc={nc}, cnonce=\"{cnonce}\"");
        if (challenge.TryGetValue("opaque", out var opaque)) value.Append($", opaque=\"{opaque}\"");
        return value.ToString();
    }
}
