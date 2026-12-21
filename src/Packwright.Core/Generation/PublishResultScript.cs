namespace Packwright.Core.Generation;

/// <summary>
/// The PowerShell both publish scripts share to report what they published. It expects <c>$ResultPath</c>,
/// <c>$result</c> (an ordered dictionary) and <c>$warnings</c> (a list of strings) to be set first.
/// </summary>
internal static class PublishResultScript
{
    public const string Functions = """
        # Writes what was published, or why publishing stopped, to the result file.
        function Write-PublishResult
        {
            if (!$ResultPath)
            {
                return
            }

            $result.published = [System.DateTime]::UtcNow.ToString('o')
            $result.warnings = [System.String[]]$warnings.ToArray()
            try
            {
                $resolvedPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultPath)
                $parentDir = Split-Path -Path $resolvedPath -Parent
                if ($parentDir -and !(Test-Path -LiteralPath $parentDir -PathType Container))
                {
                    $null = New-Item -Path $parentDir -ItemType Directory -Force
                }
                [System.IO.File]::WriteAllText($resolvedPath, (ConvertTo-Json -InputObject $result -Depth 5), [System.Text.UTF8Encoding]::new($false))
            }
            catch
            {
                Write-Warning "Couldn't write the result to ${ResultPath}: $($_.Exception.Message)"
            }
        }

        function Add-PublishWarning([System.String]$Message)
        {
            Write-Warning $Message
            $warnings.Add($Message)
        }

        # An error that stops publishing still reaches the result file.
        trap
        {
            $detail = if ($_.ErrorDetails -and $_.ErrorDetails.Message) { [System.String]$_.ErrorDetails.Message } else { '' }
            $message = [System.String]$_.Exception.Message
            $result.error = if ($detail -and $detail -ne $message -and !$message.Contains($detail)) { "$message $detail".Trim() } else { $message }
            Write-PublishResult
            break
        }
        """;
}
