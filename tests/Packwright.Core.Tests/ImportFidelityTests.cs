using System.Diagnostics;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>What a package did before it was imported, it has to do afterwards.</summary>
public class ImportFidelityTests
{
    private const string Marker = "## <Perform Installation tasks here>";

    private static ImportResult Import(string template, string steps, string? atTheTop = null)
    {
        var text = File.ReadAllText(template);
        Assert.Contains(Marker, text);
        text = text.Replace(Marker, steps);
        if (atTheTop is not null)
        {
            // After the app's details, where people put their own variables.
            var at = template == TestPaths.V3Template ? text.IndexOf("##* Do not modify section below", StringComparison.Ordinal) : text.IndexOf("function Install-ADTDeployment", StringComparison.Ordinal);
            Assert.True(at > 0);
            text = text.Insert(at, atTheTop + "\r\n");
        }

        var result = ScriptImporter.ImportText(text);
        Assert.True(result.Success, string.Join("\n", result.Messages));
        return result;
    }

    /// <summary>What a command gets for an argument, on a device where $name and $ENV:TEST have a value.</summary>
    private static string Runs(string argument)
    {
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        return Assert.Single(ps.AddScript($"$name = 'Agent'\n$x = {argument}\n\"$x\"").Invoke<string>());
    }

    private static string ArgumentOf(Step step) => StepEmitter.GetInvocation(step)!.Value.Parameters.Single(p => p.Name == "ArgumentList").Value;

    // ------------------------------------------------------------------ $ as text

    [Theory]
    [InlineData("'/user svc /password P@$$w0rd /S'")]
    [InlineData("'KEY=AB$CD ${name} $($name) $(Get-Date)'")]
    [InlineData("'a`$name b``$name c'")]
    [InlineData("\"/password P@`$name /app $name\"")]
    [InlineData("\"``$name `\"$name`\" ```$name ````$name `` end``\"")]
    [InlineData("'$'")]
    [InlineData("\"$name\"")]
    [InlineData("'it''s $name'")]
    public void ADollarSignMeansTheSameAfterAnImport(string argument)
    {
        foreach (var (template, command) in new[] { (TestPaths.V4Template, "Start-ADTProcess -FilePath 'svc.exe' -ArgumentList "), (TestPaths.V3Template, "Execute-Process -Path 'svc.exe' -Parameters ") })
        {
            var step = Assert.Single(Import(template, command + argument).Project.Install.Main, s => s.Type == "exe");
            Assert.Equal(Runs(argument), Runs(ArgumentOf(step)));

            // It also survives being built and imported again.
            var project = ProjectFactory.CreateEmpty();
            project.App.Name = "Agent";
            project.Install.Main.Add(step);
            var again = Assert.Single(ScriptImporter.ImportText(ScriptGenerator.Generate(project)).Project.Install.Main);
            Assert.Equal(step.Get("ArgumentList"), again.Get("ArgumentList"));
        }
    }

    [Theory]
    [InlineData("a $5 b", "a $5 b")]
    [InlineData("MSSQL$CONTOSO", "MSSQL`$CONTOSO")]
    [InlineData("a`$b ``$c `x ``", "a```$b `````$c `x ``")]
    [InlineData("${x} $(y) $_", "`${x} `$(y) `$_")]
    public void TextIsWrittenForAFieldWithBackticksOnlyWhereTheyAreNeeded(string text, string field)
    {
        Assert.Equal(field, Ps.EscapeVariables(text));
        Assert.Equal(text, Ps.UnescapeVariables(field));
        Assert.Equal(text, Runs(Ps.Quote(field)));
        Assert.Equal(text + "\n" + text, Runs(Ps.QuoteMessage(field + "\r" + field)));
        Assert.Equal(text + " Agent", Runs(Ps.Quote(field + " $name")));
    }

    [Fact]
    public void NamesAndMessagesKeepADollarSignWithoutABacktick()
    {
        var text = File.ReadAllText(TestPaths.V4Template)
            .Replace("AppVendor = ''", "AppVendor = 'A$AP'").Replace("AppName = ''", "AppName = 'Pay$lip'");
        var app = ScriptImporter.ImportText(text).Project.App;
        Assert.Equal(("A$AP", "Pay$lip"), (app.Vendor, app.Name));
    }

    // ------------------------------------------------------------------ variables

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VariablesSetAtTheTopOfTheScriptAreStillSet(bool isVersion3)
    {
        const string top = "$licence = 'ABC'\r\n$licenceKey = \"$licence-123\"\r\n$unused = 'x'";
        var result = isVersion3
            ? Import(TestPaths.V3Template, "Execute-MSI -Action Install -Path 'agent.msi' -AddParameters \"KEY=$licenceKey\"", top)
            : Import(TestPaths.V4Template, "Start-ADTMsiProcess -Action Install -FilePath 'agent.msi' -AdditionalArgumentList \"KEY=$licenceKey\"", top);

        var project = result.Project;
        var first = project.Install.Pre[0];
        Assert.Equal("custom", first.Type);
        Assert.Equal("$licence = 'ABC'\n$licenceKey = \"$licence-123\"", first.Get("Script"));
        Assert.Contains(first.Id, result.StepsToReview);
        Assert.Contains(result.Messages, m => m.Message.Contains("$licence, $licenceKey."));
        Assert.DoesNotContain(project.Uninstall.Pre, s => s.Type == "custom");
        Assert.DoesNotContain(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Message.Contains("nothing sets"));
    }

    [Fact]
    public void EverythingAtTheTopThatSetsAVariableComesAlong()
    {
        const string top = "$arch = 'x86'\r\nif ([Environment]::Is64BitOperatingSystem) { $arch = 'x64' }\r\n$cfg = @{}\r\n$cfg.Server = 'srv1'\r\n$a, $b = 'one', 'two'\r\nif ($env:OTHER) { $unused = 1 }";
        var steps = "Start-ADTProcess -FilePath \"setup-$arch.exe\" -ArgumentList \"$($cfg.Server) $b\"";
        var script = Import(TestPaths.V4Template, steps, top).Project.Install.Pre[0].Get("Script");
        Assert.Equal("$arch = 'x86'\nif ([Environment]::Is64BitOperatingSystem) { $arch = 'x64' }\n$cfg = @{}\n$cfg.Server = 'srv1'\n$a, $b = 'one', 'two'", script);
    }

