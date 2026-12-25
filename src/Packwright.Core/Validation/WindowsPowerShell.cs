using System.Management.Automation.Language;
using System.Text.RegularExpressions;

namespace Packwright.Core.Validation;

/// <summary>
/// Finds PowerShell that only version 6 or later understands. Packwright reads scripts with a newer parser than the
/// Windows PowerShell 5.1 that runs them on devices, where one such operator stops the whole script from starting.
/// </summary>
internal static partial class WindowsPowerShell
{
    public static List<ScriptProblem> NewerSyntax(ScriptBlockAst tree, IReadOnlyList<Token> tokens)
    {
        var problems = new List<ScriptProblem>();
        AddTokens(tokens, problems);
        foreach (var ast in tree.FindAll(a => a is TernaryExpressionAst or PipelineBaseAst or NamedBlockAst { BlockKind: TokenKind.Clean } or CommandAst, searchNestedScriptBlocks: true))
        {
            switch (ast)
            {
                case TernaryExpressionAst:
                    problems.Add(Newer(ast.Extent, "a condition with ? and :", "Use if and else instead."));
                    break;
                case PipelineAst { Background: true } or PipelineChainAst { Background: true }:
                    problems.Add(Newer(ast.Extent, "& at the end of a command", "Use Start-Job instead."));
                    break;
                case NamedBlockAst block:
                    problems.Add(Newer(block.Extent, "clean blocks", "Use try and finally instead."));
                    break;
                case CommandAst command when command.GetCommandName() is { } name && (name.Equals("ForEach-Object", StringComparison.OrdinalIgnoreCase) || name is "%")
                    && command.CommandElements.OfType<CommandParameterAst>().FirstOrDefault(p => p.ParameterName.Equals("Parallel", StringComparison.OrdinalIgnoreCase)) is { } parallel:
                    problems.Add(Newer(parallel.Extent, "ForEach-Object -Parallel", "Leave -Parallel out."));
                    break;
            }
        }

        return problems;
    }

    private static void AddTokens(IReadOnlyList<Token> tokens, List<ScriptProblem> problems)
    {
        var startsLine = false;
        foreach (var token in tokens)
        {
            switch (token)
            {
                case { Kind: TokenKind.QuestionQuestion or TokenKind.QuestionQuestionEquals }:
                    problems.Add(Newer(token.Extent, $"the {token.Text} operator", "Use if and else instead."));
                    break;
                case { Kind: TokenKind.QuestionDot or TokenKind.QuestionLBracket }:
                    problems.Add(Newer(token.Extent, $"the {token.Text} operator", "Check for $null with if instead."));
                    break;
                case { Kind: TokenKind.AndAnd or TokenKind.OrOr }:
                    problems.Add(Newer(token.Extent, $"the {token.Text} operator", "Put the commands on separate lines and check $? or $LASTEXITCODE between them."));
                    break;
                case { Kind: TokenKind.Pipe } when startsLine:
                    problems.Add(Newer(token.Extent, "a line that starts with |", "Put the | at the end of the line before it."));
                    break;
                case NumberToken number when NewerNumber().IsMatch(number.Text):
                    problems.Add(Newer(token.Extent, $"numbers such as {number.Text}", "Use a type instead, such as [byte]5."));
                    break;
                case StringExpandableToken text:
                    if (NewerEscape().Match(text.Text) is { Success: true } escape)
                    {
                        problems.Add(Newer(token.Extent, $"{escape.Groups["escape"].Value} in text", "Use [char] with the character's number instead."));
                    }

                    if (text.NestedTokens is { Count: > 0 } nested)
                    {
                        AddTokens(nested, problems);
                    }

                    break;
            }

            startsLine = token.Kind == TokenKind.NewLine || (startsLine && token.Kind == TokenKind.Comment);
        }
    }

    private static ScriptProblem Newer(IScriptExtent extent, string what, string instead) =>
        ScriptProblem.At(extent, $"Windows PowerShell 5.1, which runs this on devices, doesn't have {what}. {instead}");

    /// <summary>Binary numbers and the suffixes for bytes, shorts, unsigned and big numbers.</summary>
    [GeneratedRegex(@"^[+-]?(?:0b[01]+|(?:0x[0-9a-f]+|[0-9.]+(?:e[+-]?[0-9]+)?)(?:u[ysl]?|y|s|n))(?:[kmgtp]b)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NewerNumber();

    /// <summary>`u{1F600} and `e. A backtick after another one is only a character.</summary>
    [GeneratedRegex(@"(?<!`)(?:``)*(?<escape>`(?:u\{[0-9a-fA-F]+\}|e))", RegexOptions.CultureInvariant)]
    private static partial Regex NewerEscape();
}
