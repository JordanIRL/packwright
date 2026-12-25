using System.Diagnostics;
using System.Management.Automation.Language;
using Packwright.Core.Catalog;
using Packwright.Core.Editing;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>What the script editor offers at the caret, and what goes into the script when it's chosen.</summary>
public sealed class ScriptSuggestionTests
{
    private static readonly ScriptCommands Toolkit = new(PsadtCommandCatalog.Default, new HashSet<string>(), HasExtensions: false);

    private static readonly IReadOnlyList<Suggestion> Snippets =
    [
        Suggestion.ForSnippet(new Snippet { Name = "Pause for a while", Prefix = "pause", Tags = ["timing"], Script = "if ($true) {\n    Start-Sleep 5\n}" }, isExample: false),
        .. SnippetExamples.All.Select(s => Suggestion.ForSnippet(s, isExample: true)),
    ];

    /// <summary>Looks at the | in the script, or at the text between two of them as the selection.</summary>
    private static SuggestionList? At(string marked, bool whileTyping = false, ScriptCommands? commands = null)
    {
        var start = marked.IndexOf('|');
        var end = marked.LastIndexOf('|');
        return ScriptSuggestions.At(marked.Replace("|", string.Empty, StringComparison.Ordinal), start, end > start ? end - start - 1 : 0, commands ?? Toolkit, Snippets, whileTyping);
    }

    private static List<string> Labels(SuggestionList? list) => list?.Matches.Select(m => m.Label).ToList() ?? [];

    /// <summary>The script after choosing a suggestion, with | where the caret goes.</summary>
    private static string Choose(string marked, string label, string newLine = "\n")
    {
        var list = At(marked)!;
        var edit = list.Edit(list.Matches.First(m => m.Label == label), newLine);
        return edit.ApplyTo(list.Script).Insert(edit.Caret, "|");
    }

    /// <summary>A toolkit whose module has these functions, like a version with other commands than the bundled list.</summary>
    internal static string StandIn(string version, string functions)
    {
        var folder = TestPaths.CreateToolkit();
        var module = Path.Combine(folder, "PSAppDeployToolkit");
        File.WriteAllText(Path.Combine(module, "PSAppDeployToolkit.psd1"), $"@{{ ModuleVersion = '{version}'; FunctionsToExport = '*' }}");
        File.WriteAllText(Path.Combine(module, "PSAppDeployToolkit.psm1"), functions);
        return folder;
    }

    [Theory]
    [InlineData("|")]
    [InlineData("Write-ADTL|")]
    [InlineData("if ($a) {\n    |\n}")]
    [InlineData("if (|")]
    [InlineData("$x = |")]
    [InlineData("$x = @{ A = | }")]
    [InlineData("foreach ($x in |")]
    [InlineData("try { Get-Item a } catch { |")]
    [InlineData("Get-Item a | |")]
    [InlineData("& |")]
    [InlineData("\"Now $(|)\"")]
    [InlineData("function Get-Mine {\n    |\n}")]
    [InlineData("try|")]
    [InlineData("Get-Item a; |")]
    public void CommandsAreSuggestedWhereACommandCanStart(string script)
    {
        // The pipe that belongs to the script comes first in one of these.
        var caret = script.LastIndexOf('|');
        var list = ScriptSuggestions.At(script.Remove(caret, 1), caret, 0, Toolkit, Snippets)!;
        Assert.NotEmpty(list.Matches);
        Assert.All(list.Matches, m => Assert.True(m.Kind is SuggestionKind.Command or SuggestionKind.Snippet));
    }

