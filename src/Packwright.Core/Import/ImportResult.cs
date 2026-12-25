using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Import;

public enum ScriptFormat
{
    Unknown,

    /// <summary>PSAppDeployToolkit 3.x Deploy-Application.ps1.</summary>
    V3,

    /// <summary>PSAppDeployToolkit 4.x Invoke-AppDeployToolkit.ps1.</summary>
    V4,
}

public sealed record ImportMessage(IssueSeverity Severity, string Message, int Line = 0);

/// <summary>The project created from an existing deployment script, with notes on anything that needs a second look.</summary>
public sealed class ImportResult
{
    public ImportResult(PackageProject project) => Project = project;

    public PackageProject Project { get; }

    public ScriptFormat Format { get; internal set; }

    public string? ScriptPath { get; internal set; }

    public List<ImportMessage> Messages { get; } = [];

    /// <summary>Steps that were carried over as PowerShell and should be checked before the package is used.</summary>
    public HashSet<Guid> StepsToReview { get; } = [];

    public int StepCount { get; internal set; }

    public int CustomStepCount { get; internal set; }

    public bool Success => Format != ScriptFormat.Unknown;

    internal void Add(IssueSeverity severity, string message, int line = 0) => Messages.Add(new ImportMessage(severity, Validation.ScriptSyntax.Restore(message), line));
}
