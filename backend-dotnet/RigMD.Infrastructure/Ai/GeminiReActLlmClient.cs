using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RigMD.Application.Contracts.Autonomy;
using RigMD.Application.Models;
using RigMD.Application.Services;
using RigMD.Application.Services.Autonomy;

namespace RigMD.Infrastructure.Ai;

/// <summary>
/// Free-tier Google Gemini Function-Calling ReAct client with a zero-cost local tool-calling fallback.
/// Always drives a multi-turn Thought -> Tool Call -> Observation -> Proposal loop using real OS tools.
/// </summary>
public class GeminiReActLlmClient : IReActLlmClient
{
    private const string SubmitProposalFunctionName = "submit_diagnosis_and_remediation_plan";

    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<GeminiReActLlmClient> _logger;
    private readonly ICloudAiSession? _cloudSession;

    public GeminiReActLlmClient(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<GeminiReActLlmClient> logger,
        ICloudAiSession? cloudSession = null)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _logger = logger;
        _cloudSession = cloudSession;
    }

    public async Task<ReActModelTurnDecision> DecideNextTurnAsync(
        ReActConversationContext context,
        IReadOnlyList<AgentToolFunctionDeclaration> availableTools,
        CancellationToken cancellationToken = default)
    {
        var configuredProxy = RigMdAgentRuntimeSettingsStore.ResolveEffectiveProxyUrl(
            _configuration["Gemini:ProxyUrl"] ?? RigMdAgentRuntimeSettingsStore.DefaultProxyUrl);
        var proxy = RigMdAgentRuntimeSettingsStore.GetTrustedCloudProxyUri(configuredProxy);
        var status = configuredProxy == null ? "local-only" : "service-unavailable";
        if (context.CloudStopReason != null) status = context.CloudStopReason;
        else if (proxy != null)
        {
            var result = await CallGeminiFunctionCallingAsync(proxy, context, availableTools, cancellationToken);
            if (result.Response != null) return result.Response;
            status = result.Status;
            if (status is "rate-limited" or "timed-out" or "backend-mismatch") context.CloudStopReason = status;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var localDecision = DecideWithLocalToolCallingEngine(context, availableTools);
        if (status != "local-only")
        {
            localDecision.EngineName = "Local fallback";
            localDecision.CloudFallbackReason = status switch
            {
                "sign-in-required" => "Sign in to use Gemini.",
                "access-denied" => "Cloud AI access was denied. Check your verified RigMD account.",
                "backend-mismatch" => "Check that the desktop and cloud service updates match.",
                "timed-out" => "Gemini timed out.",
                "rate-limited" => "Gemini is busy or the cloud usage limit was reached.",
                "blocked" => "Gemini declined this request.",
                "incomplete" => "Gemini did not return a complete diagnostic decision.",
                "invalid-request" or "request-too-large" or "model-unavailable" => "Gemini could not process this diagnostic request.",
                _ => "Gemini is temporarily unavailable."
            };
        }
        var localToolLabel = localDecision.ToolCalls.FirstOrDefault()?.ToolName ??
                             localDecision.FinalProposal?.RecommendedToolName ??
                             "(Submit Plan)";
        _logger.LogInformation(
            "[AI] ReAct turn {Turn} decision made via Built-in Offline ReAct Engine (Tool: {Tool})",
            context.CurrentTurn,
            localToolLabel);
        return localDecision;
    }

    private async Task<(ReActModelTurnDecision? Response, string Status)> CallGeminiFunctionCallingAsync(
        Uri proxy,
        ReActConversationContext context,
        IReadOnlyList<AgentToolFunctionDeclaration> availableTools,
        CancellationToken cancellationToken)
    {
        var history = BuildConversationHistory(context);
        var requestBody = new
        {
            feature = "investigation",
            context = new
            {
                mode = context.DiagnosisMode,
                targetScope = context.TargetScope,
                scenarioId = context.ScenarioId ?? "",
                category = context.DiagnosedCategory,
                requiredTools = context.RequiredScenarioToolCalls.Select(call => call.ToolName)
            },
            toolNames = availableTools.Select(tool => tool.Name),
            history
        };

        return await GeminiProxyClient.GenerateAsync(
            _httpClient, proxy, _cloudSession, _logger, JsonSerializer.Serialize(requestBody),
            _configuration["Gemini:Model"], context.ProviderHistory.FirstOrDefault()?.RequestedModel,
            RigMdAgentRuntimeSettingsStore.CloudRequestTimeout,
            (root, model) => ReadDecision(root, model, context.CurrentTurn + 1), cancellationToken);
    }

    private static List<object> BuildConversationHistory(ReActConversationContext context)
    {
        var history = new List<object>();
        var providerTurns = context.ProviderHistory.ToDictionary(turn => turn.TurnNumber);
        var historyByTurn = context.History.ToLookup(turn => turn.TurnNumber);
        foreach (var turnNumber in historyByTurn.Select(group => group.Key).Union(providerTurns.Keys).Order())
        {
            var observations = historyByTurn[turnNumber];
            var local = observations.Where(observation => observation.ProviderPartIndex == null)
                .Select(observation => new
                {
                    tool = observation.ToolName,
                    summary = observation.ObservationSummary,
                    data = ParseJsonOrEmptyObject(observation.ObservationJson)
                }).ToArray();
            if (!providerTurns.TryGetValue(turnNumber, out var turn))
            {
                if (local.Length > 0)
                    history.Add(new { observations = local });
                continue;
            }

            var responses = new List<object>();
            var partIndex = 0;
            foreach (var part in turn.Content.GetProperty("parts").EnumerateArray())
            {
                var index = partIndex++;
                if (!part.TryGetProperty("functionCall", out var functionCall)) continue;
                var observation = observations.FirstOrDefault(item => item.ProviderPartIndex == index);
                var result = new Dictionary<string, object?>
                {
                    ["summary"] = observation?.ObservationSummary ?? "This call was skipped by the diagnosis scope or tool policy."
                };
                if (observation != null)
                {
                    result["executedArguments"] = ParseJsonOrEmptyObject(observation.ArgumentsJson);
                    result["data"] = ParseJsonOrEmptyObject(observation.ObservationJson);
                }
                if (responses.Count == 0 && local.Length > 0) result["independentRigMdObservations"] = local;
                var functionResponse = new Dictionary<string, object?>
                {
                    ["name"] = functionCall.GetProperty("name").GetString(),
                    ["response"] = result
                };
                if (functionCall.TryGetProperty("id", out var id)) functionResponse["id"] = id;
                responses.Add(new { functionResponse });
            }

            history.Add(new { model = turn.Content, receipt = turn.Receipt, responses = new { role = "user", parts = responses } });
        }

        return history;
    }

    private static ReActModelTurnDecision? ReadDecision(JsonElement root, string model, int turn)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("candidates", out var candidates) ||
            candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0) return null;
        var candidate = candidates[0];
        if (TryGetString(candidate, "finishReason") != "STOP" ||
            !candidate.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object ||
            !content.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array ||
            parts.GetArrayLength() is 0 or > 32) return null;

        var decision = new ReActModelTurnDecision
        {
            EngineName = $"Gemini ({GeminiAiExplainer.ReadModelVersion(root) ?? model})",
            ProviderTurn = new(turn, model, JsonSerializer.SerializeToElement(new { role = "model", parts }),
                TryGetString(root, "replayReceipt"))
        };
        var text = new List<string>();
        var partIndex = 0;
        foreach (var part in parts.EnumerateArray())
        {
            var index = partIndex++;
            if (part.ValueKind != JsonValueKind.Object) return null;
            var summary = TryGetString(part, "text");
            if (!string.IsNullOrWhiteSpace(summary) &&
                (!part.TryGetProperty("thought", out var thought) || thought.ValueKind != JsonValueKind.True))
                text.Add(summary.Trim());

            if (!part.TryGetProperty("functionCall", out var call)) continue;
            var name = TryGetString(call, "name");
            if (string.IsNullOrWhiteSpace(name)) return null;
            var args = call.TryGetProperty("args", out var arguments) ? arguments : default;
            var argumentsJson = args.ValueKind == JsonValueKind.Object ? args.GetRawText() : "{}";
            if (name == SubmitProposalFunctionName)
            {
                var analysis = TryGetString(args, "rootCauseAnalysis");
                var rationale = TryGetString(args, "remediationRationale");
                if (string.IsNullOrWhiteSpace(analysis) || string.IsNullOrWhiteSpace(rationale) ||
                    decision.FinalProposal != null) return null;
                decision.FinalProposal = new ReActFinalProposal
                {
                    RootCauseAnalysis = analysis,
                    RecommendedToolName = TryGetString(args, "recommendedToolName"),
                    RecommendedToolArgumentsJson = TryGetString(args, "recommendedToolArgumentsJson", "{}"),
                    RemediationRationale = rationale
                };
            }
            else
            {
                decision.ToolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = name,
                    ArgumentsJson = argumentsJson,
                    ProviderPartIndex = index
                });
            }
        }

        // Collect evidence before accepting a proposal. Keep the signed turn intact for replay.
        if (decision.ToolCalls.Count > 0) decision.FinalProposal = null;
        else if (decision.FinalProposal == null) return null;
        decision.Thought = text.Count > 0 ? string.Join(" ", text)
            : decision.FinalProposal != null ? "Synthesizing diagnostic observations."
            : $"Inspecting {string.Join(", ", decision.ToolCalls.Select(call => call.ToolName))}.";
        return decision;
    }

    private static ReActModelTurnDecision DecideWithLocalToolCallingEngine(
        ReActConversationContext context,
        IReadOnlyList<AgentToolFunctionDeclaration> availableTools)
    {
        var normalizedScenario = DiagnosticScopeMapper.NormalizeScenarioId(context.ScenarioId);
        var scopeText = string.Join(" ", (IEnumerable<string>?)context.TargetScope ?? Array.Empty<string>()).ToLowerInvariant();
        var combinedText = $"{context.DiagnosedCategory} {context.UserSymptom} {normalizedScenario} {scopeText}".ToLowerInvariant();
        var availableSet = new HashSet<string>(
            availableTools.Select(t => t.Name),
            StringComparer.OrdinalIgnoreCase);

        // Turn 0: Issue targeted Tier 0 read-only diagnostic tool calls based on scenario, component scope, or symptom context
        if (context.History.Count == 0)
        {
            // 1. Explicit Scenario-to-Tool Mapping
            if (context.RequiredScenarioToolCalls is { Count: > 0 })
            {
                var scenarioTools = string.Join(", ", context.RequiredScenarioToolCalls.Select(t => $"'{t.ToolName}'"));
                return new ReActModelTurnDecision
                {
                    EngineName = "RigMD Local Tool-Calling ReAct Engine",
                    Thought = $"Executing Scenario-to-Tool diagnostic plan for '{context.ScenarioId}': invoking {scenarioTools} to gather targeted telemetry before generating a diagnosis.",
                    ToolCalls = context.RequiredScenarioToolCalls.ToList()
                };
            }

            // 2. Strict Scoped "Specific Parts" Component Tool Filtering
            if (string.Equals(context.DiagnosisMode, "component", StringComparison.OrdinalIgnoreCase) &&
                context.AllowedDiagnosticTools is { Count: > 0 })
            {
                var scopedCalls = context.AllowedDiagnosticTools
                    .Where(t => !string.Equals(t, "inspect_gpu_status", StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(t, "inspect_dns", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(toolName => new ReActToolCallRequest
                    {
                        ToolName = toolName,
                        ArgumentsJson = toolName.Equals("inspect_memory_and_processes", StringComparison.OrdinalIgnoreCase)
                            ? "{\"topN\":10,\"sortBy\":\"memory\"}"
                            : "{}",
                        Thought = $"Scoped component check for [{string.Join(", ", context.TargetScope ?? new List<string>())}]: running '{toolName}'."
                    })
                    .ToList();

                if (scopedCalls.Count > 0)
                {
                    return new ReActModelTurnDecision
                    {
                        EngineName = "RigMD Local Tool-Calling ReAct Engine",
                        Thought = $"The user explicitly requested to diagnose [{string.Join(", ", context.TargetScope ?? new List<string>())}]. Running only the mapped component tool(s): {string.Join(", ", scopedCalls.Select(c => $"'{c.ToolName}'"))}.",
                        ToolCalls = scopedCalls
                    };
                }
            }

            var toolCalls = new List<ReActToolCallRequest>();
            string thought;

            void AppendWholeSystemMemoryTools()
            {
                if (availableSet.Contains("inspect_full_device_profile"))
                {
                    toolCalls.Add(new ReActToolCallRequest
                    {
                        ToolName = "inspect_full_device_profile",
                        ArgumentsJson = "{}",
                        Thought = "Reading full Windows Device Info & hardware baseline."
                    });
                }

                if (availableSet.Contains("query_past_checks_and_remediations"))
                {
                    toolCalls.Add(new ReActToolCallRequest
                    {
                        ToolName = "query_past_checks_and_remediations",
                        ArgumentsJson = "{\"maxSessions\":8}",
                        Thought = "Querying SQLite Past Checks and historical remediation outcomes."
                    });
                }

                if (availableSet.Contains("query_recurring_problems_and_warnings"))
                {
                    toolCalls.Add(new ReActToolCallRequest
                    {
                        ToolName = "query_recurring_problems_and_warnings",
                        ArgumentsJson = "{}",
                        Thought = "Analyzing Repeated Problems and Active Warning Signs across PC history."
                    });
                }
            }

            if (combinedText.Contains("network") || combinedText.Contains("dns") || combinedText.Contains("internet") || combinedText.Contains("ping") || combinedText.Contains("wifi") || combinedText.Contains("latency"))
            {
                thought =
                    "Symptom indicates network connectivity or DNS latency issues. I will first call 'inspect_network_connectivity' to probe live DNS resolution and ICMP ping, and 'query_windows_event_logs' to check for recent network/DNS client warnings.";
                AppendWholeSystemMemoryTools();
                toolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = "inspect_network_connectivity",
                    ArgumentsJson = "{\"targetHost\":\"one.one.one.one\"}",
                    Thought = thought
                });
                toolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = "query_windows_event_logs",
                    ArgumentsJson = "{\"logName\":\"System\",\"maxEvents\":8,\"hoursBack\":24}",
                    Thought = "Checking Windows System Event Log for recent network or DNS client events."
                });
            }
            else if (combinedText.Contains("thermal") || combinedText.Contains("overheat") || combinedText.Contains("fan") || combinedText.Contains("processor") || combinedText.Contains("cpu"))
            {
                thought =
                    "Symptom indicates processor load or thermal/cooling concerns. I will invoke 'inspect_cpu_and_thermals' and 'inspect_gpu_and_displays' to measure live CPU/GPU temperatures, clock speeds, and thermal throttling flags.";
                AppendWholeSystemMemoryTools();
                toolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = "inspect_cpu_and_thermals",
                    ArgumentsJson = "{}",
                    Thought = thought
                });
                toolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = "inspect_gpu_and_displays",
                    ArgumentsJson = "{}",
                    Thought = "Checking GPU thermal sensors and graphics load."
                });
            }
            else if (combinedText.Contains("driver") || combinedText.Contains("display") || combinedText.Contains("gpu") || combinedText.Contains("graphics"))
            {
                thought =
                    "Symptom points to graphics, display, or hardware driver behavior. I will invoke 'inspect_gpu_and_displays' and 'query_windows_event_logs' to inspect Device Manager status, driver versions, and system event warnings.";
                AppendWholeSystemMemoryTools();
                toolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = "inspect_gpu_and_displays",
                    ArgumentsJson = "{}",
                    Thought = thought
                });
                toolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = "query_windows_event_logs",
                    ArgumentsJson = "{\"logName\":\"System\",\"maxEvents\":10,\"hoursBack\":72}",
                    Thought = "Checking Windows System Event Log for driver or display errors."
                });
            }
            else if (combinedText.Contains("storage") || combinedText.Contains("disk") || combinedText.Contains("space") || combinedText.Contains("cache") || combinedText.Contains("temp") || combinedText.Contains("update"))
            {
                thought =
                    "Symptom points to storage capacity, cache bloat, or drive health. I will invoke 'inspect_storage_health' to measure volume free space, S.M.A.R.T. status, and reclaimable temporary caches.";
                AppendWholeSystemMemoryTools();
                toolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = "inspect_storage_health",
                    ArgumentsJson = "{}",
                    Thought = thought
                });
            }
            else if (combinedText.Contains("memory") || combinedText.Contains("ram") || combinedText.Contains("browser") || combinedText.Contains("leak") || combinedText.Contains("slow") || combinedText.Contains("freeze") || combinedText.Contains("lag"))
            {
                thought =
                    "Symptom indicates system responsiveness, RAM pressure, or background process contention. I will invoke 'inspect_memory_and_processes' to identify the top memory-consuming processes and 'inspect_cpu_and_thermals' + 'inspect_storage_health' to check CPU load, temperatures, and reclaimable temp/browser caches.";
                AppendWholeSystemMemoryTools();
                toolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = "inspect_memory_and_processes",
                    ArgumentsJson = "{\"topN\":10,\"sortBy\":\"memory\"}",
                    Thought = thought
                });
                toolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = "inspect_cpu_and_thermals",
                    ArgumentsJson = "{}",
                    Thought = "Checking live CPU load, clock frequency, and package temperature."
                });
                toolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = "inspect_storage_health",
                    ArgumentsJson = "{}",
                    Thought = "Measuring reclaimable disk cache and temporary file sizes."
                });
            }
            else
            {
                thought =
                    "Starting multi-sensor diagnostic investigation across Device Info, Past Checks, Repeated Problems, CPU thermals, RAM/processes, and storage caches.";
                AppendWholeSystemMemoryTools();
                toolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = "inspect_cpu_and_thermals",
                    ArgumentsJson = "{}",
                    Thought = thought
                });
                toolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = "inspect_memory_and_processes",
                    ArgumentsJson = "{\"topN\":8,\"sortBy\":\"memory\"}",
                    Thought = "Inspecting active memory usage and top running processes."
                });
                toolCalls.Add(new ReActToolCallRequest
                {
                    ToolName = "inspect_storage_health",
                    ArgumentsJson = "{}",
                    Thought = "Inspecting volume health and reclaimable temp/cache directories."
                });
            }

            return new ReActModelTurnDecision
            {
                EngineName = "RigMD Local Tool-Calling ReAct Engine",
                Thought = thought,
                ToolCalls = toolCalls
            };
        }

        // Turn 1+: Synthesize actual observations returned by Tier 0 tools strictly within the active diagnostic scope
        var evidence = context.History
            .Select(h => $"{h.ToolName}: {h.ObservationSummary}")
            .ToList();

        var storageObs = context.History.FirstOrDefault(h => h.ToolName.Equals("inspect_storage_health", StringComparison.OrdinalIgnoreCase));
        var memObs = context.History.FirstOrDefault(h => h.ToolName.Equals("inspect_memory_and_processes", StringComparison.OrdinalIgnoreCase));
        var netObs = context.History.FirstOrDefault(h =>
            h.ToolName.Equals("inspect_network_connectivity", StringComparison.OrdinalIgnoreCase) ||
            h.ToolName.Equals("inspect_dns", StringComparison.OrdinalIgnoreCase));
        var cpuObs = context.History.FirstOrDefault(h => h.ToolName.Equals("inspect_cpu_and_thermals", StringComparison.OrdinalIgnoreCase));
        var gpuObs = context.History.FirstOrDefault(h =>
            h.ToolName.Equals("inspect_gpu_and_displays", StringComparison.OrdinalIgnoreCase) ||
            h.ToolName.Equals("inspect_gpu_status", StringComparison.OrdinalIgnoreCase));
        var eventObs = context.History.FirstOrDefault(h => h.ToolName.Equals("query_windows_event_logs", StringComparison.OrdinalIgnoreCase));
        var startupObs = context.History.FirstOrDefault(h => h.ToolName.Equals("query_startup_apps", StringComparison.OrdinalIgnoreCase));
        var batteryObs = context.History.FirstOrDefault(h => h.ToolName.Equals("inspect_battery_and_power", StringComparison.OrdinalIgnoreCase));
        var historyObs = context.History.FirstOrDefault(h => h.ToolName.Equals("query_past_checks_and_remediations", StringComparison.OrdinalIgnoreCase));
        var recurringObs = context.History.FirstOrDefault(h => h.ToolName.Equals("query_recurring_problems_and_warnings", StringComparison.OrdinalIgnoreCase));

        double userTempMb = ExtractNestedDouble(storageObs?.ObservationJson, "reclaimableCaches", "userTemp", "sizeMb");
        double chromeCacheMb = ExtractNestedDouble(storageObs?.ObservationJson, "reclaimableCaches", "chromeCache", "sizeMb");
        double edgeCacheMb = ExtractNestedDouble(storageObs?.ObservationJson, "reclaimableCaches", "edgeCache", "sizeMb");
        double wuCacheMb = ExtractNestedDouble(storageObs?.ObservationJson, "reclaimableCaches", "windowsUpdateCache", "sizeMb");
        double browserCacheMb = chromeCacheMb + edgeCacheMb;

        double ramUsagePercent = ExtractNestedDouble(memObs?.ObservationJson, "memory", "usagePercent");
        double browserMemMb = ExtractNestedDouble(memObs?.ObservationJson, "browserSummary", "browserMemoryMb");

        if (context.DiagnosedCategory.Contains("memory", StringComparison.OrdinalIgnoreCase) ||
            System.Text.RegularExpressions.Regex.IsMatch(context.DiagnosedCategory, @"\bram\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            return new ReActModelTurnDecision
            {
                EngineName = "RigMD Local Tool-Calling ReAct Engine",
                Thought = "Memory readings require review; storage cleanup is not a memory remedy.",
                FinalProposal = new ReActFinalProposal
                {
                    RootCauseAnalysis = memObs?.ObservationSummary ?? "Current memory readings could not be verified.",
                    ConfidenceLevel = memObs == null ? "Low" : "Medium",
                    RecommendedToolName = null,
                    RemediationRationale = "Save work and review specific unused apps before choosing which to close.",
                    EvidenceCitations = evidence
                }
            };
        }

        // 1. Network scenario or network component scope
        if (netObs != null && (normalizedScenario == "network-problem" || combinedText.Contains("network") || combinedText.Contains("dns") || combinedText.Contains("internet") || combinedText.Contains("ping")))
        {
            return new ReActModelTurnDecision
            {
                EngineName = "RigMD Local Tool-Calling ReAct Engine",
                Thought = $"Analyzed live network probe ({netObs.ObservationSummary}). Proposing 'flush_dns_cache' to clear stale resolver entries and force clean DNS resolution.",
                FinalProposal = new ReActFinalProposal
                {
                    RootCauseAnalysis = $"Live network inspection reported: {netObs.ObservationSummary}",
                    ConfidenceLevel = "NotRated",
                    RecommendedToolName = "flush_dns_cache",
                    RecommendedToolArgumentsJson = "{}",
                    RemediationRationale = "Flushing the Windows DNS Client resolver cache purges stale or cached domain mappings without dropping active connections.",
                    EvidenceCitations = evidence
                }
            };
        }

        // 2. Thermal / Overheating / CPU scope
        if (normalizedScenario == "overheating-loud-fan" ||
            scopeText.Contains("thermal") ||
            (scopeText.Contains("processor") && !scopeText.Contains("memory")) ||
            combinedText.Contains("thermal condition") ||
            combinedText.Contains("overheat"))
        {
            var thermalSummary = string.Join(" ", new[] { cpuObs?.ObservationSummary, gpuObs?.ObservationSummary }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (string.IsNullOrWhiteSpace(thermalSummary))
            {
                thermalSummary = "Completed live CPU and GPU thermal inspection.";
            }

            return new ReActModelTurnDecision
            {
                EngineName = "RigMD Local Tool-Calling ReAct Engine",
                Thought = "Temperature and workload observations support investigation, not an unnamed app-close request.",
                FinalProposal = new ReActFinalProposal
                {
                    RootCauseAnalysis = thermalSummary,
                    ConfidenceLevel = "NotRated",
                    RecommendedToolName = null,
                    RemediationRationale = "Review airflow, ventilation and current workload. A separate memory check must support any app-closing review; no automatic cooling repair is offered.",
                    EvidenceCitations = evidence
                }
            };
        }

        // 3. Driver / Display / GPU / Peripherals / Audio scope
        if (normalizedScenario is "driver-error" or "no-display" ||
            scopeText.Contains("graphics") ||
            scopeText.Contains("display") ||
            scopeText.Contains("driver") ||
            scopeText.Contains("peripheral") ||
            scopeText.Contains("audio") ||
            combinedText.Contains("driver conflict") ||
            combinedText.Contains("display driver"))
        {
            var driverSummary = string.Join(" ", new[] { gpuObs?.ObservationSummary, eventObs?.ObservationSummary }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (string.IsNullOrWhiteSpace(driverSummary))
            {
                driverSummary = "Completed GPU, display adapter, and Windows Device Manager inspection.";
            }

            bool isDisplayFocus = normalizedScenario == "no-display" || scopeText.Contains("display") || scopeText.Contains("graphics");
            var toolName = !isDisplayFocus && availableSet.Contains("rescan_plug_and_play_devices")
                ? "rescan_plug_and_play_devices"
                : isDisplayFocus && availableSet.Contains("restart_windows_explorer")
                    ? "restart_windows_explorer"
                    : availableSet.Contains("rescan_plug_and_play_devices")
                        ? "rescan_plug_and_play_devices"
                        : availableSet.Contains("run_system_file_checker")
                            ? "run_system_file_checker"
                            : "restart_windows_explorer";

            return new ReActModelTurnDecision
            {
                EngineName = "RigMD Local Tool-Calling ReAct Engine",
                Thought = $"Synthesized graphics and driver telemetry ({driverSummary}). Proposing '{toolName}'.",
                FinalProposal = new ReActFinalProposal
                {
                    RootCauseAnalysis = driverSummary,
                    ConfidenceLevel = "NotRated",
                    RecommendedToolName = toolName,
                    RecommendedToolArgumentsJson = "{}",
                    RemediationRationale = toolName == "rescan_plug_and_play_devices"
                        ? "Rescanning connected devices asks Windows Plug and Play to rediscover USB/peripheral hardware without uninstalling drivers or deleting user files."
                        : toolName == "restart_windows_explorer"
                            ? "Restarting the Windows Explorer shell refreshes desktop window composition and taskbar/display hooks without closing user apps."
                            : "Running Windows System File Checker (sfc /scannow) verifies and repairs protected OS and driver system binaries.",
                    EvidenceCitations = evidence
                }
            };
        }

        // 4. Application Crashes / Blue Screen Stop Error scope
        if (normalizedScenario is "app-crashes" or "blue-screen-crash" ||
            combinedText.Contains("crash") ||
            combinedText.Contains("stop error"))
        {
            var crashSummary = string.Join(" ", new[] { eventObs?.ObservationSummary, gpuObs?.ObservationSummary, cpuObs?.ObservationSummary }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (string.IsNullOrWhiteSpace(crashSummary))
            {
                crashSummary = "Completed Windows Event Log and processor/driver stability inspection.";
            }

            var toolName = normalizedScenario == "blue-screen-crash" && availableSet.Contains("run_system_file_checker")
                ? "run_system_file_checker"
                : combinedText.Contains("explorer") && availableSet.Contains("restart_windows_explorer")
                    ? "restart_windows_explorer"
                    : availableSet.Contains("run_system_file_checker")
                        ? "run_system_file_checker"
                        : availableSet.Contains("restart_windows_explorer")
                            ? "restart_windows_explorer"
                            : "clear_temp_files";

            return new ReActModelTurnDecision
            {
                EngineName = "RigMD Local Tool-Calling ReAct Engine",
                Thought = $"Synthesized stability and event log findings ({crashSummary}). Proposing '{toolName}'.",
                FinalProposal = new ReActFinalProposal
                {
                    RootCauseAnalysis = crashSummary,
                    ConfidenceLevel = "NotRated",
                    RecommendedToolName = toolName,
                    RecommendedToolArgumentsJson = toolName == "clear_temp_files" ? "{\"includeWindowsTemp\":false,\"minAgeMinutes\":0}" : "{}",
                    RemediationRationale = toolName == "run_system_file_checker"
                        ? normalizedScenario == "blue-screen-crash"
                            ? "Running Windows System File Checker (sfc /scannow) verifies protected Windows kernel and driver files after stop errors."
                            : "Application crashes are usually app-specific. This Windows-safe action checks protected system files only; if the same app keeps failing, update or repair that app rather than changing unrelated caches."
                        : toolName == "restart_windows_explorer"
                            ? "Restarting Windows Explorer is only appropriate when the crash evidence involves Explorer, shell, or desktop UI instability."
                            : "Clearing temporary files is a fallback maintenance action only when no app-specific Windows repair action is available.",
                    EvidenceCitations = evidence
                }
            };
        }

        // 5. Slow Boot / Startup scope
        if (normalizedScenario == "slow-boot" ||
            scopeText.Contains("startup") ||
            combinedText.Contains("boot and startup"))
        {
            var bootSummary = string.Join(" ", new[] { startupObs?.ObservationSummary, storageObs?.ObservationSummary, eventObs?.ObservationSummary }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (string.IsNullOrWhiteSpace(bootSummary))
            {
                bootSummary = "Completed startup application and boot storage inspection.";
            }

            return new ReActModelTurnDecision
            {
                EngineName = "RigMD Local Tool-Calling ReAct Engine",
                Thought = $"Synthesized boot and startup telemetry ({bootSummary}). Proposing 'clear_temp_files' to purge accumulated startup temp files.",
                FinalProposal = new ReActFinalProposal
                {
                    RootCauseAnalysis = bootSummary,
                    ConfidenceLevel = "NotRated",
                    RecommendedToolName = "clear_temp_files",
                    RecommendedToolArgumentsJson = "{\"includeWindowsTemp\":false,\"minAgeMinutes\":0}",
                    RemediationRationale = $"Purging unlocked temporary files in %TEMP% (~{userTempMb:F1} MB measured) reduces boot-time directory scanning overhead.",
                    EvidenceCitations = evidence
                }
            };
        }

        // 6. Battery & Power scope
        if (normalizedScenario == "rapid-battery-drain" ||
            scopeText.Contains("battery") ||
            combinedText.Contains("battery"))
        {
            var batterySummary = string.Join(" ", new[] { batteryObs?.ObservationSummary, cpuObs?.ObservationSummary }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (string.IsNullOrWhiteSpace(batterySummary))
            {
                batterySummary = "Completed battery and power plan inspection.";
            }

            return new ReActModelTurnDecision
            {
                EngineName = "RigMD Local Tool-Calling ReAct Engine",
                Thought = "Battery observations support charging and power review, not an unnamed app-close request.",
                FinalProposal = new ReActFinalProposal
                {
                    RootCauseAnalysis = batterySummary,
                    ConfidenceLevel = "NotRated",
                    RecommendedToolName = null,
                    RemediationRationale = "Review charging and Windows power settings. A separate memory check must support any app-closing review. These readings do not verify battery recovery.",
                    EvidenceCitations = evidence
                }
            };
        }

        if (combinedText.Contains("browser") && browserCacheMb > 10 && !combinedText.Contains("temp"))
        {
            return new ReActModelTurnDecision
            {
                EngineName = "RigMD Local Tool-Calling ReAct Engine",
                Thought = $"Observed {browserCacheMb:F1} MB of browser disk cache (Chrome: {chromeCacheMb:F1} MB, Edge: {edgeCacheMb:F1} MB) and {browserMemMb:F0} MB of active browser memory. Proposing 'clear_browser_cache'.",
                FinalProposal = new ReActFinalProposal
                {
                    RootCauseAnalysis = $"Live storage and process inspection found {browserCacheMb:F1} MB of accumulated browser disk caches alongside {browserMemMb:F0} MB of active browser RAM usage.",
                    ConfidenceLevel = "NotRated",
                    RecommendedToolName = "clear_browser_cache",
                    RecommendedToolArgumentsJson = "{\"browsers\":[\"chrome\",\"edge\",\"firefox\"]}",
                    RemediationRationale = "Clearing browser disk caches reclaims storage and removes stale cached web assets while preserving passwords, cookies, and history.",
                    EvidenceCitations = evidence
                }
            };
        }

        if (combinedText.Contains("update") && wuCacheMb > 0)
        {
            return new ReActModelTurnDecision
            {
                EngineName = "RigMD Local Tool-Calling ReAct Engine",
                Thought = $"Observed {wuCacheMb:F1} MB in C:\\Windows\\SoftwareDistribution\\Download. Proposing 'clear_windows_update_cache'.",
                FinalProposal = new ReActFinalProposal
                {
                    RootCauseAnalysis = $"Live storage inspection measured {wuCacheMb:F1} MB in the Windows Update Download cache.",
                    ConfidenceLevel = "NotRated",
                    RecommendedToolName = "clear_windows_update_cache",
                    RecommendedToolArgumentsJson = "{}",
                    RemediationRationale = "Stopping wuauserv and purging SoftwareDistribution\\Download clears stale update packages and reclaims disk space.",
                    EvidenceCitations = evidence
                }
            };
        }

        if (combinedText.Contains("corrupt") || combinedText.Contains("sfc") || combinedText.Contains("system file"))
        {
            return new ReActModelTurnDecision
            {
                EngineName = "RigMD Local Tool-Calling ReAct Engine",
                Thought = "System file corruption or OS integrity issue suspected. Proposing 'run_system_file_checker' (sfc /scannow).",
                FinalProposal = new ReActFinalProposal
                {
                    RootCauseAnalysis = $"Live telemetry review ({string.Join(" | ", evidence)}) indicates potential OS component corruption requiring integrity verification.",
                    ConfidenceLevel = "Medium",
                    RecommendedToolName = "run_system_file_checker",
                    RecommendedToolArgumentsJson = "{}",
                    RemediationRationale = "Runs Windows System File Checker (sfc.exe /scannow) to verify and repair protected system binaries.",
                    EvidenceCitations = evidence
                }
            };
        }

        // Default data-driven remediation selection for Storage / Memory / Full System scans
        var rootCauseParts = new List<string>();
        if (cpuObs != null) rootCauseParts.Add(cpuObs.ObservationSummary);
        if (memObs != null) rootCauseParts.Add(memObs.ObservationSummary);
        if (storageObs != null) rootCauseParts.Add(storageObs.ObservationSummary);
        if (historyObs != null) rootCauseParts.Add(historyObs.ObservationSummary);
        if (recurringObs != null) rootCauseParts.Add(recurringObs.ObservationSummary);

        var rootCause = rootCauseParts.Count > 0
            ? string.Join(" ", rootCauseParts)
            : "Completed live hardware and OS inspection.";

        var thoughtSummary = memObs != null
            ? $"Synthesized {context.History.Count} live tool observation(s): %TEMP% holds {userTempMb:F1} MB, Browser caches hold {browserCacheMb:F1} MB, RAM is at {ramUsagePercent:F1}%. Proposing 'clear_temp_files' as an approval-required storage cleanup option."
            : $"Synthesized {context.History.Count} live tool observation(s): %TEMP% holds {userTempMb:F1} MB, Windows Update cache holds {wuCacheMb:F1} MB. Proposing 'clear_temp_files' as an approval-required storage cleanup option.";

        return new ReActModelTurnDecision
        {
            EngineName = "RigMD Local Tool-Calling ReAct Engine",
            Thought = thoughtSummary,
            FinalProposal = new ReActFinalProposal
            {
                RootCauseAnalysis = rootCause,
                ConfidenceLevel = "NotRated",
                RecommendedToolName = "clear_temp_files",
                RecommendedToolArgumentsJson = "{\"includeWindowsTemp\":false,\"minAgeMinutes\":0}",
                RemediationRationale = $"Purging unlocked temporary files in %TEMP% (~{userTempMb:F1} MB measured) safely reclaims disk space and removes stale application temp artifacts without disrupting running work.",
                EvidenceCitations = evidence
            }
        };
    }

    private static object ParseJsonOrEmptyObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new { };
        }

        try
        {
            return JsonSerializer.Deserialize<JsonElement>(json);
        }
        catch
        {
            return new { };
        }
    }

    private static string TryGetString(JsonElement element, string propName, string fallback = "")
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propName, out var val) &&
            val.ValueKind == JsonValueKind.String)
        {
            return val.GetString() ?? fallback;
        }

        return fallback;
    }

    private static double ExtractNestedDouble(string? json, params string[] path)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return 0;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var current = doc.RootElement;
            foreach (var segment in path)
            {
                if (current.ValueKind != JsonValueKind.Object ||
                    !current.TryGetProperty(segment, out current))
                {
                    return 0;
                }
            }

            if (current.ValueKind == JsonValueKind.Number && current.TryGetDouble(out var d))
            {
                return d;
            }
        }
        catch
        {
            // Ignore malformed JSON
        }

        return 0;
    }
}
