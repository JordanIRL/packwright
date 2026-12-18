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
                [System.IO.File]::WriteAllText($ResultPath, (ConvertTo-Json -InputObject $result -Depth 5), [System.Text.UTF8Encoding]::new($false))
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
            $result.error = $_.Exception.Message
            Write-PublishResult
            break
        }
        """;
}
