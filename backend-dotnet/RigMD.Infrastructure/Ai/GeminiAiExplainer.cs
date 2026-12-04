using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RigMD.Application.Contracts.Ai;
using RigMD.Application.Contracts.Autonomy;
using RigMD.Application.Services;
using RigMD.Domain.Rules;

namespace RigMD.Infrastructure.Ai;

/// <summary>
/// Generates optional Gemini explanations with deterministic local fallback.
/// </summary>
public class GeminiAiExplainer : IAiExplainer
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly OfflineAiExplainer _offlineFallback;
    private readonly ILogger<GeminiAiExplainer> _logger;
    private readonly ICloudAiSession? _cloudSession;

    public GeminiAiExplainer(
        HttpClient httpClient,
        IConfiguration configuration,
        OfflineAiExplainer offlineFallback,
        ILogger<GeminiAiExplainer> logger,
        ICloudAiSession? cloudSession = null)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _offlineFallback = offlineFallback;
        _logger = logger;
        _cloudSession = cloudSession;
    }

    public async Task<string> GenerateExplanationAsync(
        DiagnosticResult result,
        DiagnosticSymptomPayload symptomPayload)
        => (await GenerateExplanationWithSourceAsync(result, symptomPayload)).Text;

    public Task<DiagnosticExplanation> GenerateExplanationWithSourceAsync(
        DiagnosticResult result,
        DiagnosticSymptomPayload symptomPayload) =>
        GenerateExplanationWithSourceAsync(result, symptomPayload, CancellationToken.None);

    public async Task<DiagnosticExplanation> GenerateExplanationWithSourceAsync(
        DiagnosticResult result,
        DiagnosticSymptomPayload symptomPayload,
        CancellationToken token)
    {
        async Task<DiagnosticExplanation> Fallback(string status) =>
            (await _offlineFallback.GenerateExplanationWithSourceAsync(result, symptomPayload)) with { Status = status };

        token.ThrowIfCancellationRequested();
        var proxyUrl = ResolveProxyUrl();
        if (proxyUrl == null) return await Fallback("local-only");
        var proxy = RigMdAgentRuntimeSettingsStore.GetTrustedCloudProxyUri(proxyUrl);
        if (proxy == null) return await Fallback("service-unavailable");

        var readings = result.Proof is { Count: > 0 } ? result.Proof : result.AllLiveProof;
        var body = new
        {
            feature = "explanation",
            diagnosis = new
            {
                category = Bound(result.DiagnosedCategory, 180),
                action = Bound(result.ActionCategory, 24),
                scope = Bound(symptomPayload.SymptomType, 200),
                readings = readings.Take(48).Select(reading => new
                {
                    label = Bound(reading.Label, 120),
                    value = Bound(reading.Value, 160),
                    status = Bound(reading.Status, 40)
                })
            }
        };
        var diagnostics = new List<string>();
        var preferred = _configuration["Gemini:Model"];
        var (generated, status) = await GeminiProxyClient.GenerateAsync(
            _httpClient, proxy, _cloudSession, _logger, JsonSerializer.Serialize(body),
            string.IsNullOrWhiteSpace(preferred) ? "gemini-3.5-flash-lite" : preferred, null,
            RigMdAgentRuntimeSettingsStore.CloudRequestTimeout, ReadExplanationResponse, token, diagnostics.Add);
        var resultWithSource = generated != null ? generated with { Status = "completed" } : await Fallback(status);
        return resultWithSource with { CloudDiagnostics = string.Join(Environment.NewLine, diagnostics) };
    }

    internal static string? ReadModelVersion(JsonElement response)
    {
        var model = response.TryGetProperty("modelVersion", out var version) && version.ValueKind == JsonValueKind.String
            ? version.GetString() : null;
        return !string.IsNullOrEmpty(model) && model.Length <= 100 && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            ? model : null;
    }

    internal static DiagnosticExplanation? ReadExplanationResponse(JsonElement response, string requestedModel)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("candidates", out var candidates) ||
            candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0) return null;
        var text = ReadCompletedExplanation(candidates[0]);
        return text == null ? null : new(text, "gemini", ReadModelVersion(response));
    }

    internal static string? ReadCompletedExplanation(JsonElement candidate)
    {
        if (candidate.ValueKind != JsonValueKind.Object ||
            !candidate.TryGetProperty("finishReason", out var finishReason) || finishReason.ValueKind != JsonValueKind.String ||
            !string.Equals(finishReason.GetString(), "STOP", StringComparison.OrdinalIgnoreCase) ||
            !candidate.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object ||
            !content.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
            return null;

        // Completion metadata, not punctuation, determines whether an answer finished.
        var text = string.Concat(parts.EnumerateArray()
            .Where(part => part.ValueKind == JsonValueKind.Object &&
                (!part.TryGetProperty("thought", out var thought) || thought.ValueKind == JsonValueKind.False) &&
                part.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String)
            .Select(part => part.GetProperty("text").GetString())).Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private string? ResolveProxyUrl()
    {
        return RigMdAgentRuntimeSettingsStore.ResolveEffectiveProxyUrl(_configuration["Gemini:ProxyUrl"] ?? RigMdAgentRuntimeSettingsStore.DefaultProxyUrl);
    }

    private static string Bound(string? value, int length) => value is null ? "" : value[..Math.Min(value.Length, length)];
}
