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

        function Format-PublishError($ErrorRecord)
        {
            $detail = if ($ErrorRecord.ErrorDetails -and $ErrorRecord.ErrorDetails.Message) { [System.String]$ErrorRecord.ErrorDetails.Message } else { '' }
            $message = [System.String]$ErrorRecord.Exception.Message
            if ($detail -and $detail -ne $message -and !$message.Contains($detail)) { return "$message $detail".Trim() }
            return $message
        }

        function Test-GraphNotFoundError($ErrorRecord)
        {
            $ex = $ErrorRecord.Exception
            while ($ex)
            {
                if ($ex.PSObject.Properties['ResponseStatusCode'] -and $null -ne $ex.ResponseStatusCode)
                {
                    $code = [int]$ex.ResponseStatusCode
                    if ($code -gt 0) { return ($code -eq 404) }
                }
                if ($ex.PSObject.Properties['Response'] -and $ex.Response -and $ex.Response.PSObject.Properties['StatusCode'] -and $null -ne $ex.Response.StatusCode)
                {
                    $code = [int]$ex.Response.StatusCode
                    if ($code -gt 0) { return ($code -eq 404) }
                }
                $ex = $ex.InnerException
            }
            $detail = if ($ErrorRecord.ErrorDetails -and $ErrorRecord.ErrorDetails.Message) { [System.String]$ErrorRecord.ErrorDetails.Message } else { '' }
            $msg = [System.String]$ErrorRecord.Exception.Message
            if ("$msg`n$detail" -match '(?i)(?:\bHTTP\s*404\b|\b404\s*(?:\(|Not\s*Found)|\b(?:ResourceNotFound|Request_ResourceNotFound)\b|"code"\s*:\s*"NotFound"|\bNotFound\s*:|\bResource\s+not\s+found\b)') { return $true }
            return $false
        }

        # An error that stops publishing still reaches the result file.
        trap
        {
            $result.error = Format-PublishError $_
            Write-PublishResult
            break
        }
        """;
}
