using System.Text;
using System.Text.RegularExpressions;
using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

/// <summary>How far a look inside an installer has got.</summary>
public readonly record struct OptionScanProgress(string Stage, long Done, long Total)
{
    public double Fraction => Total > 0 ? Math.Clamp((double)Done / Total, 0, 1) : 0;
}

/// <summary>
/// Looks inside an installer for the options it accepts: unpacks the cabinets it carries, then reads the usage text,
/// setup program and MSI packages inside them. Nothing is run or installed.
/// </summary>
public static partial class InstallerContents
{
    private const long MaxTextFile = 4L << 20;
    private const long MaxProgramFile = 48L << 20;
    private const long MaxMsiFile = 1L << 30;
    private const long MaxOuterRead = 64L << 20;

    [GeneratedRegex(@"install|setup|bootstrap|helper|wrapper|deploy|launch|prereq|config|settings|options|feature|custom", RegexOptions.IgnoreCase)]
    private static partial Regex SetupProgramName();

    [GeneratedRegex(@"vc_?redist|vcruntime|msvcp|ucrt|api-ms-win|ndp\d|dotnet|windowsdesktop-runtime|aspnetcore|webview2|directx|dxsetup|sentry|winrt|pinvoke|newtonsoft|^system\.|^microsoft\.|^interop\.", RegexOptions.IgnoreCase)]
    private static partial Regex Redistributable();

    [GeneratedRegex(@"eula|licen[cs]e|third[-_ ]?party|notice|copying|credits", RegexOptions.IgnoreCase)]
    private static partial Regex LegalText();

