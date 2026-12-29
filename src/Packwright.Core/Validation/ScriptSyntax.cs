using System.Management.Automation.Language;
using System.Text.RegularExpressions;

namespace Packwright.Core.Validation;

/// <summary>A script as PowerShell reads it. Positions are those in the script.</summary>
/// <param name="Usings">Its "using" statements, in order. The tree doesn't have all of them.</param>
/// <param name="Problems">Syntax errors, including those in the statements that the tree doesn't have.</param>
internal sealed record ParsedScript(ScriptBlockAst Tree, IReadOnlyList<Token> Tokens, IReadOnlyList<ParseError> Errors, IReadOnlyList<IScriptExtent> Usings, IReadOnlyList<ScriptProblem> Problems);

/// <summary>
/// Reads PowerShell without leaving the script. As soon as PowerShell's own parser meets "using module", "using assembly"
/// or "configuration", it looks for modules, loads assemblies and opens network paths, even though nothing is run. It never
/// gets to see those words here, so a script can be checked offline and while someone types.
/// </summary>
internal static partial class ScriptSyntax
{
    // The last letter gets a mark of its own, a capital too, so that the word can be put back exactly as it was.
    private const string Using = "usin\u011D";
    private const string Configuration = "configuratio\u00F1";

    /// <summary>A shorter script is read again in less time than it takes to notice.</summary>
    private const int WorthKeeping = 2_000;

    private static readonly RecentResults<string, ParsedScript> Recent = new(capacity: 12, maxLength: 1_000_000);

    /// <param name="remember">False for text that nobody will ask for again.</param>
    public static ParsedScript Parse(string script, bool remember = true) =>
        remember && script.Length >= WorthKeeping ? Recent.Get(script, script.Length, () => Read(script)) : Read(script);

    private static ParsedScript Read(string script)
    {
        // With another last letter, the words mean nothing to the parser and everything stays in its place.
        var text = Keyword().Replace(script, match => match.Value[..^1] + match.Value[^1] switch { 'g' => '\u011D', 'G' => '\u011C', 'n' => '\u00F1', _ => '\u00D1' }).ToCharArray();
        var tree = Read(text, out var tokens, out var errors);
        var problems = new List<ScriptProblem>();
        var usings = new List<IScriptExtent>();
        var hidden = new List<IScriptExtent>();
        foreach (var command in text.AsSpan().SequenceEqual(script) ? [] : tree.FindAll(a => a is CommandAst { InvocationOperator: TokenKind.Unknown }, searchNestedScriptBlocks: true).Cast<CommandAst>())
        {
            if (IsWord(command, 0, Configuration) && !HasNameAndBlock(command, tokens))
            {
                problems.Add(ScriptProblem.At(command.Extent, "A configuration needs a name and then a block in braces."));
            }
            else if (IsWord(command, 0, Using))
            {
                usings.Add(command.Extent);
                if (command.CommandElements.Count > 2 && (IsWord(command, 1, "module") || IsWord(command, 1, "assembly")))
                {
                    hidden.Add(command.Extent);
                    for (var i = command.Extent.StartOffset; i < command.Extent.EndOffset; i++)
                    {
                        text[i] = text[i] is '\r' or '\n' ? text[i] : ' ';
                    }
                }
                else if (command.CommandElements.Count > 2 && IsWord(command, 1, "namespace"))
                {
                    // Nothing is looked up for this one, and the parser knows best where it can go.
                    script.AsSpan(command.Extent.StartOffset, Using.Length).CopyTo(text.AsSpan(command.Extent.StartOffset));
                    if (command.CommandElements is [_, _, StringConstantExpressionAst { StringConstantType: StringConstantType.BareWord } ns])
                    {
                        script.AsSpan(ns.Extent.StartOffset, ns.Extent.EndOffset - ns.Extent.StartOffset).CopyTo(text.AsSpan(ns.Extent.StartOffset));
                    }
                }
                else
                {
                    problems.Add(ScriptProblem.At(command.Extent, "A using statement needs namespace, module or assembly and then a name."));
                }
            }
        }

        if (usings.Count > 0)
        {
            var before = errors;
            tree = Read(text, out tokens, out errors);
            if (hidden.Count > 0)
            {
                // Classes can use types and attributes from what wasn't looked up.
                errors = [.. errors.Where(e => e.ErrorId is not ("TypeNotFound" or "CustomAttributeTypeNotFound"))];
                problems.AddRange(before
                    .Where(e => hidden.Any(h => h.StartOffset <= e.Extent.StartOffset && (e.Extent.StartOffset < h.EndOffset || e.Extent.EndOffset == h.EndOffset))
                        && !errors.Any(after => after.Extent.StartOffset == e.Extent.StartOffset && after.ErrorId == e.ErrorId))
                    .Select(e => ScriptProblem.At(e.Extent, e.Message)));
                var firstCode = tokens
                    .Where(t => t.Kind is not (TokenKind.NewLine or TokenKind.Comment or TokenKind.Semi or TokenKind.LineContinuation or TokenKind.EndOfInput)
                        && !usings.Any(u => u.StartOffset <= t.Extent.StartOffset && t.Extent.StartOffset < u.EndOffset))
                    .Select(t => t.Extent.StartOffset)
                    .DefaultIfEmpty(int.MaxValue)
                    .Min();
                problems.AddRange(hidden.Where(h => h.StartOffset > firstCode).Select(h => ScriptProblem.At(h, "A 'using' statement must appear before any other statements in a script.")));
            }
        }

        problems.AddRange(WindowsPowerShell.NewerSyntax(tree, tokens));

        // Where both have something to say about one place, PowerShell's own words come first.
        return new ParsedScript(tree, tokens, errors, [.. usings.OrderBy(u => u.StartOffset)], [.. errors.Select(e => ScriptProblem.At(e.Extent, e.Message)).Concat(problems).OrderBy(p => p.Start)]);
    }

