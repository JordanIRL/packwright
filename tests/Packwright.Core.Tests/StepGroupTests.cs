using System.Management.Automation.Language;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public sealed class StepGroupTests
{
    internal static Step Make(string type, params (string Key, string Value)[] values)
    {
        var step = StepCatalog.Create(type);
        foreach (var (key, value) in values)
        {
            step.Set(key, value);
        }

        return step;
    }

    /// <summary>Steps of different kinds that use everything a step can hold.</summary>
    internal static StepGroup Mixed()
    {
        var registry = RegistryImport.Parse("Windows Registry Editor Version 5.00\n\n[HKEY_LOCAL_MACHINE\\Software\\Contoso]\n\"Path\"=\"$(throw 1);B\"\n").Single().ToStep(allUsers: false);
        var folder = Make("remove-folder", ("Path", @"$envProgramData\Contoso\Old"));
        folder.Condition = new StepCondition { Kind = ConditionKind.RegistryValueExists, Value = @"HKLM\SOFTWARE\Contoso", Value2 = "Version", Negate = true };
        folder.RetryCount = 3;
        folder.RetryDelaySeconds = 45;
        folder.ContinueOnError = true;
        folder.Note = "Left by version 1\nÜnïcode";
        var script = Make("custom", ("Script", "if ($true) {\n    Write-ADTLogEntry -Message 'Café'\n}"));
        script.Enabled = false;
        return new StepGroup { Name = "Tidy up", Steps = [registry, folder, script] };
    }

    private static string Text(IEnumerable<Step> steps)
    {
        var project = new PackageProject();
        foreach (var step in steps)
        {
            var copy = step.Clone();
            copy.Id = Guid.Empty;
            project.Install.Post.Add(copy);
        }

        return ProjectSerializer.Serialize(project);
    }

    private static IReadOnlyList<IReadOnlyList<StepProblem>> Check(PackageProject project, params Step[] steps) =>
        StepGroupCheck.Problems(project, DeploymentType.Install, Phase.Post, 0, steps, [], p => ProjectValidator.Validate(p, checkGeneratedScript: false));

    [Fact]
    public void AGroupKeepsEverythingAboutItsStepsAndGivesEachCopyItsOwnId()
    {
        var group = Mixed();
        var format = new StepGroupFormat();
        var read = format.Deserialize(format.Serialize(group));
        Assert.Equal(Text(group.Steps), Text(read.Steps));
        Assert.True(read.Steps[0].GetBool("LiteralData"));
        Assert.Contains("'$(throw 1);B'", StepEffects.Script(read.Steps[0]));

        var copies = read.CreateCopies().Concat(read.CreateCopies()).ToList();
        Assert.Equal(6, copies.Concat(read.Steps).Select(s => s.Id).Distinct().Count() - read.Steps.Count);
        copies[0].Set("Value", "Changed");
        copies[1].Condition.Value = "Changed";
        Assert.Equal(Text(group.Steps), Text(read.Steps));
        Assert.Equal(Text(group.Steps), Text(copies.Skip(3)));
        Assert.Equal("Set registry value, Delete folder, Custom PowerShell", read.Summary);
        Assert.True(read.Matches("registry tidy") && !read.Matches("firewall"));
    }

    [Theory]
    [InlineData("{}", "no steps")]
    [InlineData("""{ "steps": [] }""", "no steps")]
    [InlineData("""{ "steps": "all" }""", "no steps")]
    [InlineData("""{ "steps": [ { "type": "log" }, 7 ] }""", "Step 2 isn't a step")]
    [InlineData("""{ "steps": [ { "type": "" } ] }""", "Step 1 has no type")]
    [InlineData("""{ "steps": [ { "type": "log", "enabled": "yes" } ] }""", "\"enabled\"")]
    [InlineData("""{ "steps": [ { "type": "log", "retryCount": 1.5 } ] }""", "\"retryCount\"")]
    [InlineData("""{ "steps": [ { "type": "log", "values": [] } ] }""", "settings that aren't valid")]
    [InlineData("""{ "steps": [ { "type": "log", "values": { "Message": { "a": 1 } } } ] }""", "isn't text")]
    [InlineData("""{ "steps": [ { "type": "log", "values": { "Message": "a", "message": "b" } } ] }""", "twice")]
    [InlineData("""{ "steps": [ { "type": "log", "condition": { "kind": "99" } } ] }""", "condition")]
    [InlineData("""{ "steps": [ { "type": "log", "condition": { "kind": "fullMoon" } } ] }""", "fullMoon")]
    public void DamagedGroupsAreRefusedAsAWhole(string body, string reason)
    {
        var json = """{ "format": "packwright-steps", "schemaVersion": 1, "name": "Bad" """ + (body == "{}" ? body[1..] : "," + body[1..]);
        Assert.Contains(reason, Assert.Throws<FormatException>(() => new StepGroupFormat().Deserialize(json)).Message);
    }

    [Fact]
    public void ATemplateFileIsNotAStepGroup() =>
        Assert.Throws<FormatException>(() => new StepGroupFormat().Deserialize("""{ "format": "packwright-template", "schemaVersion": 1, "name": "x", "steps": [ { "type": "log" } ] }"""));

    /// <summary>Text from a file must stay text. Only code fields, expression conditions and $(…) are PowerShell, and those are pointed out.</summary>
    [Fact]
    public void NoOrdinaryValueInAnyStepCanBecomeACommand()
    {
        string[] hostile = ["x; Invoke-Injected", "x'; Invoke-Injected; '", "x\"; Invoke-Injected; \"", "x)\nInvoke-Injected\n(", "x\rInvoke-Injected", "x}; Invoke-Injected; {", "x’; Invoke-Injected; ‘", "x #>\nInvoke-Injected\n<#", "@(Invoke-Injected)", "(Invoke-Injected)"];
        var escaped = new List<string>();
        foreach (var definition in StepCatalog.All)
        {
            var plain = definition.Fields.Where(f => f.Kind != FieldKind.Code).ToList();
            foreach (var text in hostile)
            {
                // Each field in turn, so one that's refused can't hide another. Some are only written beside others, so
                // try them with the rest filled in too.
                foreach (var field in plain)
                {
                    foreach (var others in new[] { plain.Where(f => f.Required), plain.Where(f => f.Kind is not (FieldKind.Switch or FieldKind.Choice)) })
                    {
                        var step = StepCatalog.Create(definition.Id);
                        foreach (var other in others.Where(f => !step.Has(f.Name)))
                        {
                            step.Set(other.Name, "value");
                        }

                        step.Set(field.Name, text);
                        Look(step, $"{definition.Id}.{field.Name}: {text}");
                    }
                }

                var guarded = StepCatalog.Create(definition.Id);
                guarded.Note = text;
                guarded.Condition = new StepCondition { Kind = ConditionKind.RegistryValueExists, Value = text, Value2 = text };
                Look(guarded, $"{definition.Id} note and condition: {text}");
            }
        }

        Assert.Empty(escaped);

        void Look(Step step, string what)
        {
            var ast = Parser.ParseInput(StepEffects.Script(step), out _, out _);
            if (ast.FindAll(a => a is CommandAst c && c.GetCommandName() == "Invoke-Injected", searchNestedScriptBlocks: true).Any())
            {
                escaped.Add(what.ReplaceLineEndings("\\n"));
            }
        }
    }

    [Fact]
    public void StepsThatDeleteStopOrRestartSaySo()
    {
        string[] always = ["remove-file", "remove-folder", "remove-from-profiles", "remove-leftovers", "remove-cache", "remove-reg", "remove-reg-allusers", "uninstall-app", "msix-remove",
            "firewall-remove", "stop-service", "remove-env", "ini-remove", "ini-remove-section", "remove-font", "remove-desktop-shortcut", "unregister-dll", "edge-extension-remove",
            "block-apps", "restart-prompt", "reset-defer"];
        Assert.All(always, id => Assert.NotNull(StepEffects.Destructive(StepCatalog.Create(id))));

        // Any step added later with a name like these needs an answer too.
        Assert.All(StepCatalog.All.Where(d => d.Id.Contains("remove") || d.Id.Contains("uninstall") || d.Id.StartsWith("stop")), d => Assert.Contains(d.Id, always));
        Assert.Null(StepEffects.Destructive(Make("msi", ("Action", "Install"))));
        Assert.Equal("Uninstalls software", StepEffects.Destructive(Make("msi", ("Action", "Uninstall"))));
        Assert.Equal("Takes permissions away", StepEffects.Destructive(Make("permissions", ("PermissionType", "Deny"))));
        Assert.Equal("Takes permissions away", StepEffects.Destructive(Make("permissions", ("Method", "ResetAccessRule"))));
        Assert.Equal("Takes permissions away", StepEffects.Destructive(Make("permissions", ("Method", "SetAccessRule"))));
        Assert.Equal("Deletes files", StepEffects.Destructive(Make("copy-file", ("RobocopyAdditionalParams", "/E /mir"))));
        Assert.Null(StepEffects.Destructive(Make("copy-file", ("RobocopyParams", "/E"))));
        Assert.True(StepEffects.NeedsAdministrator(Make("remove-leftovers", ("Services", "Agent"))));
        Assert.True(StepEffects.NeedsAdministrator(Make("remove-leftovers", ("EmptyKeys", @"HKLM:\SOFTWARE\Contoso"))));
        Assert.False(StepEffects.NeedsAdministrator(Make("remove-leftovers", ("RegistryKeys", @"HKCU:\SOFTWARE\Contoso"))));
        Assert.Null(StepEffects.Destructive(Make("permissions")));
        Assert.Equal("Blocks network traffic", StepEffects.Destructive(Make("firewall-set", ("Action", "Block"))));
        Assert.Equal("Deletes the original files", StepEffects.Destructive(Make("zip-files", ("RemoveSourceAfterArchiving", "true"))));
    }

    [Fact]
    public void StepsThatHoldPowerShellSaySo()
    {
        Assert.True(StepEffects.RunsPowerShell(Make("custom", ("Script", "Get-Date"))));
        Assert.True(StepEffects.RunsPowerShell(Make("log", ("Message", "Now $(Get-Date)"))));
        Assert.True(StepEffects.RunsPowerShell(Make("uninstall-app", ("FilterScript", "$_.Publisher -eq 'Contoso'"))));
        var guarded = Make("log", ("Message", "Hello"));
        guarded.Condition.Kind = ConditionKind.Expression;
        Assert.True(StepEffects.RunsPowerShell(guarded));
        Assert.False(StepEffects.RunsPowerShell(Make("copy-file", ("Path", @"$($adtSession.DirSupportFiles)\a.ini"), ("Destination", "$envProgramData"))));

        // Imported registry data is written as it is, so an expression in it never runs. The flag means nothing elsewhere.
        Assert.False(StepEffects.RunsPowerShell(Mixed().Steps[0]));
        Assert.True(StepEffects.RunsPowerShell(Make("copy-file", ("LiteralData", "true"), ("Path", "$(calc.exe)"))));
        Assert.True(StepEffects.RunsPowerShell(Make("set-reg", ("LiteralData", "true"), ("sid", "$(calc.exe)"))));
    }

    [Fact]
    public void ChecksAndPreviewsNeverRunASteporChangeTheProject()
    {
        using var work = TestPaths.Temp();
        var trace = Path.Combine(work, "ran.txt");
        var script = Make("custom", ("Script", $"Set-Content -LiteralPath '{trace}' -Value 1"));
        script.Condition = new StepCondition { Kind = ConditionKind.Expression, Value = $"Set-Content -LiteralPath '{trace}' -Value 2" };
        var log = Make("log", ("Message", $"$(Set-Content -LiteralPath '{trace}' -Value 3)"));
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var before = ProjectSerializer.Serialize(project);
        var group = new StepGroupFormat().Deserialize(new StepGroupFormat().Serialize(new StepGroup { Name = "Trap", Steps = [script, log] }));
        Check(project, [.. group.Steps]);
        Assert.All(group.Steps, s => Assert.Contains("Set-Content", StepEffects.Script(s)));
        Assert.False(File.Exists(trace));
        Assert.Equal(before, ProjectSerializer.Serialize(project));
    }

    [Fact]
    public void StepsThatCannotWorkInAPackageAreBlocked()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        string? Why(Step step, string toolkit = "4.1.8", DeploymentType type = DeploymentType.Install) => StepGroupCheck.Blocker(project, type, step, toolkit)?.Message;
        Assert.Contains("doesn't know the step \"teleport\"", Why(new Step("teleport")));
        Assert.Contains("Needs PSAppDeployToolkit 4.2", Why(Make("add-font")));
        Assert.Null(Why(Make("add-font"), "4.2.0"));
        Assert.Null(Why(Make("firewall-set")));
        project.Intune.InstallExperience = "user";
        Assert.Contains("signed-in user", Why(Make("firewall-set")));

        project = ProjectFactory.CreateForRemoval();
        Assert.Null(Why(Make("uninstall-app"), type: DeploymentType.Uninstall));
        Assert.Null(Why(Make("msi", ("Action", "Uninstall")), type: DeploymentType.Uninstall));
        Assert.Contains("only uninstall", Why(Make("msi"), type: DeploymentType.Uninstall));
        Assert.Contains("only uninstall", Why(Make("custom"), type: DeploymentType.Uninstall));
    }

    [Theory]
    [InlineData("exe", "FilePath", "other.exe", "other.exe", "FilePath")]
    [InlineData("exe", "FilePath", "x64/other.exe", @"x64\other.exe", "FilePath")]
    [InlineData("msi", "Transforms", "corp.mst", "corp.mst", null)]
    [InlineData("copy-file", "Path", @"$($adtSession.DirSupportFiles)\settings.ini", "settings.ini", null)]
    [InlineData("exe", "ArgumentList", "/s /f1\"$($adtSession.DirSupportFiles)\\setup.iss\" /v", "setup.iss", null)]
    [InlineData("exe", "ArgumentList", @"/config $($adtSession.DirFiles)\cfg\a.xml /quiet", @"cfg\a.xml", null)]
    [InlineData("custom", "Script", "Copy-Item \"$($adtSession.DirFiles)\\tool.exe\" $envTemp", "tool.exe", null)]
    [InlineData("copy-file", "Path", @"$($adtSession.DirFiles)\Contoso - Jo's settings (x64).xml", "Contoso - Jo's settings (x64).xml", null)]
    [InlineData("exe", "ArgumentList", @"TRANSFORMS=$($adtSession.DirFiles)\a.mst PROP=1", "a.mst", null)]
    [InlineData("custom", "Script", @"Copy-Item ($adtSession.DirSupportFiles\Templates) C:\x", "Templates", null)]
    [InlineData("msu", "Directory", @"$($adtSession.DirFiles)\Updates", "Updates", null)]
    [InlineData("mount-wim", "Path", @"$($adtSession.DirFiles)\Mounted", null, null)]
    [InlineData("new-mst", "NewTransformPath", @"$($adtSession.DirFiles)\custom.mst", null, null)]
    [InlineData("exe", "FilePath", @"$envProgramFiles\Contoso\a.exe", null, null)]
    [InlineData("exe", "FilePath", @"C:\Tools\a.exe", null, null)]
    [InlineData("copy-file", "Path", @"$($adtSession.DirFiles)\*", null, null)]
    [InlineData("exe", "ArgumentList", "\"$($adtSession.DirFiles)\\ContosoAgent-2.4.1-x64.msi\" /q", null, null)]
    public void FilesAStepNeedsAreFoundWhereverTheyAreNamed(string type, string field, string value, string? missing, string? canChange)
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var step = Make(type, (type == "mount-wim" ? "ImagePath" : type == "new-mst" ? "MsiPath" : "FilePath", "ContosoAgent-2.4.1-x64.msi"), (field, value));
        var file = StepGroupCheck.Files(project, step).SingleOrDefault()?.File;
        Assert.Equal(missing, file?.Path);
        Assert.Equal(canChange, file?.Field);
        if (file is not null)
        {
            project.Files.Add(new PackageFile { SourcePath = Path.Combine(@"C:\Source", file.Name), Folder = file.Folder, SubFolder = Path.GetDirectoryName(file.Path)! });
            Assert.Empty(StepGroupCheck.Files(project, step));
        }
    }

    [Fact]
    public void WhatOtherStepsMakeAndWhatSitsBesideTheMsiIsNotMissing()
    {
        var project = ProjectFactory.CreateEmpty();
        project.Files.Add(new PackageFile { SourcePath = @"C:\Source\app.wim" });
        project.Files.Add(new PackageFile { SourcePath = @"C:\Source\app.msi", SubFolder = "x64" });
        project.Files.Add(new PackageFile { SourcePath = @"C:\Source\corp.mst", SubFolder = "x64" });
        var mounted = Check(
            project,
            Make("mount-wim", ("ImagePath", "app.wim"), ("Path", @"$($adtSession.DirFiles)\Mounted")),
            Make("exe", ("FilePath", @"$($adtSession.DirFiles)\Mounted\setup.exe")),
            Make("dismount-wim", ("Path", @"$($adtSession.DirFiles)\Mounted")),
            Make("msi", ("FilePath", @"x64\app.msi"), ("Transforms", "corp.mst")));
        Assert.All(mounted, p => Assert.Empty(p));
        Assert.Equal(@"x64\other.mst", Assert.Single(Check(project, Make("msi", ("FilePath", @"x64\app.msi"), ("Transforms", "other.mst")))[0]).File!.Path);
        Assert.Equal(@"Mounted\setup.exe", Assert.Single(Check(project, Make("exe", ("FilePath", @"$($adtSession.DirFiles)\Mounted\setup.exe")))[0]).File!.Path);
    }

    [Fact]
    public void AVeryDeepExpressionInAFileCannotHangTheApp()
    {
        var deep = Make("log", ("Message", string.Concat(Enumerable.Repeat("$(", 10_000)) + "1" + new string(')', 10_000)));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.NotEmpty(StepEffects.Script(deep));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"It took {clock.Elapsed}.");
    }

    [Fact]
    public void AnImportedVariableForTheRegistryTypeStillWorks() =>
        Assert.Contains("-Type \"$kind\"", StepEffects.Script(Make("set-reg", ("LiteralPath", @"HKLM:\SOFTWARE\Contoso"), ("Name", "A"), ("Value", "1"), ("Type", "$kind"))).ReplaceLineEndings(" ").Replace("Type = ", "-Type ", StringComparison.Ordinal));

    [Fact]
    public void AGroupTooBigToReadAgainIsNotSavedOverAGoodOne()
    {
        using var work = TestPaths.Temp();
        var library = new SavedLibrary<StepGroup>(work, new StepGroupFormat());
        var group = new StepGroup { Name = "Icon", Steps = [Make("log", ("Message", "small"))] };
        library.Save(group);
        var big = new StepGroup { Id = group.Id, Name = "Icon", Steps = [Make("custom", ("Script", new string('a', 2_200_000)))] };
        Assert.Contains("too big for a step group", Assert.Throws<FormatException>(() => library.Save(big)).Message);
        Assert.Throws<FormatException>(() => library.Export(big, Path.Combine(work, "big.pwsteps")));
        Assert.Equal("log", library.List().Items.Single().Steps.Single().Type);
        Assert.Single(Directory.GetFiles(work));
    }

    [Fact]
    public void FilesInsideAnAddedFolderCountWhenTheyExist()
    {
        using var work = TestPaths.Temp();
        var folder = Directory.CreateDirectory(Path.Combine(work, "Drivers")).FullName;
        System.IO.File.WriteAllText(Path.Combine(folder, "a.exe"), "x");
        var project = ProjectFactory.CreateEmpty();
        project.Files.Add(new PackageFile { SourcePath = folder, IsDirectory = true });
        Assert.Empty(StepGroupCheck.Files(project, Make("exe", ("FilePath", @"Drivers\a.exe"))));
        Assert.Single(StepGroupCheck.Files(project, Make("exe", ("FilePath", @"Drivers\b.exe"))));
    }

    [Fact]
    public void TheAccountAPackageInstallsAsIsCheckedAgainstEachStep()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var machine = Make("set-reg", ("LiteralPath", @"HKLM\SOFTWARE\Contoso"), ("Name", "A"), ("Value", "1"));
        var person = Make("set-reg", ("LiteralPath", @"Microsoft.PowerShell.Core\Registry::HKEY_CURRENT_USER\SOFTWARE\Contoso"), ("Name", "A"), ("Value", "1"));
        var system = Check(project, machine, person);
        Assert.Empty(system[0]);
        Assert.Contains("SYSTEM account", Assert.Single(system[1]).Message);

        project.Intune.InstallExperience = "user";
        var user = Check(project, machine, person);
        Assert.Contains("administrator rights", Assert.Single(user[0]).Message);
        Assert.Empty(user[1]);
    }

    [Fact]
    public void AFirewallRuleSetTwiceIsPointedOutWhileAddingAndAfterwards()
    {
        var rule = Make("firewall-set", ("RuleName", "Contoso Agent"), ("Program", @"C:\Contoso\Agent.exe"));
        var again = Make("firewall-set", ("RuleName", " contoso agent "), ("Program", @"C:\Contoso\Other.exe"));
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Install.Pre.Add(rule);
        Assert.Contains("set by an earlier step too", Assert.Single(Check(project, again)[0]).Message);
        Assert.DoesNotContain("Install ›", Check(project, again)[0][0].Message);

        // Going in before the rule that's there matters as much: that one then wins.
        var before = StepGroupCheck.Problems(project, DeploymentType.Install, Phase.Pre, 0, [again], [], p => ProjectValidator.Validate(p, checkGeneratedScript: false));
        Assert.Contains("set by a later step too", Assert.Single(before[0]).Message);

        project.Install.Post.Add(again);
        Assert.Equal(again, Assert.Single(ProjectValidator.Validate(project, false), i => i.Message.Contains("set by an earlier step")).Step);

        // Removing the rule, using it in Repair, or choosing between two with conditions is fine.
        project.Install.Post.Clear();
        project.Repair.Post.Add(again);
        project.Uninstall.Post.Add(Make("firewall-remove", ("RuleName", "Contoso Agent")));
        var guarded = rule.Clone();
        guarded.Condition.Kind = ConditionKind.OnAcPower;
        project.Install.Post.Add(guarded);
        Assert.DoesNotContain(ProjectValidator.Validate(project, false), i => i.Message.Contains("set by an earlier step"));
    }

    [Fact]
    public void ProblemsNameWhatNeedsFixingInOrder()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var problems = Check(project, Make("log", ("Message", "fine")), Make("copy-file"), Make("custom", ("Script", "if (")));
        Assert.Empty(problems[0]);
        Assert.Contains(problems[1], p => p.Message.StartsWith("\"Copy files\" needs", StringComparison.Ordinal));
        Assert.NotEmpty(problems[2]);
        Assert.All(problems.SelectMany(p => p), p => Assert.False(p.Blocks));
    }
}
