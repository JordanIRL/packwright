using System.Text;
using Packwright.Core.Models;

namespace Packwright.Core.Generation;

/// <summary>
/// Writes Test-Detection.ps1: a function that evaluates the project's detection rules the way Intune does
/// (every manual rule must match, or the detection script must exit 0 with output) and explains each result.
/// </summary>
public static class DetectionTestGenerator
{
    public const string DetectionScriptFileName = "Detection.ps1";

    public static string Script(PackageProject project)
    {
        var sb = new StringBuilder();
        void L(string line = "") => sb.AppendLine(line);

        L("<#");
        L(".SYNOPSIS");
        L($"Checks whether Intune would detect {Ps.Comment(project.App.DisplayTitle)} on this device.");
        L();
        L(".DESCRIPTION");
        L("Test-PackwrightDetection evaluates the package's detection rules as Intune does and returns whether the app is");
        L("detected, with the result of each rule. Run the file directly to see the result as JSON.");
        L("#>");
        L();
        L(Helpers);
        L();
        L("function Test-PackwrightDetection");
        L("{");
        L("    $rules = [System.Collections.Generic.List[System.Object]]::new()");

        var rules = project.Detection.Rules.ToList();
        var scriptRule = rules.FirstOrDefault(r => r.IsScriptBased);
        if (scriptRule is not null)
        {
            var powershell = scriptRule.RunAs32Bit
                ? "\"$env:WinDir\\SysWOW64\\WindowsPowerShell\\v1.0\\powershell.exe\""
                : "$(if ([System.Environment]::Is64BitOperatingSystem -and -not [System.Environment]::Is64BitProcess) { \"$env:WinDir\\SysNative\\WindowsPowerShell\\v1.0\\powershell.exe\" } else { \"$env:WinDir\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" })";
            L($"    $scriptPath = Join-Path -Path $PSScriptRoot -ChildPath '{DetectionScriptFileName}'");
            L("    # Capture STDOUT and STDERR separately via Process so STDERR never throws in Windows PowerShell 5.1");
            L("    # and any STDERR output fails detection, matching Intune Win32 detection behaviour.");
            L("    $ErrorActionPreference = 'Continue'");
            L("    $stdout = ''");
            L("    $stderr = ''");
            L("    $exitCode = -1");
            L("    $launchError = ''");
            L("    $process = $null");
            L("    try");
            L("    {");
            L("        $psi = [System.Diagnostics.ProcessStartInfo]::new()");
            L($"        $psi.FileName = {powershell}");
            L("        $psi.Arguments = ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{0}\"' -f $scriptPath.Replace('\"', '\\\"'))");
            L("        $psi.RedirectStandardOutput = $true");
            L("        $psi.RedirectStandardError = $true");
            L("        $psi.UseShellExecute = $false");
            L("        $psi.CreateNoWindow = $true");
            L("        $process = [System.Diagnostics.Process]::Start($psi)");
            L("        $outTask = $process.StandardOutput.ReadToEndAsync()");
            L("        $errTask = $process.StandardError.ReadToEndAsync()");
            L("        $process.WaitForExit()");
            L("        $stdout = $outTask.GetAwaiter().GetResult()");
            L("        $stderr = $errTask.GetAwaiter().GetResult()");
            L("        $exitCode = $process.ExitCode");
            L("    }");
            L("    catch");
            L("    {");
            L("        $launchError = $_.Exception.Message");
            L("    }");
            L("    finally");
            L("    {");
            L("        if ($null -ne $process) { $process.Dispose() }");
            L("    }");
            L("    $hasOutput = -not [System.String]::IsNullOrWhiteSpace($stdout)");
            L("    $hasStderr = -not [System.String]::IsNullOrWhiteSpace($stderr)");
            L("    $stderrSummary = if ($hasStderr) { $flat = ($stderr.Trim() -replace '\\s+', ' '); if ($flat.Length -gt 200) { $flat.Substring(0, 197) + '...' } else { $flat } } else { '' }");
            L("    $passed = ($exitCode -eq 0) -and $hasOutput -and (-not $hasStderr)");
            L("    $detail = if ($passed) { 'The script exited with 0 and wrote output.' } elseif ($launchError) { \"The detection script couldn't be started: $launchError\" } elseif ($exitCode -ne 0 -and $hasStderr) { \"The script exited with $exitCode and wrote to stderr: $stderrSummary\" } elseif ($exitCode -ne 0) { \"The script exited with $exitCode.\" } elseif ($hasStderr) { \"The script exited with 0 but wrote to stderr (Intune treats stderr output as not detected): $stderrSummary\" } else { 'The script exited with 0 but wrote no output.' }");
            L($"    $rules.Add([pscustomobject]@{{ rule = {Ps.SingleQuote(scriptRule.Summary)}; passed = $passed; detail = $detail }})");
        }
        else
        {
            var index = 0;
            foreach (var rule in rules)
            {
                index++;
                L();
                L($"    # Rule {index}: {Ps.Comment(rule.Summary)}");
                L("    $result = try");
                L("    {");
                L("        & {");
                foreach (var line in RuleBody(rule))
                {
                    L("            " + line);
                }

                L("        }");
                L("    }");
                L("    catch");
                L("    {");
                L("        @{ passed = $false; detail = \"The rule couldn't be checked: $($_.Exception.Message)\" }");
                L("    }");
                L($"    $rules.Add([pscustomobject]@{{ rule = {Ps.SingleQuote(rule.Summary)}; passed = [System.Boolean]$result.passed; detail = [System.String]$result.detail }})");
            }
        }

        L();
        L("    [pscustomobject]@{");
        L("        detected = ($rules.Count -gt 0) -and (@($rules | Where-Object { -not $_.passed }).Count -eq 0)");
        L("        rules = $rules.ToArray()");
        L("    }");
        L("}");
        L();
        L("if ($MyInvocation.InvocationName -ne '.')");
        L("{");
        L("    Test-PackwrightDetection | ConvertTo-Json -Depth 4");
        L("}");
        return sb.ToString();
    }

    private static IEnumerable<string> RuleBody(DetectionRule rule)
    {
        var op = Ps.SingleQuote(rule.Operator.ToString());
        switch (rule.Kind)
        {
            case DetectionKind.Msi:
            {
                yield return $"$code = {Ps.SingleQuote(IntuneArtifacts.NormalizeGuid(rule.ProductCode))}";
                yield return "$key = Get-PwUninstallKey -ProductCode $code";
                yield return "if ($null -eq $key) { return @{ passed = $false; detail = \"Product code $code isn't installed.\" } }";
                yield return "try {";
                if (rule.CheckProductVersion && !string.IsNullOrWhiteSpace(rule.ProductVersion))
                {
                    yield return "    $shown = [System.String]$key.GetValue('DisplayVersion')";
                    yield return "    $actual = ConvertTo-PwVersion -Value $shown";
                    yield return $"    $expected = ConvertTo-PwVersion -Value {Ps.SingleQuote(rule.ProductVersion.Trim())}";
                    yield return $"    $passed = Compare-PwValue -Actual $actual -Operator {op} -Expected $expected";
                    yield return "    return @{ passed = $passed; detail = \"Installed version is $shown.\" }";
                }
                else
                {
                    yield return "    return @{ passed = $true; detail = \"Installed as $([System.String]$key.GetValue('DisplayName')) $([System.String]$key.GetValue('DisplayVersion')).\" }";
                }

                yield return "} finally { $key.Dispose() }";
                break;
            }

            case DetectionKind.File:
            {
                yield return $"$folder = Expand-PwPath -Path {Ps.SingleQuote(rule.Path.Trim())} -Use32Bit:${(rule.Check32BitOn64System ? "true" : "false")}";
                yield return string.IsNullOrWhiteSpace(rule.Item)
                    ? "$path = $folder"
                    : $"$path = Join-Path -Path $folder -ChildPath {Ps.SingleQuote(rule.Item.Trim())}";
                yield return "$exists = Test-Path -LiteralPath $path";
                switch (rule.FileType)
                {
                    case FileDetectionType.Exists:
                        yield return "return @{ passed = $exists; detail = $(if ($exists) { \"$path exists.\" } else { \"$path doesn't exist.\" }) }";
                        break;
                    case FileDetectionType.DoesNotExist:
                        yield return "return @{ passed = -not $exists; detail = $(if ($exists) { \"$path exists.\" } else { \"$path doesn't exist.\" }) }";
                        break;
                    default:
                        yield return "if (-not $exists) { return @{ passed = $false; detail = \"$path doesn't exist.\" } }";
                        yield return "$item = Get-Item -LiteralPath $path -Force";
                        switch (rule.FileType)
                        {
                            case FileDetectionType.Version:
                                yield return "if ($item.PSIsContainer) { return @{ passed = $false; detail = \"$path is a folder, not a file.\" } }";
                                yield return "$info = $item.VersionInfo";
                                yield return "if ($null -eq $info -or ([System.String]::IsNullOrEmpty($info.FileVersion) -and $info.FileMajorPart -eq 0 -and $info.FileMinorPart -eq 0 -and $info.FileBuildPart -eq 0 -and $info.FilePrivatePart -eq 0)) { return @{ passed = $false; detail = \"$path has no version information.\" } }";
                                yield return "$actual = [System.Version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart)";
                                yield return $"$expected = ConvertTo-PwVersion -Value {Ps.SingleQuote(rule.Value.Trim())}";
                                yield return "$what = \"File version is $actual.\"";
                                break;
                            case FileDetectionType.Size:
                                yield return "if ($item.PSIsContainer) { return @{ passed = $false; detail = \"$path is a folder, not a file.\" } }";
                                yield return "$actual = [System.Math]::Round($item.Length / 1MB, 2)";
                                yield return $"$expected = [System.Double]::Parse({Ps.SingleQuote(rule.Value.Trim())}, [System.Globalization.CultureInfo]::InvariantCulture)";
                                yield return "$what = \"File size is $actual MB.\"";
                                break;
                            case FileDetectionType.DateModified:
                                yield return "$actual = $item.LastWriteTimeUtc";
                                yield return $"$expected = [System.DateTime]::Parse({Ps.SingleQuote(rule.Value.Trim())}, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal)";
                                yield return "$what = \"Modified $($actual.ToString('u')).\"";
                                break;
                            default:
                                yield return "$actual = $item.CreationTimeUtc";
                                yield return $"$expected = [System.DateTime]::Parse({Ps.SingleQuote(rule.Value.Trim())}, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal)";
                                yield return "$what = \"Created $($actual.ToString('u')).\"";
                                break;
                        }

                        yield return $"return @{{ passed = (Compare-PwValue -Actual $actual -Operator {op} -Expected $expected); detail = $what }}";
                        break;
                }

                break;
            }

            case DetectionKind.Registry:
            {
                var target = RegistryTarget.For(rule);
                yield return $"$key = Get-PwRegistryKey -Path {Ps.SingleQuote(target.Path)} -Use32Bit:${(target.Is32Bit ? "true" : "false")}";
                yield return "try {";
                yield return $"    $name = {Ps.SingleQuote(rule.Item.Trim())}";
                var keyOnly = string.IsNullOrWhiteSpace(rule.Item) && rule.RegistryType is RegistryDetectionType.Exists or RegistryDetectionType.DoesNotExist;
                yield return keyOnly ? "    $found = $null -ne $key" : "    $found = ($null -ne $key) -and (@($key.GetValueNames()) -contains $name)";
                yield return $"    $where = {Ps.SingleQuote(target.EditorPath)}";
                yield return "    $missing = if ($null -eq $key) { \"Registry key not found at $where.\" } elseif ($name) { \"Value '$name' not found at $where.\" } else { \"No default value at $where.\" }";
                switch (rule.RegistryType)
                {
                    case RegistryDetectionType.Exists:
                        yield return "    return @{ passed = $found; detail = $(if ($found) { \"Found at $where.\" } else { $missing }) }";
                        break;
                    case RegistryDetectionType.DoesNotExist:
                        yield return "    return @{ passed = -not $found; detail = $(if ($found) { \"Found at $where.\" } else { $missing }) }";
                        break;
                    default:
                        yield return "    if (-not $found) { return @{ passed = $false; detail = $missing } }";
                        yield return "    $raw = $key.GetValue($name)";
                        yield return "    $note = ''";
                        switch (rule.RegistryType)
                        {
                            case RegistryDetectionType.Integer:
                                yield return $"    $expected = [System.Int64]::Parse({Ps.SingleQuote(rule.Value.Trim())}, [System.Globalization.CultureInfo]::InvariantCulture)";
                                yield return "    $parsedInt = 0L";
                                yield return "    $actual = if ($raw -is [System.Int32] -and $raw -lt 0 -and $expected -gt [System.Int32]::MaxValue) { [System.Int64]$raw -band 4294967295L } elseif ($raw -is [System.Int32] -or $raw -is [System.Int64]) { [System.Int64]$raw } elseif ($raw -is [System.String] -and [System.Int64]::TryParse($raw.Trim(), [System.Globalization.NumberStyles]::Integer, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$parsedInt)) { $parsedInt } else { $note = ' It isn''t a whole number.'; $null }";
                                break;
                            case RegistryDetectionType.Version:
                                yield return "    $actual = ConvertTo-PwVersion -Value ([System.String]$raw)";
                                yield return $"    $expected = ConvertTo-PwVersion -Value {Ps.SingleQuote(rule.Value.Trim())}";
                                yield return "    if ($null -eq $actual)";
                                yield return "    {";
                                yield return "        $actual = ([System.String]$raw).Trim()";
                                yield return $"        $expected = {Ps.SingleQuote(rule.Value.Trim())}";
                                yield return "        $note = \" It isn't a version, so Intune compares it as text.\"";
                                yield return "    }";
                                break;
                            default:
                                yield return "    $actual = [System.String]$raw";
                                yield return $"    $expected = {Ps.SingleQuote(rule.Value)}";
                                break;
                        }

                        yield return $"    return @{{ passed = (Compare-PwValue -Actual $actual -Operator {op} -Expected $expected); detail = \"The value at $where is $raw.$note\" }}";
                        break;
                }

                yield return "} finally { if ($null -ne $key) { $key.Dispose() } }";
                break;
            }

            default:
                yield return "return @{ passed = $false; detail = 'This rule type is checked by its detection script.' }";
                break;
        }
    }

    private const string Helpers =
        """
        # Intune reads both values as versions and compares them as they are, so 2.4.1 is older than 2.4.1.0.
        function ConvertTo-PwVersion([System.String]$Value)
        {
            $parsed = $null
            if ([System.Version]::TryParse($Value.Trim(), [ref]$parsed)) { return $parsed }
            return $null
        }

        function Compare-PwValue($Actual, [System.String]$Operator, $Expected)
        {
            if ($null -eq $Actual -or $null -eq $Expected) { return $false }
            switch ($Operator)
            {
                'Equal' { return $Actual -eq $Expected }
                'NotEqual' { return $Actual -ne $Expected }
                'GreaterThan' { return $Actual -gt $Expected }
                'GreaterThanOrEqual' { return $Actual -ge $Expected }
                'LessThan' { return $Actual -lt $Expected }
                'LessThanOrEqual' { return $Actual -le $Expected }
            }
            return $false
        }

        function Expand-PwPath([System.String]$Path, [System.Boolean]$Use32Bit)
        {
            if ([System.Environment]::Is64BitOperatingSystem)
            {
                if ($Use32Bit)
                {
                    $Path = $Path -replace '%ProgramFiles%', '%ProgramFiles(x86)%' -replace '%CommonProgramFiles%', '%CommonProgramFiles(x86)%' -replace '\\System32(?=\\|$)', '\SysWOW64'
                    $pf64 = if ([System.Environment]::Is64BitProcess) { $env:ProgramFiles } else { $env:ProgramW6432 }
                    $pf32 = ${env:ProgramFiles(x86)}
                    $pf64Trim = if ($pf64) { $pf64.TrimEnd('\') } else { '' }
                    if ($pf64Trim -and $pf32 -and ($Path.Equals($pf64Trim, [System.StringComparison]::OrdinalIgnoreCase) -or $Path.StartsWith($pf64Trim + '\', [System.StringComparison]::OrdinalIgnoreCase)))
                    {
                        $Path = $pf32.TrimEnd('\') + $Path.Substring($pf64Trim.Length)
                    }
                }
                elseif (-not [System.Environment]::Is64BitProcess)
                {
                    if ($env:ProgramW6432) { $Path = $Path -replace '%ProgramFiles%', '%ProgramW6432%' }
                    if ($env:CommonProgramW6432) { $Path = $Path -replace '%CommonProgramFiles%', '%CommonProgramW6432%' }
                    $Path = $Path -replace '\\System32(?=\\|$)', '\SysNative'
                }
            }
            return [System.Environment]::ExpandEnvironmentVariables($Path)
        }

        function Get-PwRegistryKey([System.String]$Path, [System.Boolean]$Use32Bit)
        {
            $hiveName, $subKey = $Path -split '\\', 2
            $hive = switch ($hiveName.ToUpperInvariant())
            {
                { $_ -in 'HKEY_LOCAL_MACHINE', 'HKLM' } { [Microsoft.Win32.RegistryHive]::LocalMachine }
                { $_ -in 'HKEY_CURRENT_USER', 'HKCU' } { [Microsoft.Win32.RegistryHive]::CurrentUser }
                { $_ -in 'HKEY_CLASSES_ROOT', 'HKCR' } { [Microsoft.Win32.RegistryHive]::ClassesRoot }
                { $_ -in 'HKEY_USERS', 'HKU' } { [Microsoft.Win32.RegistryHive]::Users }
                { $_ -in 'HKEY_CURRENT_CONFIG', 'HKCC' } { [Microsoft.Win32.RegistryHive]::CurrentConfig }
                default { return $null }
            }
            $view = if ($Use32Bit) { [Microsoft.Win32.RegistryView]::Registry32 } else { [Microsoft.Win32.RegistryView]::Registry64 }
            $base = $null
            try
            {
                $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, $view)
                return $base.OpenSubKey($subKey)
            }
            catch { return $null }
            finally { if ($null -ne $base) { $base.Dispose() } }
        }

        function Get-PwUninstallKey([System.String]$ProductCode)
        {
            foreach ($hive in [Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryHive]::CurrentUser)
            {
                $views = if ($hive -eq [Microsoft.Win32.RegistryHive]::LocalMachine) {
                    @([Microsoft.Win32.RegistryView]::Registry64, [Microsoft.Win32.RegistryView]::Registry32)
                } else {
                    @([Microsoft.Win32.RegistryView]::Default)
                }
                foreach ($view in $views)
                {
                    $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, $view)
                    try
                    {
                        $key = $base.OpenSubKey("SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\$ProductCode")
                        if ($null -ne $key) { return $key }
                    }
                    finally { $base.Dispose() }
                }
            }
            return $null
        }
        """;
}
