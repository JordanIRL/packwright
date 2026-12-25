using System.Text.RegularExpressions;
using Packwright.Core.Catalog;
using Packwright.Core.Models;

namespace Packwright.Core.Generation;

public static class FirewallRule
{
    public static IEnumerable<string> Errors(Step step)
    {
        if (!Regex.IsMatch(step.Get("RuleName").Trim(), @"\A[\p{L}\d][\p{L}\d ._()-]{0,119}\z"))
            yield return "Enter a unique firewall rule name starting with a letter or number, without wildcards.";
        if (step.Type == "firewall-remove") yield break;
        if (!Regex.IsMatch(step.Get("Program").Trim(), @"\A(?:[a-z]:|%[a-z0-9_()]+%)\\[^:*?""<>|\r\n]+\.exe\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            yield return @"Enter a full .exe path such as %ProgramFiles%\Contoso\Agent.exe.";
        if (step.Has("Port") && (!ushort.TryParse(step.Get("Port").Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port) || port == 0))
            yield return "Use a port between 1 and 65535 or leave it empty.";
        foreach (var field in StepCatalog.Get(step.Type).Fields.Where(f => f.Kind == FieldKind.Choice))
            if (!field.Choices.Contains(step.Get(field.Name)))
                yield return $"Choose a valid firewall {field.Label.ToLowerInvariant()}.";
    }

    public static IReadOnlyList<string> Emit(Step step)
    {
        if (Errors(step).FirstOrDefault() is { } problem)
            return [$"throw {Ps.Literal(problem)}"];

        string Arg(string field) => Ps.Literal(step.Get(field).Trim());
        var lines = new List<string>
        {
            $"$pwRuleId = {Ps.Literal("Packwright." + step.Get("RuleName").Trim())}",
            "$pwExisting = Get-NetFirewallRule -PolicyStore PersistentStore -ErrorAction Stop | Where-Object { $_.Name -eq $pwRuleId }",
            "if ($pwExisting -and $pwExisting.Group -ne 'Packwright') { throw 'A different application owns this firewall rule.' }",
        };
        if (step.Type == "firewall-remove")
        {
            lines.Add("if ($pwExisting) { Remove-NetFirewallRule -Name $pwRuleId -PolicyStore PersistentStore -ErrorAction Stop }");
            return lines;
        }

        string port = step.Has("Port") ? Arg("Port") : "'Any'";
        bool inbound = step.Get("Direction") == "Inbound";
        lines.AddRange([
            $"$pwProgram = [Environment]::ExpandEnvironmentVariables({Arg("Program")})",
            @"if ($pwProgram -notmatch '^[A-Za-z]:\\' -or $pwProgram -match '%[^%]+%') { throw 'Cannot resolve firewall program path.' }",
            "$pwRule = @{",
            "    Name = $pwRuleId",
            "    PolicyStore = 'PersistentStore'",
            "    Program = $pwProgram",
            "    Enabled = 'True'",
            $"    Direction = {Arg("Direction")}",
            $"    Action = {Arg("Action")}",
            $"    Profile = {Arg("Profile")}",
            $"    Protocol = {Arg("Protocol")}",
            $"    LocalPort = {(inbound ? port : "'Any'")}",
            $"    RemotePort = {(inbound ? "'Any'" : port)}",
            $"    RemoteAddress = {Arg("RemoteAddress")}",
            "    ErrorAction = 'Stop'",
            "}",
            "if ($pwExisting) { Set-NetFirewallRule @pwRule }",
            $"else {{ New-NetFirewallRule @pwRule -DisplayName {Arg("RuleName")} -Group 'Packwright' | Out-Null }}",
        ]);
        return lines;
    }
}
