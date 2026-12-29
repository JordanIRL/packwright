using System.Management.Automation;
using System.Management.Automation.Language;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Validation;

/// <summary>
/// Finds variables in a step's fields that nothing sets. The toolkit runs scripts in a way that leaves them out of text
/// without a word, so the password P@$word would become P@.
/// </summary>
internal static class ScriptVariables
{
    /// <summary>What PowerShell, the deployment script and PSAppDeployToolkit 4.1 or later set.</summary>
    private static readonly HashSet<string> Provided = new(("""
        _ args ConfirmPreference ConsoleFileName DebugPreference Error ErrorActionPreference ErrorView EventArgs ExecutionContext false foreach HOME Host
        InformationPreference input LASTEXITCODE Matches MaximumHistoryCount MyInvocation NestedPromptLevel null OutputEncoding PID PROFILE ProgressPreference
        PSBoundParameters PSCmdlet PSCommandPath PSCulture PSDefaultParameterValues PSEdition PSHOME PSItem PSScriptRoot PSSessionOption PSUICulture
        PSVersionTable PWD Sender ShellId StackTrace switch this true VerbosePreference WarningPreference WhatIfPreference
        adtSession DeploymentType DeployMode SuppressRebootPassThru TerminalServerMode DisableLogging
        appDeployMainScriptVersion appDeployToolkitName appDeployToolkitPath culture CurrentConsoleUserSession currentLanguage CurrentLoggedOnUserSession
        CurrentProcessSID CurrentProcessToken currentUILanguage dirUserProfile envAllUsersProfile envAppData envArchitecture envCLRVersion envCLRVersionBuild
        envCLRVersionMajor envCLRVersionMinor envCLRVersionRevision envCommonDesktop envCommonDocuments envCommonProgramFiles envCommonProgramFilesX86
        envCommonStartMenu envCommonStartMenuPrograms envCommonStartUp envCommonTemplates envComputerName envComputerNameFQDN envHardwareType envHomeDrive
        envHomePath envHomeShare envHost envHostVersion envHostVersionBuild envHostVersionBuildLabel envHostVersionMajor envHostVersionMinor
        envHostVersionPreReleaseLabel envHostVersionRevision envHostVersionSemantic envLocalAppData envLogicalDrives envLogonServer envMachineADDomain
        envMachineDNSDomain envMachineWorkgroup envOfficeBitness envOfficeChannel envOfficeVars envOfficeVersion envOS envOSArchitecture envOSName
        envOSProductType envOSProductTypeName envOSServicePack envOSVersion envOSVersionBuild envOSVersionMajor envOSVersionMinor envOSVersionRevision
        envProgramData envProgramFiles envProgramFilesX86 envPSProcessPath envPSVersion envPSVersionBuild envPSVersionBuildLabel envPSVersionMajor
        envPSVersionMinor envPSVersionPreReleaseLabel envPSVersionRevision envPSVersionSemantic envPSVersionTable envPublic envSysNativeDirectory
        envSystem32Directory envSystemDrive envSystemRAM envSystemRoot envSYSWOW64Directory envTemp envUserCookies envUserDesktop envUserDNSDomain envUserDomain
        envUserFavorites envUserInternetCache envUserInternetHistory envUserMyDocuments envUserName envUserPictures envUserProfile envUserSendTo
        envUserStartMenu envUserStartMenuPrograms envUserStartUp envUserTemplates envWinDir invalidFileNameChars invalidFileNameCharsRegExPattern
        InvalidScheduledTaskNameCharsRegExPattern Is64Bit Is64BitProcess IsAdmin IsDomainControllerOS IsLocalServiceAccount IsLocalSystemAccount
        IsMachinePartOfDomain IsMultiSessionOS IsNetworkServiceAccount IsProcessUserInteractive IsServerOS IsServiceAccount IsTerminalServer IsWorkstationOS
        LocalAdministratorsGroup LocalSystemNTAccount LocalUsersGroup LoggedOnUserSessions LoggedOnUserSessionsText MachineDomainController
        MSIProductCodeRegExPattern ProcessNTAccount ProcessNTAccountSID psArchitecture RunAsActiveUser runasUserProfile RunningTaskSequence SessionZero uiculture
        userProfileName usersLoggedOn
        """).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    /// <summary>The first variable in the step that neither the toolkit nor the package's own scripts set, or null.</summary>
    /// <param name="set">What the whole deployment script sets, from <see cref="SetByDeployment"/>.</param>
    public static string? FirstUnset(Step step, IReadOnlySet<string> set)
    {
        // Someone who writes PowerShell can test for a variable, so only values that end up in a command count.
        if (step.Type == "custom" || !step.Values.Values.Append(step.Condition.Value).Append(step.Condition.Value2).Any(Ps.ContainsVariable))
        {
            return null;
        }

        var tree = ScriptSyntax.Parse(string.Join('\n', StepEmitter.Emit(step, includeComment: false))).Tree;
        var own = SetBy(tree);
        return tree.FindAll(a => a is VariableExpressionAst, searchNestedScriptBlocks: true).Cast<VariableExpressionAst>()
            .Where(v => !v.VariablePath.IsDriveQualified)
            .Select(v => Name(v.VariablePath))
            .FirstOrDefault(n => !Provided.Contains(n) && !set.Contains(n) && !own.Contains(n));
    }

    /// <summary>The names of all variables a script gives a value.</summary>
    public static HashSet<string> SetBy(Ast tree) => SetBy(tree, searchNestedScriptBlocks: true);

    /// <summary>
    /// The names of all variables set before or during <paramref name="type"/>'s deployment function, leaving out local
    /// variables of top-level helper functions and of the other deployment functions.
    /// </summary>
    public static HashSet<string> SetByDeployment(ScriptBlockAst tree, DeploymentType type)
    {
        var names = SetBy(tree, searchNestedScriptBlocks: false);
        var functionName = $"{type}-ADTDeployment";
        foreach (var fn in tree.FindAll(a => a is FunctionDefinitionAst, searchNestedScriptBlocks: false).Cast<FunctionDefinitionAst>())
        {
            if (string.Equals(fn.Name, functionName, StringComparison.OrdinalIgnoreCase))
            {
                names.UnionWith(SetBy(fn.Body, searchNestedScriptBlocks: true));
            }
        }

        return names;
    }

    private static HashSet<string> SetBy(Ast tree, bool searchNestedScriptBlocks)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ast in tree.FindAll(a => a is AssignmentStatementAst or ForEachStatementAst or ParameterAst or CommandAst, searchNestedScriptBlocks))
        {
            switch (ast)
            {
                case AssignmentStatementAst assignment:
                    // $env:NAME is something else than $NAME.
                    names.UnionWith(Targets(assignment.Left).Where(v => !v.VariablePath.IsDriveQualified).Select(v => Name(v.VariablePath)));
                    break;
                case ForEachStatementAst loop:
                    names.Add(Name(loop.Variable.VariablePath));
                    break;
                case ParameterAst parameter:
                    names.Add(Name(parameter.Name.VariablePath));
                    break;
                case CommandAst command:
                    names.UnionWith(SetByCommand(command));
                    break;
            }
        }