    [Theory]
    [InlineData("'Write-ADT|'")]
    [InlineData("\"Write-ADT|\"")]
    [InlineData("'not closed Write-ADT|")]
    [InlineData("@'\nWrite-ADT|\n'@")]
    [InlineData("# Write-ADT|")]
    [InlineData("<# Write-ADT| #>")]
    [InlineData("$Write|")]
    [InlineData("$a.Write|")]
    [InlineData("$a -|")]
    [InlineData("$a |")]
    [InlineData("$a.Do(|)")]
    [InlineData("[int]|")]
    [InlineData("-|")]
    [InlineData("@{ | }")]
    [InlineData(".\\tool|")]
    [InlineData("tool|.exe")]
    [InlineData("Get-Item |")]
    [InlineData("Get-Item -|")]
    [InlineData("Write-ADTLogEntry -Message |")]
    [InlineData("Write-ADTLogEntry Mes|")]
    [InlineData("Write-ADTLogEntry 'a',|")]
    [InlineData("Contoso\\Write-ADTLogEntry -|")]
    public void NothingIsSuggestedWhereNoCommandOrParameterBelongs(string script)
    {
        Assert.Null(At(script));
        Assert.Null(At(script, whileTyping: true));
    }

    [Theory]
    [InlineData("Write-ADTLogEntry |")]
    [InlineData("Write-ADTLogEntry -|")]
    [InlineData("Write-ADTLogEntry -Mes|")]
    [InlineData("write-adtlogentry -mes|")]
    [InlineData("Write-ADTLogEntry -Severity 1 -|")]
    [InlineData("Write-ADTLogEntry -| -Severity 1")]
    [InlineData("Write-ADTLogEntry `\r    -|")]
    [InlineData("Write-ADTLogEntry `\r\n    -|\r\nGet-Date")]
    [InlineData("if ($a) { Write-ADTLogEntry -|")]
    [InlineData("while ($true) { try { Write-ADTLogEntry |")]
    [InlineData("Get-Item (Write-ADTLogEntry -|")]
    [InlineData("PSAppDeployToolkit\\Write-ADTLogEntry -|")]
    [InlineData("& Write-ADTLogEntry -|")]
    public void ParametersOfTheCommandAroundTheCaretAreSuggested(string script)
    {
        var list = At(script)!;
        Assert.Equal("-Message", list.Best!.Label);
        Assert.Equal("String[], required", list.Best.Detail);
        Assert.All(list.Matches, m => Assert.Equal(SuggestionKind.Parameter, m.Kind));
    }

    [Fact]
    public void ParametersThatCantBeAddedAreLeftOut()
    {
        // Used already, by name, by alias and shortened.
        Assert.DoesNotContain("-Message", Labels(At("Write-ADTLogEntry -Message 'x' -|")));
        Assert.DoesNotContain("-Message", Labels(At("Write-ADTLogEntry -Mes 'x' -|")));
        Assert.DoesNotContain("-Processes", Labels(At("Block-ADTAppExecution -ProcessName 'x' -|")));
        Assert.DoesNotContain("-ErrorAction", Labels(At("Write-ADTLogEntry -ea Stop -|")));
        Assert.DoesNotContain("-Message", Labels(At("Write-ADTLogEntry -| -Message 'x'")));

        // Only in a parameter set the call has ruled out.
        Assert.Contains("-Force", Labels(At("Close-ADTSession -|")));
        var closing = Labels(At("Close-ADTSession -NoShellExit -|"));
        Assert.DoesNotContain("-Force", closing);
        Assert.Contains("-ExitCode", closing);

        // Not there on every device, or not for every command.
        Assert.DoesNotContain(Labels(At("Write-ADTLogEntry -|")), l => l is "-ProgressAction" or "-WhatIf" or "-Confirm");
    }

    [Fact]
    public void AddingWhatEachCommandNeedsAlwaysEndsInACallTheToolkitAccepts()
    {
        foreach (var command in PsadtCommandCatalog.Default.Commands)
        {
            // Whichever of the alternatives is chosen first, the list has to lead somewhere.
            var alternatives = command.Remaining([]).Where(p => p.Need == ParameterNeed.OneOfSeveral).Select(p => p.Parameter).ToList();
            foreach (var first in alternatives.Count == 0 ? [null] : alternatives.Cast<ParameterInfo?>())
            {
                var used = first is null ? new List<ParameterInfo>() : [first];
                while (command.Remaining(used).Where(p => p.Need != ParameterNeed.Optional).OrderBy(p => p.Need).Select(p => p.Parameter).FirstOrDefault() is { } next)
                {
                    used.Add(next);
                }

                var check = PsadtCommandCatalog.Default.Check(command.Name, used.Select(p => p.Name));
                Assert.True(check.IsValid, $"{command.Name} -{string.Join(" -", used.Select(p => p.Name))}: {check.Message}");
            }

            Assert.Equal(command.Parameters.Count, command.Remaining([]).Count);
        }
    }

