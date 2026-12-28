namespace Packwright.App.ViewModels;

/// <summary>A page about the app that Settings → About opens in the browser.</summary>
public sealed record AboutLink(string Title, string Detail, string IconKey, string Url)
{
    public const string Repository = "https://github.com/JordanIRL/packwright";

    /// <summary>Where the files in the repository are shown.</summary>
    public const string Files = Repository + "/blob/main/";

    public Uri Uri { get; } = new(Url);

    public static IReadOnlyList<AboutLink> Guides { get; } =
    [
        new("Configure a package", "Import scripts, add files and steps, set prompts and choose detection.", "package", Files + "docs/packaging.md"),
        new("Update, test and publish", "Replace an installer, test it in Windows Sandbox and publish to Intune.", "cloud-upload", Files + "docs/deployment.md"),
        new("Remove an app", "Create removal remediations, publish them and read their results.", "shield-check", Files + "docs/removal.md"),
        new("PSAppDeployToolkit documentation", "The toolkit's own guides, functions and configuration.", "globe", "https://psappdeploytoolkit.com/docs/introduction"),
    ];

    public static IReadOnlyList<AboutLink> Project { get; } =
    [
        new("Packwright on GitHub", "Source code and an introduction to the app.", "code", Repository),
        new("Latest release", "The newest build and what changed in it.", "download", Repository + "/releases/latest"),
        new("Issues", "Report a problem, without tenant IDs or private logs.", "message-square", Repository + "/issues"),
        new("PSAppDeployToolkit releases", "Release notes and downloads for the toolkit.", "layers", "https://github.com/PSAppDeployToolkit/PSAppDeployToolkit/releases"),
    ];

    public static IReadOnlyList<AboutLink> Notices { get; } =
    [
        new("Licence", "MIT with the Commons Clause.", "file-text", Files + "LICENSE"),
        new("Third-party notices", "The software Packwright includes, and its licences.", "scroll-text", Files + "THIRD-PARTY-NOTICES.md"),
        new("Privacy", "What stays on your PC and what uses the network.", "shield", Files + "PRIVACY.md"),
    ];
}
