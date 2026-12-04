using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RigMD.Application.Models;

public sealed record DriveHealthTarget(int Number, string Model, double SizeGb, string[] Volumes,
    string? HealthIdentity = null, string? Type = null);

public class DiagnosticSessionDto
{
    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = string.Empty;

    [JsonPropertyName("profile_id")]
    public string ProfileId { get; set; } = string.Empty;

    [JsonPropertyName("device_id")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("symptom_type")]
    public string SymptomType { get; set; } = string.Empty;

    [JsonPropertyName("affected_activity")]
    public string AffectedActivity { get; set; } = string.Empty;

    [JsonPropertyName("frequency")]
    public string Frequency { get; set; } = string.Empty;

    [JsonPropertyName("severity")]
    public string Severity { get; set; } = string.Empty;

    [JsonPropertyName("duration")]
    public string Duration { get; set; } = string.Empty;

    [JsonPropertyName("recent_changes")]
    public string RecentChanges { get; set; } = string.Empty;

    [JsonPropertyName("system_state")]
    public string SystemState { get; set; } = string.Empty;

    [JsonPropertyName("warning_signs")]
    public string WarningSigns { get; set; } = string.Empty;

    [JsonPropertyName("diagnosed_category")]
    public string DiagnosedCategory { get; set; } = string.Empty;

    [JsonPropertyName("action_category")]
    public string ActionCategory { get; set; } = string.Empty;

    [JsonPropertyName("confidence_label")]
    public string ConfidenceLabel { get; set; } = string.Empty;

    [JsonPropertyName("ai_explanation")]
    public string AiExplanation { get; set; } = string.Empty;

    [JsonPropertyName("explanation_source")]
    public string ExplanationSource { get; set; } = string.Empty;

    [JsonPropertyName("explanation_model")]
    public string ExplanationModel { get; set; } = string.Empty;

    [JsonPropertyName("explanation_status")]
    public string ExplanationStatus { get; set; } = string.Empty;

    [JsonPropertyName("cloud_diagnostics")]
    public string CloudDiagnostics { get; set; } = string.Empty;

    [JsonPropertyName("drive_health_targets")]
    public IReadOnlyList<DriveHealthTarget> DriveHealthTargets { get; set; } = Array.Empty<DriveHealthTarget>();

    [JsonPropertyName("is_recurring")]
    public bool IsRecurring { get; set; }

    [JsonPropertyName("created_at")]
    public string? CreatedAt { get; set; }

    [JsonPropertyName("days_ago")]
    public int? DaysAgo { get; set; }

    [JsonPropertyName("display_date")]
    public string? DisplayDate { get; set; }

    [JsonPropertyName("display_time")]
    public string? DisplayTime { get; set; }

    [JsonPropertyName("session_code")]
    public string? SessionCode { get; set; }

    [JsonPropertyName("recommended_next_step")]
    public string? RecommendedNextStep { get; set; }

    [JsonPropertyName("resolution_status")]
    public string ResolutionStatus { get; set; } = string.Empty;

    [JsonPropertyName("resolution_checked_at")]
    public string? ResolutionCheckedAt { get; set; }

    [JsonPropertyName("resolution_device_id")]
    public string ResolutionDeviceId { get; set; } = string.Empty;

    [JsonPropertyName("resolution_summary")]
    public string ResolutionSummary { get; set; } = string.Empty;

    [JsonPropertyName("resolution_proof")]
    public object[] ResolutionProof { get; set; } = Array.Empty<object>();

    [JsonPropertyName("follow_up_history")]
    public List<FollowUpObservationDto> FollowUpHistory { get; set; } = new();

    [JsonPropertyName("follow_up_history_status")]
    public string FollowUpHistoryStatus { get; set; } = "not_loaded";

    [JsonPropertyName("proof")]
    public object[] Proof { get; set; } = Array.Empty<object>();

    [JsonPropertyName("last_action_status")]
    public string LastActionStatus { get; set; } = string.Empty;

    [JsonPropertyName("last_action_summary")]
    public string LastActionSummary { get; set; } = string.Empty;

    [JsonPropertyName("diagnosis_mode")]
    public string DiagnosisMode { get; set; } = string.Empty;

    [JsonPropertyName("component_ids")]
    public string ComponentIds { get; set; } = string.Empty;

    [JsonPropertyName("scenario_id")]
    public string ScenarioId { get; set; } = string.Empty;

    [JsonPropertyName("agent_id")]
    public string AgentId { get; set; } = string.Empty;

    [JsonPropertyName("agent_command_id")]
    public string AgentCommandId { get; set; } = string.Empty;

    [JsonPropertyName("client_id")]
    public string ClientId { get; set; } = string.Empty;

    [JsonPropertyName("primary_result")]
    public string PrimaryResult { get; set; } = string.Empty;

    [JsonPropertyName("incidental_warning")]
    public string IncidentalWarning { get; set; } = string.Empty;

    [JsonPropertyName("component_status")]
    public string ComponentStatus { get; set; } = "Present";

    [JsonPropertyName("remediation_history")]
    public List<RemediationRunDto> RemediationHistory { get; set; } = new();

}

/// <summary>
/// Lightweight projection of a RemediationRun for API responses.
/// </summary>
public class RemediationRunDto
{
    [JsonPropertyName("run_id")]
    public string RunId { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("created_at")]
    public string CreatedAt { get; set; } = string.Empty;

    [JsonPropertyName("completed_at")]
    public string? CompletedAt { get; set; }

    [JsonPropertyName("attempts")]
    public List<ActionAttemptDto> Attempts { get; set; } = new();
}

/// <summary>
/// Lightweight projection of an ActionAttempt for API responses.
/// </summary>
public class ActionAttemptDto
{
    [JsonPropertyName("execution_summary")]
    public string? ExecutionSummary { get; set; }

    [JsonPropertyName("proof")]
    public List<ExecutionProof> Proof { get; set; } = new();

    [JsonPropertyName("action_code")]
    public string ActionCode { get; set; } = string.Empty;

    [JsonPropertyName("verification_status")]
    public string? VerificationStatus { get; set; }

    [JsonPropertyName("created_at")]
    public string CreatedAt { get; set; } = string.Empty;
}
