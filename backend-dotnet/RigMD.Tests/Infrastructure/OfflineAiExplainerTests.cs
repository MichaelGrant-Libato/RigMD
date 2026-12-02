using RigMD.Domain.Rules;
using RigMD.Infrastructure.Ai;

namespace RigMD.Tests.Infrastructure;

public class OfflineAiExplainerTests
{
    [Fact]
    public async Task GenerateExplanationAsync_DeviceStatusWarningWithCode28_ProducesMissingDriverGuidance()
    {
        var explainer = new OfflineAiExplainer();
        var result = new DiagnosticResult
        {
            DiagnosedCategory = "Device status warning",
            ConfidenceLabel = "Partial",
            AllLiveProof =
            [
                new() { Label = "PCI Device", Value = "Device Manager code 28", Status = "high" }
            ]
        };

        var explanation = await explainer.GenerateExplanationAsync(result, new DiagnosticSymptomPayload());

        Assert.Contains("Code 28", explanation);
        Assert.Contains("PCI Device (Device Manager code 28)", explanation);
        Assert.Contains("Optional Updates", explanation);
        Assert.DoesNotContain("RigMD evaluated the live readings", explanation);
    }

    [Fact]
    public async Task GenerateExplanationAsync_StorageAndNetworkCanonicalCategories_UseLiveProofLabels()
    {
        var explainer = new OfflineAiExplainer();

        var storageText = await explainer.GenerateExplanationAsync(new DiagnosticResult
        {
            DiagnosedCategory = "Elevated Storage Utilization",
            ConfidenceLabel = "Available",
            AllLiveProof =
            [
                new() { Label = "Storage space", Value = "93% used", Status = "high" },
                new() { Label = "Drive-health warnings", Value = "No warning reported", Status = "info" }
            ]
        }, new DiagnosticSymptomPayload());

        Assert.Contains("93% used", storageText);
        Assert.Contains("storage review threshold", storageText, StringComparison.OrdinalIgnoreCase);

        var networkText = await explainer.GenerateExplanationAsync(new DiagnosticResult
        {
            DiagnosedCategory = "Network issue",
            ConfidenceLabel = "Available",
            AllLiveProof =
            [
                new() { Label = "Website address lookup", Value = "Not reported", Status = "high" },
                new() { Label = "Connection test latency", Value = "Unavailable", Status = "unknown" }
            ]
        }, new DiagnosticSymptomPayload());

        Assert.Contains("address lookup: Not reported", networkText);
        Assert.Contains("DNS", networkText);
    }

    [Fact]
    public async Task GenerateExplanationAsync_ComponentNotPresentAndUnavailable_StayExplicit()
    {
        var explainer = new OfflineAiExplainer();

        var absent = await explainer.GenerateExplanationAsync(new DiagnosticResult
        {
            DiagnosedCategory = "Component Not Present"
        }, new DiagnosticSymptomPayload());
        Assert.Contains("not detected", absent, StringComparison.OrdinalIgnoreCase);

        var unavailable = await explainer.GenerateExplanationAsync(new DiagnosticResult
        {
            DiagnosedCategory = "Scanner evidence unavailable",
            ConfidenceLabel = "Unavailable",
            AllLiveProof = [new() { Label = "Processor temperature", Value = "Unavailable", Status = "unknown" }]
        }, new DiagnosticSymptomPayload());
        Assert.Contains("Processor temperature", unavailable);
        Assert.Contains("could not be verified", unavailable, StringComparison.OrdinalIgnoreCase);
    }
}