    [Fact]
    public void ACommandWithAlternativesSaysThatItNeedsOneOfThem()
    {
        Assert.Equal("Needs -LiteralPath or -Path", Suggestion.ForCommand(PsadtCommandCatalog.Default.Get("Remove-ADTFile")!).Detail.Replace("-Path or -LiteralPath", "-LiteralPath or -Path", StringComparison.Ordinal));
        var list = At("Remove-ADTFile -|")!;
        Assert.Equal(["-LiteralPath", "-Path"], Labels(list).Take(2));
        Assert.EndsWith(", one required", list.Matches[1].Detail);

        // With one of them there, nothing else is needed.
        Assert.DoesNotContain(At("Remove-ADTFile -Path 'x' -|")!.Matches, m => m.Label == "-LiteralPath" || m.Detail.EndsWith("required", StringComparison.Ordinal));
    }

    [Fact]
    public void ASplattedHashtableCountsAsParameters()
    {
        var known = At("$entry = @{ Message = 'x'; Severity = 'Info' }\rWrite-ADTLogEntry @entry -|")!;
        Assert.DoesNotContain(Labels(known), l => l is "-Message" or "-Severity");
        Assert.Contains("-Source", Labels(known));

        // The same goes for an argument that may be the message.
        Assert.Equal("String[]", At("Write-ADTLogEntry 'text' -|")!.Matches.Single(m => m.Label == "-Message").Detail);
        Assert.Equal("String[], required", At("Write-ADTLogEntry -Severity 1 -|")!.Best!.Detail);

        // It could hold anything here, so nothing is called required.
        var unknown = At("Write-ADTLogEntry @entry -|")!;
        Assert.Equal("String[]", unknown.Matches.Single(m => m.Label == "-Message").Detail);
    }
    [Fact]
    public void AParameterIsFoundByItsAliasAndEveryCommandHasTheCommonOnesLast()
    {
        Assert.Equal("-Processes", At("Block-ADTAppExecution -ProcessN|")!.Best!.Label);
        Assert.Equal("-ErrorAction", At("Write-ADTLogEntry -ErrorA|")!.Best!.Label);
        var all = Labels(At("Write-ADTLogEntry -|"));
        Assert.True(all.IndexOf("-Severity") < all.IndexOf("-ErrorAction"));
    }

    [Fact]
    public void ValuesTheToolkitListsAreSuggestedInQuotes()
    {
        Assert.Equal(["Native", "Robocopy"], Labels(At("Copy-ADTFile -FileCopyMode |")));
        Assert.Equal("Copy-ADTFile -FileCopyMode 'Robocopy'|", Choose("Copy-ADTFile -FileCopyMode Rob|", "Robocopy"));
        Assert.All(At("Copy-ADTFile -FileCopyMode 'Native' |")!.Matches, m => Assert.Equal(SuggestionKind.Parameter, m.Kind));
    }

    [Fact]
    public void SnippetsAreSuggestedAlongsideCommands()
    {
        // The few snippets come before the many commands, people's own first.
        var everything = At("|")!;
        Assert.Equal("Pause for a while", everything.Best!.Label);
        Assert.Equal("Snippet · pause", everything.Best.Detail);
        Assert.Equal(SnippetExamples.All.Count + 1, everything.Matches.TakeWhile(m => m.Kind == SuggestionKind.Snippet).Count());
        Assert.Equal(PsadtCommandCatalog.Default.Commands.Count(), everything.Matches.Count(m => m.Kind == SuggestionKind.Command));

        // A prefix finds its snippet first, and commands with the word in them follow.
        var log = At("log|")!;
        Assert.Equal("Write to the log", log.Best!.Label);
        Assert.Contains("Write-ADTLogEntry", Labels(log));
        Assert.Equal("Pause for a while", At("timing|")!.Best!.Label);
        Assert.Equal("Try something and log a failure", At("try|")!.Best!.Label);
    }

