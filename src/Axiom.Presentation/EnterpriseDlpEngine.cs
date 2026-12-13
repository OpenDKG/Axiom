// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Axiom.Presentation;

public sealed record CustomDlpRule(
    string Name,
    string Severity,
    Regex Pattern);

public sealed record EnterpriseDlpScanResult(
    string ProcessedText,
    int RedactedCount,
    IReadOnlyList<string> Findings);

/// <summary>
/// Enterprise DLP &amp; SIEM engine for Axiom AI Security Gateway (requires valid signed AxiomLicenseInfo):
/// 1. PII / GDPR / HIPAA detection &amp; redaction (Luhn-validated payment cards, IBAN, US SSN, personal emails).
/// 2. Custom organization DLP rules loaded from JSON policy packs (250 ms ReDoS timeout).
/// 3. Secret-free structured JSON SIEM webhook emitter (Microsoft Sentinel, Splunk, Datadog, Teams/Slack).
/// </summary>
public static class EnterpriseDlpEngine
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex CardCandidateRegex = new(
        @"\b(?:\d[ -]*?){13,19}\b",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex IbanRegex = new(
        @"\b[A-Z]{2}\d{2}[A-Z0-9]{11,30}\b",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UsSsnRegex = new(
        @"\b(?!000|666|9\d{2})\d{3}-(?!00)\d{2}-(?!0000)\d{4}\b",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex EmailRegex = new(
        @"\b[A-Za-z0-9._%+-]{2,}@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b",
        RegexOptions.Compiled,
        RegexTimeout);

    public static bool PassesLuhnCheck(string candidate)
    {
        var digits = new List<int>(20);
        foreach (var ch in candidate)
        {
            if (ch >= '0' && ch <= '9')
            {
                digits.Add(ch - '0');
            }
        }

        if (digits.Count < 13 || digits.Count > 19)
        {
            return false;
        }

        var sum = 0;
        var alt = false;
        for (var i = digits.Count - 1; i >= 0; i--)
        {
            var d = digits[i];
            if (alt)
            {
                d *= 2;
                if (d > 9) d -= 9;
            }
            sum += d;
            alt = !alt;
        }

        return sum % 10 == 0;
    }

    public static IReadOnlyList<CustomDlpRule> LoadCustomRulesFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return Array.Empty<CustomDlpRule>();
        }

        var json = File.ReadAllText(filePath, Encoding.UTF8);
        return ParseCustomRulesJson(json);
    }

    public static IReadOnlyList<CustomDlpRule> ParseCustomRulesJson(string json)
    {
        var rules = new List<CustomDlpRule>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return rules;
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("rules", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return rules;
        }

        foreach (var item in arr.EnumerateArray())
        {
            var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
            var pattern = item.TryGetProperty("pattern", out var pEl) ? pEl.GetString() : null;
            var severity = item.TryGetProperty("severity", out var sEl) ? (sEl.GetString() ?? "high") : "high";
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            try
            {
                var regex = new Regex(pattern, RegexOptions.Compiled, RegexTimeout);
                rules.Add(new CustomDlpRule(name.Trim(), severity.Trim(), regex));
            }
            catch
            {
                // Skip invalid regex rules without crashing gateway startup.
            }
        }

        return rules;
    }

    public static EnterpriseDlpScanResult Inspect(
        string text,
        bool enablePiiDlp,
        IReadOnlyList<CustomDlpRule>? customRules,
        bool redact)
    {
        var findings = new List<string>();
        var processed = text ?? string.Empty;
        var redacted = 0;

        if (string.IsNullOrEmpty(processed))
        {
            return new EnterpriseDlpScanResult(processed, 0, findings);
        }

        if (enablePiiDlp)
        {
            // 1. Luhn-validated payment card numbers (Visa/Mastercard/Amex/etc.)
            var cardMatches = 0;
            processed = CardCandidateRegex.Replace(processed, m =>
            {
                if (!PassesLuhnCheck(m.Value))
                {
                    return m.Value;
                }

                cardMatches++;
                if (redact)
                {
                    redacted++;
                    return "[AXIOM-REDACTED:PAYMENT-CARD]";
                }
                return m.Value;
            });
            if (cardMatches > 0)
            {
                findings.Add($"Enterprise PII-DLP: Payment Card number ({cardMatches} match(es), Luhn-verified)");
            }

            // 2. IBAN account numbers
            var ibanMatches = 0;
            processed = IbanRegex.Replace(processed, m =>
            {
                ibanMatches++;
                if (redact)
                {
                    redacted++;
                    return "[AXIOM-REDACTED:IBAN]";
                }
                return m.Value;
            });
            if (ibanMatches > 0)
            {
                findings.Add($"Enterprise PII-DLP: IBAN account number ({ibanMatches} match(es))");
            }

            // 3. US SSN
            var ssnMatches = 0;
            processed = UsSsnRegex.Replace(processed, m =>
            {
                ssnMatches++;
                if (redact)
                {
                    redacted++;
                    return "[AXIOM-REDACTED:US-SSN]";
                }
                return m.Value;
            });
            if (ssnMatches > 0)
            {
                findings.Add($"Enterprise PII-DLP: US SSN ({ssnMatches} match(es))");
            }

            // 4. Personal email addresses (GDPR/HIPAA PII)
            var emailMatches = 0;
            processed = EmailRegex.Replace(processed, m =>
            {
                emailMatches++;
                if (redact)
                {
                    redacted++;
                    return "[AXIOM-REDACTED:EMAIL]";
                }
                return m.Value;
            });
            if (emailMatches > 0)
            {
                findings.Add($"Enterprise PII-DLP: Email address ({emailMatches} match(es))");
            }
        }

        if (customRules is not null && customRules.Count > 0)
        {
            foreach (var rule in customRules)
            {
                var ruleMatches = 0;
                try
                {
                    processed = rule.Pattern.Replace(processed, m =>
                    {
                        ruleMatches++;
                        if (redact)
                        {
                            redacted++;
                            return $"[AXIOM-REDACTED:{rule.Name.ToUpperInvariant()}]";
                        }
                        return m.Value;
                    });
                }
                catch (RegexMatchTimeoutException)
                {
                    // Guard against pathological inputs.
                }

                if (ruleMatches > 0)
                {
                    findings.Add($"Enterprise Custom DLP [{rule.Name}]: {ruleMatches} match(es)");
                }
            }
        }

        return new EnterpriseDlpScanResult(processed, redacted, findings);
    }

    public static async Task TryEmitSiemEventAsync(
        HttpClient http,
        Uri webhookUri,
        AxiomLicenseInfo license,
        string direction,
        string action,
        string path,
        int secretsRedacted,
        IReadOnlyList<string> findings)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                schema = "axiom.siem.event.v1",
                timestamp_utc = DateTimeOffset.UtcNow.ToString("O"),
                service = "axiom-ai-gateway",
                organization = license.Organization,
                tier = license.Tier,
                direction,
                action,
                path,
                secrets_redacted = secretsRedacted,
                findings,
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync(webhookUri, content).ConfigureAwait(false);
        }
        catch
        {
            // Never disrupt live AI traffic on transient SIEM webhook failures.
        }
    }
}