    [Theory]
    [InlineData("Agent", "", false)]
    [InlineData("Agent*\nAgent's $tool", "$_.Publisher -match 'Contoso' -and\n    $_.DisplayVersion", false)]
    [InlineData("A name that makes the whole command too long for one line, so that its parameters go into a table of their own first", "", true)]
    public void TheWaitForAnAppToGoStaysPartOfItsUninstallStep(string name, string filter, bool isGuarded)
    {
        var step = StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = name, ["NameMatch"] = "Wildcard", ["ApplicationType"] = "EXE", ["ArgumentList"] = "/S", ["FilterScript"] = filter, ["WaitUntilRemoved"] = "true",
        });
        if (isGuarded)
        {
            step.Condition = new StepCondition { Kind = ConditionKind.FileExists, Value = "C:\\Agent\\a.txt" };
            step.ContinueOnError = true;
            step.RetryCount = 2;
        }

        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Agent";
        project.Uninstall.Main.Add(step);
        project.Uninstall.Main.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["Name"] = "Other" }));
        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        var again = ScriptImporter.ImportText(script).Project.Uninstall.Main;
        Assert.Equal(["uninstall-app", "uninstall-app"], again.Select(s => s.Type));
        Assert.True(again[0].GetBool("WaitUntilRemoved"));
        Assert.False(again[1].GetBool("WaitUntilRemoved"));
        Assert.Equal(StepEmitter.Emit(step), StepEmitter.Emit(again[0]));

        // A comment that someone wrote above the loop isn't lost.
        var commented = ScriptImporter.ImportText(script.Replace("for ($waited", "# See ticket 12\n    for ($waited")).Project;
        Assert.Contains("See ticket 12", ScriptGenerator.Generate(commented));

        // A loop of someone's own stays the script it was.
        var changed = ScriptImporter.ImportText(script.Replace("Start-Sleep -Seconds 2", "Start-Sleep -Seconds 9")).Project.Uninstall.Main;
        Assert.Contains(changed, s => s.Type == "custom" && s.Get("Script").Contains("Start-Sleep -Seconds 9"));
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(3, 0, 3)]
    [InlineData(1, 4, 4)]
    [InlineData(int.MaxValue, 0, 150)]
    [InlineData(0, int.MaxValue, 150)]
    public void TheWaitForAnAppToGoEndsWithTheAppAndItsUninstallerOrAfterFiveMinutes(int gone, int ended, int sleeps)
    {
        var step = StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["Name"] = "Agent", ["WaitUntilRemoved"] = "true" });
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        var slept = ps.AddScript($$"""
            $script:slept = 0
            function Uninstall-ADTApplication($Name) { }
            function Get-ADTApplication($Name) { if ($Name -eq 'Agent' -and $script:slept -lt {{gone}}) { 'Agent' } }
            function Get-Process { [pscustomobject]@{ Path = 'C:\Windows\explorer.exe' }; if ($script:slept -lt {{ended}}) { [pscustomobject]@{ Path = 'C:\Windows\TEMP\~nsu1.tmp\Un.exe' } } }
            function Start-Sleep($Seconds) { $script:slept++ }

            """ + string.Join('\n', StepEmitter.Emit(step)) + "\n$script:slept").Invoke<int>();
        Assert.Empty(ps.Streams.Error);
        Assert.Equal(sleeps, Assert.Single(slept));
    }

    [Theory]
    [InlineData(@"C:\Windows\TEMP\~nsu1.tmp\Un.exe", true)]
    [InlineData(@"C:\Users\ann\AppData\Local\Temp\~nsu.tmp\Au_.exe", true)]
    [InlineData(@"C:\Windows\TEMP\_uninstall33819A3E\_uninstall9088.000", true)]
    [InlineData(@"C:\Program Files\HandBrake\uninst.exe", false)]
    [InlineData(@"C:\Tools\_uninstaller\remove.exe", false)]
    [InlineData(null, false)]
    public void OnlyAnUninstallersCopyOfItselfIsWaitedFor(string? path, bool waits)
    {
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        ps.Runspace.SessionStateProxy.SetVariable("path", path);
        Assert.Equal(waits, ps.AddScript("function Get-Process { [pscustomobject]@{ Path = $path } }\n[bool](" + StepCatalog.UninstallerCopies + ")").Invoke<bool>().Single());
        Assert.Contains(StepCatalog.UninstallerCopies, UpgradeScript.Functions);
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Agent";
        Assert.Contains(StepCatalog.UninstallerCopies, RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));
    }

    [Fact]
    public void ImportingAPackageAgainAddsNothing()
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Agent";
        project.Install.Main.Add(new Step("custom", new Dictionary<string, string> { ["Script"] = "$ProgressPreference = 'SilentlyContinue'\n$key = 'ABC'\nInvoke-Contoso $key" }));
        for (var i = 0; i < 3; i++)
        {
            var result = ScriptImporter.ImportText(ScriptGenerator.Generate(project));
            project = result.Project;
            Assert.Single(project.Install.Pre.Concat(project.Install.Main).Concat(project.Install.Post));
            Assert.DoesNotContain(result.Messages, m => m.Message.Contains("at its top"));
        }

        // An environment variable with the same name is something else.
        Assert.Single(Import(TestPaths.V4Template, "$env:KEY = 'server'\nInvoke-Contoso $key", "$key = 'top'").Project.Install.Pre);

        // A script that gives the variable a value of its own doesn't need the one from the top.
        Assert.Empty(Import(TestPaths.V4Template, "$key = 'mine'\nInvoke-Contoso $key", "$key = 'top'").Project.Install.Pre);
        Assert.Single(Import(TestPaths.V4Template, "$key = \"$key-mine\"\nInvoke-Contoso $key", "$key = 'top'").Project.Install.Pre);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATryAtTheTopComesAlongWithItsCatch(bool isVersion3)
    {
        const string top = "try { $old = (Get-Item 'HKLM:\\SOFTWARE\\Contoso' -ErrorAction Stop).Name } catch { $old = '0' }";
        var result = isVersion3 ? Import(TestPaths.V3Template, "Execute-Process -Path 'a.exe' -Parameters \"/old=$old\"", top)
            : Import(TestPaths.V4Template, "Start-ADTProcess -FilePath 'a.exe' -ArgumentList \"/old=$old\"", top);
        Assert.Equal(top, result.Project.Install.Pre[0].Get("Script"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhatChangesTheAppsDetailsStaysBehindWithAWarning(bool isVersion3)
    {
        // The session is open by the time a step runs, and its details can't be set any more.
        var details = isVersion3 ? "$appArch" : "$adtSession.AppArch";
        var top = $"if ([Environment]::Is64BitOperatingSystem) {{ {details} = 'x64'; $setup = 'setup64.exe' }} else {{ $setup = 'setup32.exe' }}\r\n$key = 'ABC'";
        var result = isVersion3 ? Import(TestPaths.V3Template, "Execute-Process -Path $setup -Parameters \"/key=$key\"", top)
            : Import(TestPaths.V4Template, "Start-ADTProcess -FilePath $setup -ArgumentList \"/key=$key\"", top);

        Assert.Equal("$key = 'ABC'", result.Project.Install.Pre[0].Get("Script"));
        Assert.Contains(result.Messages, m => m.Severity == IssueSeverity.Warning && m.Message.Contains("The script sets $setup together with the app's details") && m.Line > 0);
        Assert.Contains(ProjectValidator.Validate(result.Project, checkFilesOnDisk: false), i => i.Message.Contains("nothing sets $setup"));
    }

    [Fact]
    public void AVariableThatIsReadWithItsScopeIsSetThereToo()
    {
        var script = Import(TestPaths.V4Template, "Start-ADTProcess -FilePath 'a.exe' -ArgumentList \"/key=$script:LicenceKey\"", "$LicenceKey = 'ABC'").Project.Install.Pre[0].Get("Script");
        Assert.Equal("$LicenceKey = 'ABC'\n$script:LicenceKey = $LicenceKey", script);
    }

    [Theory]
    [InlineData("([string[]]@('a;b', 'c'))", "([string[]]@('a;b', 'c'))")]
    [InlineData("([string[]]@('a', '', ' b'))", "([string[]]@('a', '', ' b'))")]
    [InlineData("@('a;b', 'c')", "([string[]]@('a;b', 'c'))")]
    [InlineData("([string[]]@('$a', 'b'))", "([string[]]@('$a', 'b'))")]
    [InlineData("@('a', 'b')", "@('a', 'b')")]
    [InlineData("([string[]]@())", "([string[]]@())")]
    [InlineData("([string[]]@(''))", null)]
    [InlineData("@('')", null)]
    [InlineData("([string[]]$list)", null)]
    [InlineData("([string[]]@(\"$list\", 'b'))", null)]
    [InlineData("@(\"$list;x\", 'b')", null)]
    public void AListForTheRegistryStaysTheSameList(string value, string? emitted)
    {
        var step = Assert.Single(Import(TestPaths.V4Template, $"Set-ADTRegistryKey -LiteralPath 'HKLM:\\SOFTWARE\\Con$toso' -Name 'List' -Value {value} -Type MultiString").Project.Install.Main);
        Assert.Equal(emitted is null ? "custom" : "set-reg", step.Type);
        Assert.Contains($"-Value {emitted ?? value} -Type MultiString", string.Join("\n", StepEmitter.Emit(step)));
        Assert.Contains("'HKLM:\\SOFTWARE\\Con$toso'", string.Join("\n", StepEmitter.Emit(step)));
    }

    [Theory]
    [InlineData("$m = \"$(\"$(foo \"\"\"$(using module \\\\192.0.2.1\\share\\m.dll)\"\"\")\")\"")]
    [InlineData("$m = { using module \\\\192.0.2.1\\share\\m.psd1 }")]
    [InlineData("function f { \"$(using assembly \\\\192.0.2.1\\share\\m.dll)\" }")]
    public void HoweverDeepItIsHiddenNothingIsLookedUp(string statement)
    {
        var watch = Stopwatch.StartNew();
        ScriptImporter.ImportText(statement + "\r\n" + File.ReadAllText(TestPaths.V4Template));
        Psd1Reader.Read("@{ A = 1 }\n" + statement);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"The import took {watch.Elapsed}.");
    }

    /// <summary>Everything an import gives, as text.</summary>
    private static string Describe(ImportResult result) => string.Join('\n',
        new[] { result.Project.App.Name, result.Project.App.Vendor, result.Project.App.InstallTitle }
            .Concat(result.Project.Experience.ProcessesToClose.Select(p => $"{p.Name}={p.Description}"))
            .Concat(result.Project.AllSteps().Select(s => $"{s.Type} {s.Phase} {s.Step.Type} [{string.Join("; ", s.Step.Values.OrderBy(v => v.Key).Select(v => $"{v.Key}={v.Value}"))}] {s.Step.Note} {s.Step.Condition.Kind} {s.Step.Condition.Value} {s.Step.Condition.Value2}"))
            .Concat(result.Messages.Select(m => $"{m.Severity} {m.Line} {m.Message}")));

    [Fact]
    public void WordsThatAreHiddenFromTheParserImportLikeAnyOtherWord()
    {
        // The same scripts, once with a word that means nothing to PowerShell and once with each of those that do.
        var scripts = new List<string>();
        foreach (var definition in StepCatalog.All)
        {
            var step = StepCatalog.Create(definition.Id);
            foreach (var field in definition.Fields.Where(f => f.Kind is FieldKind.Text or FieldKind.MultiLine or FieldKind.List or FieldKind.Path or FieldKind.RegistryPath or FieldKind.PackageFile or FieldKind.CsvStrings or FieldKind.Code))
            {
                step.Set(field.Name, field.Kind == FieldKind.Code ? "$_.DisplayName -like 'Contoso WORD*'" : "C:\\Contoso\\WORD x WORD $WORD.xml");
            }

            step.Note = "Before WORD this";
            step.Condition = new StepCondition { Kind = ConditionKind.FileExists, Value = "C:\\WORD\\a.txt" };
            var project = ProjectFactory.CreateEmpty();
            project.App.Name = "Contoso WORD";
            project.App.Vendor = "WORD Ltd";
            project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "WORD", Description = "Contoso WORD" });
            project.Install.Main.Add(step);
            scripts.Add(ScriptGenerator.Generate(project));
        }

        foreach (var line in new[]
        {
            "Execute-Process -Path 'WORD.exe' -Parameters \"/a WORD /b $WORD\" -WindowStyle Hidden", "Execute-MSI -Action Install -Path 'WORD.msi' -Transform 'WORD.mst'",
            "Show-InstallationPrompt -Message 'RESTART BEFORE WORD IT' -ButtonRightText 'WORD'", "Set-RegistryKey -Key 'HKLM\\SOFTWARE\\WORD' -Name 'WORD' -Value 'MODE=WORD'",
            "Remove-RegistryKey -Key 'HKLM\\SOFTWARE\\WORD' -Name 'WORD'", "New-Shortcut -Path \"$envCommonDesktop\\WORD.lnk\" -TargetPath 'C:\\WORD.exe'", "Write-Log -Message \"Now WORD $WORD\"",
            "Copy-File -Path \"$dirFiles\\WORD.xml\" -Destination 'C:\\WORD'", "Remove-MSIApplications -Name 'WORD' -Exact", "Set-IniValue -FilePath 'C:\\WORD.ini' -Section 'WORD' -Key 'WORD' -Value 'WORD'",
            "Get-Thing -WORD 'WORD' | Where-Object { $_.WORD -eq 'WORD' }", "If (Test-Path 'C:\\WORD') { Remove-File -Path 'C:\\WORD\\a.txt' }", "WORD-Helper 'x' # WORD",
        })
        {
            scripts.Add(File.ReadAllText(TestPaths.V3Template).Replace(Marker, "# Before WORD this\r\n" + line).Replace("##* Do not modify section below", "$WORD = 'WORD'\r\nfunction WORD-Helper { 'WORD' }\r\n##* Do not modify section below"));
            scripts.Add(File.ReadAllText(TestPaths.V4Template).Replace(Marker, "# Before WORD this\r\n" + line).Replace("$adtSession = @{", "$adtSession = @{\r\n    WORD = 'WORD'"));
        }

        foreach (var script in scripts)
        {
            // As long as the word it stands for, because long texts are cut off in comments.
            foreach (var (other, words) in new[] { ("Zonfiguratiox", new[] { "configuration", "CONFIGURATION", "ConfiguratioN" }), ("Zebra", ["using", "USING", "usinG"]) })
            {
                var expected = Describe(ScriptImporter.ImportText(script.Replace("WORD", other)));
                Assert.Contains(other, expected);
                foreach (var word in words)
                {
                    Assert.Equal(expected.Replace(other, word), Describe(ScriptImporter.ImportText(script.Replace("WORD", word))));
                }
            }
        }
    }

    private const string TestFunctions = "function Get-Items { 'p'; 'q' }\nfunction Get-Codes { 5; 7 }\n";
    private const string TestVariables = "$list = 'a', 'b;c'\r\n$one = 'one'\r\n$bytes = 1, 10, 200\r\n$codes = 5, 7\r\n$cfg = @{ Items = 'x', 'y' }";

    /// <summary>What the toolkit's commands get from each script.</summary>
    private static string[] Received(IEnumerable<string> scripts)
    {
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault());
        var output = ps.AddScript(TestFunctions + """
            function Show { param($Name, $Items) "$Name $(@($Items).Count): " + ((@($Items) | ForEach-Object { "<$_>" }) -join '') }
            function Set-ADTRegistryKey { param($LiteralPath, $Key, $Name, $Value, $Type, $SID)
                try {
                    if ($Type -eq 'MultiString') { [string[]]$got = $Value } elseif ($Type -in 'Binary', 'None') { [byte[]]$got = $Value } elseif ($Type -eq 'DWord') { [int]$got = $Value } else { [string]$got = $Value }
                    Show "$LiteralPath$Key $Name $SID $(if ($Type) { $Type } else { 'String' })" $got
                } catch { 'error' } }
            function Set-RegistryKey { param($Key, $Name, $Value, $Type) Set-ADTRegistryKey @PSBoundParameters }
            function Invoke-ADTAllUsersRegistryAction { param($ScriptBlock) [pscustomobject]@{ SID = 'S-1' } | ForEach-Object $ScriptBlock }
            function Remove-ADTFile { param([string[]]$Path, [string[]]$LiteralPath) Show 'Remove-ADTFile' ($Path + $LiteralPath) }
            function Copy-ADTFile { param([string[]]$Path, $Destination) Show 'Copy-ADTFile' $Path }
            function Block-ADTAppExecution { param([string[]]$Processes) Show 'Block' $Processes }
            function Start-ADTProcess { param($FilePath, [string[]]$ArgumentList, [int[]]$SuccessExitCodes, [string[]]$IgnoreExitCodes) Show 'Arguments' $ArgumentList; Show 'Codes' $SuccessExitCodes; Show 'Ignore' $IgnoreExitCodes }

            """ + string.Join('\n', scripts.Select(s => $"& {{ try {{\n{s}\n}} catch {{ \"failed: $_\" }} }}\n'----'"))).Invoke().Select(o => o?.ToString());
        return string.Join('\n', output).Split("----");
    }

    private static void ArriveUnchanged(List<string> commands)
    {
        var rebuilt = commands.Select(command =>
        {
            var project = Import(TestPaths.V4Template, command, TestVariables).Project;
            return string.Join('\n', project.Install.Pre.Concat(project.Install.Main).SelectMany(s => StepEmitter.Emit(s)));
        }).ToList();
        var expected = Received(commands.Select(c => TestVariables + "\n" + c));
        var actual = Received(rebuilt);
        Assert.Equal(commands.Count + 1, expected.Length);
        var changed = commands.Select((command, i) => (command, i)).Where(c => expected[c.i].Trim().Length == 0 || expected[c.i] != actual[c.i])
            .Select(c => $"{c.command}{expected[c.i]}became\n{rebuilt[c.i]}{actual[c.i]}").ToList();
        Assert.True(changed.Count == 0, string.Join("\n\n", changed));
    }

    [Fact]
    public void TheRegistryGetsTheSameValueFromTheRebuiltPackage()
    {
        string[] texts = ["\"$list\"", "@(\"$list\")", "@(\"$list\", $one)", "$list", "@($list)", "([string[]]$list)", "$one", "@($one, 'x')", "'a;b'", "\"a;b\"", "@('a;b', 'c')", "'x', 'y'", "@('x', 'y')", "@(Get-Items)", "([string[]]@(Get-Items))", "@('a'; Get-Items)",
            "@($list | Sort-Object)", "@()", "@('')", "''", "' a '", "\"x`ny\"", "@(\"$one;z\", 'b')", "\"$one z\"", "'plain'", "$cfg.Items", "@($cfg.Items)", "5", "([string[]]'a;b')"];
        string[] numbers = ["([byte[]](1, 10, 20))", "([byte[]](144, 18, 3, 10))", "([byte[]]@(0x01, 0x10))", "@(1, 10)", "1, 10", "10", "$bytes", "([byte[]]$bytes)", "([byte[]]@())", "([byte[]](Get-Codes))", "'10'", "([byte[]](1, 300))"];
        IEnumerable<(string Value, string Type)> cases = texts.Select(t => (t, "MultiString")).Concat(numbers.SelectMany(n => new[] { (n, "Binary"), (n, "None") }))
            .Concat(texts.Concat(numbers).SelectMany(v => new[] { (v, "String"), (v, "") })).Concat(new[] { "1", "0x10", "'5'", "-1", "0xFFFFFFFF" }.Select(v => (v, "DWord")));
        ArriveUnchanged(cases.Select(c => $"-Name 'Key' -Value {c.Value}{(c.Type.Length > 0 ? " -Type " + c.Type : string.Empty)}").SelectMany(arguments => new[]
        {
            "Set-ADTRegistryKey -LiteralPath 'HKLM:\\SOFTWARE\\Contoso' " + arguments,
            "Invoke-ADTAllUsersRegistryAction -ScriptBlock { Set-ADTRegistryKey -LiteralPath 'HKCU:\\Software\\Contoso' " + arguments + " -SID $_.SID }",
        }).ToList());
    }

    [Fact]
    public void ListsReachTheToolkitAsTheyWere()
    {
        string[] values = ["\"$list\"", "\"$($cfg.Items)\"", "@(\"$list\", 'x')", "@(\"$list\", $list)", "${env:ProgramFiles(x86)}", "$list", "@($list)", "$one", "@($one, 'x')", "'a', 'b'", "@('a, b', 'c d')", "@(Get-Items)", "@('a'; Get-Items)", "@($list + 'x')", "$cfg.Items", "\"$one\\x\"", "@('a;b')"];
        string[] commands = ["Remove-ADTFile -LiteralPath", "Remove-ADTFile -Path", "Copy-ADTFile -Destination 'C:\\x' -Path", "Block-ADTAppExecution -Processes", "Start-ADTProcess -FilePath 'a.exe' -ArgumentList", "Start-ADTProcess -FilePath 'a.exe' -IgnoreExitCodes"];
        string[] codes = ["$codes", "0, 3010", "@(Get-Codes)", "@(0; Get-Codes)", "5", "@($codes)", "@(0, $codes[0])"];
        ArriveUnchanged([.. commands.SelectMany(c => values.Select(v => $"{c} {v}")), .. codes.Select(c => $"Start-ADTProcess -FilePath 'a.exe' -SuccessExitCodes {c}")]);
    }

    [Fact]
    public void AToolkit3CommandDoesTheSameInAScriptStepAsInAStepOfItsOwn()
    {
        string[] commands =
        [
            "Remove-MSIApplications -Name $product", "Remove-MSIApplications -Name 'Contoso' -Exact", "Remove-MSIApplications -Name 'Contoso' -ContinueOnError $false",
            "Remove-File -Path $files", "Remove-File -Path 'C:\\a.txt' -ContinueOnError $false", "Copy-File -Path $files -Destination 'C:\\x'", "Copy-File -Path 'a' -Destination 'C:\\x' -UseRobocopy $false",
            "Copy-File -Path \"$dirFiles\\a.txt\" -Destination ${env:ProgramFiles(x86)}", "Remove-Folder -Path $folder", "New-Folder -Path $folder",
            "Execute-Process -Path 'a.exe' -Parameters $arguments -IgnoreExitCodes '1,2'", "Execute-Process -Path 'a.exe' -IgnoreExitCodes '*'", "Execute-Process -Path 'a.exe' -ContinueOnError $true", "Execute-Process -Path 'a.exe' -ExitOnProcessFailure $false",
            "Execute-MSI -Action 'Install' -Path 'a.msi' -Transform 'a.mst;b.mst' -AddParameters $arguments", "Execute-MSI -Action 'Repair' -Path 'a.msi' -RepairFromSource $true", "Execute-MSI -Action 'Install' -Path 'a.msi' -IgnoreExitCodes '1,2'",
            "Set-RegistryKey -Key 'HKLM\\SOFTWARE\\Contoso' -Name 'a' -Value $files -Type 'MultiString'", "Set-RegistryKey -Key 'HKLM\\SOFTWARE\\Contoso' -Name 'a' -Value 'b'", "Set-IniValue -FilePath 'C:\\x.ini' -Section 'a' -Key 'b' -Value 'c'",
            "Remove-FileFromUserProfiles -Path 'a' -ExcludeSystemProfiles $false", "Stop-ServiceAndDependencies -Name 'Contoso'", "Set-ItemPermission -Path 'C:\\x' -User 'Users' -Permission 'Modify' -Method 'Add'",
        ];
        const string top = "$product = $appName + ' x'\r\n$files = 'C:\\a.txt', 'C:\\b c.txt'\r\n$folder = Join-Path 'C:\\Contoso' 'x'\r\n$arguments = '/D={0}' -f 'x'\r\n$arguments += ' /S'";

        // Every toolkit command shows what it gets, and whether an error in it would end the deployment.
        const string stubs = """
            $adtSession = [pscustomobject]@{ AppName = 'Contoso'; DirFiles = 'C:\Files'; AppRebootExitCodes = @(3010) } | Add-Member -PassThru ScriptMethod GetExitCode { 0 } | Add-Member -PassThru ScriptMethod SetExitCode { }
            function Write-ADTLogEntry { }
            function Resolve-ADTErrorRecord { }
            foreach ($name in 'Uninstall-ADTApplication', 'Remove-ADTFile', 'Copy-ADTFile', 'Remove-ADTFolder', 'New-ADTFolder', 'Start-ADTProcess', 'Start-ADTMsiProcess', 'Set-ADTRegistryKey', 'Set-ADTIniValue', 'Remove-ADTFileFromUserProfiles', 'Stop-ADTServiceAndDependencies', 'Set-ADTItemPermission') {
                Set-Item "function:$name" {
                    $given = @{}; for ($i = 0; $i -lt $args.Count; $i++) {
                        if ("$($args[$i])" -notmatch '^-[A-Za-z]+:?$') { throw "$($args[$i]) has no name" }
                        $next = if ($i + 1 -lt $args.Count) { $args[$i + 1] }
                        $parameter = "$($args[$i])".Trim('-', ':')
                        $given[$parameter] = if ($i + 1 -lt $args.Count -and "$next" -notmatch '^-[A-Za-z]+:?$') { (@($next) | ForEach-Object { "<$_>" }) -join ''; $i++ } else { '<True>' } }
                    $carriesOn = $given['ErrorAction'] -eq '<SilentlyContinue>'; $given.Remove('ErrorAction')
                    $script:shown += "$($MyInvocation.MyCommand.Name) " + (($given.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ' ')
                    if (!$carriesOn) { throw 'stop' } }
            }

            """;
        string Shown(IEnumerable<Step> steps)
        {
            using var ps = PowerShell.Create(InitialSessionState.CreateDefault());
            return string.Join('\n', ps.AddScript(stubs + "$shown = @()\ntry {\n" + string.Join('\n', steps.SelectMany(s => StepEmitter.Emit(s))) + "\n$shown += 'went on' } catch { $shown += \"$_\" }\n$shown").Invoke().Select(o => o?.ToString()));
        }

        var changed = new List<string>();
        foreach (var command in commands)
        {
            var step = Import(TestPaths.V3Template, command, top).Project.Install;
            var script = Import(TestPaths.V3Template, "$null = 'something that is no step'\r\n" + command, top).Project.Install;
            Assert.NotEqual("custom", Assert.Single(step.Main).Type);
            Assert.Equal("custom", Assert.Single(script.Main).Type);
            var (one, other) = (Shown(step.Pre.Concat(step.Main)), Shown(script.Pre.Concat(script.Main)));
            if (one != other || !one.Contains("-ADT"))
            {
                changed.Add($"{command}\n  step:   {one}\n  script: {other}\n  {script.Main[0].Get("Script")}");
            }
        }

        Assert.True(changed.Count == 0, string.Join("\n\n", changed));

        // In the middle of something else, and when the script decides it.
        string Rewritten(string line) => Assert.Single(Import(TestPaths.V3Template, "$null = 'x'\r\n" + line, top).Project.Install.Main).Get("Script").Split('\n', 2)[1];
        Assert.Equal("$found = Get-ADTRegistryKey -LiteralPath 'HKLM\\SOFTWARE\\Contoso' -ErrorAction SilentlyContinue", Rewritten("$found = Get-RegistryKey -Key 'HKLM\\SOFTWARE\\Contoso'"));
        Assert.Equal("$found = Get-ADTRegistryKey -LiteralPath 'HKLM\\SOFTWARE\\Contoso' -EA 0", Rewritten("$found = Get-RegistryKey -Key 'HKLM\\SOFTWARE\\Contoso' -EA 0"));
        Assert.Equal("if ([version]($(try { Get-ADTFileVersion -File 'C:\\a.exe' -ErrorAction SilentlyContinue } catch { })) -lt '2.0') { 'old' }", Rewritten("if ([version](Get-FileVersion -File 'C:\\a.exe') -lt '2.0') { 'old' }"));
        Assert.StartsWith("try\n{\n    $old = Get-ADTIniValue -FilePath 'C:\\a.ini' -Section 'a' -Key 'b'\n}\ncatch\n{\n    $old = $null\n", Rewritten("$old = Get-IniValue -FilePath 'C:\\a.ini' -Section 'a' -Key 'b'"));
        Assert.Equal("$old = Get-ADTFileVersion -File 'C:\\a.exe'", Rewritten("$old = Get-FileVersion -File 'C:\\a.exe' -ContinueOnError $false"));
        Assert.Equal("foreach ($f in $files) { try { Remove-ADTFile -Path $f } catch { Write-ADTLogEntry -Message \"Remove-ADTFile failed and was skipped: $($_.Exception.Message)\" -Severity 2 } }", Rewritten("foreach ($f in $files) { Remove-File -Path $f }"));
        Assert.Equal("try\n{\n    " + StepEmitter.SaveExitCode + "\n    $r = Start-ADTProcess -FilePath 'a.exe' -PassThru -ErrorAction $(if ($go) { 'SilentlyContinue' } else { 'Stop' })\n}\ncatch\n{\n    if (!($go)) { throw }\n    $r = $null\n    " + StepEmitter.RestoreExitCode
            + "\n    Write-ADTLogEntry -Message \"Start-ADTProcess failed and was skipped: $($_.Exception.Message)\" -Severity 2\n}", Rewritten("$r = Execute-Process -Path 'a.exe' -PassThru -ContinueOnError $go"));
    }

    [Theory]
    [InlineData("$msiArgs = 'INSTALLDIR=\"' + $dir + '\"'")]
    [InlineData("$msiArgs = '/D={0}' -f $dir")]
    [InlineData("$msiArgs = '/S'\r\n$msiArgs += ' /D=C:\\x'")]
    [InlineData("$msiArgs = Join-Path $envProgramFiles 'Contoso'")]
    [InlineData("$msiArgs = $dir.TrimEnd('\\')")]
    [InlineData("$msiArgs = $appVersion")]
    [InlineData("$msiArgs = 'a', 'b c'")]
    public void AVariableInAStepIsNoReasonForAScript(string set)
    {
        var project = Import(TestPaths.V3Template, "Execute-MSI -Action Install -Path 'agent.msi' -AddParameters $msiArgs\r\nCopy-File -Path $msiArgs -Destination 'C:\\x'\r\nRemove-Folder -Path $msiArgs", "$dir = 'C:\\x'\r\n" + set).Project;
        Assert.Equal(["msi", "copy-file", "remove-folder"], project.Install.Main.Select(s => s.Type));
        Assert.All(project.Install.Main, s => Assert.Contains(" $msiArgs", string.Join("\n", StepEmitter.Emit(s, includeComment: false))));
        var again = ScriptImporter.ImportText(ScriptGenerator.Generate(project)).Project;
        Assert.Equal(project.Install.Main.Select(s => string.Join(";", s.Values)), again.Install.Main.Select(s => string.Join(";", s.Values)));
    }

    [Theory]
    [InlineData("$files", true)]
    [InlineData(" $script:files ", true)]
    [InlineData("${env:ProgramFiles(x86)}", true)]
    [InlineData("$($cfg.Items)", true)]
    [InlineData("$env:TEMP", true)]
    [InlineData("$files\\x", false)]
    [InlineData("$a $b", false)]
    [InlineData("$(1) $(2)", false)]
    [InlineData("$($a", false)]
    [InlineData("`$files", false)]
    [InlineData("$", false)]
    [InlineData("$5", false)]
    [InlineData("files", false)]
    [InlineData("", false)]
    public void OnlyAVariableOnItsOwnCanGoInWithoutQuotes(string text, bool isVariable)
    {
        Assert.Equal(isVariable, Ps.IsOnlyVariable(text));

        // Only when it had none in an imported script. What people type has always been put in quotes.
        var step = StepCatalog.Create("remove-file", new Dictionary<string, string> { ["Path"] = "$files" });
        Assert.Contains("-Path \"$files\"", string.Join('\n', StepEmitter.Emit(step)));
        step.Set(StepCatalog.BareVariables, "Path");
        Assert.Contains("-Path $files", string.Join('\n', StepEmitter.Emit(step)));
        Assert.Contains("-Value $bytes -Type Binary", string.Join('\n', StepEmitter.Emit(StepCatalog.Create("set-reg", new Dictionary<string, string> { ["LiteralPath"] = "HKLM:\\SOFTWARE\\Contoso", ["Name"] = "a", ["Value"] = "$bytes", ["Type"] = "Binary" }))).Replace("'", string.Empty));
        step.Set("Path", "$files\\a.txt");
        Assert.Contains("-Path \"$files\\a.txt\"", string.Join('\n', StepEmitter.Emit(step)));
    }

    [Fact]
    public void ProductCodesInAVariableDontStopTheBuild()
    {
        var project = Import(TestPaths.V4Template, "Uninstall-ADTApplication -ProductCode $codes -ApplicationType 'MSI'", "$codes = '{11111111-1111-1111-1111-111111111111}', '{22222222-2222-2222-2222-222222222222}'").Project;
        Assert.Contains("-ProductCode $codes", string.Join('\n', StepEmitter.Emit(Assert.Single(project.Install.Main))));
        Assert.DoesNotContain(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Message.Contains("product code"));
    }

    [Fact]
    public void WelcomeOptionsInVariablesAreReadOrPointedOut()
    {
        const string top = "[string]$closeApps = 'excel,winword=Microsoft Word'\r\n[int]$countdown = 300\r\n$defer = $true\r\n$times = Get-Times";
        var text = File.ReadAllText(TestPaths.V3Template);
        var start = text.IndexOf("Show-InstallationWelcome", StringComparison.Ordinal);
        text = text[..start] + "Show-InstallationWelcome -CloseApps $closeApps -CloseAppsCountdown $countdown -AllowDefer:$defer -DeferTimes $times" + text[text.IndexOfAny(['\r', '\n'], start)..];
        text = text.Insert(text.IndexOf("##* Do not modify section below", StringComparison.Ordinal), top + "\r\n");
        var result = ScriptImporter.ImportText(text);

        // The template closes one app itself when it uninstalls.
        Assert.Equal(["excel", "winword", "iexplore"], result.Project.Experience.ProcessesToClose.Select(p => p.Name));
        Assert.Equal((300, true, null), (result.Project.Experience.InstallWelcome.CloseProcessesCountdown, result.Project.Experience.InstallWelcome.AllowDefer, result.Project.Experience.InstallWelcome.DeferTimes));
        Assert.Contains("-DeferTimes (Install) couldn't be read from $times", Assert.Single(result.Messages, m => m.Message.Contains("welcome option")).Message);

        // Without a value of its own, the variable is no app.
        result = ScriptImporter.ImportText(text.Replace("[string]$closeApps = 'excel,winword=Microsoft Word'", "$closeApps = Get-Apps"));
        Assert.Equal(["iexplore"], result.Project.Experience.ProcessesToClose.Select(p => p.Name));
        Assert.Contains(result.Messages, m => m.Severity == IssueSeverity.Warning && m.Message.Contains("The apps to close couldn't be read from $closeApps"));
    }

    [Fact]
    public void WhatFillsAListOrTheEnvironmentAtTheTopComesAlong()
    {
        const string top = "$features = New-Object System.Collections.ArrayList\r\n[void]$features.Add('Core')\r\n$null = $features.Add('Help')\r\n$opts = @{ LANG = 'en' }\r\n$opts.Add('KEY', 'ABC')\r\n$other = $features.Count\r\n$env:SEE_MASK_NOZONECHECKS = 1";
        var pre = Import(TestPaths.V4Template, "Start-ADTProcess -FilePath 'a.exe' -ArgumentList \"/f=$($features -join ',') /key=$($opts.KEY)\"", top).Project.Install.Pre;
        Assert.Equal(top.Replace("\r\n", "\n").Replace("$other = $features.Count\n", string.Empty), Assert.Single(pre).Get("Script"));
    }

    [Theory]
    [InlineData("$cfg = . \"$PSScriptRoot\\Get-Config.ps1\"", "Get-Config.ps1")]
    [InlineData("$cfg = Get-Content (Join-Path $PSScriptRoot 'My Settings.json')", "My Settings.json")]
    [InlineData("$cfg = Get-Content $PSScriptRoot\\data\\a.txt -Raw", "data\\a.txt")]
    [InlineData("$cfg = Get-Content \"$PSScriptRoot\\SupportFiles\\a.txt\"", null)]
    [InlineData("$cfg = Get-Content -Path $PSScriptRoot\\a.txt,$env:TEMP\\b.txt", "a.txt")]
    [InlineData("$cfg = 1; Set-Content -Path 'C:\\x.ini' -Value (Get-Content -Path \"$PSScriptRoot\\x.ini\" -Raw)", "x.ini", true)]
    [InlineData("$cfg = 1; Set-Content -Path (Join-Path $PSScriptRoot 'state.txt') -Value 'x'", null, true)]
    [InlineData("$cfg = 1; Start-Transcript -Path \"$PSScriptRoot\\install.log\"", null, true)]
    [InlineData("if ($true) { $cfg = 1; Set-Content -Path \"$PSScriptRoot\\state.txt\" -Value 'x' }", null)]
    public void AFileThatIsNotImportedIsPointedOut(string set, string? file, bool isStep = false)
    {
        var messages = (isStep ? Import(TestPaths.V4Template, set) : Import(TestPaths.V4Template, "Start-ADTProcess -FilePath 'a.exe' -ArgumentList \"$cfg\"", set)).Messages.Where(m => m.Message.Contains("the package's own folder")).ToList();
        if (file is null)
        {
            Assert.Empty(messages);
        }
        else
        {
            Assert.Contains($"uses {file} from", Assert.Single(messages).Message);
        }
    }

    [Fact]
    public void AFileInAFieldIsNamedWhole()
    {
        string Message(string command) => Assert.Single(Import(TestPaths.V4Template, command).Messages, m => m.Message.Contains("the package's own folder")).Message;
        Assert.Contains("uses Contoso Agent\\setup.exe from", Message("Start-ADTProcess -FilePath \"$PSScriptRoot\\Contoso Agent\\setup.exe\""));
        Assert.Contains("uses fix.cmd from", Message("Start-ADTProcess -FilePath 'cmd.exe' -ArgumentList \"$PSScriptRoot\\fix.cmd /quiet\""));
    }

    [Fact]
    public void AnIniValueThatIsEmptyOrPaddedStaysAsItIs()
    {
        foreach (var value in new[] { "''", "' c '" })
        {
            Assert.Contains($"-Value {value}", Assert.Single(Import(TestPaths.V4Template, $"Set-ADTIniValue -FilePath 'C:\\x.ini' -Section 'a' -Key 'b' -Value {value}").Project.Install.Main).Get("Script"));
        }
    }

    [Fact]
    public void NothingFromTheTopIsLeftBehindWithoutAWord()
    {
        // $suffix is only needed for something that's needed itself.
        var result = Import(TestPaths.V3Template, "Execute-Process -Path $installer", "If ([Environment]::Is64BitOperatingSystem) { $appArch = 'x64'; $suffix = 'x64' } Else { $suffix = 'x86' }\r\n$installer = \"Contoso_$suffix.exe\"");
        Assert.Contains(result.Messages, m => m.Severity == IssueSeverity.Warning && m.Message.Contains("The script sets $suffix together with the app's details"));

        // The name of the app is only read here.
        Assert.Equal("$paths = @{}\n$paths[$adtSession.AppName] = 'C:\\x'", Import(TestPaths.V4Template, "Start-ADTProcess -FilePath \"$($paths.Values)\"", "$paths = @{}\r\n$paths[$adtSession.AppName] = 'C:\\x'").Project.Install.Pre[0].Get("Script"));

        const string settings = "if (Test-Path \"$PSScriptRoot\\Settings.ps1\") { . \"$PSScriptRoot\\Settings.ps1\" } else { $LicenceKey = 'ABC-123' }";
        Assert.Equal(settings, Import(TestPaths.V4Template, "Set-Content 'C:\\licence.txt' $LicenceKey", settings).Project.Install.Pre[0].Get("Script"));
        Assert.Contains(Import(TestPaths.V4Template, "Invoke-Contoso", ". \"$PSScriptRoot\\Settings.ps1\"").Messages, m => m.Severity == IssueSeverity.Warning && m.Message.Contains("runs another script at its top"));

        // A script without anything of its own has nothing to say about its top.
        Assert.DoesNotContain(new[] { TestPaths.V3Template, TestPaths.V4Template }.SelectMany(t => Import(t, "Write-Host 'x'").Messages), m => m.Message.Contains("its top"));

        // What's made from $script:Key needs it before.
        Assert.Equal("$Key = 'ABC'\n$script:Key = $Key\n$line = \"k-$script:Key\"", Import(TestPaths.V4Template, "Start-ADTProcess -FilePath 'a.exe' -ArgumentList \"$line\"", "$Key = 'ABC'\r\n$line = \"k-$script:Key\"").Project.Install.Pre[0].Get("Script"));

        var apps = ScriptImporter.ImportText(File.ReadAllText(TestPaths.V4Template).Replace("AppProcessesToClose = @()", "AppProcessesToClose = @('excel'; Get-Content 'C:\\apps.txt')"));
        Assert.Equal("excel", Assert.Single(apps.Project.Experience.ProcessesToClose).Name);
        Assert.Contains(apps.Messages, m => m.Severity == IssueSeverity.Warning && m.Message.Contains("The apps to close couldn't be read"));
    }

    [Fact]
    public void WordsThatAreHiddenFromTheParserComeBack()
    {
        // The parser never sees "using" and "configuration", because it would look up modules for them.
        var result = Import(TestPaths.V4Template, "# Before using this configuration\nStart-ADTProcess -FilePath 'setup.exe' -ArgumentList '/configure configuration.xml'\nWrite-ADTLogEntry -Message \"Copying $configuration using robocopy\"",
            "$configuration = \"$PSScriptRoot\\configuration.xml\"");
        var steps = result.Project.Install.Main;
        Assert.Equal("/configure configuration.xml", steps[0].Get("ArgumentList"));
        Assert.Contains("Before using this configuration", steps[0].Note);
        Assert.Equal("Copying $configuration using robocopy", steps[1].Get("Message"));
        Assert.Equal("$configuration = \"$PSScriptRoot\\configuration.xml\"", result.Project.Install.Pre[0].Get("Script"));
        Assert.Equal("Save the configuration before using it", Psd1Reader.GetString(Psd1Reader.Read("@{ A = @{ configuration = 'Save the configuration before using it' } }"), "A.configuration"));

        var project = new PackageProject();
        project.Install.Main.Add(StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = "a.exe", ["ArgumentList"] = "$configuration" }));
        Assert.Contains(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Message.Contains("nothing sets $configuration,"));
    }

    [Theory]
    [InlineData(". \"$($adtSession.DirSupportFiles)\\settings.ps1\"")]
    [InlineData("Set-Variable -Scope Script LicenceKey 'x'")]
    [InlineData("Get-Secret -ov LicenceKey")]
    [InlineData("New-Variable LicenceKey -Value 'x'")]
    public void AVariableThatAScriptSetsInAnotherWayIsFine(string script)
    {
        var project = ProjectFactory.CreateEmpty();
        project.Install.Pre.Add(new Step("custom", new Dictionary<string, string> { ["Script"] = script }));
        project.Install.Main.Add(StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = "a.exe", ["ArgumentList"] = "/key=$LicenceKey" }));
        Assert.DoesNotContain(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Message.Contains("nothing sets"));
    }

    [Fact]
    public void AVariableNothingSetsIsPointedOut()
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Agent";
        var setup = StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = "setup.exe", ["ArgumentList"] = "/S PASSWORD=Pa$Word1" });
        project.Install.Main.Add(setup);
        string? Warning() => ProjectValidator.Validate(project, checkFilesOnDisk: false).SingleOrDefault(i => i.Message.Contains("nothing sets"))?.Message;

        Assert.Contains("nothing sets $Word1, so it will be empty", Warning());

        // As the message says, a backtick makes it text.
        setup.Set("ArgumentList", "/S PASSWORD=Pa`$Word1");
        Assert.Null(Warning());
        Assert.Contains("'/S PASSWORD=Pa$Word1'", string.Join("\n", StepEmitter.Emit(setup)));

        setup.Set("ArgumentList", "/S PASSWORD=Pa$Word1");
        project.Install.Pre.Add(new Step("custom", new Dictionary<string, string> { ["Script"] = "Get-Secret -OutVariable Word1" }));
        Assert.Null(Warning());
    }

    [Theory]
    [InlineData("$envProgramFiles\\Contoso $env:TEMP ${env:ProgramFiles(x86)}")]
    [InlineData("$($adtSession.DirFiles)\\x $DeploymentType $RunAsActiveUser")]
    [InlineData("$(Get-ChildItem | ForEach-Object { $_.Name }) $PSScriptRoot $true")]
    public void VariablesTheToolkitOrPowerShellSetsAreFine(string argument)
    {
        var project = ProjectFactory.CreateEmpty();
        project.Install.Main.Add(StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = "setup.exe", ["ArgumentList"] = argument }));
        Assert.DoesNotContain(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Message.Contains("nothing sets"));
    }

    [Fact]
    public void NoStepUsesAVariableOfItsOwnThatIsPointedOut()
    {
        // Every kind of step, with a toolkit variable in every field that takes text.
        foreach (var definition in StepCatalog.All.Where(d => d.Id != "custom"))
        {
            var step = StepCatalog.Create(definition.Id);
            foreach (var field in definition.Fields.Where(f => f.Kind is FieldKind.Text or FieldKind.MultiLine or FieldKind.List or FieldKind.Path or FieldKind.RegistryPath))
            {
                step.Set(field.Name, "$envProgramData\\Contoso");
            }

            var project = new PackageProject();
            project.Install.Main.Add(step);
            Assert.DoesNotContain(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Message.Contains("nothing sets"));
        }
    }

    // ------------------------------------------------------------------ files

    [Fact]
    public void AScriptSavedInThePcsCodePageKeepsItsAccents()
    {
        using var folder = TestPaths.Temp();
        var text = File.ReadAllText(TestPaths.V3Template).Replace("[String]$appVendor = ''", "[String]$appVendor = 'Société Générale'")
            .Replace(Marker, "Execute-Process -Path 'Prüfgerät-Setup.exe' -Parameters '/S'");
        Assert.Contains("Société", text);
        foreach (var encoding in new Encoding[] { CodePagesEncodingProvider.Instance.GetEncoding(1252)!, new UTF8Encoding(false), new UTF8Encoding(true), Encoding.Unicode })
        {
            var path = Path.Combine(folder, "Deploy-Application.ps1");
            File.WriteAllText(path, text, encoding);
            if (encoding.CodePage == 1252 && TextFiles.Ansi.CodePage != 1252)
            {
                continue;
            }

            var project = ScriptImporter.ImportFile(path).Project;
            Assert.Equal("Société Générale", project.App.Vendor);
            Assert.Equal("Prüfgerät-Setup.exe", Assert.Single(project.Install.Main).Get("FilePath"));
        }
    }

    [Fact]
    public void AnImportNeverLooksForModulesOnTheNetwork()
    {
        // 192.0.2.1 is an address for examples, where nothing answers. Looking there takes more than 20 seconds.
        var text = "using module \\\\192.0.2.1\\share\\Contoso.psd1\r\n" + File.ReadAllText(TestPaths.V4Template);
        var watch = Stopwatch.StartNew();

        Assert.True(ScriptImporter.ImportText(text).Success);
        Assert.Empty(Psd1Reader.Read("using module \\\\192.0.2.1\\share\\Contoso.psd1"));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"The import took {watch.Elapsed}.");
    }

    // ------------------------------------------------------------------ registry exports

    /// <summary>What Windows exports for values that are empty, have no type or hold line breaks.</summary>
    private const string Export = "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_LOCAL_MACHINE\\SOFTWARE\\Contoso]\r\n"
        + "\"EmptyMulti\"=hex(7):00,00\r\n\"OneMulti\"=hex(7):61,00,00,00,00,00,00,00\r\n\"EmptyBinary\"=hex:\r\n\"None\"=hex(0):\r\n\"Empty\"=\"\"\r\n"
        + "\"Lines\"=\"a \r\n\\\"b\\\" \\\\\r\n\"\r\n\"After\"=\"x\"\r\n\"NoBytes\"=hex(2):\r\n\"Servers\"=hex(7):61,00,00,00,62,00,00,00,00,00\r\n";

    [Fact]
    public void ValuesThatAreEmptyHaveNoTypeOrHoldLineBreaksAreImported()
    {
        var entries = RegistryImport.Parse(Export);

        Assert.Equal(
            [("EmptyMulti", "MultiString", ""), ("OneMulti", "MultiString", "a\n"), ("EmptyBinary", "Binary", ""), ("None", "None", ""), ("Empty", "String", ""), ("Lines", "String", "a \n\"b\" \\\n"), ("After", "String", "x"), ("NoBytes", "ExpandString", ""), ("Servers", "MultiString", "a\nb")],
            entries.Select(e => (e.Name, e.Type, e.Value)));
        var script = string.Join("\n", entries.SelectMany(e => StepEmitter.Emit(e.ToStep(allUsers: false))));
        Assert.Empty(ScriptAnalyzer.Analyze(script));
        Assert.Contains("-Name 'EmptyMulti' -Value ([string[]]@()) -Type MultiString", script);
        Assert.Contains("-Name 'None' -Value ([byte[]]@()) -Type None", script);

        // Without the outer brackets, PowerShell takes the list for another argument.
        Assert.Contains("-Name 'Servers' -Value ([string[]]@('a', 'b')) -Type MultiString", script);
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Agent";
        project.Install.Main.Add(entries[^1].ToStep(allUsers: false));
        Assert.Equal(("set-reg", "a\nb"), Assert.Single(ScriptImporter.ImportText(ScriptGenerator.Generate(project)).Project.Install.Main) is var again ? (again.Type, again.Get("Value")) : default);
        Assert.Contains("-Name 'Lines' -Value \"a `n`\"b`\" \\`n\" -Type String", script);
    }

    [Fact]
    public void AnOlderExportIsReadInThePcsCodePage()
    {
        using var folder = TestPaths.Temp();
        var path = Path.Combine(folder, "older.reg");
        var letter = TextFiles.Ansi.GetString([0xE4]);
        File.WriteAllBytes(path, [.. "REGEDIT4\r\n\r\n[HKEY_LOCAL_MACHINE\\SOFTWARE\\Contoso]\r\n\"Name\"=\"Ger"u8, 0xE4, .. "t\"\r\n\"Path\"=hex(2):25,54,45,4d,50,25,5c,e4,00\r\n\"List\"=hex(7):61,00,62,00,00\r\n"u8]);

        Assert.Equal([("Name", $"Ger{letter}t"), ("Path", $"%TEMP%\\{letter}"), ("List", "a\nb")], RegistryImport.Read(path).Select(e => (e.Name, e.Value)));
    }

    [Theory]
    [InlineData("\"Name\"=\"never closed")]
    [InlineData("\"Name\"=hex(7):61,00")]
    [InlineData("\"Name\"=hex(2):61")]
    public void AValueThatIsCutOffIsStillRefused(string value) =>
        Assert.StartsWith("Line 4", Assert.Throws<FormatException>(() => RegistryImport.Parse("Windows Registry Editor Version 5.00\r\n\r\n[HKEY_LOCAL_MACHINE\\SOFTWARE\\Contoso]\r\n" + value)).Message);
}
