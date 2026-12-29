using Packwright.Core.Analysis;
using Packwright.Core.Models;

namespace Packwright.Core.Generation;

/// <summary>
/// Writes a package's upgrade rules into the install. Everything is looked up and compared before the first dialog, so
/// a package that has to stop, or leaves a newer version alone, hasn't changed anything yet.
/// </summary>
internal static class UpgradeScript
{
    public static readonly IReadOnlyList<string> FunctionNames =
    [
        "ConvertTo-PackwrightVersion",
        "Get-PackwrightRelatedProduct",
        "Get-PackwrightUpgradeApp",
        "Remove-PackwrightUpgradeApp",
    ];

    /// <summary>The variables the install sets, which the importer has to recognise.</summary>
    public const string RulesVariable = "upgradeRules";

    public const string AppsVariable = "upgradeApps";

    /// <summary>Looks up the installed versions and stops, finishes or remembers what to remove.</summary>
    public static IEnumerable<string> CheckLines(PackageProject project, UpgradePlan plan)
    {
        yield return "## Check the installed versions before anything changes.";
        yield return $"${RulesVariable} = @(";
        foreach (var rule in plan.Rules)
        {
            yield return "    @{";
            foreach (var (name, value) in Values(rule, plan))
            {
                yield return $"        {name} = {value}";
            }

            yield return "    }";
        }

        yield return ")";
        var user = string.Equals(project.Intune.InstallExperience.Trim(), "user", StringComparison.OrdinalIgnoreCase);
        yield return $"${AppsVariable} = @(Get-PackwrightUpgradeApp -Rule ${RulesVariable}{(user ? " -CurrentUser" : string.Empty)})";
    }

    /// <summary>Uninstalls what the check found.</summary>
    public static IEnumerable<string> RemoveLines(PackageProject project, UpgradePlan plan)
    {
        if (plan.Older == OlderVersionAction.Remove && KnownInstallers.FindFor(project, InstallerSwitches.MainInstaller(project)?.Analysis) is { AfterInstall.Length: > 0 } known)
        {
            foreach (var line in StepEmitter.Emit(ProjectFactory.RepairStep(known)))
            {
                yield return line;
            }
        }

        yield return "## Uninstall the older versions and replaced apps the check found.";
        yield return $"Remove-PackwrightUpgradeApp -Application ${AppsVariable}";
    }

    private static IEnumerable<(string Name, string Value)> Values(UpgradeRule rule, UpgradePlan plan)
    {
        yield return ("Label", Ps.SingleQuote(rule.Label));
        yield return ("Name", Ps.SingleQuote(rule.NamePattern));
        yield return ("Publisher", Ps.SingleQuote(rule.PublisherPattern));
        yield return ("Key", Ps.SingleQuote(rule.EntryKey));
        yield return ("UpgradeCodes", List(rule.UpgradeCodes));
        yield return ("ProductCodes", List(rule.ProductCodes));
        yield return ("From", Ps.SingleQuote(rule.From));
        yield return ("Below", Ps.SingleQuote(rule.Below));
        yield return ("Older", Ps.SingleQuote(rule.IsApp && plan.Older == OlderVersionAction.Installer ? "Keep" : "Remove"));
        yield return ("Newer", Ps.SingleQuote(!rule.IsApp ? string.Empty : plan.Newer.ToString()));

        // The uninstall step's arguments can hold toolkit variables, as they do in the step. Those of a replaced app are plain text.
        Func<string, string> quote = rule.IsApp ? Ps.Quote : Ps.SingleQuote;
        yield return ("ArgumentList", quote(rule.Arguments));
        yield return ("AdditionalArgumentList", quote(rule.AdditionalArguments));
        yield return ("WaitForChildProcesses", rule.WaitForChildProcesses ? "$true" : "$false");
    }

    private static string List(IReadOnlyList<string> values) => $"@({string.Join(", ", values.Select(Ps.SingleQuote))})";

    public const string Functions = LookupFunctions + "\n\n" + RuleFunctions;