    /// <summary>Parses text that has nothing to look up in it. For code that's nested too deeply there's an error and an empty tree.</summary>
    private static ScriptBlockAst Read(char[] text, out Token[] tokens, out ParseError[] errors) =>
        Parser.ParseInput(new string(text), out tokens, out errors) ?? Parser.ParseInput(string.Empty, out _, out _);

    /// <summary>
    /// A name, message or value from a parsed script with the words as they are in the script. Everything that's taken out of
    /// a tree to keep has to go through here, because "using" and "configuration" are changed in it wherever they are, also
    /// in a file name. Positions are right, so a part of the script itself can also be cut out by its place.
    /// </summary>
    public static string Restore(string text) =>
        text.AsSpan().IndexOfAny("\u011D\u011C\u00F1\u00D1") < 0 ? text
            : SwappedKeyword().Replace(text, match => match.Value[..^1] + match.Value[^1] switch { '\u011D' => 'g', '\u011C' => 'G', '\u00F1' => 'n', _ => 'N' });

    /// <summary>In quotes or with a backtick in it, a word isn't a keyword.</summary>
    private static bool IsWord(CommandAst command, int index, string word) => command.CommandElements[index].Extent.Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    private static bool HasNameAndBlock(CommandAst configuration, Token[] tokens) => configuration.CommandElements.Count switch
    {
        1 => false,

        // The block can start on the next line, also after a comment.
        2 => configuration.CommandElements[1].Extent.Text is not ['=', ..]
            && tokens.FirstOrDefault(t => t.Extent.StartOffset >= configuration.Extent.EndOffset
                && t.Kind is not (TokenKind.NewLine or TokenKind.Comment or TokenKind.LineContinuation))?.Kind == TokenKind.LCurly,
        _ => configuration.CommandElements[^1] is ScriptBlockExpressionAst && configuration.CommandElements[1].Extent.Text is not ['=', ..],
    };

    [GeneratedRegex(@"(?<![\w.$@:-])(?:using|configuration)(?![\w:-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Keyword();

    [GeneratedRegex(@"(?:usin\u011D|configuratio\u00F1)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SwappedKeyword();
}
