using System.Diagnostics;
using System.Text;
using Packwright.Core.Editing;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>Scripts run in Windows PowerShell 5.1 on devices, but Packwright reads them with the parser of a newer version.</summary>
public class WindowsPowerShellTests
{
    /// <summary>PowerShell 7 that Windows PowerShell can't start or does something else with, and what to call it.</summary>
    private static readonly (string Script, string Name, bool StopsTheScript)[] Newer =
    [
        ("$channel = $env:CHANNEL ?? 'Stable'", "the ?? operator", true),
        ("$a = $null\n$a ??= 5", "the ??= operator", true),
        ("$x = $true ? 1 : 2", "a condition with ? and :", true),
        ("$s = 'abc'\n${s}?.Length", "the ?. operator", true),
        ("$s = 'abc'\n${s}?[0]", "the ?[ operator", true),
        ("Get-Item C:\\ && Write-Output 'ok'", "the && operator", true),
        ("Get-Item C:\\ || Write-Output 'ok'", "the || operator", true),
        ("Get-Process &", "& at the end of a command", true),
        ("Get-Process\n    | Select-Object Name", "a line that starts with |", true),
        ("Get-Process\n# all of them\n| Select-Object Name", "a line that starts with |", true),
        ("Write-Output \"$($a ?? 'b')\"", "the ?? operator", true),
        ("function f { process { 1 } clean { 2 } }", "clean blocks", true),
        ("1..3 | ForEach-Object -Parallel { $_ }", "ForEach-Object -Parallel", false),
        ("$x = 5uy", "numbers such as 5uy", false),
        ("$x = 0b1010", "numbers such as 0b1010", false),
    ];

    [Theory]
    [InlineData("Write-Output \"`u{1F600}\"", "`u{1F600} in text")]
    [InlineData("Write-Output \"`e[31mred\"", "`e in text")]
    public void CharactersOnlyNewerPowerShellHasAreAWarningAsTheScriptStillRuns(string script, string name)
    {
        var problem = Assert.Single(ScriptAnalyzer.AnalyzeStep(script));
        Assert.True(problem.IsWarning);
        Assert.Contains($"doesn't have {name}.", problem.Message);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
    }

    [Fact]
    public void ACommandThatRunsAnotherOneTakesItsParameters() =>
        Assert.Empty(ScriptAnalyzer.AnalyzeStep("Invoke-ADTCommandWithRetries -Command Invoke-WebRequest -Uri 'https://contoso.example/a.zip' -OutFile 'C:\\a.zip' -Retries 3"));

    private static readonly string[] Fine =
    [
        "Write-Output 'a ?? b && c || d ? e : f'",
        "# $a ?? $b && $c",
        "Write-Output \"Is it there? Yes: $($a.Length)\"",
        "$a = 5kb; $b = 1.5e3; $c = 0xFF; $d = 12l; $e = 3.5d; $f = 10MB",
        "Get-Process |\n    Select-Object Name",
        "Get-Process | Where-Object { $_.Name -like 'a?c' } | % { $_.Name }",
        "Get-ChildItem | ? { $_.Length -gt 1 }",
        "Write-Output \"``e and ``u{41} and `r`n`t\"",
        "Write-Output '`u{41}'",
        "& 'C:\\Windows\\System32\\cmd.exe' /c 'a && b'",
        "function f { begin { 1 } process { 2 } end { 3 } }",
        "$x = if ($a) { 1 } else { 2 }",
        "Write-Output @'\n$a ?? $b\n| c\n'@",
        "& 'tool.exe' --timeout 30s /wait 10n",
        "Start-ADTProcess -FilePath 'x.exe' -ArgumentList 30s, 5y",
        "Get-Item 100u",
        "Write-Output \"Open `explorer.exe` in C:\\Tools\\`example\"",
    ];

    public static IEnumerable<object[]> NewerScripts => Newer.Select(n => new object[] { n.Script, n.Name });

    public static IEnumerable<object[]> FineScripts => Fine.Select(f => new object[] { f });

    [Theory]
    [MemberData(nameof(NewerScripts))]
    public void WhatOnlyNewerPowerShellUnderstandsIsAMistake(string script, string name)
    {
        foreach (var problems in new[] { ScriptAnalyzer.SyntaxErrors(script), ScriptAnalyzer.AnalyzeStep(script) })
        {
            var problem = Assert.Single(problems);
            Assert.Contains($"doesn't have {name}.", problem.Message);
            Assert.True(problem.Length > 0);
        }
    }

