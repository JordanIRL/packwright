using System.Management.Automation.Language;
using Packwright.Core.Catalog;
using Packwright.Core.Library;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public sealed class SnippetTests
{
    private static Snippet Make(string script, string prefix = "") => new() { Name = "Test", Script = script, Prefix = prefix };

    /// <summary>Inserts at the | in the script, or over the text between two of them.</summary>
    private static string Insert(string marked, string snippet, string prefix = "", string newLine = "\n")
    {
        var start = marked.IndexOf('|');
        var end = marked.LastIndexOf('|');
        var length = end > start ? end - start - 1 : 0;
        var script = marked.Replace("|", string.Empty, StringComparison.Ordinal);
        var edit = SnippetText.Insert(script, start, length, Make(snippet, prefix), newLine);
        return edit.ApplyTo(script).Insert(edit.Caret, "|");
    }

    [Theory]
    [InlineData("|", "a\nb", "a\nb|")]
    [InlineData("one\n|\ntwo", "a", "one\na|\ntwo")]
    [InlineData("if (1) {\n    |\n}", "try {\n    a\n}\ncatch { }", "if (1) {\n    try {\n        a\n    }\n    catch { }|\n}")]
    [InlineData("\t|", "a\n\nb", "\ta\n\n\tb|")]
    [InlineData("    $x = |1|", "@{\n    A = 1\n}", "    $x = @{\n        A = 1\n    }|")]
    [InlineData("    |old\n    lines|\n", "a\nb", "    a\n    b|\n")]
    [InlineData("|everything|", "", "|")]
    [InlineData("if (1) {\n|    Old\n|    Next\n}", "New", "if (1) {\n    New|\n    Next\n}")]
    [InlineData("|    Old\n    Gone\n|    Next", "a\nb", "    a\n    b|\n    Next")]
    [InlineData("a |  b|", "c", "a c|")]
    [InlineData("|\n|x", "c", "c|\nx")]
    [InlineData("x|", "    a\n      b\n    c", "xa\n  b\nc|")]
    public void SnippetsLineUpWithTheCaretAndReplaceTheSelection(string script, string snippet, string expected) =>
        Assert.Equal(expected, Insert(script, snippet));

    [Theory]
    [InlineData("a\r\n    |", "b\nc", "\n", "a\r\n    b\r\n    c|")]
    [InlineData("a\r    |", "b\r\nc", "\n", "a\r    b\r    c|")]
    [InlineData("a\n    |", "b\rc", "\r", "a\n    b\n    c|")]
    [InlineData("|", "b\nc", "\r", "b\rc|")]
    [InlineData("|  a\r\n|b", "c", "\n", "  c|\r\nb")]
    public void SnippetsUseTheLineEndingsAlreadyInTheScript(string script, string snippet, string newLine, string expected) =>
        Assert.Equal(expected, Insert(script, snippet, newLine: newLine));

    [Fact]
    public void TextInsideStringsNeverMoves()
    {
        const string snippet = "$text = @'\nName\n  Indented\n'@\nWrite-Output $text\n$more = \"one\ntwo\"";
        var result = Insert("if (1) {\n    |\n}", snippet).Replace("|", string.Empty, StringComparison.Ordinal);
        Assert.Equal("if (1) {\n    $text = @'\nName\n  Indented\n'@\n    Write-Output $text\n    $more = \"one\ntwo\"\n}", result);
        Parser.ParseInput(result, out _, out var errors);
        Assert.Empty(errors);

        // Taking the shared indentation away leaves such lines alone too.
        Assert.Equal("$t = @\"\nx\n\"@\nb", SnippetText.Outdent("\n    $t = @\"\nx\n\"@\n    b\n\n"));
    }

    [Fact]
    public void UnicodeGoesInAsItIs()
    {
        const string script = "Write-Output 'Zażółć 日本語 🎁 | é'";
        Assert.Equal("Write-Output 'Zażółć 日本語 🎁 naïve “quotes” 🚀| é'", Insert(script, "naïve “quotes” 🚀"));
        var format = new SnippetFormat();
        var saved = format.Deserialize(format.Serialize(new Snippet { Name = "Ünï 🎁", Script = "'日本語 🚀'\r\n'é'", Tags = ["żółty"], Prefix = "uni" }));
        Assert.Equal(("Ünï 🎁", "'日本語 🚀'\n'é'", "żółty", "uni"), (saved.Name, saved.Script, saved.Tags.Single(), saved.Prefix));
    }

    [Theory]
    [InlineData("    LOG|", "    a\n    b|")]
    [InlineData("x; log|", "x; a\nb|")]
    [InlineData("$log|", "$loga\nb|")]
    [InlineData("catalog|", "cataloga\nb|")]
    [InlineData("'log|'", "'loga\nb|'")]
    [InlineData("a.log|", "a.loga\nb|")]
    public void APrefixTypedBeforeTheCaretIsReplaced(string script, string expected) => Assert.Equal(expected, Insert(script, "a\nb", prefix: "log"));

    [Fact]
    public void ASelectionBecomesASnippetWithoutItsIndentation()
    {
        const string script = "if (1) {\r        try {\r            a\r        }\r}";
        Assert.Equal("try {\n    a\n}", SnippetText.FromSelection(script, script.IndexOf("try", StringComparison.Ordinal), "try {\r            a\r        }".Length));
        Assert.Equal("if (1) {\n        try {\n            a\n        }\n}", SnippetText.FromSelection(script, 3, 0));
        Assert.Equal(string.Empty, SnippetText.FromSelection(" \n ", 0, 0));
        Assert.Equal("\ta\n  b", SnippetText.Outdent("\ta\n  b"));
    }

    [Fact]
    public void PrefixesAreShortWordsNobodyElseUses()
    {
        var saved = new Snippet { Name = "First", Prefix = "log" };
        Assert.Null(Snippet.PrefixProblem("", [saved]));
        Assert.Null(Snippet.PrefixProblem(" wait-2 ", [saved]));
        Assert.Equal("\"First\" already uses the prefix log.", Snippet.PrefixProblem("LOG", [saved]));
        Assert.All(new[] { "two words", "1st", "$x", "a.b", new string('a', 21) }, p => Assert.Contains("letters, numbers", Snippet.PrefixProblem(p, [])));

        using var work = TestPaths.Temp();
        var library = new SavedLibrary<Snippet>(work, new SnippetFormat());
        library.Save(new Snippet { Name = "First", Script = "a", Prefix = "log", Tags = ["x"] });
        Assert.Contains("already uses", Assert.Throws<InvalidOperationException>(() => library.Save(new Snippet { Name = "Second", Script = "b", Prefix = "Log" })).Message);
        Assert.Throws<InvalidOperationException>(() => library.Save(new Snippet { Name = "Empty", Script = " \n" }));
        var copy = library.Duplicate(library.List().Items.Single().Id);
        Assert.Equal(("First copy", "", "a", "x"), (copy.Name, copy.Prefix, copy.Script, copy.Tags.Single()));
        Assert.Equal(2, library.List().Items.Count);
    }

    [Theory]
    [InlineData("""{ "script": "" }""")]
    [InlineData("""{ "script": 5 }""")]
    [InlineData("""{ "script": "a", "tags": "x" }""")]
    [InlineData("""{ "script": "a", "tags": [ 1 ] }""")]
    [InlineData("""{ "script": "a", "prefix": "two words" }""")]
    public void DamagedSnippetsAreRefused(string body) =>
        Assert.Throws<FormatException>(() => new SnippetFormat().Deserialize("""{ "format": "packwright-snippet", "schemaVersion": 1, "name": "Bad", """ + body[1..]));

    [Fact]
    public void ExamplesAreValidForTheOldestToolkitAndHaveTheirOwnPrefixes()
    {
        Assert.All(SnippetExamples.All, e =>
        {
            Assert.Empty(ScriptAnalyzer.Analyze(e.Script, PsadtCommandCatalog.Default));
            Assert.Null(new SnippetFormat().Problem(e, SnippetExamples.All.Where(o => o != e).ToList()));
            Assert.Equal(e.Script, SnippetText.Outdent(e.Script));
            Assert.NotEmpty(e.Description);
            Assert.NotEmpty(e.Tags);
        });
        Assert.Equal(SnippetExamples.All.Count, SnippetExamples.All.Select(e => (e.Id, e.Name)).Distinct().Count());
    }

    [Fact]
    public void SearchLooksThroughNamesTagsPrefixesAndCode()
    {
        var snippet = new Snippet { Name = "Wait", Description = "Five minutes", Tags = ["installer"], Prefix = "w8", Script = "Start-Sleep 5" };
        Assert.All(new[] { "wait", "FIVE", "install", "w8", "start-sleep minutes", "" }, q => Assert.True(snippet.Matches(q)));
        Assert.False(snippet.Matches("wait registry"));
    }
}