        return names;
    }

    /// <summary>The variables that change when something is assigned to <paramref name="left"/>, such as $a and $b in $a.Name, $b[$i] = 1, 2.</summary>
    public static IEnumerable<VariableExpressionAst> Targets(ExpressionAst left) => left switch
    {
        VariableExpressionAst variable => [variable],
        AttributedExpressionAst typed => Targets(typed.Child),
        MemberExpressionAst member => Targets(member.Expression),
        IndexExpressionAst index => Targets(index.Target),
        ArrayLiteralAst several => several.Elements.SelectMany(Targets),
        ParenExpressionAst { Pipeline: PipelineAst inner } when inner.GetPureExpression() is { } expression => Targets(expression),
        _ => [],
    };


    /// <summary>Set-Variable and New-Variable, and parameters such as -OutVariable.</summary>
    private static IEnumerable<string> SetByCommand(CommandAst command)
    {
        var cmdName = command.GetCommandName();
        if (cmdName is not null && cmdName.IndexOf('\\') is >= 0 and var slash)
        {
            cmdName = cmdName[(slash + 1)..];
        }

        var setsVariable = cmdName?.ToLowerInvariant() is "set-variable" or "new-variable" or "sv" or "nv" or "set";
        var takesValue = false;
        for (var i = 1; i < command.CommandElements.Count; i++)
        {
            if (command.CommandElements[i] is CommandParameterAst parameter)
            {
                var name = parameter.ParameterName.ToLowerInvariant();
                var value = parameter.Argument ?? (i + 1 < command.CommandElements.Count ? command.CommandElements[i + 1] as ExpressionAst : null);
                if (value is StringConstantExpressionAst text
                    && (name.EndsWith("variable", StringComparison.Ordinal) || name is "ov" or "ev" or "wv" or "iv" or "pv" || (setsVariable && name == "name")))
                {
                    yield return PlainName(text.Value.TrimStart('+'));
                }

                takesValue = parameter.Argument is null
                    && name is not ("force" or "passthru" or "verbose" or "vb" or "debug" or "db" or "whatif" or "wi" or "confirm" or "cf");
            }
            else
            {
                // The name can also come without -Name, before or after the other parameters.
                if (setsVariable && !takesValue && command.CommandElements[i] is StringConstantExpressionAst first)
                {
                    yield return PlainName(first.Value);
                    setsVariable = false;
                }

                takesValue = false;
            }
        }
    }

    /// <summary>True when the script runs another one in its own scope, which can set anything.</summary>
    public static bool RunsAnotherScript(string script) =>
        script.Contains('.') && ScriptSyntax.Parse(script).Tree.Find(a => a is CommandAst { InvocationOperator: TokenKind.Dot }, searchNestedScriptBlocks: true) is not null;

    /// <summary>The name of a variable without its scope.</summary>
    public static string Name(VariablePath path) => PlainName(path.UserPath);

    private static string PlainName(string userPath) => ScriptSyntax.Restore(userPath[(userPath.LastIndexOf(':') + 1)..]);
}
