using Packwright.Core.Models;

namespace Packwright.Core.Generation;

/// <summary>Deploy an explicitly opted-in custom registry entry in the same view that Intune checks.</summary>
internal static class RegistryMarker
{
    public static string Command(DetectionRule rule, DeploymentType type)
    {
        var target = RegistryTarget.For(rule);
        var hive = target.IsMachine ? "LocalMachine" : "CurrentUser";
        var view = target.Is32Bit ? "Registry32" : "Registry64";
        var kind = rule.RegistryType == RegistryDetectionType.Integer ? "DWord" : "String";
        var flags = RegistryTarget.KeyOnly(rule) ? " -KeyOnly" : string.Empty;
        if (type == DeploymentType.Uninstall)
        {
            flags += " -Remove";
        }

        return $"Update-PackwrightRegistryEntry -Hive {hive} -View {view} -Path {Ps.Literal(target.ItemPath)}"
            + $" -Name {Ps.Literal(rule.Item.Trim())} -Kind {kind} -Data {Ps.Literal(RegistryTarget.MarkerData(rule))}"
            + $" -Owner 'Packwright.{rule.RegistryMarkerId:N}'{flags}";
    }

    // Keep an ownership record beside the entry. This makes repeat installs safe, lets
    // an upgrade change the value and protects existing keys, sibling values and subkeys.
    public const string Function = """
        function Update-PackwrightRegistryEntry
        {
            param(
                [Microsoft.Win32.RegistryHive]$Hive, [Microsoft.Win32.RegistryView]$View,
                [string]$Path, [string]$Name, [Microsoft.Win32.RegistryValueKind]$Kind,
                [string]$Data, [string]$Owner, [switch]$KeyOnly, [switch]$Remove
            )
            $ErrorActionPreference = 'Stop'
            $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey($Hive, $View)
            $key = $null
            try
            {
                $key = $root.OpenSubKey($Path, $true)
                $created = $null -eq $key
                $createdPath = ''
                if ($created)
                {
                    if ($Remove) { return }
                    $parts = @($Path -split '\\' | Where-Object { $_ -ne '' })
                    $probe = ''
                    for ($i = 0; $i -lt $parts.Length; $i++)
                    {
                        $probe = if ($i -eq 0) { $parts[0] } else { "$probe\$($parts[$i])" }
                        $existingAncestor = $root.OpenSubKey($probe, $false)
                        if ($null -eq $existingAncestor)
                        {
                            $createdPath = $probe
                            break
                        }
                        $existingAncestor.Dispose()
                    }
                    $key = $root.CreateSubKey($Path)
                }

                $raw = $key.GetValue($Owner, $null, 'DoNotExpandEnvironmentNames')
                $hasValue = !$KeyOnly -and ($key.GetValueNames() -contains $Name)
                $value = if ($Kind -eq 'DWord') { [int]$Data } else { $Data }
                if ($null -eq $raw)
                {
                    if ($Remove) { return }
                    if (($KeyOnly -and !$created) -or $hasValue)
                    {
                        throw "The detection entry already exists at $Hive\$Path. Choose a dedicated key or value, or use a read-only detection rule."
                    }
                }
                else
                {
                    $saved = try { ConvertFrom-Json -InputObject ([string]$raw) } catch { $null }
                    if ($null -eq $saved -or $null -eq $saved.PSObject.Properties['name'] -or $null -eq $saved.PSObject.Properties['keyOnly'])
                    {
                        throw "The managed detection entry metadata is invalid at $Hive\$Path. Choose a dedicated key or value."
                    }
                    if ($saved.name -ne $Name -or $saved.keyOnly -ne [bool]$KeyOnly)
                    {
                        throw "The managed detection entry changed at $Hive\$Path. Choose a dedicated key or value."
                    }
                    $created = [bool]$saved.created
                    $createdPath = if ($null -ne $saved.PSObject.Properties['createdPath'] -and ![string]::IsNullOrWhiteSpace([string]$saved.createdPath)) { [string]$saved.createdPath } else { '' }
                    if ($Remove -and ($saved.kind -ne [string]$Kind -or $saved.data -cne [string]$value)) { return }
                    if ($hasValue -and ($key.GetValueKind($Name).ToString() -ne $saved.kind -or
                        [string]$key.GetValue($Name, $null, 'DoNotExpandEnvironmentNames') -cne $saved.data))
                    {
                        if ($Remove)
                        {
                            $key.DeleteValue($Owner, $false)
                            return
                        }
                        throw "Another program changed the detection value at $Hive\$Path. It was left untouched."
                    }
                }

                if ($Remove)
                {
                    if ($hasValue) { $key.DeleteValue($Name, $false) }
                    $key.DeleteValue($Owner, $false)
                    if ($created -and $key.ValueCount -eq 0 -and $key.SubKeyCount -eq 0)
                    {
                        $key.Dispose()
                        $key = $null
                        $stopAt = if ($createdPath) { $createdPath } else { $Path }
                        $curr = $Path
                        while ($curr.Length -ge $stopAt.Length)
                        {
                            $check = $root.OpenSubKey($curr, $false)
                            if ($null -eq $check) { break }
                            $empty = ($check.ValueCount -eq 0 -and $check.SubKeyCount -eq 0)
                            $check.Dispose()
                            if (!$empty) { break }
                            $root.DeleteSubKey($curr, $false)
                            if ($curr.Equals($stopAt, [System.StringComparison]::OrdinalIgnoreCase)) { break }
                            $slash = $curr.LastIndexOf('\')
                            if ($slash -le 0) { break }
                            $curr = $curr.Substring(0, $slash)
                        }
                    }
                    return
                }

                $record = @{ name = $Name; keyOnly = [bool]$KeyOnly; created = [bool]$created; createdPath = $createdPath; kind = [string]$Kind; data = [string]$value }
                $key.SetValue($Owner, (ConvertTo-Json -InputObject $record -Compress), 'String')
                if (!$KeyOnly) { $key.SetValue($Name, $value, $Kind) }
            }
            finally
            {
                if ($null -ne $key) { $key.Dispose() }
                $root.Dispose()
            }
        }
        """;
}