    [Theory]
    [MemberData(nameof(FineScripts))]
    public void WhatWindowsPowerShellUnderstandsIsFine(string script) => Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

    [Fact]
    public void WindowsPowerShellItselfAgrees()
    {
        using var folder = TestPaths.Temp();
        var scripts = Newer.Where(n => n.StopsTheScript).Select(n => n.Script).Concat(Fine).ToList();
        for (var i = 0; i < scripts.Count; i++)
        {
            File.WriteAllText(Path.Combine(folder, $"{i:000}.ps1"), scripts[i], new UTF8Encoding(true));
        }

        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe")) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", $"foreach ($f in Get-ChildItem -LiteralPath '{folder}' -Filter *.ps1 | Sort-Object Name) {{ $e = $null; $t = $null; $null = [System.Management.Automation.Language.Parser]::ParseFile($f.FullName, [ref]$t, [ref]$e); [int][bool]$e.Count }}" })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        var stopped = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => l == "1").ToList();
        Assert.Equal(scripts.Count, stopped.Count);

        // A clean block is read as a command called clean, or as a mistake beside another block.
        Assert.All(scripts.Zip(stopped), r => Assert.True(r.Second == !Fine.Contains(r.First), $"{r.First} gave {(r.Second ? "a mistake" : "none")} in Windows PowerShell."));
    }

    [Fact]
    public void ConditionsAndDetectionScriptsAreCheckedToo()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Install.Main[0].Condition = new StepCondition { Kind = ConditionKind.Expression, Value = "($env:A ?? 'b') -eq 'b'" };
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.Script, Script = "$v = (Get-Item C:\\agent.exe) ? 'found' : $null\n$v" });

        var issues = ProjectValidator.Validate(project).Where(i => i.Severity == IssueSeverity.Error && i.Message.Contains("Windows PowerShell 5.1")).ToList();

        Assert.Contains(issues, i => i.Area == IssueArea.Install);
        Assert.Contains(issues, i => i.Area == IssueArea.Detection);
    }

    [Fact]
    public void AStepCanUseAFunctionThatAnEarlierOneDefines()
    {
        static Step Script(string text) => new("custom", new Dictionary<string, string> { ["Script"] = text });
        const string define = "function Write-ADTContosoLog { param($Text) Write-ADTLogEntry -Message $Text }";
        const string use = "Write-ADTContosoLog -Text 'hello'";
        bool IsUnknown(PackageProject project) => ProjectValidator.Validate(project, checkFilesOnDisk: false).Any(i => i.IsInScript && i.Message.Contains("Write-ADTContosoLog isn't"));

        var project = new PackageProject();
        project.Install.Pre.Add(Script(define));
        var user = Script(use);
        project.Install.Main.Add(user);
        Assert.False(IsUnknown(project));

        // The editor says the same as the checks before a build, and suggests the function.
        var commands = ScriptCommands.Load(null, [], null, null, ScriptAnalyzer.FunctionsBefore(project, user));
        Assert.Empty(commands.Check(use));
        Assert.False(commands.HasExtensions);
        Assert.Contains(ScriptSuggestions.At("Write-ADTC", 10, 0, commands, [])!.Matches, s => s.Label == "Write-ADTContosoLog");

        // It has to run first, and an uninstall doesn't run the install's steps.
        project.Install.Pre[0].Enabled = false;
        Assert.True(IsUnknown(project));
        project.Install.Pre.Clear();
        project.Install.Post.Add(Script(define));
        Assert.True(IsUnknown(project));
        project.Install.Post.Clear();
        project.Uninstall.Pre.Add(Script(define));
        Assert.True(IsUnknown(project));
    }

    [Fact]
    public void OnlyTheLatestScriptsAreKept()
    {
        var results = new RecentResults<string, object>(capacity: 2, maxLength: 100);
        object Get(string key, int length = 10) => results.Get(key, length, () => new object());

        var a = Get("a");
        var b = Get("b");
        Assert.Same(a, Get("a"));
        Get("c");
        Assert.Same(a, Get("a"));
        Assert.NotSame(b, Get("b"));

        // Long scripts push out more than their share, and one that's too long isn't kept at all.
        Get("long", 95);
        Assert.NotSame(a, Get("a"));
        Assert.NotSame(Get("too long", 101), Get("too long", 101));
    }
}