    [Theory]
    [InlineData("Write-ADTL|", "Write-ADTLogEntry")]
    [InlineData("write-log|", "Write-ADTLogEntry")]
    [InlineData("LogEntry|", "Write-ADTLogEntry")]
    [InlineData("Show-InstallationW|", "Show-ADTInstallationWelcome")]
    public void ACommandIsFoundByAnyPartOfItsName(string script, string expected) => Assert.Equal(expected, At(script)!.Best!.Label);

    [Fact]
    public void NoMatchIsNotTheSameAsNowhereToSuggest()
    {
        var list = At("Xyzzy|")!;
        Assert.Empty(list.Matches);
        Assert.Equal("Xyzzy", list.Typed);
        Assert.Null(list.Best);
    }

    [Theory]
    [InlineData("Write-A|", "Write-ADTLogEntry")]
    [InlineData("Write-ADTLogEntry -|", "-Message")]
    [InlineData("Write-ADTLogEntry -Se|", "-Severity")]
    public void TheListOpensByItselfForWhatSomeoneHasStartedToWrite(string script, string expected)
    {
        Assert.True(ScriptSuggestions.MayStartHere(script.Replace("|", string.Empty, StringComparison.Ordinal), script.IndexOf('|')));
        Assert.Contains(expected, Labels(At(script, whileTyping: true)));
        Assert.NotNull(At(script, whileTyping: true)!.Best);
    }

    [Theory]
    [InlineData("|")]
    [InlineData("Get-|")]
    [InlineData("Get-Process|")]
    [InlineData("Get-Service|")]
    [InlineData("LogEntry|")]
    [InlineData("Write-ADTLogEntry|")]
    [InlineData("Write-ADTLogEntry |")]
    [InlineData("Write-ADTLogEntry -Message|")]
    [InlineData("Write-ADTLogEntry -ea|")]
    [InlineData("Start-Sleep -|")]
    [InlineData("lo|")]
    [InlineData("Xyzzy|")]
    public void TheListStaysAwayFromOrdinaryTypingAndFinishedNames(string script) => Assert.Null(At(script, whileTyping: true));

    [Fact]
    public void ASnippetThatShowsUpWhileTypingIsNotSelected()
    {
        // Enter after try has to start a new line, not put the snippet in.
        var list = At("try|", whileTyping: true)!;
        Assert.Equal(["Try something and log a failure"], Labels(list));
        Assert.Null(list.Best);
        Assert.NotNull(At("try|")!.Best);
    }

    [Theory]
    [InlineData("Write-ADTL|", "Write-ADTLogEntry", "Write-ADTLogEntry|")]
    [InlineData("if ($a) {\r    Write-ADTL|\r}", "Write-ADTLogEntry", "if ($a) {\r    Write-ADTLogEntry|\r}")]
    [InlineData("Write-ADT|LogThing -Message 'x'", "Write-ADTLogEntry", "Write-ADTLogEntry| -Message 'x'")]
    [InlineData("|Get-Date", "Write-ADTLogEntry", "Write-ADTLogEntry| Get-Date")]
    [InlineData("|$a = 1", "Write-ADTLogEntry", "Write-ADTLogEntry| $a = 1")]
    [InlineData("$a = (|)", "Write-ADTLogEntry", "$a = (Write-ADTLogEntry|)")]
    [InlineData("Write-ADTLogEntry |$text", "-Message", "Write-ADTLogEntry -Message| $text")]
    [InlineData("|Write-Lo|", "Write-ADTLogEntry", "Write-ADTLogEntry|")]
    [InlineData("|$a = 1\r|Get-Date", "Write-ADTLogEntry", "Write-ADTLogEntry|\rGet-Date")]
    [InlineData("Write-ADTLogEntry |", "-Message", "Write-ADTLogEntry -Message|")]
    [InlineData("Write-ADTLogEntry -me| -Severity 1", "-Message", "Write-ADTLogEntry -Message| -Severity 1")]
    [InlineData("Write-ADTLogEntry |-Severity 1", "-Message", "Write-ADTLogEntry -Message| -Severity 1")]
    [InlineData("Write-ADTLogEntry -|Message:'x'", "-Message", "Write-ADTLogEntry -Message|:'x'")]
    [InlineData("a\r    pau|\rb", "Pause for a while", "a\r    if ($true) {\r        Start-Sleep 5\r    }|\rb")]
    [InlineData("    |Get-Date", "Pause for a while", "    if ($true) {\r        Start-Sleep 5\r    }|\r    Get-Date")]
    [InlineData("    |old code|", "Pause for a while", "    if ($true) {\r        Start-Sleep 5\r    }|")]
    public void AChosenSuggestionTakesThePlaceOfTheWordAndLeavesTheCaretAfterIt(string script, string label, string expected)
    {
        Assert.Equal(expected, Choose(script, label, "\r"));
    }

