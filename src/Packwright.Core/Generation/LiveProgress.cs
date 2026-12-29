using Packwright.Core.Models;

namespace Packwright.Core.Generation;

/// <summary>Describes how live progress is wired into a single deployment type.</summary>
public sealed class LiveProgressPlan
{
    /// <summary>At least one eligible MSI step reports real 0-100% progress from Windows Installer.</summary>
    public bool UsesPercentage { get; init; }

    /// <summary>At least one eligible EXE step reports live elapsed time while it runs.</summary>
    public bool UsesProcessTimer { get; init; }

    /// <summary>True when non-MSI steps span multiple phases so stage messages (Preparing, Installing, Finishing up) help.</summary>
    public bool UsesStages { get; init; }

    /// <summary>True when a percentage deployment has multiple steps to advance the bar across.</summary>
    public bool UsesStepPercentages { get; init; }

    public IReadOnlyDictionary<Step, (int Start, int End)> StepRanges { get; init; } = new Dictionary<Step, (int, int)>();

    public int? PostMarkerStart { get; init; }

    public static readonly LiveProgressPlan Off = new();
}

/// <summary>
/// Live progress helpers embedded into generated PSAppDeployToolkit 4.1 scripts:
/// real Windows Installer (msi.dll) percentage and action text for MSI steps,
/// live elapsed time for EXE installers, and stage/step updates across phases.
/// </summary>
public static class LiveProgress
{
    /// <summary>Names of top-level helper functions emitted by Packwright for live progress.</summary>
    public static readonly string[] HelperFunctionNames =
    [
        "Get-PackwrightProgressBase",
        "Format-PackwrightProgressMessage",
        "Update-PackwrightProgress",
        "Complete-PackwrightExitCode",
        "Invoke-PackwrightMsi",
        "Invoke-PackwrightProcess",
    ];

    /// <summary>Internal parameters added to Packwright's wrapper calls and stripped on import.</summary>
    public static readonly string[] WrapperParameterNames =
    [
        "ProgressStart",
        "ProgressEnd",
        "ProgressPercent",
        "ProgressMessage",
        "ProgressDetail",
        "ThrowOnFailure",
    ];

