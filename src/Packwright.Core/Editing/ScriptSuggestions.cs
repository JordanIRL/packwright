using System.Management.Automation.Language;
using Packwright.Core.Catalog;
using Packwright.Core.Validation;

namespace Packwright.Core.Editing;

/// <summary>Works out what can go into a script at the caret. The script is parsed, never run, and nothing outside it is looked up.</summary>
public static class ScriptSuggestions
{
    /// <summary>Stands in for the word at the caret, so PowerShell's own parser says what belongs there, also in unfinished code.</summary>
    private const string Placeholder = "PackwrightCaret";

    /// <summary>True when what was just typed could be the start of something to suggest. It saves reading the script after every key.</summary>
    public static bool MayStartHere(string script, int caret)
    {
        caret = Math.Clamp(caret, 0, script.Length);
        var start = WordStart(script, caret);
        return caret - start >= 3 || (caret > start && script[start] == '-');
    }

    /// <summary>
    /// Finds the toolkit commands and snippets, or the parameters or values of the command being written, that can go at the
    /// caret or in place of the selection. Returns null where none belong, such as in a string or a comment.
    /// </summary>
    /// <param name="whileTyping">
    /// True to only list what someone has clearly started to write, and nothing once it's complete. False when they asked.
    /// </param>
    public static SuggestionList? At(string script, int start, int length, ScriptCommands commands, IReadOnlyList<Suggestion> snippets, bool whileTyping = false, CancellationToken ct = default)
    {
        start = Math.Clamp(start, 0, script.Length);
        length = Math.Clamp(length, 0, script.Length - start);
        if (start > 0 && start < script.Length && script[start - 1] == '\r' && script[start] == '\n')
        {
            start--;
            if (length > 0)
            {
                length++;
            }
        }

        if (length > 0 && start + length < script.Length && script[start + length - 1] == '\r' && script[start + length] == '\n')
        {
            length--;
        }

        // A selected word is one to complete. Of whole lines, the break after them stays.
        if (script.AsSpan(start, length).ToArray().All(IsWordCharacter))
        {
            (start, length) = (start + length, 0);
        }
        else if (script[start + length - 1] is '\n' or '\r')
        {
            length -= length > 1 && script[start + length - 1] == '\n' && script[start + length - 2] == '\r' ? 2 : 1;
        }

        var from = WordStart(script, start);
        var typed = script[from..start];
        if (typed.StartsWith("--", StringComparison.Ordinal))
        {
            return null;
        }

        var to = start + length;
        while (typed.Length > 0 && to < script.Length && IsWordCharacter(script[to]))
        {
            to++;
        }

        var gap = typed.Length == 0 && to < script.Length && !char.IsWhiteSpace(script[to]) && !")}];,|&".Contains(script[to]) ? " " : string.Empty;
        var parsed = ScriptSyntax.Parse(string.Concat(script.AsSpan(0, from), (typed.StartsWith('-') ? "-" : string.Empty) + Placeholder + gap, script.AsSpan(to)), remember: false);
        ct.ThrowIfCancellationRequested();
        if (parsed.Errors.Any(e => e.Extent.StartOffset == from && e.ErrorId == "UnexpectedToken"))
        {
            return null;
        }

        var all = parsed.Tree.FindAll(a => a is CommandAst, searchNestedScriptBlocks: true).Cast<CommandAst>()
            .Select(c => (Call: c, Index: IndexOfPlaceholder(c, from)))
            .FirstOrDefault(c => c.Index >= 0) is { Call: { } call, Index: var index }
            ? index == 0 ? (typed.StartsWith('-') ? [] : ForNewCommand(commands, snippets)) : ForCall(parsed.Tree, call, index, typed, commands.Catalog)
            : [];
        ct.ThrowIfCancellationRequested();
        if (all.Count == 0)
        {
            return null;
        }

        var list = new SuggestionList(script, from, start, to, gap, all, whileTyping);
        return whileTyping && (list.Matches.Count == 0 || list.IsWritten) ? null : list;
    }

    /// <summary>True for what can be part of the name of a command, parameter or prefix.</summary>
    public static bool IsWordCharacter(char c) => char.IsLetterOrDigit(c) || c is '-' or '_';

    private static int WordStart(string script, int caret)
    {
        while (caret > 0 && IsWordCharacter(script[caret - 1]))
        {
            caret--;
        }

        return caret;
    }