    [Fact]
    public void TheListFollowsWhatIsTypedWithoutReadingTheScriptAgain()
    {
        var list = At("$a = 1\rWrite-A|\r$b = 2", whileTyping: true)!;
        SuggestionList? Type(string marked) => list.Follow(marked.Replace("|", string.Empty, StringComparison.Ordinal), marked.IndexOf('|'));

        var narrower = Type("$a = 1\rWrite-ADTLog|\r$b = 2")!;
        Assert.Equal(["Write-ADTLogEntry"], Labels(narrower));
        Assert.Equal("$a = 1\rWrite-ADTLogEntry\r$b = 2", narrower.Edit(narrower.Best!).ApplyTo(narrower.Script));
        Assert.Equal(Labels(list), Labels(narrower.Follow(list.Script, list.Caret)));
        Assert.Same(list, list.Follow(list.Script, list.Caret));

        // Finished, no longer a match, another word, the caret somewhere else, or a change elsewhere.
        Assert.Null(Type("$a = 1\rWrite-ADTLogEntry|\r$b = 2"));
        Assert.Null(Type("$a = 1\rWrite-Af|\r$b = 2"));
        Assert.Null(Type("$a = 1\rWrite-A |\r$b = 2"));
        Assert.Null(Type("$a = 1\rWrite-A\r|\r$b = 2"));
        Assert.Null(Type("$a = |1\rWrite-A\r$b = 2"));
        Assert.Null(Type("$a = 12\rWrite-A|\r$b = 2"));
        Assert.Null(Type("$a = 1\rWrite-A|\r$b = 23"));
        Assert.Null(Type("|"));

        // Without its hyphen it isn't a parameter any more.
        var parameters = At("Write-ADTLogEntry -|")!;
        Assert.Equal("-Severity", parameters.Follow("Write-ADTLogEntry -Sev", 22)!.Best!.Label);
        Assert.Null(parameters.Follow("Write-ADTLogEntry ", 18));
        Assert.Null(parameters.Follow("Write-ADTLogEntry S", 19));
    }

    [Fact]
    public void SuggestionsAndMistakesComeFromTheToolkitInUse()
    {
        var newer = StandIn("4.2.0", """
            function Write-ADTLogEntry { [CmdletBinding()] param ([Parameter(Mandatory = $true)] [string[]]$Message, [string]$Channel) }
            function Start-ADTContosoThing { [CmdletBinding()] param ([Parameter(Mandatory = $true)] [string]$Speed) }
            """);
        var version42 = ScriptCommands.Load(newer, [], null, null);
        var version41 = ScriptCommands.Load(null, [], null, null);
        Assert.Equal(("4.2.0", "4.1.8"), (version42.Catalog.ToolkitVersion, version41.Catalog.ToolkitVersion));
        Assert.Equal("Needs -Speed", At("Start-ADTContoso|", commands: version42)!.Best!.Detail);
        Assert.Empty(At("Start-ADTContoso|", commands: version41)!.Matches);
        Assert.Contains("-Channel", Labels(At("Write-ADTLogEntry -|", commands: version42)));
        Assert.DoesNotContain("-Channel", Labels(At("Write-ADTLogEntry -|", commands: version41)));

        const string script = "Start-ADTContosoThing -Speed 'Fast'";
        Assert.Empty(version42.Check(script));
        Assert.Equal("Start-ADTContosoThing isn't a PSAppDeployToolkit 4.1.8 command.", Assert.Single(version41.Check(script)).Message);
    }

