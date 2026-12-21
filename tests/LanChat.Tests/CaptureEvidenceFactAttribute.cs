using Xunit;

namespace LanChat.Tests;

// Evidence capture opens windows and is not a headless regression test. Make
// absence of a capture directory visible to xUnit/VSTest instead of passing it.
[AttributeUsage(AttributeTargets.Method)]
internal sealed class CaptureEvidenceFactAttribute : FactAttribute
{
    public CaptureEvidenceFactAttribute(string outputVariable)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(outputVariable)))
            Skip = $"Opt-in desktop evidence only; set {outputVariable} to an isolated output directory.";
    }
}
