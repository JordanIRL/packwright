using System.Management.Automation.Language;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Library;
using Packwright.Core.Models;

namespace Packwright.Core.Tests;

/// <summary>Text boxes in the app put a lone carriage return between lines, and files usually hold line feeds.</summary>
public sealed class TypedLineEndingTests
{
    public static TheoryData<string, string> MultilineFields()
    {
        var data = new TheoryData<string, string>();
        foreach (var definition in StepCatalog.All)
        {
            foreach (var field in definition.Fields.Where(f => f.Kind is FieldKind.MultiLine or FieldKind.List or FieldKind.Code or FieldKind.IntList or FieldKind.CsvStrings))
            {
                data.Add(definition.Id, field.Name);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(MultilineFields))]
    public void LinesTypedInTheAppMeanTheSameAsLinesFromAFile(string type, string field)
    {
        var numbers = StepCatalog.Get(type).Fields.Single(f => f.Name == field).Kind == FieldKind.IntList;
        string Script(string separator)
        {
            var step = StepCatalog.Create(type);
            step.Set("Type", type.StartsWith("set-reg", StringComparison.Ordinal) ? "MultiString" : step.Get("Type"));
            step.Set("Name", step.Get("Name").Length > 0 ? step.Get("Name") : "Name");
            step.Set(field, numbers ? $"1{separator}2" : $"First=1{separator}Second=2");
            return $"{StepCatalog.Get(type).GetSummary(step)}\n{StepEffects.Script(step)}".ReplaceLineEndings("\n");
        }

        Assert.Equal(Script("\n"), Script("\r"));
        Assert.Equal(Script("\n"), Script("\r\n"));
    }

    [Fact]
    public void SectionsAndListsTypedInTheAppKeepTheirEntriesApart()
    {
        var ini = string.Join("\n", StepEmitter.Emit(StepGroupTests.Make("ini-set-section", ("FilePath", @"C:\a.ini"), ("Section", "Main"), ("Content", "First=1\rSecond=2"))));
        Assert.Matches(@"First'?\s*=\s*'1'", ini);
        Assert.Matches(@"Second'?\s*=\s*'2'", ini);
        var registry = string.Join("\n", StepEmitter.Emit(StepGroupTests.Make("set-reg", ("LiteralPath", @"HKLM:\SOFTWARE\Contoso"), ("Name", "List"), ("Type", "MultiString"), ("Value", "One\rTwo"))));
        Assert.Contains("@('One', 'Two')", registry);
        Assert.Equal("'One\r\nTwo'", Ps.DataString("One\rTwo"));
        Assert.Equal(Ps.QuoteMessage("One\nTwo"), Ps.QuoteMessage("One\rTwo"));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\r\n")]
    public void TextOverSeveralLinesReachesTheScriptUnchanged(string separator)
    {
        string[] script = ["$ini = @'", "[Main]", "  Key=1  ", "'@", "$more = @\"", "$env:TEMP", "\"@", "$text = 'one", "  two  ", "three'", "if ($ini) {", "    Write-Output $text   ", "}"];
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        foreach (var guard in new Action<Step>[]
        {
            _ => { },
            s => s.Condition = new StepCondition { Kind = ConditionKind.FileExists, Value = @"C:\a" },
            s => s.RetryCount = 2,
            s => s.ContinueOnError = true,
            s => (s.RetryCount, s.ContinueOnError, s.Condition) = (2, true, new StepCondition { Kind = ConditionKind.OnAcPower }),
        })
        {
            var step = StepGroupTests.Make("custom", ("Script", string.Join(separator, script)));
            guard(step);
            project.Install.Post.Clear();
            project.Install.Post.Add(step);
            project.Uninstall.Pre.Clear();
            project.Uninstall.Pre.Add(StepGroupTests.Make("uninstall-app", ("Name", "Contoso"), ("FilterScript", string.Join(separator, script[..4]) + separator + "$_.Name -eq $ini")));
            var generated = ScriptGenerator.Generate(project);
            var ast = Parser.ParseInput(generated, out _, out var errors);
            Assert.Empty(errors);
            var strings = ast.FindAll(a => a is StringConstantExpressionAst or ExpandableStringExpressionAst, searchNestedScriptBlocks: true)
                .Select(a => (a is StringConstantExpressionAst s ? s.Value : ((ExpandableStringExpressionAst)a).Value).ReplaceLineEndings("\n")).ToList();
            Assert.Equal(2, strings.Count(s => s == "[Main]\n  Key=1  "));
            Assert.Contains("$env:TEMP", strings);
            Assert.Contains("one\n  two  \nthree", strings);
            Assert.DoesNotContain("Write-Output $text   ", generated);
            Assert.DoesNotContain("\n", generated.Replace("\r\n", string.Empty, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void AStepTitleShowsOnlyTheFirstLineOfTypedPowerShell()
    {
        var step = StepGroupTests.Make("custom", ("Script", "Get-Date\r    Get-Item C:\\"));
        Assert.Equal("Get-Date", StepCatalog.Get("custom").GetSummary(step));
        Assert.DoesNotContain("Get-DateGet-Item", string.Join("", StepEmitter.Emit(step)));
    }
}