    [Fact]
    public void CommandsOfThePackagesExtensionsAreSuggestedToo()
    {
        using var work = TestPaths.Temp();
        var folder = Directory.CreateDirectory(Path.Combine(work, "PSAppDeployToolkit.Contoso")).FullName;
        File.WriteAllText(Path.Combine(folder, "PSAppDeployToolkit.Contoso.psm1"), "function Get-ADTContosoLicence { }");
        var commands = ScriptCommands.Load(null, [folder, Path.Combine(work, "PSAppDeployToolkit.Missing"), " "], null, null);
        var licence = Assert.Single(At("Get-ADTContoso|", commands: commands)!.Matches);
        Assert.Equal(("Get-ADTContosoLicence", "Extension"), (licence.Label, licence.Detail));
        Assert.Empty(commands.Check("Get-ADTContosoLicence"));

        // Another extension might add the command, so it's only a warning.
        Assert.True(commands.IsWarning(Assert.Single(commands.Check("Get-ADTContosoOther"))));
        Assert.False(commands.IsWarning(Assert.Single(commands.Check("Write-ADTLogEntry -Mesage 'x'"))));
        Assert.False(Toolkit.IsWarning(Assert.Single(Toolkit.Check("Get-ADTContosoOther"))));
    }

    [Theory]
    [InlineData("Get-Date\r\rWrite-ADTLogEntry -Mesage 'x'", 3, "-Mesage")]
    [InlineData("Write-ADTLogEntry `\r    -Message 'x' `\r    -Sevrity 1", 3, "-Sevrity")]
    [InlineData("$a = 1\r    Write-ADTLogentri 'x'", 2, "Write-ADTLogentri")]
    [InlineData("$p = @{\r    Message = 'x'\r    Colour = 1\r}\rWrite-ADTLogEntry @p", 3, "Colour")]
    [InlineData("Write-ADTLogEntry -Severity 1", 1, "Write-ADTLogEntry")]
    [InlineData("if ($a) {\r    Get-Date", 1, "{")]
    public void AMistakePointsAtTheTextItIsAbout(string script, int line, string expected)
    {
        var problem = Assert.Single(Toolkit.Check(script));
        Assert.Equal((line, expected), (problem.Line, script.Substring(problem.Start, problem.Length)));
    }

    [Fact]
    public void AStepSaysWhyPartsOfAWholeScriptCantBeInIt()
    {
        var statement = Assert.Single(Toolkit.Check("# First\rusing namespace System.IO\rGet-Date"));
        Assert.Equal((2, "using namespace System.IO"), (statement.Line, "# First\rusing namespace System.IO\rGet-Date".Substring(statement.Start, statement.Length)));
        Assert.Contains("can't go in a step", statement.Message);
        Assert.Contains("can't go in a step", Assert.Single(Toolkit.Check("Get-Date\rusing module Contoso")).Message);

        var signature = Assert.Single(Toolkit.Check("Get-Date\n# SIG # Begin signature block\n# AAAA\n# SIG # End signature block\n"));
        Assert.Equal(2, signature.Line);
        Assert.Contains("signature block", signature.Message);
        Assert.Empty(Toolkit.Check("$text = 'using module Contoso'\r# using module Contoso\rWrite-Host using configuration"));

        // So can other things that belong in a script of their own.
        Assert.Contains("param block", Assert.Single(Toolkit.Check("[CmdletBinding()]\rparam($Name)\rGet-Date")).Message);
        Assert.Contains("A process block", Assert.Single(Toolkit.Check("process { Get-Date }")).Message);
        var version = Assert.Single(Toolkit.Check("Get-Date\r#Requires -Version 7.4"));
        Assert.Equal(2, version.Line);
        Assert.EndsWith("asks for a newer PowerShell.", version.Message);
        Assert.Contains("newer PowerShell", Assert.Single(Toolkit.Check("#Requires -PSEdition Core\rGet-Date")).Message);
        Assert.Empty(Toolkit.Check("#Requires -Version 5.1\rfunction Get-Mine { param($Name) process { $Name } }\r& { param($a) $a } 1"));

        // The checks before a build say the same.
        var project = new PackageProject();
        project.Install.Main.Add(new Step("custom", new Dictionary<string, string> { ["Script"] = "using module Contoso" }));
        var issue = Assert.Single(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.IsInScript);
        Assert.Equal(IssueSeverity.Error, issue.Severity);
        Assert.Contains("can't go in a step", issue.Message);
    }