    /// <summary>Reads versions and MSI upgrade codes. The upgrade test in Windows Sandbox uses these too.</summary>
    public const string LookupFunctions = """
        function ConvertTo-PackwrightVersion([System.String]$Value)
        {
            # Reads 5.2 from "v5.2 (x64)" and "app 5.2", as the detection script does. Returns nothing for text without a version.
            $Value = $Value.Trim() -replace '^[^0-9]+(?=[0-9]+\.[0-9])', ''
            $clean = (($Value.Trim() -replace '^[vV](?=\d)', '') -replace '[^0-9\.].*$', '').Trim('.')
            $parts = @($clean -split '\.' | Where-Object { $_ -ne '' } | Select-Object -First 4)
            if ($parts.Count -eq 0) { return }
            while ($parts.Count -lt 4) { $parts += '0' }
            $parsed = $null
            if ([System.Version]::TryParse(($parts -join '.'), [ref]$parsed)) { return $parsed }
        }

        function Get-PackwrightRelatedProduct([System.String[]]$UpgradeCode, [System.Management.Automation.SwitchParameter]$CurrentUser)
        {
            # Windows Installer lists the products that share an upgrade code. It keeps codes with each part reversed.
            $order = 7, 6, 5, 4, 3, 2, 1, 0, 11, 10, 9, 8, 15, 14, 13, 12, 17, 16, 19, 18, 21, 20, 23, 22, 25, 24, 27, 26, 29, 28, 31, 30
            $roots = if ($CurrentUser) { @('Registry::HKEY_CURRENT_USER\Software\Microsoft\Installer\UpgradeCodes') }
            else { @('Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Installer\UpgradeCodes', 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UpgradeCodes') }
            foreach ($code in $UpgradeCode)
            {
                $hex = ([System.Guid]$code).ToString('N').ToUpperInvariant()
                $packed = -join ($order | ForEach-Object { $hex[$_] })
                $found = [System.Collections.Generic.HashSet[System.String]]::new([System.StringComparer]::OrdinalIgnoreCase)
                foreach ($root in $roots)
                {
                    $key = $null
                    try
                    {
                        $key = Get-Item -LiteralPath "$root\$packed" -ErrorAction Ignore
                        if ($null -eq $key) { continue }
                        foreach ($product in $key.GetValueNames())
                        {
                            if ($product -match '^[0-9A-Fa-f]{32}$')
                            {
                                $unpacked = ([System.Guid](-join ($order | ForEach-Object { $product[$_] }))).ToString('B').ToUpperInvariant()
                                if ($found.Add($unpacked)) { $unpacked }
                            }
                        }
                    }
                    finally
                    {
                        if ($key -is [System.IDisposable]) { try { $key.Dispose() } catch { } }
                    }
                }
            }
        }
        """;

