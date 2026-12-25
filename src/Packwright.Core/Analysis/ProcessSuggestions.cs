using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

public sealed record ProcessSuggestion(string Name, string Source);

public static class ProcessSuggestions
{
    public static IReadOnlyList<string> Protected { get; } =
    [
        "powershell", "pwsh", "conhost", "msiexec", "IntuneManagementExtension", "AgentExecutor",
        "csrss", "lsass", "svchost", "winlogon", "services", "smss", "wininit", "explorer", "taskhostw",
        "sihost", "dwm", "cmd", "system", "registry", "rundll32", "dllhost", "wscript", "cscript",
    ];

    public static IEnumerable<string> Exclusions(PackageProject project) =>
        (project.Experience.RemovalExclusions ?? "").Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(ScriptGenerator.NormalizeProcessName).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ProcessSuggestion> For(PackageProject project)
    {
        var installer = InstallerSwitches.MainInstaller(project)?.Analysis;
        var seen = new HashSet<string>(Protected, StringComparer.OrdinalIgnoreCase) { "java", "javaw", "python", "dotnet" };
        seen.UnionWith(Exclusions(project));
        seen.UnionWith(project.Experience.ProcessesToClose.Select(p => ScriptGenerator.NormalizeProcessName(p.Name)));
        var result = new List<ProcessSuggestion>();
        void Suggest(string executable, string source)
        {
            var name = ScriptGenerator.NormalizeProcessName(executable);
            if (name.Length > 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                && name.IndexOfAny(['[', ']', ',', ';']) < 0 && seen.Add(name))
                result.Add(new(name, source));
        }
        if (installer?.InstalledApp?.MainFile is { Length: > 0 } file && file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            Suggest(Path.GetFileName(file), "Installed app");
        foreach (var program in installer?.ShortcutPrograms ?? [])
            Suggest(program, "MSI shortcut");
        foreach (var process in KnownInstallers.FindFor(project, installer)?.Processes ?? [])
            Suggest(process, "Known app");
        return result;
    }
}
