using System.Text.RegularExpressions;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Library;

/// <summary>What a step does that's worth knowing before adding it from somewhere else.</summary>
public static partial class StepEffects
{
    /// <summary>Says what the step deletes, stops, blocks or restarts, or null when it does none of that.</summary>
    public static string? Destructive(Step step) => step.Type switch
    {
        "remove-file" or "remove-folder" or "remove-from-profiles" or "remove-cache" => "Deletes files",
        "remove-leftovers" => "Deletes files, registry keys, services and tasks",
        "copy-file" when RobocopyDeletes().IsMatch(step.Get("RobocopyParams") + " " + step.Get("RobocopyAdditionalParams")) => "Deletes files",
        "zip-files" when step.GetBool("RemoveSourceAfterArchiving") => "Deletes the original files",
        "remove-reg" => step.Has("Name") ? "Deletes a registry value" : "Deletes a registry key",
        "remove-reg-allusers" => "Deletes registry data for every user",
        "uninstall-app" or "msix-remove" => "Uninstalls software",
        "msi" or "msi-user" when Is(step, "Action", "Uninstall") => "Uninstalls software",
        "firewall-remove" => "Deletes a firewall rule",
        "firewall-set" when Is(step, "Action", "Block") => "Blocks network traffic",
        "stop-service" => "Stops a service",
        "service-startmode" when Is(step, "StartMode", "Disabled") => "Disables a service",
        "remove-env" => "Deletes an environment variable",
        "set-env" when step.GetBool("Remove") => "Removes part of an environment variable",
        "active-setup" when step.GetBool("PurgeActiveSetupKey") => "Deletes an Active Setup entry",
        "ini-remove" or "ini-remove-section" => "Deletes INI settings",
        "ini-set-section" when step.GetBool("Overwrite") => "Replaces an INI section",
        "remove-font" => "Deletes fonts",
        "remove-desktop-shortcut" => "Deletes shortcuts",
        "unregister-dll" => "Unregisters a DLL",
        "edge-extension-remove" => "Removes a browser extension",
        "edge-extension-add" when Is(step, "InstallationMode", "blocked") || Is(step, "InstallationMode", "removed") => "Blocks a browser extension",
        "permissions" when Is(step, "PermissionType", "Deny") || RemovesAccess().IsMatch(step.Get("Method")) => "Takes permissions away",
        "block-apps" => "Stops apps from opening",
        "restart-prompt" => "Restarts the device",
        "reset-defer" => "Clears the deferral history",
        _ => null,
    };

    /// <summary>True when the step holds PowerShell someone wrote, rather than only values for a toolkit command.</summary>
    public static bool RunsPowerShell(Step step) =>
        step.Condition.Kind == ConditionKind.Expression
        || (StepCatalog.Find(step.Type)?.Fields ?? []).Any(f => f.Kind == FieldKind.Code && step.Has(f.Name))
        || Texts(step).Any(t => Expression().IsMatch(t));

    /// <summary>True when the step changes something only an administrator can.</summary>
    public static bool NeedsAdministrator(Step step) => step.Type switch
    {
        "firewall-set" or "firewall-remove" or "msix-install" or "msix-remove" or "msu" or "add-font" or "remove-font"
            or "register-dll" or "unregister-dll" or "edge-extension-add" or "edge-extension-remove" or "ts-install-on" or "ts-install-off"
            or "stop-service" or "start-service" or "service-startmode" or "active-setup" or "mount-wim" or "dismount-wim"
            or "set-reg-allusers" or "remove-reg-allusers" or "copy-to-profiles" or "remove-from-profiles"
            or "block-apps" or "unblock-apps" or "msi-user" or "exe-user" or "msp-user" => true,
        "set-env" or "remove-env" => !Is(step, "Target", "User") && !Is(step, "Target", "Process"),
        "set-reg" or "remove-reg" => IsMachineHive(step.Get("LiteralPath")),
        "remove-leftovers" => step.Has("Services") || step.Has("ProfilePaths") || step.Has("UserKeys") || step.Has("EmptyProfilePaths") || step.Has("EmptyUserKeys") || step.Has("ChildlessUserKeys")
            || new[] { "RegistryKeys", "EmptyKeys", "ChildlessKeys" }.SelectMany(f => Ps.SplitList(step.Get(f))).Any(IsMachineHive),
        _ => false,
    };

    /// <summary>True when the step writes to HKEY_CURRENT_USER, which is SYSTEM's own registry in a System package.</summary>
    public static bool UsesCurrentUser(Step step) =>
        step.Type is "set-reg" or "remove-reg" && !step.Has("SID") && Hive(step.Get("LiteralPath")) is "HKCU" or "HKEY_CURRENT_USER";

    /// <summary>True for the steps a removal remediation without a package can use.</summary>
    public static bool WorksInRemediation(Step step) =>
        step.Type is "uninstall-app" or "msix-remove" or "remove-leftovers" || (step.Type == "msi" && step.Get("Action") == "Uninstall");

    /// <summary>The step's PowerShell. This only writes text: nothing in the step is run.</summary>
    public static string Script(Step step)
    {
        try
        {
            return string.Join("\n", StepEmitter.Emit(step));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
        {
            return $"# Packwright can't write this step: {ex.Message.ReplaceLineEndings(" ")}";
        }
    }

    /// <summary>
    /// Every text in the step that PowerShell reads. Imported registry data is written as it is, but only in the steps
    /// and fields that respect the flag: anywhere else it changes nothing.
    /// </summary>
    internal static IEnumerable<string> Texts(Step step)
    {
        var literal = step.GetBool("LiteralData") && step.Type is ("set-reg" or "set-reg-allusers" or "remove-reg" or "remove-reg-allusers");
        return
        [
            .. step.Values.Where(v => !literal || !LiteralFields.Contains(v.Key, StringComparer.OrdinalIgnoreCase)).Select(v => v.Value),
            step.Condition.Value,
            step.Condition.Value2,
        ];
    }

    private static readonly string[] LiteralFields = ["LiteralPath", "Name", "Value"];

    private static bool Is(Step step, string field, string value) => string.Equals(step.Get(field).Trim(), value, StringComparison.OrdinalIgnoreCase);

    private static bool IsMachineHive(string path) =>
        Hive(path) is "HKLM" or "HKEY_LOCAL_MACHINE" or "HKCR" or "HKEY_CLASSES_ROOT" or "HKU" or "HKEY_USERS" or "HKCC" or "HKEY_CURRENT_CONFIG";

    private static string Hive(string path)
    {
        path = path.Trim();
        path = path[(path.LastIndexOf("::", StringComparison.Ordinal) is var i and >= 0 ? i + 2 : 0)..];
        return path.Split(':', '\\', '/')[0].ToUpperInvariant();
    }

    [GeneratedRegex(@"/(MIR|PURGE|MOVE|MOV)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RobocopyDeletes();

    [GeneratedRegex(@"\A\s*(Remove|Reset|Set)", RegexOptions.IgnoreCase)]
    private static partial Regex RemovesAccess();

    // $(…) runs whatever is inside it. The toolkit's own folders, such as $($adtSession.DirFiles), only read a value.
    [GeneratedRegex(@"\$\((?!\$adtSession\.\w+\))", RegexOptions.IgnoreCase)]
    private static partial Regex Expression();
}
