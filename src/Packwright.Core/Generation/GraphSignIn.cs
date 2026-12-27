namespace Packwright.Core.Generation;

/// <summary>
/// How the publish scripts sign in to Microsoft Graph: as the administrator who runs them, through the Windows sign-in
/// window (Web Account Manager), with Microsoft's own Graph PowerShell app. They need no app registration or tenant ID.
/// </summary>
public static class GraphSignIn
{
    /// <summary>The first version of the module that always signs in through the Windows sign-in window.</summary>
    public const string ModuleVersion = "2.34.0";

    public const string Requires = $"#Requires -Modules @{{ ModuleName = 'Microsoft.Graph.Authentication'; ModuleVersion = '{ModuleVersion}' }}";

    /// <summary>
    /// A PowerShell function that loads the module before a publish script asks for it, so publishing from the app works
    /// without installing it first. Windows PowerShell never looks in the folders where PowerShell 7 keeps its modules, but
    /// this module runs in both, so a copy from there does too. Without any copy, it's installed for the current user, which
    /// needs no administrator rights.
    /// </summary>
    internal const string ImportModuleFunction = $$"""
        function Import-PackwrightGraphModule
        {
            $name = 'Microsoft.Graph.Authentication'
            $needed = @{ ModuleName = $name; ModuleVersion = '{{ModuleVersion}}' }
            if (Get-Module -FullyQualifiedName $needed) { return }

            # Install-Module uses this folder even when PSModulePath leaves it out.
            $documents = [System.Environment]::GetFolderPath('MyDocuments')
            if (!$documents) { $documents = "$env:USERPROFILE\Documents" }
            $windowsPowerShell = "$env:PSModulePath;$documents\WindowsPowerShell\Modules"
            $powerShell7 = "$documents\PowerShell\Modules;$env:ProgramFiles\PowerShell\Modules"
            $problems = [System.Collections.Generic.List[string]]::new()
            $load = {
                param ($folders)
                $own = $env:PSModulePath
                $env:PSModulePath = $folders
                try { $copies = @(Get-Module -FullyQualifiedName $needed -ListAvailable -ErrorAction SilentlyContinue) }
                finally { $env:PSModulePath = $own }
                foreach ($copy in @($copies | Sort-Object -Property Version -Descending))
                {
                    try
                    {
                        $null = Import-Module -Name $copy.Path -Global -ErrorAction Stop
                        return $true
                    }
                    catch
                    {
                        $problems.Add("Version $($copy.Version) in $($copy.ModuleBase) didn't load: $($_.Exception.Message)")
                    }
                }

                return $false
            }
            if ((& $load $windowsPowerShell) -or (& $load $powerShell7)) { return }

            Write-Host "Installing the $name module for your account. This happens only once."
            try
            {
                [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.ServicePointManager]::SecurityProtocol -bor [System.Net.SecurityProtocolType]::Tls12
                if (!(Get-PackageProvider -Name NuGet -ListAvailable -ErrorAction SilentlyContinue | Where-Object { $_.Version -ge [version]'2.8.5.201' }))
                {
                    $null = Install-PackageProvider -Name NuGet -MinimumVersion 2.8.5.201 -Scope CurrentUser -Force -ErrorAction Stop
                }

                Install-Module -Name $name -MinimumVersion {{ModuleVersion}} -Repository PSGallery -Scope CurrentUser -Force -ErrorAction Stop
            }
            catch
            {
                $problems.Insert(0, $_.Exception.Message)
                throw "Couldn't install the $name module that signs in to Intune. $($problems -join ' ') Check that this PC can reach the PowerShell Gallery and publish again, or run this in Windows PowerShell first: Install-Module -Name $name -Scope CurrentUser"
            }

            $problems.Clear()
            if (!(& $load $windowsPowerShell)) { throw "The $name module that signs in to Intune is installed, but Windows PowerShell can't load it. $($problems -join ' ')".Trim() }
        }
        """;

    /// <summary>Sign-in and consent details for the two generated README files.</summary>
    internal static string Readme(string permission, string scopeTags)
    {
        var scopes = Ps.SplitCsvKeepSpaces(scopeTags).Any() ? $"{permission}, {IntuneArtifacts.ScopeTagPermission}" : permission;
        return $"Use Microsoft.Graph.Authentication {ModuleVersion} or later and sign in as an Intune administrator.\r\nDelegated permissions: {scopes}";
    }

    /// <summary>Lines for the .DESCRIPTION of a script that asks for <paramref name="permissions"/>, in ASCII.</summary>
    public static IEnumerable<string> Help(params string[] permissions) =>
    [
        "Run it and sign in as an Intune administrator in the Windows sign-in window. It needs no app registration or tenant ID.",
        permissions.Length == 1
            ? "It signs in with Microsoft Graph Command Line Tools and asks for this delegated permission:"
            : "It signs in with Microsoft Graph Command Line Tools and asks for these delegated permissions:",
        string.Join(", ", permissions) + ".",
        "If the tenant hasn't allowed that yet, an administrator who can grant consent approves it at sign-in.",
        $"Requires the Microsoft.Graph.Authentication module {ModuleVersion} or later (Install-Module -Name Microsoft.Graph.Authentication).",
    ];

    /// <summary>The PowerShell that signs in and says which account it used.</summary>
    public static IEnumerable<string> Connect(params string[] permissions) =>
    [
        $"Connect-MgGraph -Scopes {string.Join(", ", permissions.Select(Ps.SingleQuote))} -ContextScope Process -NoWelcome",
        "Write-Host \"Signed in as $((Get-MgContext).Account) (tenant $((Get-MgContext).TenantId)).\"",
    ];
}
