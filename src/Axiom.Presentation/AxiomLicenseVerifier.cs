// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Axiom.Presentation;

public sealed record AxiomLicenseInfo(
    bool IsValid,
    string Organization,
    string Tier,
    int Seats,
    DateTimeOffset ExpiresUtc,
    IReadOnlyCollection<string> Features,
    string StatusMessage)
{
    public bool HasFeature(string feature)
    {
        if (!IsValid) return false;
        return Features.Contains(feature, StringComparer.OrdinalIgnoreCase)
            || Features.Contains("*", StringComparer.OrdinalIgnoreCase);
    }

    public static AxiomLicenseInfo Community(string reason = "Community (GPL-3.0) — no Enterprise license key supplied.") =>
        new(false, "Community", "community", 1, DateTimeOffset.MinValue, Array.Empty<string>(), reason);
}

/// <summary>
/// Offline, zero-phone-home ECDSA P-256 license verifier for Axiom Team Pro &amp; Enterprise.
/// License format: <c>axlic1.&lt;base64url-json-payload&gt;.&lt;base64url-der-ecdsa-sha256-signature&gt;</c>.
/// Verifies signature strictly locally against the pinned OpenDKG/Axiom Enterprise public key.
/// </summary>
public static class AxiomLicenseVerifier
{
    public const string PinnedEnterprisePublicKeySpkiBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEEcRWGamOWUhwXf4WqfOLScxXd5ZFJyYnqlGnNLFz55ZD8UkEgVWcatEy8JMTAuWNs8Mf/7Ckoy2mqjW9q8aTcA==";

    public static AxiomLicenseInfo Verify(
        string? rawKey,
        DateTimeOffset? utcNow = null,
        string? overridePublicKeySpkiBase64 = null)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            return AxiomLicenseInfo.Community();
        }

        var trimmed = rawKey.Trim();
        var parts = trimmed.Split('.');
        if (parts.Length != 3 || !string.Equals(parts[0], "axlic1", StringComparison.Ordinal))
        {
            return AxiomLicenseInfo.Community("Invalid license format (expected axlic1.<payload>.<signature>).");
        }

        byte[] payloadBytes;
        byte[] sigDerBytes;
        try
        {
            payloadBytes = Base64UrlDecode(parts[1]);
            sigDerBytes = Base64UrlDecode(parts[2]);
        }
        catch
        {
            return AxiomLicenseInfo.Community("License key contains invalid base64url encoding.");
        }

        var pubB64 = string.IsNullOrWhiteSpace(overridePublicKeySpkiBase64)
            ? PinnedEnterprisePublicKeySpkiBase64
            : overridePublicKeySpkiBase64;

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(pubB64), out _);
            var sigOk = ecdsa.VerifyData(
                payloadBytes,
                sigDerBytes,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence);

            if (!sigOk)
            {
                return AxiomLicenseInfo.Community("License signature verification failed (invalid or tampered key).");
            }
        }
        catch
        {
            return AxiomLicenseInfo.Community("License signature verification error.");
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadBytes);
            var root = doc.RootElement;
            var org = root.TryGetProperty("org", out var orgEl) ? (orgEl.GetString() ?? "Unknown Org") : "Unknown Org";
            var tier = root.TryGetProperty("tier", out var tierEl) ? (tierEl.GetString() ?? "enterprise") : "enterprise";
            var seats = root.TryGetProperty("seats", out var seatsEl) && seatsEl.TryGetInt32(out var s) ? s : 1;
            var expRaw = root.TryGetProperty("expires_utc", out var expEl) ? expEl.GetString() : null;

            if (!DateTimeOffset.TryParse(expRaw, out var expiresUtc))
            {
                return AxiomLicenseInfo.Community("License payload missing valid expires_utc.");
            }

            var now = utcNow ?? DateTimeOffset.UtcNow;
            if (expiresUtc < now)
            {
                return new AxiomLicenseInfo(
                    false,
                    org,
                    tier,
                    seats,
                    expiresUtc,
                    Array.Empty<string>(),
                    $"License for '{org}' expired on {expiresUtc:yyyy-MM-dd} UTC.");
            }

            var features = new List<string>();
            if (root.TryGetProperty("features", out var featEl) && featEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in featEl.EnumerateArray())
                {
                    var f = item.GetString();
                    if (!string.IsNullOrWhiteSpace(f))
                    {
                        features.Add(f.Trim());
                    }
                }
            }

            return new AxiomLicenseInfo(
                true,
                org,
                tier,
                seats,
                expiresUtc,
                features,
                $"Licensed to {org} ({tier.ToUpperInvariant()}, {seats} seats/nodes, expires {expiresUtc:yyyy-MM-dd} UTC).");
        }
        catch
        {
            return AxiomLicenseInfo.Community("License payload JSON is malformed.");
        }
    }

    private static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }
}
