using System.Diagnostics;
using System.IO;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RigMD.Application.Contracts.Autonomy;

namespace RigMD.Infrastructure.Ai;

internal static class GeminiProxyClient
{
    private static readonly string[] Models = ["gemini-3.6-flash", "gemini-3.8-flash", "gemini-3.5-flash-lite"];
    private const int MaxAttempts = 4;

    // Allow all three server stages (4 + 4 + 32 seconds) and transport overhead.
    internal static bool CanRetry(TimeSpan remaining) => remaining >= TimeSpan.FromSeconds(43);

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("X-RigMD-" + name, out var values) ? values.FirstOrDefault() : null;

    private static string DescribeResponse(HttpResponseMessage response, Guid? requestId)
    {
        // Only persist known labels, bounded numbers and parsed IDs. Never copy raw headers or bodies.
        var lines = new List<string>();
        var stageName = Header(response, "Stage") switch
        {
            "request" => "Request validation",
            "identity" => "Account verification",
            "quota" => "Usage check",
            "provider" => "Gemini generation",
            _ => null
        };
        if (stageName != null) lines.Add("Last server stage: " + stageName);
        foreach (var stage in new[] { "identity", "quota", "provider" })
            if (int.TryParse(Header(response, stage + "-ms"), out var ms) && ms is >= 0 and <= 120000)
                lines.Add($"{stage}: {ms} ms");
        if (requestId != null) lines.Add($"Request ID: {requestId}");
        return string.Join(Environment.NewLine, lines);
    }

