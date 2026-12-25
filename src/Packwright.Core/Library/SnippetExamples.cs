namespace Packwright.Core.Library;

/// <summary>Snippets that come with Packwright. They're kept apart from people's own and can't be changed, only copied.</summary>
public static class SnippetExamples
{
    public static IReadOnlyList<Snippet> All { get; } =
    [
        Example("6b0f1d5e-0c1c-4f0a-9d55-2f6f3b8c1a01", "Write to the log", "log", "Add a line to the deployment log.", ["logging"], """
            Write-ADTLogEntry -Message 'Describe what happened here.' -Severity 'Info'
            """),
        Example("6b0f1d5e-0c1c-4f0a-9d55-2f6f3b8c1a02", "Try something and log a failure", "try", "Carry on when a command fails, and say why in the log.", ["errors", "logging"], """
            try {
                # Replace with the command to run.
                Get-Item -LiteralPath "$envProgramData\Contoso\settings.json" -ErrorAction Stop
            }
            catch {
                Write-ADTLogEntry -Message "That didn't work: $($_.Exception.Message)" -Severity 'Warning'
            }
            """),
        Example("6b0f1d5e-0c1c-4f0a-9d55-2f6f3b8c1a03", "Wait for a process to finish", "wait", "Wait up to five minutes for a program that setup leaves running.", ["process", "installer"], """
            $deadline = (Get-Date).AddMinutes(5)
            while ((Get-Process -Name 'contoso-setup' -ErrorAction Ignore) -and (Get-Date) -lt $deadline) {
                Start-Sleep -Seconds 5
            }
            """),
        Example("6b0f1d5e-0c1c-4f0a-9d55-2f6f3b8c1a04", "Do something only for older versions", "version", "Compare a file's version before changing anything.", ["version", "upgrade"], """
            $file = "$envProgramFiles\Contoso\Agent\agent.exe"
            if (Test-Path -LiteralPath $file) {
                $installed = [version](Get-Item -LiteralPath $file).VersionInfo.FileVersionRaw
                if ($installed -lt [version]'2.0.0.0') {
                    Write-ADTLogEntry -Message "Version $installed needs the extra clean-up."
                }
            }
            """),
        Example("6b0f1d5e-0c1c-4f0a-9d55-2f6f3b8c1a05", "Read a registry value", "reg", "Read a value and act on it. A missing value gives nothing instead of an error.", ["registry"], """
            $value = Get-ADTRegistryKey -LiteralPath 'HKLM:\SOFTWARE\Contoso' -Name 'Version'
            if ($null -ne $value) {
                Write-ADTLogEntry -Message "Contoso $value is set up on this device."
            }
            """),
        Example("6b0f1d5e-0c1c-4f0a-9d55-2f6f3b8c1a06", "Change a setting in a JSON file", "json", "Read a JSON file, set one value and save it again.", ["files", "configuration"], """
            $path = "$envProgramData\Contoso\settings.json"
            if (Test-Path -LiteralPath $path) {
                $settings = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
                $settings | Add-Member -NotePropertyName 'autoUpdate' -NotePropertyValue $false -Force
                # Set-Content would add a byte order mark here, which some apps can't read.
                [System.IO.File]::WriteAllText($path, ($settings | ConvertTo-Json -Depth 20))
            }
            """),
        Example("6b0f1d5e-0c1c-4f0a-9d55-2f6f3b8c1a07", "Do something in every user's profile", "users", "Go through the profiles of people who have signed in.", ["users", "files"], """
            foreach ($person in Get-ADTUserProfiles -ExcludeDefaultUser) {
                $folder = Join-Path $person.ProfilePath 'AppData\Roaming\Contoso'
                if (Test-Path -LiteralPath $folder) {
                    Write-ADTLogEntry -Message "Found Contoso settings for $($person.NTAccount)."
                }
            }
            """),
        Example("6b0f1d5e-0c1c-4f0a-9d55-2f6f3b8c1a08", "Turn off a scheduled task", "task", "Stop an app's own updater from running. Nothing happens when the task isn't there.", ["tasks", "updates"], """
            Get-ScheduledTask -TaskName 'Contoso Updater' -ErrorAction Ignore | Disable-ScheduledTask | Out-Null
            """),
    ];

    private static Snippet Example(string id, string name, string prefix, string description, string[] tags, string script) =>
        new() { Id = Guid.Parse(id), Name = name, Prefix = prefix, Description = description, Tags = tags, Script = script.ReplaceLineEndings("\n") };
}
