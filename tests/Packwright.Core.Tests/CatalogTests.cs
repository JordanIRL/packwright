using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class CatalogTests
{
    public static TheoryData<string> CommandSteps()
    {
        var data = new TheoryData<string>();
        foreach (var d in StepCatalog.All.Where(d => d.Command is not null))
        {
            data.Add(d.Id);
        }

        return data;
    }

    public static TheoryData<string> AllSteps()
    {
        var data = new TheoryData<string>();
        foreach (var d in StepCatalog.All)
        {
            data.Add(d.Id);
        }

        return data;
    }

    [Fact]
    public void CommandCatalogHasEveryExportedFunction()
    {
        var catalog = PsadtCommandCatalog.Default;
        Assert.Equal("4.1.8", catalog.ToolkitVersion);
        Assert.True(catalog.CommandNames.Count() >= 130);
        Assert.True(catalog.Contains("Start-ADTMsiProcess"));
        Assert.True(catalog.Contains("Show-ADTInstallationWelcome"));
    }

    [Theory]
    [MemberData(nameof(CommandSteps))]
    public void EveryFieldMapsToARealParameter(string id)
    {
        var definition = StepCatalog.Get(id);
        if (!ToolkitLibrary.MeetsMinimumVersion(PsadtCommandCatalog.Default.ToolkitVersion, definition.MinToolkitVersion))
        {
            return;
        }

        var command = PsadtCommandCatalog.Default.Get(definition.Command!);
        Assert.NotNull(command);
        foreach (var field in definition.Fields.Where(f => f.Parameter is not null
            && ToolkitLibrary.MeetsMinimumVersion(PsadtCommandCatalog.Default.ToolkitVersion, f.MinToolkitVersion)))
        {
            Assert.True(command!.Find(field.Parameter!) is not null, $"{id}: {definition.Command} has no parameter -{field.Parameter}");
        }
    }

    [Theory]
    [MemberData(nameof(AllSteps))]
    public void RequiredFieldsProduceValidScript(string id)
    {
        var definition = StepCatalog.Get(id);
        var step = StepCatalog.Create(id);
        foreach (var field in definition.Fields.Where(f => f.Required && f.IsVisible(step.Get) && !step.Has(f.Name)))
        {
            step.Set(field.Name, SampleValue(field));
        }

        if (id is "msi" or "msi-user")
        {
            step.Set("FilePath", "setup.msi");
        }

        var lines = StepEmitter.Emit(step);
        var script = string.Join("\n", lines);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        if (ToolkitLibrary.MeetsMinimumVersion(PsadtCommandCatalog.Default.ToolkitVersion, definition.MinToolkitVersion))
        {
            Assert.Empty(ScriptAnalyzer.Analyze(script));
            if (StepEmitter.GetInvocation(step) is { } invocation)
            {
                var check = PsadtCommandCatalog.Default.Check(invocation.Command, invocation.Parameters.Select(p => p.Name));
                Assert.True(check.IsValid, $"{id}: {check.Message}");
            }
        }
    }

    [Fact]
    public void ParameterSetConflictsAreReported()
    {
        var check = PsadtCommandCatalog.Default.Check("Start-ADTProcess", ["FilePath", "WindowStyle", "CreateNoWindow"]);
        Assert.False(check.IsValid);

        var ok = PsadtCommandCatalog.Default.Check("Start-ADTProcess", ["FilePath", "ArgumentList"]);
        Assert.True(ok.IsValid);

        var unknown = PsadtCommandCatalog.Default.Check("Start-ADTMsiProcess", ["Path2"]);
        Assert.False(unknown.IsValid);
    }

    [Fact]
    public void ConditionsAndErrorHandlingWrapTheStep()
    {
        var step = StepCatalog.Create("remove-file", new Dictionary<string, string> { ["Path"] = "$envCommonDesktop\\Contoso.lnk" });
        step.ContinueOnError = true;
        step.Condition.Kind = ConditionKind.FileExists;
        step.Condition.Value = "$envCommonDesktop\\Contoso.lnk";
        var script = string.Join("\n", StepEmitter.Emit(step));

        Assert.Contains("if (Test-Path -LiteralPath \"$envCommonDesktop\\Contoso.lnk\" -PathType Leaf)", script);
        Assert.Contains("try", script);
        Assert.Contains("-Severity 2", script);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
    }

    [Fact]
    public void PackageFilesInSubfoldersUseTheFilesDirectory()
    {
        Assert.Equal("'setup.exe'", StepCatalog.PackageFileArgument("setup.exe"));
        Assert.Equal("\"$($adtSession.DirFiles)\\x64\\setup.exe\"", StepCatalog.PackageFileArgument("x64/setup.exe"));
        Assert.Equal("\"$envProgramFiles\\Contoso\\uninstall.exe\"", StepCatalog.PackageFileArgument("$envProgramFiles\\Contoso\\uninstall.exe"));
    }

    internal static string SampleValue(FieldDefinition field) => field.Kind switch
    {
        FieldKind.Switch => "true",
        FieldKind.Integer or FieldKind.Seconds or FieldKind.Minutes => "5",
        FieldKind.Number => "2.5",
        FieldKind.Choice => field.Choices.First(c => c.Length > 0),
        FieldKind.List => "first\nsecond",
        FieldKind.IntList => "0, 3010",
        FieldKind.CsvStrings => "1, 2",
        FieldKind.Guid => "{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}",
        FieldKind.Code => "Write-ADTLogEntry -Message 'Hello'",
        FieldKind.RegistryPath => "HKLM:\\SOFTWARE\\Contoso",
        FieldKind.PackageFile => "setup" + (field.FileExtensions.FirstOrDefault() ?? ".exe"),
        FieldKind.Path => "$envProgramFiles\\Contoso",
        _ => field.Name == "Service" || field.Name == "Name" ? "ContosoAgent" : "Sample value",
    };
}
