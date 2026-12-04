// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Axiom.Contracts.Dkg;

public sealed record OpenDkgRelayFindingRequest
{
    public string ContextGraphId { get; init; } = "axiom-security-memory";

    public string Indicator { get; init; } = string.Empty;

    public string IndicatorType { get; init; } = "domain";

    public string Category { get; init; } = "ai-analyst-triage";

    public string Severity { get; init; } = "medium";

    public string Summary { get; init; } = string.Empty;

    public string SourceComponent { get; init; } = "Axiom.AiAnalyst";

    public string ObservedUtc { get; init; } = string.Empty;
}

public sealed record OpenDkgRelaySubmitResult
{
    public bool Ok { get; init; }

    public string Id { get; init; } = string.Empty;

    public string Status { get; init; } = string.Empty;

    public string? Ual { get; init; }

    public bool Deduplicated { get; init; }

    public string? Error { get; init; }
}

/// <summary>
/// Lightweight HTTPS client for the OpenDKG Community Relay (<c>https://relay.opendkg.org</c>).
/// Allows users to opt-in share sanitized findings without running a heavy local DKG node.
/// Strictly opt-in (only called on explicit user action), HTTPS-only, and never follows redirects.
/// </summary>
public sealed class OpenDkgRelayClient : IDisposable
{
    public const string DefaultRelayUrl = "https://relay.opendkg.org";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly Uri _baseUri;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;

    public OpenDkgRelayClient(Uri? baseUri = null, HttpClient? httpClient = null)
    {
        var resolved = baseUri ?? new Uri(DefaultRelayUrl, UriKind.Absolute);
        if (!string.Equals(resolved.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && !resolved.IsLoopback)
        {
            throw new ArgumentException("OpenDKG Relay URL must use HTTPS (or loopback for tests).", nameof(baseUri));
        }

        _baseUri = resolved;
        _ownsHttpClient = httpClient is null;
        _http = httpClient ?? CreateSafeClient();
    }

    private static HttpClient CreateSafeClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
    }

    public async Task<OpenDkgRelaySubmitResult> SubmitFindingAsync(
        OpenDkgRelayFindingRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, "/v1/findings"));
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        message.Headers.UserAgent.ParseAdd("Axiom/1.6");
        message.Content = new StringContent(
            JsonSerializer.Serialize(request, JsonOptions),
            Encoding.UTF8,
            "application/json");

        using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var parsed = JsonSerializer.Deserialize<OpenDkgRelaySubmitResult>(body, JsonOptions);
            if (parsed is not null)
            {
                return parsed;
            }
        }
        catch (JsonException)
        {
        }

        return new OpenDkgRelaySubmitResult
        {
            Ok = false,
            Error = $"HTTP {(int)response.StatusCode}",
        };
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }
}
