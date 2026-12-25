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

    [Fact]
    public void NoFieldOfAnyStepComesBackWithAHiddenWord()
    {
        foreach (var definition in StepCatalog.All)
        {
            var step = StepCatalog.Create(definition.Id);
            foreach (var field in definition.Fields.Where(f => f.Kind is FieldKind.Text or FieldKind.MultiLine or FieldKind.List or FieldKind.Path or FieldKind.RegistryPath))
            {
                step.Set(field.Name, "C:\\Contoso\\configuration using $configuration.xml");
            }

            step.Note = "Before using this configuration";
            var project = ProjectFactory.CreateEmpty();
            project.App.Name = "Contoso configuration";
            project.App.Vendor = "Using Ltd";
            project.Install.Main.Add(step);
            var result = ScriptImporter.ImportText(ScriptGenerator.Generate(project));

            Assert.Equal("Contoso configuration", result.Project.App.Name);
            Assert.Equal("Using Ltd", result.Project.App.Vendor);
            var texts = result.Project.AllSteps().SelectMany(s => s.Step.Values.Values.Append(s.Step.Note).Append(s.Step.Condition.Value).Append(s.Step.Condition.Value2))
                .Concat(result.Messages.Select(m => m.Message)).ToList();
            Assert.DoesNotContain(texts, t => t.Contains("usin_", StringComparison.OrdinalIgnoreCase) || t.Contains("configuratio_", StringComparison.OrdinalIgnoreCase));
        }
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