    [GeneratedRegex(@"^(?<stem>.*?)[_.\-](?<lang>[a-z]{2}(?:[-_][A-Za-z]{2,4})?)$", RegexOptions.IgnoreCase)]
    private static partial Regex LanguageSuffix();

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xml", ".ini", ".txt", ".json", ".cfg", ".config", ".inf", ".properties", ".md",
    };

    private static readonly HashSet<string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        "en", "de", "es", "fr", "it", "ja", "ko", "nl", "pt", "ru", "zh", "sv", "da", "fi", "nb", "no", "pl", "cs", "hu", "tr", "el",
        "he", "ar", "th", "uk", "ro", "sk", "sl", "hr", "bg", "et", "lv", "lt", "ca", "eu", "gl", "id", "ms", "vi",
    };

    /// <summary>Looks inside the installer at <paramref name="path"/> for the options it accepts.</summary>
    public static OptionFinding FindOptions(string path, InstallerAnalysis? analysis = null, IProgress<OptionScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var finding = new OptionFinding { CheckedUtc = DateTime.UtcNow };
        var texts = new List<(string Name, string Text)>();
        var programs = new List<(string File, BinaryStrings Strings)>();
        var msiOptions = new List<InstallerOption>();
        var icons = analysis?.Icon is null ? new List<(string Product, byte[] Icon)>() : null;
        var ownNames = new List<string> { Path.GetFileNameWithoutExtension(path) };
        if (analysis is not null)
        {
            ownNames.Add(analysis.ProductName);
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        var head = new byte[8];
        stream.ReadAtLeast(head, head.Length, false);
        stream.Position = 0;
        if (head.AsSpan().SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }))
        {
            try
            {
                var msi = MsiReader.Open(stream);
                finding.Options = InstallerOptions.FromMsi(Path.GetFileName(path), msi.Properties);
                finding.FilesRead.Add(Path.GetFileName(path));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or ArgumentException or OpenMcdf.FileFormatException)
            {
                finding.Problem = "The MSI package is truncated or damaged.";
            }

            return finding;
        }

        progress?.Report(new OptionScanProgress("Looking for packed files", 0, 1));
        var cabinets = Cabinet.FindAll(stream, cancellationToken);
        finding.FilesInside = cabinets.Sum(c => c.Files.Count);
        ownNames.AddRange(cabinets.SelectMany(c => c.Files).Select(f => Path.GetFileNameWithoutExtension(f.Name)));

        var tempFolder = Path.Combine(Path.GetTempPath(), "Packwright", "Unpack", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            foreach (var cab in cabinets)
            {
                var picks = cab.Files.Where(f => Kind(f) != FileKind.Skip).ToList();
                if (picks.Count == 0)
                {
                    continue;
                }

                var wanted = new HashSet<CabinetEntry>(picks, ReferenceEqualityComparer.Instance);
                cab.Extract(
                    wanted.Contains,
                    entry => Kind(entry) == FileKind.Msi
                        ? CreateTempFile(tempFolder)
                        : new MemoryStream((int)Math.Min(Math.Max(0, entry.Size), 64 << 10)),
                    (entry, s) =>
                    {
                        try
                        {
                            Read(entry, s, texts, programs, msiOptions, finding, icons);
                        }
                        finally
                        {
                            var temp = (s as FileStream)?.Name;
                            s.Dispose();
                            if (temp is not null)
                            {
                                TryDelete(temp);
                            }
                        }
                    },
                    progress is null ? null : new RelayProgress<CabinetProgress>(p => progress.Report(new OptionScanProgress("Unpacking", p.Done, p.Total))),
                    cancellationToken);
            }
        }
        catch (CompressedDataException ex)
        {
            finding.Problem = ex.Message;
        }
        finally
        {
            TryDeleteFolder(tempFolder);
        }

        finding.Icon = icons is null ? null : ChooseIcon(icons, analysis?.BestName ?? string.Empty);

        // The installer's own program, outside the cabinets it carries.
        programs.Add((Path.GetFileName(path), ReadOuterProgram(stream, cabinets)));

        if (analysis?.Help is { Text.Length: > 0 } help)
        {
            texts.Insert(0, (HelpName, help.Text));
        }

        progress?.Report(new OptionScanProgress("Reading", 1, 1));
        var helpOptions = new List<InstallerOption>();
        foreach (var (name, text) in PreferEnglish(texts))
        {
            var found = InstallerOptions.FromHelp(text, name);
            if (found.Count > 0)
            {
                helpOptions.AddRange(found);
                if (!finding.FilesRead.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    finding.FilesRead.Add(name);
                }
            }

            if (name != HelpName)
            {
                NoteSwitches(finding, text, name);
            }

            if (InstallerOptions.LooksLikeHelp(text) && InstallerOptions.MentionsMsiProperties(text))
            {
                finding.PassesMsiProperties = true;
            }
        }

        // Usage text kept as a string inside a program, such as a message box shown for /?.
        foreach (var (file, strings) in programs)
        {
            foreach (var text in strings.Literals.Concat(strings.Native).Where(t => t.Length >= 120 && t.Contains('\n') && InstallerOptions.LooksLikeHelp(t)))
            {
                helpOptions.AddRange(InstallerOptions.FromHelp(text, file));
                NoteSwitches(finding, text, file);
            }
        }

        var codeOptions = InstallerOptions.FromCode(programs, ownNames);
        finding.Options = InstallerOptions.Merge(Distinct(helpOptions), codeOptions, msiOptions);
        foreach (var file in codeOptions.SelectMany(o => o.FoundIn).Concat(msiOptions.SelectMany(o => o.FoundIn)))
        {
            if (!finding.FilesRead.Contains(file, StringComparer.OrdinalIgnoreCase))
            {
                finding.FilesRead.Add(file);
            }
        }

        if (finding.Options.Count == 0 && finding.Problem.Length == 0)
        {
            finding.Problem = cabinets.Count == 0
                ? "Packwright found no packed files it can open inside this installer, and its own program lists no options."
                : $"None of the {finding.FilesInside} files packed inside it list options.";
        }

        return finding;
    }

    /// <summary>The icon of the MSI that's most like the app. The one of a runtime the app needs says nothing about it.</summary>
    private static byte[]? ChooseIcon(List<(string Product, byte[] Icon)> icons, string app) => icons
        .Where(i => !InstalledAppNames.IsPrerequisite(i.Product) || InstalledAppNames.IsPrerequisite(app))
        .OrderByDescending(i => i.Product.Length > 0 && app.Length > 0
            && (i.Product.Contains(app, StringComparison.OrdinalIgnoreCase) || app.Contains(i.Product, StringComparison.OrdinalIgnoreCase)))
        .FirstOrDefault().Icon;

    private const string HelpName = "the installer's help";

    /// <summary>Keeps the switches of the first usage text that lists a silent one.</summary>
    private static void NoteSwitches(OptionFinding finding, string text, string file)
    {
        var switches = InstallerOptions.SwitchesIn(text);
        if (finding.Switches.Count == 0 && SwitchText.Suggest(new SwitchMentions(switches, []), SwitchSource.PackedHelp, string.Empty) is not null)
        {
            finding.Switches = switches;
            finding.SwitchesFrom = file;
        }
    }

    /// <summary>Records what was found inside the installer, and suggests the silent switches its packed usage text lists.</summary>
    public static void Apply(InstallerAnalysis analysis, OptionFinding finding)
    {
        analysis.Options = finding;
        analysis.SwitchCandidates.RemoveAll(c => c.Source == SwitchSource.PackedHelp);
        var mentions = new SwitchMentions(finding.Switches, []);
        if (SwitchText.Suggest(mentions, SwitchSource.PackedHelp, $"The usage text packed inside the installer ({finding.SwitchesFrom}) lists these switches.") is { } candidate)
        {
            SwitchSuggestions.Add(analysis, candidate, "The usage text packed inside the installer lists the same switches.");
        }
        else
        {
            SwitchSuggestions.Order(analysis);
        }
    }

    private enum FileKind
    {
        Skip,
        Text,
        Program,
        Msi,
    }

    private static FileKind Kind(CabinetEntry entry)
    {
        var name = Path.GetFileName(entry.Name);
        var extension = Path.GetExtension(name);
        if (string.Equals(extension, ".msi", StringComparison.OrdinalIgnoreCase))
        {
            return entry.Size <= MaxMsiFile ? FileKind.Msi : FileKind.Skip;
        }

        if (TextExtensions.Contains(extension))
        {
            return entry.Size <= MaxTextFile && !LegalText().IsMatch(name) ? FileKind.Text : FileKind.Skip;
        }

        if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) || extension.Equals(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return entry.Size <= MaxProgramFile && SetupProgramName().IsMatch(name) && !Redistributable().IsMatch(name) ? FileKind.Program : FileKind.Skip;
        }

        return FileKind.Skip;
    }

    private static void Read(CabinetEntry entry, Stream stream, List<(string, string)> texts, List<(string, BinaryStrings)> programs, List<InstallerOption> msiOptions, OptionFinding finding, List<(string, byte[])>? icons)
    {
        var name = Path.GetFileName(entry.Name);
        switch (Kind(entry))
        {
            case FileKind.Text:
                texts.Add((name, Decode(((MemoryStream)stream).ToArray())));
                break;
            case FileKind.Program:
                programs.Add((name, BinaryStrings.Read(((MemoryStream)stream).GetBuffer().AsSpan(0, (int)stream.Length))));
                break;
            case FileKind.Msi:
                try
                {
                    var msi = MsiReader.Open(stream);
                    if (icons is not null && InstallerIcon.FromMsi(stream, msi, unpack: false) is { } icon)
                    {
                        icons.Add((msi.Get("ProductName"), icon));
                    }

                    msiOptions.AddRange(InstallerOptions.FromMsi(name, msi.Properties));
                    if (msi.Get("ProductCode") is { Length: > 0 } productCode)
                    {
                        finding.Msis.Add(new PackedMsi
                        {
                            File = name,
                            ProductName = msi.Get("ProductName"),
                            ProductVersion = msi.Get("ProductVersion"),
                            Manufacturer = msi.Get("Manufacturer"),
                            ProductCode = productCode,
                            UpgradeCode = msi.Get("UpgradeCode"),
                        });
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or ArgumentException or OpenMcdf.FileFormatException)
                {
                    // A damaged MSI only means fewer options.
                }

                break;
        }
    }

    private static BinaryStrings ReadOuterProgram(FileStream stream, List<Cabinet> cabinets)
    {
        var ranges = new List<(long Start, long End)>();
        var position = 0L;
        foreach (var cab in cabinets.OrderBy(c => c.Offset))
        {
            if (cab.Offset > position)
            {
                ranges.Add((position, cab.Offset));
            }

            position = Math.Max(position, cab.Offset + cab.Size);
        }

        ranges.Add((position, stream.Length));
        using var buffer = new MemoryStream();
        foreach (var (start, end) in ranges)
        {
            var take = Math.Min(end - start, MaxOuterRead - buffer.Length);
            if (take <= 0)
            {
                continue;
            }

            stream.Position = start;
            var chunk = new byte[take];
            stream.ReadExactly(chunk);
            buffer.Write(chunk);
        }

        return BinaryStrings.Read(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    /// <summary>When the same text comes in several languages, such as Strings_en.xml and Strings_de.xml, keeps the English one.</summary>
    private static IEnumerable<(string Name, string Text)> PreferEnglish(List<(string Name, string Text)> texts)
    {
        var groups = texts.GroupBy(t =>
        {
            var stem = Path.GetFileNameWithoutExtension(t.Name);
            return LanguageSuffix().Match(stem) is { Success: true } m && Languages.Contains(m.Groups["lang"].Value.Split('-', '_')[0])
                ? m.Groups["stem"].Value + Path.GetExtension(t.Name)
                : t.Name;
        }, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var list = group.ToList();
            var english = list.Where(t => LanguageSuffix().Match(Path.GetFileNameWithoutExtension(t.Name)) is { Success: true } m
                && m.Groups["lang"].Value.StartsWith("en", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var t in english.Count > 0 ? english : list)
            {
                yield return t;
            }
        }
    }

    private static List<InstallerOption> Distinct(List<InstallerOption> options) =>
        options.GroupBy(o => o.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();

    private static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, (bytes.Length - 2) & ~1);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, (bytes.Length - 2) & ~1);
        }

        var zeros = 0;
        var pairs = 0;
        var limit = Math.Min(bytes.Length, 400);
        for (var i = 1; i < limit; i += 2)
        {
            pairs++;
            if (bytes[i] == 0)
            {
                zeros++;
            }
        }

        return pairs >= 8 && zeros * 4 >= pairs * 3 ? Encoding.Unicode.GetString(bytes, 0, bytes.Length & ~1) : Encoding.UTF8.GetString(bytes);
    }

    private static FileStream CreateTempFile(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N")[..12] + ".msi");
        return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1 << 16, FileOptions.DeleteOnClose);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Passes progress straight on, on the thread that reports it. Progress&lt;T&gt; would queue each report on the thread
/// pool, so reports could arrive out of order or after the work has finished.
/// </summary>
internal sealed class RelayProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