    private static int IndexOfPlaceholder(CommandAst call, int offset)
    {
        for (var i = 0; i < call.CommandElements.Count; i++)
        {
            if (call.CommandElements[i] is StringConstantExpressionAst { Value: Placeholder } or CommandParameterAst { ParameterName: Placeholder }
                && call.CommandElements[i].Extent.StartOffset == offset)
            {
                return i;
            }

            if (call.CommandElements[i] is CommandParameterAst { Argument: StringConstantExpressionAst { Value: Placeholder } arg }
                && arg.Extent.StartOffset == offset)
            {
                return i;
            }
        }

        return -1;
    }

    private static List<Suggestion> ForNewCommand(ScriptCommands commands, IReadOnlyList<Suggestion> snippets) =>
        [.. snippets, .. commands.Catalog.Commands.Select(Suggestion.ForCommand), .. commands.Extensions.Where(e => !commands.Catalog.Contains(e)).Select(Suggestion.ForExtensionCommand)];

    private static List<Suggestion> ForCall(Ast script, CommandAst call, int index, string typed, PsadtCommandCatalog catalog)
    {
        if (call.GetCommandName() is not { } written
            || catalog.Get(ScriptAnalyzer.NormalizeCommandName(ScriptSyntax.Restore(written), out var hasForeignModule)) is not { } command
            || hasForeignModule
            || call.CommandElements.Take(index).Any(ScriptAnalyzer.IsEndOfParameters))
        {
            return [];
        }

        if (call.CommandElements[index] is CommandParameterAst { Argument: StringConstantExpressionAst { Value: Placeholder } } colonParam)
        {
            return !typed.StartsWith('-')
                && ScriptAnalyzer.ResolveParameterOrCommon(command, ScriptSyntax.Restore(colonParam.ParameterName), out var isCommonColon, out _) is { } colonTarget
                && !isCommonColon
                && command.Find(colonTarget) is { IsSwitch: false } colonInfo
                ? [.. colonInfo.ValidValues.Select(Suggestion.ForValue)]
                : [];
        }

        if (!typed.StartsWith('-') && call.CommandElements[index - 1] is CommandParameterAst { Argument: null } before
            && ScriptAnalyzer.ResolveParameterOrCommon(command, ScriptSyntax.Restore(before.ParameterName), out var isCommon, out _) is { } takesValue
            && !(isCommon ? ScriptAnalyzer.CommonParameterDefinitions.First(c => c.Name == takesValue).IsSwitch : command.Find(takesValue)!.IsSwitch))
        {
            return isCommon ? [] : [.. command.Find(takesValue)!.ValidValues.Select(Suggestion.ForValue)];
        }

        if (typed.Length > 0 && !typed.StartsWith('-'))
        {
            return [];
        }

        // A splatted hashtable sets parameters too.
        var splats = call.CommandElements.OfType<VariableExpressionAst>().Where(v => v.Splatted).ToList();
        var variables = splats.Count == 0 ? null : ScriptAnalyzer.VariablesByName(script);
        var keys = splats.Select(s => ScriptAnalyzer.TryResolveStaticSplatKeys(call, s, variables!)).ToList();
        string? Resolve(string name) => ScriptAnalyzer.ResolveParameterOrCommon(command, ScriptSyntax.Restore(name), out _, out _);
        var named = call.CommandElements.OfType<CommandParameterAst>().Select(p => (Element: p, Name: Resolve(p.ParameterName))).Where(p => p.Name is not null).ToDictionary(p => p.Element, p => p.Name!);
        var used = named.Values.Concat(keys.OfType<List<StringConstantExpressionAst>>().SelectMany(k => k).Select(k => Resolve(k.Value)).OfType<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // An argument without a name, or a hashtable that can't be read, may be just what would be called required.
        var isUnsure = keys.Contains(null) || ScriptAnalyzer.HasPositionalArguments(call.CommandElements.Where((_, i) => i > 0 && i != index), command, named);
        return
        [
            .. command.Remaining([.. command.Parameters.Where(p => used.Contains(p.Name))]).Select(p => Suggestion.ForParameter(p.Parameter, isUnsure ? ParameterNeed.Optional : p.Need)),
            .. ScriptAnalyzer.CommonParameterDefinitions.Where(c => !used.Contains(c.Name) && !NotOnEveryDevice.Contains(c.Name) && command.Find(c.Name) is null)
                .Select(c => Suggestion.ForCommonParameter(c.Name, c.Aliases)),
        ];
    }

    /// <summary>
    /// Common parameters that aren't always there: Windows PowerShell has no -ProgressAction, and a command has to support the others.
    /// </summary>
    private static readonly HashSet<string> NotOnEveryDevice = ["ProgressAction", "WhatIf", "Confirm"];
}