    [Theory]
    [InlineData("using assembly C:\\Missing\\Contoso.dll\nusing module \\\\contoso.invalid\\share\\Contoso.psd1\nusing namespace System.IO\nparam($Name)\nclass Mine : ContosoBase { [ContosoText()] [string]$Text }\nGet-Date")]
    [InlineData("using module @{ ModuleName = 'Contoso'; ModuleVersion = '1.0' }; using assembly `\n Contoso.dll\nGet-Date")]
    [InlineData("using module 'C:\\Tools;old\\x.psm1' # don't move this; it's needed first\nusing module Contoso\nGet-Date")]
    [InlineData("<# note #> using module Contoso\nGet-Date")]
    [InlineData("configuration Contoso\n{ Import-DscResource -ModuleName Contoso; Node a { File b { Ensure = 'Present' } } }")]
    [InlineData("Write-Host 'Old way (using module Contoso)'")]
    [InlineData("$text = \"\nusing module Contoso\"")]
    [InlineData("<#\nusing module Contoso\nDon't use this\n#>\nGet-Date")]
    [InlineData("$configuration = @{ Configuration = 1 }; & using module; $using:text; Get-Item -Using; `configuration = 1")]
    public void ReadingAScriptNeverLooksForItsModulesOrAssemblies(string script)
    {
        // PowerShell's own parser would load the assembly, look for the module and open the network path.
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        var parsed = ScriptSyntax.Parse(script);
        Assert.DoesNotContain(parsed.Tree.UsingStatements, u => u.UsingStatementKind != UsingStatementKind.Namespace);
        Assert.Empty(parsed.Tree.FindAll(a => a is ConfigurationDefinitionAst, searchNestedScriptBlocks: true));
    }

    [Theory]
    [InlineData("Get-Date\nif ($a) { using module Contoso }", 2, "A 'using' statement must appear before")]
    [InlineData("using System.IO\n[Path]::GetTempPath()", 1, "needs namespace, module or assembly")]
    [InlineData("Get-Date\nusing modul Contoso", 2, "needs namespace, module or assembly")]
    [InlineData("configuration Contoso", 1, "needs a name and then a block")]
    [InlineData("configuration = 1 { }", 1, "needs a name and then a block")]
    [InlineData("using module 'Contoso", 1, "missing the terminator")]
    [InlineData("$x = 1 configuration", 1, "Unexpected token 'configuration'")]
    public void MistakesInStatementsThatArentReadStillShow(string script, int line, string expected)
    {
        var problem = ScriptAnalyzer.SyntaxErrors(script)[0];
        Assert.Equal(line, problem.Line);
        Assert.Contains(expected, problem.Message);
    }