    public static async Task<(T? Response, string Status)> GenerateAsync<T>(
        HttpClient client, Uri proxy, ICloudAiSession? session, ILogger logger,
        string payload, string? configuredModel, string? conversationModel, TimeSpan timeout,
        Func<JsonElement, string, T?> readResponse, CancellationToken cancellationToken, Action<string>? record = null) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(payload) > 128 * 1024) return (null, "request-too-large");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var elapsed = Stopwatch.StartNew();
        var phase = "Account connection";
        budget.CancelAfter(timeout);

        async Task<string?> ConnectAsync(string? rejected)
        {
            if (session == null) return null;
            phase = rejected == null ? "Account connection" : "Account refresh";
            using var account = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            account.CancelAfter(TimeSpan.FromSeconds(12));
            var start = elapsed.ElapsedMilliseconds;
            var value = rejected == null ? await session.GetAccessTokenAsync(account.Token)
                : await session.RefreshAccessTokenAsync(rejected, account.Token);
            account.Token.ThrowIfCancellationRequested();
            record?.Invoke($"{phase}: {elapsed.ElapsedMilliseconds - start} ms");
            return value;
        }
        try
        {
            var token = await ConnectAsync(null);
            budget.Token.ThrowIfCancellationRequested();
            if (token == null)
                return (null, session?.Status is { Reconnecting: true } or { SignedIn: true }
                    ? "service-unavailable" : "sign-in-required");

            var models = conversationModel != null ? [conversationModel]
                : string.IsNullOrWhiteSpace(configuredModel) ? Models
                : new[] { configuredModel.Trim() }.Concat(Models).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var attempts = 0;
            var modelIndex = 0;
            var refreshed = false;
            var retriedTransientFailure = false;
            var status = "service-unavailable";

            while (modelIndex < models.Length && attempts++ < MaxAttempts)
            {
                if (attempts > 1 && !CanRetry(timeout - elapsed.Elapsed))
                {
                    record?.Invoke("Skipped retry because too little time remained.");
                    return (null, status);
                }
                var model = models[modelIndex];
                var label = Models.Contains(model) ? model : "configured model";
                phase = $"Attempt {attempts} ({label})";
                var start = elapsed.ElapsedMilliseconds;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, $"{proxy}?model={Uri.EscapeDataString(model)}");
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                    using var response = await client.SendAsync(request, budget.Token);
                    var code = (int)response.StatusCode;
                    var requestId = response.Headers.TryGetValues("X-RigMD-Request-Id", out var ids) &&
                                    Guid.TryParse(ids.FirstOrDefault(), out var id) ? (Guid?)id : null;
                    record?.Invoke($"{phase}: HTTP {code} in {elapsed.ElapsedMilliseconds - start} ms");
                    var detail = DescribeResponse(response, requestId);
                    if (detail.Length > 0) record?.Invoke(detail);
                    if (response.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(budget.Token));
                        if (IsBlocked(doc.RootElement)) return (null, "blocked");
                        var result = readResponse(doc.RootElement, model);
                        logger.LogInformation("Gemini request {RequestId} for {Model} returned {Result}.",
                            requestId, model, result != null ? "completed" : "incomplete");
                        return result != null ? (result, "completed") : (null, "incomplete");
                    }

                    logger.LogWarning("Gemini request {RequestId} for {Model} returned HTTP {Status}.", requestId, model, code);
                    if (code == 401)
                    {
                        if (refreshed || attempts == MaxAttempts) return (null, "sign-in-required");
                        refreshed = true;
                        var replacement = await ConnectAsync(token);
                        budget.Token.ThrowIfCancellationRequested();
                        if (replacement == null)
                            return (null, session!.Status is { SignedIn: true } or { Reconnecting: true }
                                ? "service-unavailable" : "sign-in-required");
                        if (replacement == token) return (null, "sign-in-required");
                        token = replacement;
                        continue;
                    }

                    if (code == 403) return (null, "access-denied");
                    if (code == 413) return (null, "request-too-large");
                    if (code == 422) return (null, "blocked");
                    if (code == 429) return (null, "rate-limited");
                    if (code is 400 or 404)
                    {
                        // Old proxies reject typed operations. Never downgrade to a client-supplied prompt.
                        var reason = await ReadReasonAsync(response, budget.Token);
                        if (code == 400 && reason == "invalid-request") return (null, "invalid-request");
                        if (reason is not ("model-unavailable" or "model-rejected"))
                            return (null, requestId == null ? "backend-mismatch" : "invalid-request");
                        status = "model-unavailable";
                        modelIndex++;
                        continue;
                    }

                    status = code == 504 ? "timed-out" : "service-unavailable";
                    // A gateway/provider timeout may already have consumed generation quota.
                    if (code == 504 && Header(response, "Stage") is not ("identity" or "quota"))
                        return (null, status);
                    if (code is not (500 or 502 or 503 or 504) || response.Headers.RetryAfter != null)
                        return (null, status);
                }
                catch (JsonException) { return (null, "incomplete"); }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    record?.Invoke($"{phase}: transport failure after {elapsed.ElapsedMilliseconds - start} ms");
                    logger.LogWarning("Gemini request for {Model} failed ({ErrorType}).", model, ex.GetType().Name);
                    status = "service-unavailable";
                }

                if (retriedTransientFailure || attempts == MaxAttempts) return (null, status);
                if (!CanRetry(timeout - elapsed.Elapsed - TimeSpan.FromMilliseconds(350)))
                {
                    record?.Invoke("Skipped retry because too little time remained.");
                    return (null, status);
                }
                retriedTransientFailure = true;
                await Task.Delay(350, budget.Token);
            }

            return (null, status);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            record?.Invoke($"{phase} reached the desktop deadline.");
            return (null, "timed-out");
        }
        finally
        {
            record?.Invoke($"Total: {elapsed.ElapsedMilliseconds} ms");
        }
    }

    private static async Task<string?> ReadReasonAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            return GetText(doc.RootElement, "code");
        }
        catch (JsonException) { return null; } // Older proxies may not have a reason code.
    }

    private static bool IsBlocked(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (root.TryGetProperty("promptFeedback", out var feedback) &&
            GetText(feedback, "blockReason") is { Length: > 0 } block && block != "BLOCK_REASON_UNSPECIFIED") return true;
        return root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array &&
               candidates.GetArrayLength() > 0 && GetText(candidates[0], "finishReason") is
                   "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" or "MODEL_ARMOR";
    }

    private static string? GetText(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}
