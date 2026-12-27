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
