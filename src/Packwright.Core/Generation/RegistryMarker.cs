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

        return $"Update-PackwrightRegistryEntry -Hive {hive} -View {view} -Path {Ps.SingleQuote(target.ItemPath)}"
            + $" -Name {Ps.SingleQuote(rule.Item.Trim())} -Kind {kind} -Data {Ps.SingleQuote(RegistryTarget.MarkerData(rule))}"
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
                if ($created)
                {
                    if ($Remove) { return }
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
                    $saved = ConvertFrom-Json -InputObject $raw
                    if ($saved.name -ne $Name -or $saved.keyOnly -ne [bool]$KeyOnly)
                    {
                        throw "The managed detection entry changed at $Hive\$Path. Choose a dedicated key or value."
                    }
                    $created = $saved.created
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
                        $root.DeleteSubKey($Path, $false)
                    }
                    return
                }

                $record = @{ name = $Name; keyOnly = [bool]$KeyOnly; created = $created; kind = [string]$Kind; data = [string]$value }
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
