// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Axiom.Presentation;
using Xunit;

namespace Axiom.UI.Avalonia.Tests;

public sealed class AxiomEnterpriseLicenseAndGatewayTests
{
    private static (string PublicSpkiB64, string SignedLicenseKey) IssueSyntheticTestLicense(
        string org,
        string tier,
        DateTimeOffset expiresUtc,
        string[] features)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pubSpkiB64 = Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo());
        var payloadJson = JsonSerializer.Serialize(new
        {
            v = 1,
            org,
            tier,
            seats = 25,
            expires_utc = expiresUtc.ToString("O"),
            features,
        });
        var payloadBytes = Encoding.UTF8.GetBytes(payloadJson);
        var sigDer = ecdsa.SignData(payloadBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (pubSpkiB64, $"axlic1.{B64Url(payloadBytes)}.{B64Url(sigDer)}");
    }

    [Fact]
    public void LicenseVerifier_AcceptsValidSignedKeyAndRejectsTamperedOrExpiredKey()
    {
        var now = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
        var (pub, key) = IssueSyntheticTestLicense("Contoso Bank", "enterprise", now.AddDays(90), ["pii-dlp", "custom-rules", "siem-export"]);

        var valid = AxiomLicenseVerifier.Verify(key, now, pub);
        Assert.True(valid.IsValid);
        Assert.Equal("Contoso Bank", valid.Organization);
        Assert.True(valid.HasFeature("pii-dlp"));
        Assert.True(valid.HasFeature("siem-export"));

        // Tampered key fails signature verification
        var tampered = key[..^2] + (key[^1] == 'A' ? "BB" : "AA");
        var bad = AxiomLicenseVerifier.Verify(tampered, now, pub);
        Assert.False(bad.IsValid);
        Assert.False(bad.HasFeature("pii-dlp"));

        // Expired key is rejected cleanly
        var expired = AxiomLicenseVerifier.Verify(key, now.AddDays(95), pub);
        Assert.False(expired.IsValid);
        Assert.Contains("expired", expired.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnterpriseGateway_EnforcesLicenseGateForPiiDlpAndCustomRules()
    {
        var customRules = EnterpriseDlpEngine.ParseCustomRulesJson("""
            {"rules":[{"name":"PROJECT-ORION","pattern":"\\bORION-\\d{4}\\b","severity":"high"}]}
            """);
        var sensitivePrompt = """{"prompt":"Send invoice for ORION-9021 to alice@contoso.com card 4532-0151-1283-0366"}""";

        // 1. Without a valid license, Enterprise PII DLP & Custom Rules stay locked off (Community mode)
        using var communityGw = new AxiomGatewayEngine(
            new Uri("https://contoso.openai.azure.com"),
            mode: "block",
            redactSecrets: true,
            license: AxiomLicenseInfo.Community(),
            enablePiiDlp: true,
            customDlpRules: customRules);
        Assert.False(communityGw.IsPiiDlpActive);
        Assert.Equal(0, communityGw.ActiveCustomRuleCount);
        var commResult = communityGw.InspectOutboundPayload(sensitivePrompt);
        Assert.Equal("allowed", commResult.Action);

        // 2. With a valid Enterprise license, PII (Luhn card + email) AND custom rule are auto-redacted!
        var now = DateTimeOffset.UtcNow;
        var (pub, key) = IssueSyntheticTestLicense("Contoso Bank", "enterprise", now.AddDays(30), ["pii-dlp", "custom-rules"]);
        var lic = AxiomLicenseVerifier.Verify(key, now, pub);

        using var entGw = new AxiomGatewayEngine(
            new Uri("https://contoso.openai.azure.com"),
            mode: "block",
            redactSecrets: true,
            license: lic,
            enablePiiDlp: true,
            customDlpRules: customRules);
        Assert.True(entGw.IsPiiDlpActive);
        Assert.Equal(1, entGw.ActiveCustomRuleCount);

        var entResult = entGw.InspectOutboundPayload(sensitivePrompt);
        Assert.False(entResult.Blocked);
        Assert.Equal("redacted", entResult.Action);
        Assert.Equal(3, entResult.SecretsRedacted);
        Assert.Contains("[AXIOM-REDACTED:PAYMENT-CARD]", entResult.ProcessedBody);
        Assert.Contains("[AXIOM-REDACTED:EMAIL]", entResult.ProcessedBody);
        Assert.Contains("[AXIOM-REDACTED:PROJECT-ORION]", entResult.ProcessedBody);
        Assert.DoesNotContain("4532-0151-1283-0366", entResult.ProcessedBody);
        Assert.DoesNotContain("ORION-9021", entResult.ProcessedBody);
    }

    [Fact]
    public void LuhnCheck_DistinguishesRealCardPatternFromRandomDigits()
    {
        Assert.True(EnterpriseDlpEngine.PassesLuhnCheck("4532-0151-1283-0366"));
        Assert.False(EnterpriseDlpEngine.PassesLuhnCheck("4532-0151-1283-0367"));
    }
}