    [Theory]
    [InlineData("'a'using module Contoso")]
    [InlineData("'a'configuration X { }")]
    [InlineData("$b = '\r$c = 'using module \"\\\\contoso.invalid\\x.psd1\"\r'")]
    [InlineData("$a -using module Contoso")]
    [InlineData("$a -configuration X { }")]
    [InlineData("using using module Contoso")]
    [InlineData("\"$(using module Contoso)\"")]
    public void UnfinishedCodeDoesntLookForModulesEither(string script)
    {
        var parsed = ScriptSyntax.Parse(script);
        Assert.Empty(parsed.Tree.UsingStatements ?? []);
        Assert.Empty(parsed.Tree.FindAll(a => a is UsingStatementAst or ConfigurationDefinitionAst, searchNestedScriptBlocks: true));
    }

    [Fact]
    public void AScriptIsReadTheSameWithAndWithoutTheseWordsAroundIt()
    {
        // Suggestions, snippets and messages all go through the same reading.
        Assert.Equal("Write-ADTLogEntry", At("using module \\\\contoso.invalid\\share\\Contoso.psd1\nconfiguration A { }\nWrite-ADTL|")!.Best!.Label);
        Assert.Equal("$text = \"using module Contoso\"", SnippetText.Outdent("    $text = \"using module Contoso\""));
        var snippet = new Snippet { Name = "Old", Script = "Write-Host 'Old way (using module Contoso)'\n$t = @'\nline\n'@" };
        Assert.EndsWith("\n'@", SnippetText.Insert("if (1) {\n    ", 13, 0, snippet).Text);
        Assert.Equal("Write-ADTLogEntry has no parameter -Configuration.", Assert.Single(Toolkit.Check("$configuration = @{ Configuration = 1; Message = 'x' }\rWrite-ADTLogEntry @configuration")).Message);
        Assert.Equal("Write-ADTLogEntry has no parameter -Using.", Assert.Single(Toolkit.Check("Write-ADTLogEntry -Message 'x' -Using 1")).Message);
    }

    [Theory]
    [InlineData("$x = @(")]
    [InlineData("Write-Host $(")]
    [InlineData("$x = $(Get-Date")]
    [InlineData("Write-Host \"$(Get-Date")]
    [InlineData("Write-ADTLogEntry `")]
    [InlineData("if (")]
    [InlineData("'")]
    public void AMistakeAtTheVeryEndIsStillInTheScript(string script)
    {
        var problems = Toolkit.Check(script);
        Assert.NotEmpty(problems);
        Assert.All(problems, p => Assert.True(p.Start >= 0 && p.Length >= 0 && p.Start + p.Length <= script.Length));
    }

    [Fact]
    public void CodeNestedTooDeeplyIsAMistakeAndNotACrash() =>
        Assert.NotEmpty(Toolkit.Check(new string('(', 3000) + "1" + new string(')', 3000)));
    [Fact]
    public void LargeScriptsAreReadInTimeAndCanBeCancelled()
    {
        var block = "if ($a) {\r    Write-ADTLogEntry -Message \"Row $i\" -Severity 'Info'\r    $x = Get-ADTRegistryKey -LiteralPath 'HKLM:\\SOFTWARE\\Contoso' -Name 'Version'\r}\r";
        var script = string.Concat(Enumerable.Repeat(block, 3000));
        Assert.True(script.Length > 400_000);
        var time = Stopwatch.StartNew();
        var list = ScriptSuggestions.At(script + "Write-ADTL", script.Length + 10, 0, Toolkit, Snippets, whileTyping: true)!;
        Assert.Equal("Write-ADTLogEntry", list.Best!.Label);
        var problem = Assert.Single(Toolkit.Check(script + "Write-ADTLogEntry -Mesage 'x'"));
        Assert.Equal(12_001, problem.Line);
        var splatted = string.Concat(Enumerable.Repeat("$entry = @{\r    Message = 'Row'\r    Severity = 'Info'\r}\rWrite-ADTLogEntry @entry\r", 5000));
        Assert.Empty(Toolkit.Check(splatted));
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(20), $"Took {time.Elapsed}.");

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => ScriptSuggestions.At(script, 0, 0, Toolkit, Snippets, ct: stop.Token));
        Assert.Throws<OperationCanceledException>(() => Toolkit.Check(script, stop.Token));
    }
}