    private const string RuleFunctions = """
        function Get-PackwrightUpgradeApp([System.Collections.Hashtable[]]$Rule, [System.Management.Automation.SwitchParameter]$CurrentUser)
        {
            # Returns the apps to uninstall. Closes the session first when the package has to stop or has nothing to do.
            $isSystem = [System.Security.Principal.WindowsIdentity]::GetCurrent().IsSystem
            $seen = [System.Collections.Generic.HashSet[System.String]]::new([System.StringComparer]::OrdinalIgnoreCase)
            $remove = [System.Collections.Generic.List[System.Object]]::new()
            foreach ($entry in $Rule)
            {
                $below = ConvertTo-PackwrightVersion $entry.Below
                $from = ConvertTo-PackwrightVersion $entry.From
                $codes = @(@($entry.ProductCodes) + @(if ($entry.UpgradeCodes) { Get-PackwrightRelatedProduct -UpgradeCode $entry.UpgradeCodes -CurrentUser:$CurrentUser }) | Where-Object { $_ })
                $byCode = @(if ($codes.Count -gt 0) { Get-ADTApplication -ProductCode $codes })
                $byName = @(if ($entry.Name -and ($entry.Publisher -or $entry.Key)) { Get-ADTApplication -Name $entry.Name -NameMatch Regex })
                $codePaths = @($byCode | ForEach-Object { [System.String]$_.PSPath })
                $problem = ''
                $newest = $null
                $newestText = ''
                foreach ($app in (@($byCode) + @($byName)))
                {
                    # A System package can't uninstall a copy in someone's profile, and a user package can't remove a PC-wide one.
                    $path = [System.String]$app.PSPath
                    # What an installer registered for the System account, as Python's does, is a PC-wide copy.
                    $isUserPath = (($path -like '*HKEY_CURRENT_USER*') -and !$isSystem) -or ($path -like '*HKEY_USERS\*')
                    if ($isUserPath -ne [System.Boolean]$CurrentUser -or $seen.Contains($path)) { continue }
                    $shownVersion = ([System.String]$app.DisplayVersion).Trim()
                    $text = if (!$shownVersion -or ([System.String]$app.DisplayName).IndexOf($shownVersion, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) { [System.String]$app.DisplayName } else { "$($app.DisplayName) $($app.DisplayVersion)" }
                    if ($codePaths -notcontains $path)
                    {
                        if ([System.String]::IsNullOrWhiteSpace($app.Publisher))
                        {
                            # An app that never writes a publisher is known by its own key.
                            if (!$entry.Key -or ($path -split '\\')[-1] -ne $entry.Key)
                            {
                                $problem = "[$text] has the same name but no publisher, so it can't be told apart from another app."
                                break
                            }
                        }
                        elseif (!$entry.Publisher -or $app.Publisher -notmatch $entry.Publisher)
                        {
                            Write-ADTLogEntry -Message "Leaving [$text] alone, as its publisher is [$($app.Publisher)]."
                            continue
                        }
                    }
                    $null = $seen.Add($path)

                    if ($null -ne $below -or $null -ne $from)
                    {
                        $installed = ConvertTo-PackwrightVersion ([System.String]$app.DisplayVersion)
                        if ($null -eq $installed)
                        {
                            $problem = "The version of [$text] can't be read, so it can't be compared."
                            break
                        }
                        if ($entry.Newer -and $installed -gt $below)
                        {
                            if ($null -eq $newest -or $installed -gt $newest) { $newest = $installed; $newestText = $text }
                            continue
                        }
                        if (($null -ne $below -and $installed -ge $below) -or ($null -ne $from -and $installed -lt $from))
                        {
                            Write-ADTLogEntry -Message "Leaving [$text] to the installer, as the upgrade rule for [$($entry.Label)] doesn't cover its version."
                            continue
                        }
                    }
                    if ($entry.Older -eq 'Remove')
                    {
                        $remove.Add([pscustomobject]@{ App = $app; Text = $text; Path = $path; Rule = $entry })
                    }
                }

                if ($problem)
                {
                    Write-ADTLogEntry -Message "$problem The package stopped before it changed anything." -Severity 3
                    Close-ADTSession -ExitCode 69002
                    return
                }
                if ($null -ne $newest -and $entry.Newer -eq 'Skip')
                {
                    Write-ADTLogEntry -Message "[$newestText] is newer than the version in this package, so nothing was changed."
                    Close-ADTSession -ExitCode 0
                    return
                }
                if ($null -ne $newest -and $entry.Newer -eq 'Stop')
                {
                    Write-ADTLogEntry -Message "[$newestText] is newer than the version in this package. The package stopped before it changed anything." -Severity 3
                    Close-ADTSession -ExitCode 69001
                    return
                }
            }
            return $remove
        }

        function Remove-PackwrightUpgradeApp([System.Object[]]$Application)
        {
            foreach ($item in $Application)
            {
                Write-ADTLogEntry -Message "Uninstalling [$($item.Text)] before the new version is installed."
                $uninstallParams = @{ ErrorAction = 'Stop' }
                if (-not $item.App.WindowsInstaller)
                {
                    if ($item.Rule.ArgumentList) { $uninstallParams.ArgumentList = $item.Rule.ArgumentList }
                    if ($item.Rule.AdditionalArgumentList) { $uninstallParams.AdditionalArgumentList = $item.Rule.AdditionalArgumentList }
                    if ($item.Rule.WaitForChildProcesses) { $uninstallParams.WaitForChildProcesses = $true }
                }
                $reason = ''
                $exitCodeBefore = $adtSession.GetExitCode()
                try
                {
                    # A 32-bit installer that ran as System wrote System32 in its entry, but Windows put its files in SysWOW64.
                    $registered = if (-not [System.String]::IsNullOrWhiteSpace($item.App.QuietUninstallStringFilePath)) { [System.String]$item.App.QuietUninstallStringFilePath } else { [System.String]$item.App.UninstallStringFilePath }
                    $redirected = $registered -replace '\\system32\\(?=config\\systemprofile\\)', '\SysWOW64\'
                    if ($uninstallParams.ArgumentList -and $redirected -ne $registered -and -not (Test-Path -LiteralPath $registered) -and (Test-Path -LiteralPath $redirected))
                    {
                        $redirectedArgs = if ($uninstallParams.AdditionalArgumentList) { "$($uninstallParams.ArgumentList) $($uninstallParams.AdditionalArgumentList)" } else { $uninstallParams.ArgumentList }
                        $redirectedParams = @{ FilePath = $redirected; ArgumentList = $redirectedArgs; ErrorAction = 'Stop' }
                        if ($uninstallParams.WaitForChildProcesses) { $redirectedParams.WaitForChildProcesses = $true }
                        Start-ADTProcess @redirectedParams
                    }
                    else { $item.App | Uninstall-ADTApplication @uninstallParams }
                }
                catch { $reason = " $($_.Exception.Message)" }

                # Some uninstallers hand over to a copy of themselves in the temporary folder and return early. The copy may
                # still delete files when the app is no longer listed, and those could be the new version's.
                $waitUntil = [System.DateTime]::UtcNow.AddMinutes(5)
                while (-not $reason -and ((Test-Path -LiteralPath $item.Path) -or (Get-Process | Where-Object { $_.Path -match '\\(~nsu[^\\]*\.tmp|_uninstall[0-9A-F]+)\\' })) -and [System.DateTime]::UtcNow -lt $waitUntil) { Start-Sleep -Seconds 2 }
                if (Test-Path -LiteralPath $item.Path)
                {
                    Write-ADTLogEntry -Message "[$($item.Text)] is still installed, so the new version wasn't installed.$reason" -Severity 3
                    Close-ADTSession -ExitCode 69003
                    return
                }
                if ($reason)
                {
                    # The app is gone, so the code its uninstaller ended with mustn't make the whole install fail.
                    if ($adtSession.AppRebootExitCodes -notcontains $adtSession.GetExitCode()) { $adtSession.SetExitCode($exitCodeBefore) }
                    Write-ADTLogEntry -Message "[$($item.Text)] is gone, although its uninstaller reported a problem.$reason" -Severity 2
                }
            }
        }
        """;
}