    public static bool IsLiveMsiStep(Step step)
    {
        if (!step.Enabled || !string.Equals(step.Type, "msi", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var action = step.Get("Action").Trim();
        if (action.Length > 0
            && !action.Equals("Install", StringComparison.OrdinalIgnoreCase)
            && !action.Equals("Uninstall", StringComparison.OrdinalIgnoreCase)
            && !action.Equals("Repair", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !step.GetBool("NoWait")
            && !step.Has("WorkingDirectory")
            && !step.Has("PriorityClass")
            && (step.Has("FilePath") || step.Has("ProductCode"));
    }

    public static bool IsLiveProcessStep(Step step) =>
        step.Enabled
        && string.Equals(step.Type, "exe", StringComparison.OrdinalIgnoreCase)
        && !step.GetBool("NoWait")
        && !step.Has("Timeout")
        && !step.Has("NoTerminateOnTimeout")
        && step.Has("FilePath");

    public static bool IsManualProgressStep(Step step) =>
        step.Enabled
        && (string.Equals(step.Type, "progress", StringComparison.OrdinalIgnoreCase)
            || string.Equals(step.Type, "close-progress", StringComparison.OrdinalIgnoreCase));

    /// <summary>Formats a progress message with a percentage, matching the generated PowerShell helper.</summary>
    public static string FormatPercentMessage(string message, int percent)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        var trimmed = message.TrimEnd();
        if (trimmed.EndsWith('…') || trimmed.EndsWith("...", StringComparison.Ordinal))
        {
            return $"{trimmed} {clamped}%";
        }

        return $"{trimmed} ({clamped}%)";
    }

    public static string PhaseStageMessage(DeploymentType type, Phase phase) => (type, phase) switch
    {
        (_, Phase.Pre) => "Preparing…",
        (DeploymentType.Install, Phase.Main) => "Installing…",
        (DeploymentType.Repair, Phase.Main) => "Repairing…",
        (DeploymentType.Uninstall, Phase.Main) => "Uninstalling…",
        _ => "Finishing up…",
    };

    /// <summary>Plans live progress for one deployment type based on its configured steps.</summary>
    public static LiveProgressPlan PlanFor(PackageProject project, DeploymentType type)
    {
        var progress = project.Experience.GetProgress(type);
        if (!progress.Enabled || !progress.LiveProgress)
        {
            return LiveProgressPlan.Off;
        }

        var flow = project.GetFlow(type);
        var preSteps = flow.Pre.Where(s => s.Enabled).ToList();
        var mainSteps = flow.Main.Where(s => s.Enabled).ToList();
        var postSteps = flow.Post.Where(s => s.Enabled).ToList();
        var hasPostMarkers = RegistryTarget.Markers(project, type).Any();

        var allSteps = preSteps.Concat(mainSteps).Concat(postSteps).ToList();
        var hasManualProgress = allSteps.Any(IsManualProgressStep);
        var workSteps = allSteps.Where(s => !IsManualProgressStep(s)).ToList();
        var hasMsi = workSteps.Any(IsLiveMsiStep);
        var hasExe = workSteps.Any(IsLiveProcessStep);

        var phasesWithWork = 0;
        if (preSteps.Any(s => !IsManualProgressStep(s)) || (type == DeploymentType.Install && project.Upgrade.RemovesApps))
        {
            phasesWithWork++;
        }

        if (mainSteps.Any(s => !IsManualProgressStep(s)))
        {
            phasesWithWork++;
        }

        if (postSteps.Any(s => !IsManualProgressStep(s)) || hasPostMarkers)
        {
            phasesWithWork++;
        }

        var ranges = new Dictionary<Step, (int Start, int End)>();
        int? postMarkerStart = null;
        if (hasMsi)
        {
            var weights = new List<(Step? Step, int Weight)>();
            foreach (var step in workSteps)
            {
                weights.Add((step, IsLiveMsiStep(step) ? 10 : 1));
            }

            if (hasPostMarkers)
            {
                weights.Add((null, 1));
            }

            var totalWeight = weights.Sum(w => w.Weight);
            var cumulative = 0;
            for (var i = 0; i < weights.Count; i++)
            {
                var start = (int)Math.Round(cumulative * 100.0 / totalWeight);
                cumulative += weights[i].Weight;
                var end = i == weights.Count - 1 ? 100 : (int)Math.Round(cumulative * 100.0 / totalWeight);
                if (end < start)
                {
                    end = start;
                }

                if (weights[i].Step is { } step)
                {
                    ranges[step] = (start, end);
                }
                else
                {
                    postMarkerStart = start;
                }
            }
        }

        var totalWorkUnits = workSteps.Count + (hasPostMarkers ? 1 : 0);
        return new LiveProgressPlan
        {
            UsesPercentage = hasMsi,
            UsesProcessTimer = hasExe,
            UsesStages = !hasMsi && !hasManualProgress && string.IsNullOrWhiteSpace(progress.StatusMessage) && phasesWithWork >= 2,
            UsesStepPercentages = hasMsi && !hasManualProgress && totalWorkUnits > 1,
            StepRanges = ranges,
            PostMarkerStart = postMarkerStart,
        };
    }

    public static IEnumerable<string> HelperFunctionsFor(PackageProject project)
    {
        var plans = Enum.GetValues<DeploymentType>().Select(t => PlanFor(project, t)).ToList();
        var needMsi = plans.Any(p => p.UsesPercentage);
        var needProcess = plans.Any(p => p.UsesProcessTimer);
        var needStepPercentages = plans.Any(p => p.UsesStepPercentages);
        var needUpdate = plans.Any(p => p.UsesStages || p.UsesStepPercentages);
        if (!needMsi && !needProcess && !needUpdate)
        {
            yield break;
        }

        yield return ProgressBaseFunction;
        if (needMsi || needUpdate)
        {
            yield return FormatMessageFunction;
        }

        if (needUpdate)
        {
            yield return UpdateProgressFunction;
        }

        if (needMsi || needProcess)
        {
            yield return CompleteExitCodeFunction;
        }

        if (needMsi)
        {
            yield return InvokeMsiFunction;
        }

        if (needProcess)
        {
            yield return needStepPercentages ? InvokeProcessFunction : InvokeProcessElapsedOnlyFunction;
        }
    }

    public const string ProgressBaseFunction = """
        function Get-PackwrightProgressBase
        {
            param
            (
                [string]$Message = '',
                [string]$Detail = ''
            )

            $resolvedMessage = $Message
            $resolvedDetail = $Detail
            if ([string]::IsNullOrWhiteSpace($resolvedMessage) -or [string]::IsNullOrWhiteSpace($resolvedDetail))
            {
                try
                {
                    $strings = Get-ADTStringTable
                    $deployKey = [string]$adtSession.DeploymentType
                    if ([string]::IsNullOrWhiteSpace($resolvedMessage) -and $null -ne $strings -and $null -ne $strings['ProgressPrompt'] -and $null -ne $strings['ProgressPrompt']['Message'])
                    {
                        $resolvedMessage = [string]$strings['ProgressPrompt']['Message'][$deployKey]
                    }
                    if ([string]::IsNullOrWhiteSpace($resolvedDetail) -and $null -ne $strings -and $null -ne $strings['ProgressPrompt'] -and $null -ne $strings['ProgressPrompt']['MessageDetail'])
                    {
                        $resolvedDetail = [string]$strings['ProgressPrompt']['MessageDetail'][$deployKey]
                    }
                }
                catch { }
            }

            if ([string]::IsNullOrWhiteSpace($resolvedMessage))
            {
                $resolvedMessage = switch ([string]$adtSession.DeploymentType)
                {
                    'Uninstall' { 'Uninstalling…' }
                    'Repair' { 'Repairing…' }
                    default { 'Installing…' }
                }
            }

            if ([string]::IsNullOrWhiteSpace($resolvedDetail))
            {
                $resolvedDetail = 'This window closes automatically when finished.'
            }

            return @{ Message = $resolvedMessage; Detail = $resolvedDetail }
        }
        """;

    public const string FormatMessageFunction = """
        function Format-PackwrightProgressMessage
        {
            param
            (
                [string]$Message,
                [int]$Percent
            )

            $clamped = [Math]::Max(0, [Math]::Min(100, $Percent))
            $trimmed = $Message.TrimEnd()
            if ($trimmed.EndsWith([char]0x2026) -or $trimmed.EndsWith('...'))
            {
                return "$trimmed $clamped%"
            }

            return "$trimmed ($clamped%)"
        }
        """;

    public const string UpdateProgressFunction = """
        function Update-PackwrightProgress
        {
            param
            (
                [Nullable[int]]$Percent = $null,
                [string]$StatusMessage = '',
                [string]$StatusMessageDetail = ''
            )

            if ($adtSession.IsSilent()) { return }
            $base = Get-PackwrightProgressBase -Message $StatusMessage -Detail $StatusMessageDetail
            $params = @{ StatusMessageDetail = $base.Detail }
            if ($null -ne $Percent)
            {
                $clamped = [Math]::Max(0, [Math]::Min(100, [int]$Percent))
                $params.StatusMessage = Format-PackwrightProgressMessage -Message $base.Message -Percent $clamped
                $params.StatusBarPercentage = [double]$clamped
            }
            else
            {
                $params.StatusMessage = $base.Message
            }

            Show-ADTInstallationProgress @params
        }
        """;

    public const string CompleteExitCodeFunction = """
        function Complete-PackwrightExitCode
        {
            param
            (
                [int]$ExitCode,
                [int[]]$SuccessExitCodes = @(),
                [int[]]$RebootExitCodes = @(),
                [string[]]$IgnoreExitCodes = @(),
                [string]$Detail = '',
                [switch]$ThrowOnFailure
            )

            $script:packwrightExitCompleted = $false
            $ignored = $false
            foreach ($code in $IgnoreExitCodes)
            {
                if ($code -eq '*' -or $code -eq [string]$ExitCode)
                {
                    $ignored = $true
                    break
                }
            }

            if ($ignored)
            {
                Write-ADTLogEntry -Message "Exit code [$ExitCode] is ignored; continuing."
                $script:packwrightExitCompleted = $true
                return
            }

            $successList = if ($SuccessExitCodes.Count -gt 0) { $SuccessExitCodes } else { @($adtSession.AppSuccessExitCodes) }
            if ($successList -contains $ExitCode)
            {
                Write-ADTLogEntry -Message "Execution completed successfully with exit code [$ExitCode]."
                $script:packwrightExitCompleted = $true
                return
            }

            $rebootList = if ($RebootExitCodes.Count -gt 0) { $RebootExitCodes } else { @($adtSession.AppRebootExitCodes) }
            if ($rebootList -contains $ExitCode)
            {
                Write-ADTLogEntry -Message "Execution completed with reboot exit code [$ExitCode].$Detail" -Severity 2
                if (-not $adtSession.SuppressRebootPassThru)
                {
                    $adtSession.SetExitCode($ExitCode)
                }
                $script:packwrightExitCompleted = $true
                return
            }

            $failureMessage = "Execution failed with exit code [$ExitCode].$Detail"
            Write-ADTLogEntry -Message $failureMessage -Severity 3
            if ($ThrowOnFailure)
            {
                if ($null -ne $adtSession -and $adtSession.PSObject.Methods['SetExitCode'])
                {
                    $adtSession.SetExitCode($ExitCode)
                }
                throw $failureMessage
            }

            Close-ADTSession -ExitCode $ExitCode
        }
        """;

    public const string InvokeMsiFunction = """
        function Invoke-PackwrightMsi
        {
            [CmdletBinding()]
            param
            (
                [string]$Action = 'Install',
                [string]$FilePath = '',
                [string]$ProductCode = '',
                [string[]]$Transforms = @(),
                [string[]]$ArgumentList = @(),
                [string[]]$AdditionalArgumentList = @(),
                [string[]]$Patches = @(),
                [string]$LogFileName = '',
                [string]$RepairMode = '',
                [switch]$RepairFromSource,
                [switch]$SkipMSIAlreadyInstalledCheck,
                [switch]$IncludeUpdatesAndHotfixes,
                [switch]$SecureArgumentList,
                [switch]$NoWait,
                [string]$WorkingDirectory = '',
                [string]$PriorityClass = '',
                [int[]]$SuccessExitCodes = @(),
                [int[]]$RebootExitCodes = @(),
                [string[]]$IgnoreExitCodes = @(),
                [int]$ProgressStart = 0,
                [int]$ProgressEnd = 100,
                [string]$ProgressMessage = '',
                [string]$ProgressDetail = '',
                [switch]$ThrowOnFailure
            )

            $msiParams = @{} + $PSBoundParameters
            foreach ($k in @('ProgressStart', 'ProgressEnd', 'ProgressMessage', 'ProgressDetail', 'ThrowOnFailure'))
            {
                $null = $msiParams.Remove($k)
            }

            if ($adtSession.IsSilent() -or $NoWait -or $Action -notin @('Install', 'Uninstall', 'Repair') -or
                ![string]::IsNullOrWhiteSpace($WorkingDirectory) -or ![string]::IsNullOrWhiteSpace($PriorityClass))
            {
                Start-ADTMsiProcess @msiParams
                return
            }

            $useProductCode = $false
            $target = ''
            $msiFolder = $adtSession.DirFiles
            if (![string]::IsNullOrWhiteSpace($FilePath))
            {
                $target = if ([System.IO.Path]::IsPathRooted($FilePath)) { $FilePath } else { Join-Path -Path $adtSession.DirFiles -ChildPath $FilePath }
                if (!(Test-Path -LiteralPath $target -PathType Leaf))
                {
                    Start-ADTMsiProcess @msiParams
                    return
                }
                $msiFolder = Split-Path -Path $target -Parent
            }
            elseif (![string]::IsNullOrWhiteSpace($ProductCode))
            {
                $useProductCode = $true
                $target = $ProductCode.Trim()
            }
            else
            {
                Start-ADTMsiProcess @msiParams
                return
            }

            $adtConfig = Get-ADTConfig
            $rawArgs = if ($PSBoundParameters.ContainsKey('ArgumentList'))
            {
                @($ArgumentList)
            }
            elseif ($Action -eq 'Uninstall')
            {
                @($adtConfig.MSI.UninstallParams)
            }
            else
            {
                @($adtConfig.MSI.InstallParams)
            }

            if ($PSBoundParameters.ContainsKey('AdditionalArgumentList'))
            {
                $rawArgs = @($rawArgs) + @($AdditionalArgumentList)
            }

            $propTokens = New-Object 'System.Collections.Generic.List[string]'
            $addNoRestart = $false
            foreach ($entry in $rawArgs)
            {
                if ([string]::IsNullOrWhiteSpace($entry)) { continue }
                if ((($entry.Split('"').Count - 1) % 2) -ne 0)
                {
                    Start-ADTMsiProcess @msiParams
                    return
                }
                foreach ($m in [regex]::Matches($entry, '[^"\s]*(?:"[^"]*"[^"\s]*)*'))
                {
                    $token = $m.Value
                    if ([string]::IsNullOrWhiteSpace($token)) { continue }
                    if ($token -match '^(?i)[-/](q[nrbuf]?[+!-]*|quiet|passive)$') { continue }
                    if ($token -match '^(?i)[-/]norestart$')
                    {
                        $addNoRestart = $true
                        continue
                    }
                    if ($token -match '^[-/]')
                    {
                        Start-ADTMsiProcess @msiParams
                        return
                    }
                    $propTokens.Add($token)
                }
            }

            if ($addNoRestart -and -not ($propTokens | Where-Object { $_ -match '^(?i)REBOOT=' }))
            {
                $propTokens.Add('REBOOT=ReallySuppress')
            }

            $resolvedTransforms = New-Object 'System.Collections.Generic.List[string]'
            foreach ($tr in $Transforms)
            {
                if ([string]::IsNullOrWhiteSpace($tr)) { continue }
                $resolved = if ($tr.StartsWith(':') -or [System.IO.Path]::IsPathRooted($tr)) { $tr } elseif (Test-Path -LiteralPath (Join-Path -Path $msiFolder -ChildPath $tr) -PathType Leaf) { Join-Path -Path $msiFolder -ChildPath $tr } else { Join-Path -Path $adtSession.DirFiles -ChildPath $tr }
                $resolvedTransforms.Add($resolved)
            }
            if ($resolvedTransforms.Count -gt 0)
            {
                $propTokens.Add('TRANSFORMS="' + ($resolvedTransforms -join ';') + '"')
            }

            $resolvedPatches = New-Object 'System.Collections.Generic.List[string]'
            foreach ($pt in $Patches)
            {
                if ([string]::IsNullOrWhiteSpace($pt)) { continue }
                $resolved = if ([System.IO.Path]::IsPathRooted($pt)) { $pt } elseif (Test-Path -LiteralPath (Join-Path -Path $msiFolder -ChildPath $pt) -PathType Leaf) { Join-Path -Path $msiFolder -ChildPath $pt } else { Join-Path -Path $adtSession.DirFiles -ChildPath $pt }
                $resolvedPatches.Add($resolved)
            }
            if ($resolvedPatches.Count -gt 0)
            {
                $propTokens.Add('PATCH="' + ($resolvedPatches -join ';') + '"')
            }

            if ($Action -eq 'Uninstall' -and -not $useProductCode -and -not ($propTokens | Where-Object { $_ -match '^(?i)REMOVE=' }))
            {
                $propTokens.Insert(0, 'REMOVE=ALL')
            }
            elseif ($Action -eq 'Repair')
            {
                $reinstallMode = if ($RepairMode -eq 'Reinstall' -or $RepairFromSource) { 'vomus' } else { 'omus' }
                if (-not ($propTokens | Where-Object { $_ -match '^(?i)REINSTALLMODE=' }))
                {
                    $propTokens.Insert(0, "REINSTALLMODE=$reinstallMode")
                }
                if (-not ($propTokens | Where-Object { $_ -match '^(?i)REINSTALL=' }))
                {
                    $propTokens.Insert(0, 'REINSTALL=ALL')
                }
            }

            $base = Get-PackwrightProgressBase -Message $ProgressMessage -Detail $ProgressDetail

            if ($Action -eq 'Install' -and -not $SkipMSIAlreadyInstalledCheck -and -not $useProductCode -and -not ($propTokens | Where-Object { $_ -match '^(?i)REINSTALL=' }))
            {
                try
                {
                    $tableParams = @{ LiteralPath = $target; Table = 'Property' }
                    if ($resolvedTransforms.Count -gt 0) { $tableParams.TransformPath = $resolvedTransforms.ToArray() }
                    $msiProps = Get-ADTMsiTableProperty @tableParams
                    $codeText = if ($null -ne $msiProps -and $msiProps.ContainsKey('ProductCode')) { [string]$msiProps['ProductCode'] } else { '' }
                    $parsedGuid = [Guid]::Empty
                    if (![string]::IsNullOrWhiteSpace($codeText) -and [Guid]::TryParse($codeText, [ref]$parsedGuid))
                    {
                        $appCheck = @{ ProductCode = $parsedGuid }
                        if ($IncludeUpdatesAndHotfixes) { $appCheck.IncludeUpdatesAndHotfixes = $true }
                        # As Start-ADTMsiProcess does from toolkit 4.2 on: an MSI hidden from Installed apps is still installed.
                        if ((Get-Command -Name Get-ADTApplication).Parameters.ContainsKey('Force')) { $appCheck.Force = $true }
                        if (Get-ADTApplication @appCheck)
                        {
                            Write-ADTLogEntry -Message "The MSI [$target] is already installed. Skipping action [Install]."
                            Show-ADTInstallationProgress -StatusMessage (Format-PackwrightProgressMessage -Message $base.Message -Percent $ProgressEnd) -StatusMessageDetail $base.Detail -StatusBarPercentage ([double]$ProgressEnd)
                            return
                        }
                    }
                }
                catch { }
            }
            elseif ($Action -in @('Uninstall', 'Repair') -and -not $SkipMSIAlreadyInstalledCheck)
            {
                try
                {
                    $codeText = if ($useProductCode) { $target } else { '' }
                    if ([string]::IsNullOrWhiteSpace($codeText))
                    {
                        $tableParams = @{ LiteralPath = $target; Table = 'Property' }
                        if ($resolvedTransforms.Count -gt 0) { $tableParams.TransformPath = $resolvedTransforms.ToArray() }
                        $msiProps = Get-ADTMsiTableProperty @tableParams
                        if ($null -ne $msiProps -and $msiProps.ContainsKey('ProductCode')) { $codeText = [string]$msiProps['ProductCode'] }
                    }
                    $parsedGuid = [Guid]::Empty
                    if (![string]::IsNullOrWhiteSpace($codeText) -and [Guid]::TryParse($codeText, [ref]$parsedGuid))
                    {
                        $appCheck = @{ ProductCode = $parsedGuid }
                        if ($IncludeUpdatesAndHotfixes) { $appCheck.IncludeUpdatesAndHotfixes = $true }
                        # As Start-ADTMsiProcess does from toolkit 4.2 on: an MSI hidden from Installed apps is still installed.
                        if ((Get-Command -Name Get-ADTApplication).Parameters.ContainsKey('Force')) { $appCheck.Force = $true }
                        if (-not (Get-ADTApplication @appCheck))
                        {
                            Write-ADTLogEntry -Message "The MSI product [$codeText] is not installed. Skipping action [$Action]."
                            Show-ADTInstallationProgress -StatusMessage (Format-PackwrightProgressMessage -Message $base.Message -Percent $ProgressEnd) -StatusMessageDetail $base.Detail -StatusBarPercentage ([double]$ProgressEnd)
                            return
                        }
                    }
                }
                catch { }
            }

            if (-not ('PackwrightMsiRunner' -as [type]))
            {
                try
                {
                    Add-Type -Language CSharp -TypeDefinition @'
        using System;
        using System.Globalization;
        using System.Runtime.InteropServices;
        using System.Threading;

        public sealed class PackwrightMsiRunner
        {
            public const int INSTALLSTATE_ABSENT = 2;
            public const int INSTALLSTATE_DEFAULT = 5;

            private const uint INSTALLUILEVEL_NONE = 2;
            private const int INSTALLLEVEL_DEFAULT = 0;
            private const uint INSTALLMESSAGE_ACTIONSTART = 0x08000000;
            private const uint INSTALLMESSAGE_ACTIONDATA = 0x09000000;
            private const uint INSTALLMESSAGE_PROGRESS = 0x0A000000;
            private const uint UI_FILTER = 0x00000100 | 0x00000200 | 0x00000400;
            private const uint LOG_VERBOSE = 0x00001FDF;

            [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
            private delegate int InstallUIHandler(IntPtr context, uint messageType, [MarshalAs(UnmanagedType.LPWStr)] string message);

            [DllImport("msi.dll", CharSet = CharSet.Unicode)]
            private static extern uint MsiSetInternalUI(uint dwUILevel, IntPtr phWnd);

            [DllImport("msi.dll", CharSet = CharSet.Unicode)]
            private static extern uint MsiEnableLogW(uint dwLogMode, string szLogFile, uint dwLogAttributes);

            [DllImport("msi.dll", CharSet = CharSet.Unicode)]
            private static extern IntPtr MsiSetExternalUIW(InstallUIHandler puiHandler, uint dwMessageFilter, IntPtr pvContext);

            [DllImport("msi.dll", CharSet = CharSet.Unicode)]
            private static extern uint MsiInstallProductW(string szPackagePath, string szCommandLine);

            [DllImport("msi.dll", CharSet = CharSet.Unicode)]
            private static extern uint MsiConfigureProductExW(string szProduct, int iInstallLevel, int eInstallState, string szCommandLine);

            private readonly object _sync = new object();
            private long _total;
            private long _current;
            private long _actionDataTicks;
            private bool _enableActionData;
            private bool _forward = true;
            private int _execPhaseCount;
            private int _phaseBasePercent;
            private int _percent;
            private string _actionText = string.Empty;
            private volatile bool _completed;
            private int _exitCode;
            private string _error = string.Empty;
            private Thread _thread;

            public int Percent { get { lock (_sync) { return _percent; } } }
            public string ActionText { get { lock (_sync) { return _actionText; } } }
            public bool IsCompleted { get { return _completed; } }
            public int ExitCode { get { lock (_sync) { return _exitCode; } } }
            public string Error { get { lock (_sync) { return _error; } } }

            public void Start(string target, bool useProductCode, int installState, string properties, string logPath, uint logMode, uint logAttributes)
            {
                _thread = new Thread(delegate() { Run(target, useProductCode, installState, properties, logPath, logMode, logAttributes); });
                _thread.IsBackground = true;
                _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
            }

            public static bool TryParseLogOptions(string options, out uint logMode, out uint logAttributes)
            {
                logMode = LOG_VERBOSE;
                logAttributes = 0;
                if (string.IsNullOrEmpty(options)) { return true; }
                string trimmed = options.Trim();
                if (trimmed.Length == 0) { return true; }
                if (trimmed.Length < 3 || (trimmed[0] != '/' && trimmed[0] != '-') || (trimmed[1] != 'L' && trimmed[1] != 'l'))
                {
                    return false;
                }
                uint mode = 0;
                uint attrs = 0;
                for (int i = 2; i < trimmed.Length; i++)
                {
                    char ch = char.ToLowerInvariant(trimmed[i]);
                    switch (ch)
                    {
                        case 'm': mode |= 0x00000001; break;
                        case 'e': mode |= 0x00000002; break;
                        case 'w': mode |= 0x00000004; break;
                        case 'u': mode |= 0x00000008; break;
                        case 'i': mode |= 0x00000010; break;
                        case 'o': mode |= 0x00000080; break;
                        case 'a': mode |= 0x00000100; break;
                        case 'r': mode |= 0x00000200; break;
                        case 'p': mode |= 0x00000400; break;
                        case 'c': mode |= 0x00000800; break;
                        case 'v': mode |= 0x00001000; break;
                        case 'x': mode |= 0x00002000; break;
                        case '*': mode |= 0x00000FDF; break;
                        case '+': attrs |= 0x00000001; break;
                        case '!': attrs |= 0x00000002; break;
                        default: return false;
                    }
                }
                if (mode == 0) { return false; }
                logMode = mode;
                logAttributes = attrs;
                return true;
            }

            public void Wait()
            {
                if (_thread != null) { _thread.Join(); }
            }

            private void Run(string target, bool useProductCode, int installState, string properties, string logPath, uint logMode, uint logAttributes)
            {
                uint prevUi = MsiSetInternalUI(INSTALLUILEVEL_NONE, IntPtr.Zero);
                bool logEnabled = false;
                InstallUIHandler handler = new InstallUIHandler(OnExternalUI);
                try
                {
                    if (!string.IsNullOrEmpty(logPath) && logMode != 0)
                    {
                        logEnabled = (MsiEnableLogW(logMode, logPath, logAttributes) == 0);
                    }
                    MsiSetExternalUIW(handler, UI_FILTER, IntPtr.Zero);
                    uint code = useProductCode
                        ? MsiConfigureProductExW(target, INSTALLLEVEL_DEFAULT, installState, properties)
                        : MsiInstallProductW(target, properties);
                    lock (_sync) { _exitCode = unchecked((int)code); }
                }
                catch (Exception ex)
                {
                    lock (_sync)
                    {
                        _exitCode = -1;
                        _error = ex.Message;
                    }
                }
                finally
                {
                    MsiSetExternalUIW(null, 0, IntPtr.Zero);
                    GC.KeepAlive(handler);
                    if (logEnabled) { MsiEnableLogW(0, null, 0); }
                    MsiSetInternalUI(prevUi, IntPtr.Zero);
                    _completed = true;
                }
            }

            private int OnExternalUI(IntPtr context, uint messageType, string message)
            {
                ProcessMessage(messageType, message);
                return 0;
            }

            public void ProcessMessage(uint messageType, string message)
            {
                if (string.IsNullOrEmpty(message)) { return; }
                uint kind = messageType & 0xFF000000;
                lock (_sync)
                {
                    if (kind == INSTALLMESSAGE_ACTIONSTART)
                    {
                        string text = ParseActionStart(message);
                        if (!string.IsNullOrEmpty(text)) { _actionText = text; }
                        return;
                    }
                    if (kind == INSTALLMESSAGE_ACTIONDATA)
                    {
                        if (_enableActionData && _actionDataTicks > 0)
                        {
                            _current += _forward ? _actionDataTicks : -_actionDataTicks;
                            RecalculatePercent();
                        }
                        return;
                    }
                    if (kind == INSTALLMESSAGE_PROGRESS)
                    {
                        long f1, f2, f3, f4;
                        if (!TryParseProgressFields(message, out f1, out f2, out f3, out f4)) { return; }
                        if (f1 == 0)
                        {
                            _total = f2 > 0 ? f2 : 0;
                            _forward = (f3 == 0);
                            _current = _forward ? 0 : _total;
                            _enableActionData = false;
                            _actionDataTicks = 0;
                            if (f4 == 1)
                            {
                                _execPhaseCount++;
                                _phaseBasePercent = _percent > 15 ? _percent : 15;
                                if (_percent < _phaseBasePercent) { _percent = _phaseBasePercent; }
                            }
                            else if (_execPhaseCount > 0)
                            {
                                _phaseBasePercent = _percent;
                            }
                        }
                        else if (f1 == 1)
                        {
                            _actionDataTicks = f2 > 0 ? f2 : 0;
                            _enableActionData = (f3 != 0);
                        }
                        else if (f1 == 2)
                        {
                            _current += _forward ? f2 : -f2;
                            RecalculatePercent();
                        }
                        else if (f1 == 3)
                        {
                            if (f2 > 0) { _total += f2; }
                            RecalculatePercent();
                        }
                    }
                }
            }

            private void RecalculatePercent()
            {
                if (_total <= 0) { return; }
                double ratio = (double)_current / (double)_total;
                if (ratio < 0.0) { ratio = 0.0; }
                else if (ratio > 1.0) { ratio = 1.0; }

                int low;
                int high;
                if (_execPhaseCount == 0)
                {
                    low = 0;
                    high = 15;
                }
                else if (_execPhaseCount == 1)
                {
                    low = _phaseBasePercent;
                    high = 95;
                }
                else
                {
                    low = _phaseBasePercent;
                    high = 99;
                }

                int candidate = low + (int)Math.Round((high - low) * ratio);
                if (candidate < 0) { candidate = 0; }
                else if (candidate > 99) { candidate = 99; }

                if (_forward)
                {
                    if (candidate > _percent) { _percent = candidate; }
                }
                else
                {
                    _percent = candidate;
                }
            }

            public static string ParseActionStart(string message)
            {
                if (string.IsNullOrEmpty(message)) { return string.Empty; }
                int colon = message.IndexOf(": ", StringComparison.Ordinal);
                if (colon < 0 || colon + 2 >= message.Length) { return string.Empty; }
                int dot = message.IndexOf(". ", colon + 2, StringComparison.Ordinal);
                if (dot < 0 || dot + 2 >= message.Length) { return string.Empty; }
                string actionName = message.Substring(colon + 2, dot - colon - 2).Trim();
                if (actionName.Length == 0 || actionName.IndexOf(' ') >= 0) { return string.Empty; }
                return message.Substring(dot + 2).Trim();
            }

            public static bool TryParseProgressFields(string message, out long f1, out long f2, out long f3, out long f4)
            {
                f1 = 0;
                f2 = 0;
                f3 = 0;
                f4 = 0;
                bool has1 = false;
                bool has2 = false;
                string[] parts = message.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i + 1 < parts.Length; i++)
                {
                    string key = parts[i];
                    long val;
                    if (key == "1:" && long.TryParse(parts[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
                    {
                        f1 = val;
                        has1 = true;
                        i++;
                    }
                    else if (key == "2:" && long.TryParse(parts[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
                    {
                        f2 = val;
                        has2 = true;
                        i++;
                    }
                    else if (key == "3:" && long.TryParse(parts[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
                    {
                        f3 = val;
                        i++;
                    }
                    else if (key == "4:" && long.TryParse(parts[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
                    {
                        f4 = val;
                        i++;
                    }
                }
                return has1 && has2;
            }
        }
        '@
                }
                catch
                {
                    Write-ADTLogEntry -Message "Live MSI progress is unavailable ($($_.Exception.Message)); falling back to Start-ADTMsiProcess."
                    Start-ADTMsiProcess @msiParams
                    return
                }
            }

            $mutexSeconds = if ($null -ne $adtConfig.MSI.MutexWaitTime) { [int]$adtConfig.MSI.MutexWaitTime } else { 600 }
            if (-not (Test-ADTMutexAvailability -MutexName 'Global\_MSIExecute' -MutexWaitTime ([TimeSpan]::FromSeconds($mutexSeconds))))
            {
                Write-ADTLogEntry -Message 'Another Windows Installer operation is still running; falling back to Start-ADTMsiProcess.' -Severity 2
                Start-ADTMsiProcess @msiParams
                return
            }

            $disableLoggingProp = $adtSession.PSObject.Properties['DisableLogging']
            $disableLogging = ($null -ne $disableLoggingProp -and [bool]$disableLoggingProp.Value)

            $logMode = [uint32]0x00001FDF
            $logAttributes = [uint32]0
            $logFile = ''
            if (-not $disableLogging)
            {
                $loggingOptions = if ($null -ne $adtConfig.MSI -and $null -ne $adtConfig.MSI.LoggingOptions)
                {
                    [string]$adtConfig.MSI.LoggingOptions
                }
                else
                {
                    ''
                }

                if (![string]::IsNullOrWhiteSpace($loggingOptions) -and -not [PackwrightMsiRunner]::TryParseLogOptions($loggingOptions, [ref]$logMode, [ref]$logAttributes))
                {
                    Write-ADTLogEntry -Message "Custom MSI logging options [$loggingOptions] are not supported by live progress; falling back to Start-ADTMsiProcess."
                    Start-ADTMsiProcess @msiParams
                    return
                }

                $logDir = if ($adtSession.RequireAdmin -and ![string]::IsNullOrWhiteSpace([string]$adtConfig.MSI.LogPath))
                {
                    [string]$adtConfig.MSI.LogPath
                }
                elseif (-not $adtSession.RequireAdmin -and ![string]::IsNullOrWhiteSpace([string]$adtConfig.MSI.LogPathNoAdminRights))
                {
                    [string]$adtConfig.MSI.LogPathNoAdminRights
                }
                else
                {
                    [string]$adtSession.LogPath
                }

                if (![string]::IsNullOrWhiteSpace($logDir))
                {
                    $null = New-Item -Path $logDir -ItemType Directory -Force
                    $fileName = if (![string]::IsNullOrWhiteSpace($LogFileName))
                    {
                        if ($LogFileName.EndsWith('.log', [StringComparison]::OrdinalIgnoreCase)) { $LogFileName } else { "$LogFileName.log" }
                    }
                    else
                    {
                        $stem = if ($useProductCode) { $target.Trim('{}') } else { [System.IO.Path]::GetFileNameWithoutExtension($target) }
                        $prefix = if (![string]::IsNullOrWhiteSpace([string]$adtSession.InstallName)) { "$($adtSession.InstallName)_" } else { '' }
                        (Remove-ADTInvalidFileNameChars -Name "${prefix}${stem}_${Action}.log")
                    }
                    $logFile = Join-Path -Path $logDir -ChildPath $fileName
                }
            }

            $propertyLine = ($propTokens.ToArray() -join ' ')
            $loggedProps = if ($SecureArgumentList) { '(parameters hidden)' } else { $propertyLine }
            Write-ADTLogEntry -Message "Running Windows Installer [$Action] on [$target] with properties [$loggedProps] and live progress."
            if (![string]::IsNullOrWhiteSpace($logFile))
            {
                Write-ADTLogEntry -Message "MSI log file: [$logFile]."
            }

            $installState = if ($Action -eq 'Uninstall') { [PackwrightMsiRunner]::INSTALLSTATE_ABSENT } else { [PackwrightMsiRunner]::INSTALLSTATE_DEFAULT }
            Show-ADTInstallationProgress -StatusMessage (Format-PackwrightProgressMessage -Message $base.Message -Percent $ProgressStart) -StatusMessageDetail $base.Detail -StatusBarPercentage ([double]$ProgressStart)

            $runner = New-Object PackwrightMsiRunner
            $runner.Start($target, $useProductCode, $installState, $propertyLine, $logFile, $logMode, $logAttributes)

            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $lastShownPct = $ProgressStart
            $lastShownAction = ''
            $lastUpdateMs = 0L
            $maxRunningPct = if ($ProgressEnd -ge 100) { 99 } else { $ProgressEnd }

            while (-not $runner.IsCompleted)
            {
                Start-Sleep -Milliseconds 200
                $localPct = $runner.Percent
                $overall = $ProgressStart + [int][Math]::Round(($ProgressEnd - $ProgressStart) * ($localPct / 100.0))
                if ($overall -lt $ProgressStart) { $overall = $ProgressStart }
                elseif ($overall -gt $maxRunningPct) { $overall = $maxRunningPct }

                $act = $runner.ActionText
                $elapsedMs = $sw.ElapsedMilliseconds
                $pctChanged = ($overall -ne $lastShownPct) -and ([Math]::Abs($overall - $lastShownPct) -ge 2 -or ($elapsedMs - $lastUpdateMs) -ge 600)
                $actChanged = ($act -ne $lastShownAction) -and ![string]::IsNullOrWhiteSpace($act) -and ($elapsedMs - $lastUpdateMs) -ge 800
                if ($pctChanged -or $actChanged)
                {
                    $lastShownPct = $overall
                    if (![string]::IsNullOrWhiteSpace($act)) { $lastShownAction = $act }
                    $lastUpdateMs = $elapsedMs
                    $detail = if (![string]::IsNullOrWhiteSpace($act)) { $act } else { $base.Detail }
                    Show-ADTInstallationProgress -StatusMessage (Format-PackwrightProgressMessage -Message $base.Message -Percent $overall) -StatusMessageDetail $detail -StatusBarPercentage ([double]$overall)
                }
            }

            $runner.Wait()
            if (![string]::IsNullOrWhiteSpace($runner.Error))
            {
                Write-ADTLogEntry -Message "Live MSI progress failed ($($runner.Error)); falling back to Start-ADTMsiProcess." -Severity 2
                Start-ADTMsiProcess @msiParams
                return
            }

            $exitCode = [int]$runner.ExitCode
            $msiMsg = ''
            if ($exitCode -ge 0)
            {
                try
                {
                    $desc = Get-ADTMsiExitCodeMessage -MsiExitCode ([uint32]$exitCode)
                    if (![string]::IsNullOrWhiteSpace($desc)) { $msiMsg = " $desc" }
                }
                catch { }
            }

            $effectiveSuccess = if ($SuccessExitCodes.Count -gt 0) { @($SuccessExitCodes) } else { @($adtSession.AppSuccessExitCodes) }
            if ($Action -eq 'Uninstall')
            {
                foreach ($absentCode in @(1605, 1614))
                {
                    if (-not ($effectiveSuccess -contains $absentCode))
                    {
                        $effectiveSuccess = @($effectiveSuccess) + @($absentCode)
                    }
                }
            }

            Complete-PackwrightExitCode -ExitCode $exitCode -SuccessExitCodes $effectiveSuccess -RebootExitCodes $RebootExitCodes -IgnoreExitCodes $IgnoreExitCodes -Detail $msiMsg -ThrowOnFailure:$ThrowOnFailure
            if ($script:packwrightExitCompleted)
            {
                Show-ADTInstallationProgress -StatusMessage (Format-PackwrightProgressMessage -Message $base.Message -Percent $ProgressEnd) -StatusMessageDetail $base.Detail -StatusBarPercentage ([double]$ProgressEnd)
            }
        }
        """;

    public const string InvokeProcessFunction = """
        function Invoke-PackwrightProcess
        {
            [CmdletBinding()]
            param
            (
                [string]$FilePath,
                [string[]]$ArgumentList = @(),
                [switch]$SecureArgumentList,
                [string]$WorkingDirectory = '',
                [string]$WindowStyle = '',
                [switch]$CreateNoWindow,
                [switch]$UseShellExecute,
                [switch]$WaitForMsiExec,
                [TimeSpan]$MsiExecWaitTime,
                [TimeSpan]$Timeout,
                [switch]$NoTerminateOnTimeout,
                [switch]$WaitForChildProcesses,
                [switch]$KillChildProcessesWithParent,
                [switch]$NoWait,
                [string]$PriorityClass = '',
                [int[]]$SuccessExitCodes = @(),
                [int[]]$RebootExitCodes = @(),
                [string[]]$IgnoreExitCodes = @(),
                [Nullable[int]]$ProgressPercent = $null,
                [string]$ProgressMessage = '',
                [string]$ProgressDetail = '',
                [switch]$ThrowOnFailure
            )

            $processParams = @{} + $PSBoundParameters
            foreach ($k in @('ProgressPercent', 'ProgressMessage', 'ProgressDetail', 'ThrowOnFailure'))
            {
                $null = $processParams.Remove($k)
            }

            if ($adtSession.IsSilent() -or $NoWait -or $PSBoundParameters.ContainsKey('Timeout') -or $NoTerminateOnTimeout)
            {
                Start-ADTProcess @processParams
                return
            }

            $launchParams = @{} + $processParams
            foreach ($k in @('SuccessExitCodes', 'RebootExitCodes', 'IgnoreExitCodes'))
            {
                $null = $launchParams.Remove($k)
            }

            $base = Get-PackwrightProgressBase -Message $ProgressMessage -Detail $ProgressDetail
            $hasCustomDetail = ![string]::IsNullOrWhiteSpace($ProgressDetail)

            $handle = Start-ADTProcess @launchParams -NoWait -PassThru
            if ($UseShellExecute -and $null -eq $handle)
            {
                return
            }
            $taskProp = if ($null -ne $handle) { $handle.PSObject.Properties['Task'] } else { $null }
            $task = if ($null -ne $taskProp) { $taskProp.Value } else { $null }
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $lastBucket = 0

            while ($null -ne $task -and -not $task.IsCompleted)
            {
                Start-Sleep -Milliseconds 250
                $elapsedSec = [int][Math]::Floor($sw.Elapsed.TotalSeconds)
                $bucket = [int][Math]::Floor($elapsedSec / 5)
                if ($bucket -gt $lastBucket)
                {
                    $lastBucket = $bucket
                    $elapsedText = if ($elapsedSec -ge 3600)
                    {
                        '{0}:{1:D2}:{2:D2}' -f [int][Math]::Floor($elapsedSec / 3600), [int][Math]::Floor(($elapsedSec % 3600) / 60), ($elapsedSec % 60)
                    }
                    else
                    {
                        '{0}:{1:D2}' -f [int][Math]::Floor($elapsedSec / 60), ($elapsedSec % 60)
                    }
                    $detail = if ($hasCustomDetail) { "$($base.Detail) · $elapsedText" } else { "Elapsed time: $elapsedText" }
                    $progressUpdate = @{ StatusMessageDetail = $detail }
                    if ($null -ne $ProgressPercent)
                    {
                        $clamped = [Math]::Max(0, [Math]::Min(100, [int]$ProgressPercent))
                        $progressUpdate.StatusMessage = Format-PackwrightProgressMessage -Message $base.Message -Percent $clamped
                        $progressUpdate.StatusBarPercentage = [double]$clamped
                    }
                    else
                    {
                        $progressUpdate.StatusMessage = $base.Message
                    }
                    Show-ADTInstallationProgress @progressUpdate
                }
            }

            $result = $null
            $exitCode = 0
            try
            {
                $result = if ($null -ne $task) { $task.GetAwaiter().GetResult() } elseif ($null -ne $handle -and $null -ne $handle.PSObject.Properties['ExitCode']) { $handle } else { $null }
                if ($null -ne $result)
                {
                    foreach ($streamName in @('StdOut', 'StdErr'))
                    {
                        $prop = $result.PSObject.Properties[$streamName]
                        if ($null -ne $prop -and $null -ne $prop.Value)
                        {
                            $lines = @($prop.Value | Where-Object { ![string]::IsNullOrWhiteSpace([string]$_) })
                            if ($lines.Count -gt 0)
                            {
                                Write-ADTLogEntry -Message "$streamName Output from Execution:`n$($lines -join "`n")"
                            }
                        }
                    }
                    $exitCode = [int]$result.ExitCode
                }
            }
            finally
            {
                if ($result -is [System.IDisposable]) { try { $result.Dispose() } catch { } }
            }
            Complete-PackwrightExitCode -ExitCode $exitCode -SuccessExitCodes $SuccessExitCodes -RebootExitCodes $RebootExitCodes -IgnoreExitCodes $IgnoreExitCodes -ThrowOnFailure:$ThrowOnFailure
        }
        """;

    private const string InvokeProcessElapsedOnlyFunction = """
        function Invoke-PackwrightProcess
        {
            [CmdletBinding()]
            param
            (
                [string]$FilePath,
                [string[]]$ArgumentList = @(),
                [switch]$SecureArgumentList,
                [string]$WorkingDirectory = '',
                [string]$WindowStyle = '',
                [switch]$CreateNoWindow,
                [switch]$UseShellExecute,
                [switch]$WaitForMsiExec,
                [TimeSpan]$MsiExecWaitTime,
                [TimeSpan]$Timeout,
                [switch]$NoTerminateOnTimeout,
                [switch]$WaitForChildProcesses,
                [switch]$KillChildProcessesWithParent,
                [switch]$NoWait,
                [string]$PriorityClass = '',
                [int[]]$SuccessExitCodes = @(),
                [int[]]$RebootExitCodes = @(),
                [string[]]$IgnoreExitCodes = @(),
                [string]$ProgressMessage = '',
                [string]$ProgressDetail = '',
                [switch]$ThrowOnFailure
            )

            $processParams = @{} + $PSBoundParameters
            foreach ($k in @('ProgressMessage', 'ProgressDetail', 'ThrowOnFailure'))
            {
                $null = $processParams.Remove($k)
            }

            if ($adtSession.IsSilent() -or $NoWait -or $PSBoundParameters.ContainsKey('Timeout') -or $NoTerminateOnTimeout)
            {
                Start-ADTProcess @processParams
                return
            }

            $launchParams = @{} + $processParams
            foreach ($k in @('SuccessExitCodes', 'RebootExitCodes', 'IgnoreExitCodes'))
            {
                $null = $launchParams.Remove($k)
            }

            $base = Get-PackwrightProgressBase -Message $ProgressMessage -Detail $ProgressDetail
            $hasCustomDetail = ![string]::IsNullOrWhiteSpace($ProgressDetail)

            $handle = Start-ADTProcess @launchParams -NoWait -PassThru
            if ($UseShellExecute -and $null -eq $handle)
            {
                return
            }
            $taskProp = if ($null -ne $handle) { $handle.PSObject.Properties['Task'] } else { $null }
            $task = if ($null -ne $taskProp) { $taskProp.Value } else { $null }
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $lastBucket = 0

            while ($null -ne $task -and -not $task.IsCompleted)
            {
                Start-Sleep -Milliseconds 250
                $elapsedSec = [int][Math]::Floor($sw.Elapsed.TotalSeconds)
                $bucket = [int][Math]::Floor($elapsedSec / 5)
                if ($bucket -gt $lastBucket)
                {
                    $lastBucket = $bucket
                    $elapsedText = if ($elapsedSec -ge 3600)
                    {
                        '{0}:{1:D2}:{2:D2}' -f [int][Math]::Floor($elapsedSec / 3600), [int][Math]::Floor(($elapsedSec % 3600) / 60), ($elapsedSec % 60)
                    }
                    else
                    {
                        '{0}:{1:D2}' -f [int][Math]::Floor($elapsedSec / 60), ($elapsedSec % 60)
                    }
                    $detail = if ($hasCustomDetail) { "$($base.Detail) · $elapsedText" } else { "Elapsed time: $elapsedText" }
                    Show-ADTInstallationProgress -StatusMessage $base.Message -StatusMessageDetail $detail
                }
            }

            $result = $null
            $exitCode = 0
            try
            {
                $result = if ($null -ne $task) { $task.GetAwaiter().GetResult() } elseif ($null -ne $handle -and $null -ne $handle.PSObject.Properties['ExitCode']) { $handle } else { $null }
                if ($null -ne $result)
                {
                    foreach ($streamName in @('StdOut', 'StdErr'))
                    {
                        $prop = $result.PSObject.Properties[$streamName]
                        if ($null -ne $prop -and $null -ne $prop.Value)
                        {
                            $lines = @($prop.Value | Where-Object { ![string]::IsNullOrWhiteSpace([string]$_) })
                            if ($lines.Count -gt 0)
                            {
                                Write-ADTLogEntry -Message "$streamName Output from Execution:`n$($lines -join "`n")"
                            }
                        }
                    }
                    $exitCode = [int]$result.ExitCode
                }
            }
            finally
            {
                if ($result -is [System.IDisposable]) { try { $result.Dispose() } catch { } }
            }
            Complete-PackwrightExitCode -ExitCode $exitCode -SuccessExitCodes $SuccessExitCodes -RebootExitCodes $RebootExitCodes -IgnoreExitCodes $IgnoreExitCodes -ThrowOnFailure:$ThrowOnFailure
        }
        """;
}
