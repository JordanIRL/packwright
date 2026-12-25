using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

/// <summary>Works out what an installer is, who makes it, and how to run it silently.</summary>
public static class InstallerAnalyzer
{
    private const int HeadScanBytes = 8 * 1024 * 1024;
    private const int TailScanBytes = 2 * 1024 * 1024;

    public static InstallerAnalysis Analyze(string path)
    {
        var info = new FileInfo(path);
        var result = new InstallerAnalysis { FileName = info.Name, FileSize = info.Exists ? info.Length : 0 };
        var ext = info.Extension.ToLowerInvariant();

        try
        {
            switch (ext)
            {
                case ".msi":
                    AnalyzeMsi(path, result);
                    break;
                case ".msp":
                    result.Kind = InstallerKind.Msp;
                    result.Framework = InstallerFramework.WindowsInstaller;
                    result.Confidence = Confidence.High;
                    ReadMspSummary(path, result);
                    break;
                case ".mst":
                    result.Kind = InstallerKind.Mst;
                    result.Framework = InstallerFramework.WindowsInstaller;
                    result.Confidence = Confidence.High;
                    break;
                case ".msix" or ".msixbundle" or ".appx" or ".appxbundle":
                    AnalyzeMsix(path, result);
                    break;
                case ".exe":
                    AnalyzeExe(path, result);
                    break;
                case ".ps1" or ".cmd" or ".bat" or ".vbs":
                    result.Kind = InstallerKind.Script;
                    result.Framework = InstallerFramework.None;
                    result.Confidence = Confidence.Medium;
                    break;
                case ".zip" or ".7z" or ".cab":
                    result.Kind = InstallerKind.Archive;
                    result.Notes.Add("Archives aren't run directly. Extract them in a step, or add the extracted files instead.");
                    break;
                default:
                    result.Kind = InstallerKind.Unknown;
                    break;
            }
        }
        catch (Exception ex)
        {
            result.Notes.Add($"Couldn't read all metadata: {ex.Message}");
        }

        return result;
    }

    // ------------------------------------------------------------------ MSI

    private static void AnalyzeMsi(string path, InstallerAnalysis result)
    {
        result.Kind = InstallerKind.Msi;
        result.Framework = InstallerFramework.WindowsInstaller;
        result.Confidence = Confidence.High;
        result.Evidence.Add("It's a Windows Installer package. The toolkit runs it silently with msiexec, so no switches are needed.");

        var msi = MsiReader.Open(path);
        if (msi.ShortcutPrograms.Count > 0)
            result.ShortcutPrograms = msi.ShortcutPrograms.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        result.ProductName = msi.Get("ProductName");
        result.ProductVersion = msi.Get("ProductVersion");
        result.Manufacturer = msi.Get("Manufacturer");
        result.ProductCode = msi.Get("ProductCode");
        result.UpgradeCode = msi.Get("UpgradeCode");
        result.AllUsers = msi.Get("ALLUSERS");
        result.PackageCode = msi.PackageCode ?? string.Empty;
        result.Language = LanguageCode(msi.Get("ProductLanguage"));
        result.Architecture = ArchitectureFromTemplate(msi.Template);

        foreach (var key in new[] { "ALLUSERS", "MSIINSTALLPERUSER", "ARPSYSTEMCOMPONENT", "ARPNOREMOVE", "ARPNOMODIFY", "REBOOT", "INSTALLLEVEL", "ProductLanguage", "SecureCustomProperties" })
        {
            if (msi.Properties.TryGetValue(key, out var v))
            {
                result.Properties[key] = v;
            }
        }

        if (result.AllUsers is "2" && msi.Get("MSIINSTALLPERUSER") == "1")
        {
            result.Notes.Add("This MSI defaults to a per-user install. The install step adds ALLUSERS=1 so it installs for the whole device.");
        }
        else if (string.IsNullOrEmpty(result.AllUsers))
        {
            result.Notes.Add("The MSI doesn't set ALLUSERS, so it could install for one user only. The install step adds ALLUSERS=1 so it installs for the whole device.");
        }

        if (msi.Get("ARPSYSTEMCOMPONENT") == "1")
        {
            result.Notes.Add("The product is hidden from Installed apps (ARPSYSTEMCOMPONENT=1). Use the MSI product code for detection.");
        }
    }

    private static void ReadMspSummary(string path, InstallerAnalysis result)
    {
        try
        {
            var msp = MsiReader.Open(path);
            result.ProductName = msp.Subject ?? string.Empty;
            result.Manufacturer = msp.Author ?? string.Empty;
            result.ProductCode = (msp.Template ?? string.Empty).Split(';').FirstOrDefault() ?? string.Empty;
            if (!string.IsNullOrEmpty(msp.Comments))
            {
                result.Notes.Add(msp.Comments!);
            }
        }
        catch (Exception)
        {
            // Patches are still usable without summary data.
        }
    }

    public static string ArchitectureFromTemplate(string? template)
    {
        var platform = (template ?? string.Empty).Split(';').FirstOrDefault()?.Trim() ?? string.Empty;
        return platform.ToLowerInvariant() switch
        {
            "x64" or "amd64" => "x64",
            "arm64" => "arm64",
            "intel64" => "ia64",
            "intel" or "" => "x86",
            "arm" => "arm",
            _ => platform,
        };
    }

    /// <summary>Converts an LCID such as 1033 to the two-letter code PSADT uses for AppLang (EN).</summary>
    public static string LanguageCode(string lcid)
    {
        if (!int.TryParse(lcid.Split(',').FirstOrDefault(), out var id) || id == 0)
        {
            return string.Empty;
        }

        try
        {
            return CultureInfo.GetCultureInfo(id).TwoLetterISOLanguageName.ToUpperInvariant();
        }
        catch (CultureNotFoundException)
        {
            return string.Empty;
        }
    }

    // ------------------------------------------------------------------ MSIX

    private static void AnalyzeMsix(string path, InstallerAnalysis result)
    {
        result.Kind = InstallerKind.Msix;
        result.Framework = InstallerFramework.Msix;
        result.Confidence = Confidence.High;
        result.Evidence.Add("It's an MSIX package. The toolkit provisions it for every user without any switches.");

        using var zip = ZipFile.OpenRead(path);
        var manifest = FindZipEntry(zip, "AppxManifest.xml");
        if (manifest is null)
        {
            var bundle = FindZipEntry(zip, "AppxMetadata/AppxBundleManifest.xml");
            if (bundle is not null)
            {
                using var bs = bundle.Open();
                var bdoc = XDocument.Load(bs);
                var bid = bdoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Identity");
                result.PackageIdentityName = (string?)bid?.Attribute("Name") ?? string.Empty;
                result.PackagePublisher = (string?)bid?.Attribute("Publisher") ?? string.Empty;
                result.ProductVersion = (string?)bid?.Attribute("Version") ?? string.Empty;
                var archs = bdoc.Descendants().Where(e => e.Name.LocalName == "Package")
                    .Select(e => ((string?)e.Attribute("Architecture") ?? string.Empty).ToLowerInvariant())
                    .Where(a => a.Length > 0)
                    .Select(a => a == "neutral" ? "x64" : a)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                result.Architecture = archs.Contains("x64") ? "x64" : archs.FirstOrDefault() ?? string.Empty;
                result.ProductName = result.PackageIdentityName;
                result.Manufacturer = PublisherDisplay(result.PackagePublisher);

                // The display name lives in the inner package manifest.
                var inner = bdoc.Descendants().Where(e => e.Name.LocalName == "Package" && string.Equals((string?)e.Attribute("Type"), "application", StringComparison.OrdinalIgnoreCase))
                    .Select(e => (string?)e.Attribute("FileName")).FirstOrDefault(n => n is not null);
                var innerEntry = inner is null ? null : FindZipEntry(zip, inner);
                if (innerEntry is not null)
                {
                    ReadInnerAppxManifest(innerEntry, result);
                }
            }

            return;
        }

        ReadAppxManifest(manifest, result, keepIdentity: false);
    }

    private static ZipArchiveEntry? FindZipEntry(ZipArchive zip, string path)
    {
        var normalized = path.Replace('\\', '/');
        return zip.GetEntry(normalized)
            ?? zip.GetEntry(path)
            ?? zip.Entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase));
    }

    private const long MaxInMemoryInnerMsixBytes = 32L * 1024 * 1024;

    private static void ReadInnerAppxManifest(ZipArchiveEntry innerEntry, InstallerAnalysis result)
    {
        if (innerEntry.Length <= MaxInMemoryInnerMsixBytes)
        {
            using var innerStream = innerEntry.Open();
            using var ms = new MemoryStream();
            innerStream.CopyTo(ms);
            ms.Position = 0;
            using var innerZip = new ZipArchive(ms);
            if (FindZipEntry(innerZip, "AppxManifest.xml") is { } innerManifest)
            {
                ReadAppxManifest(innerManifest, result, keepIdentity: true);
            }

            return;
        }

        var temp = Path.Combine(Path.GetTempPath(), "packwright-msix-" + Guid.NewGuid().ToString("N") + ".msix");
        try
        {
            using (var innerStream = innerEntry.Open())
            using (var tempStream = File.Create(temp))
            {
                innerStream.CopyTo(tempStream);
            }

            using var innerZip = ZipFile.OpenRead(temp);
            if (FindZipEntry(innerZip, "AppxManifest.xml") is { } innerManifest)
            {
                ReadAppxManifest(innerManifest, result, keepIdentity: true);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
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

    private static void ReadAppxManifest(ZipArchiveEntry entry, InstallerAnalysis result, bool keepIdentity)
    {
        using var s = entry.Open();
        var doc = XDocument.Load(s);
        var identity = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Identity");
        var props = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Properties");
        if (!keepIdentity)
        {
            result.PackageIdentityName = (string?)identity?.Attribute("Name") ?? string.Empty;
            result.PackagePublisher = (string?)identity?.Attribute("Publisher") ?? string.Empty;
            result.ProductVersion = (string?)identity?.Attribute("Version") ?? string.Empty;
            result.Architecture = ((string?)identity?.Attribute("ProcessorArchitecture") ?? string.Empty).ToLowerInvariant() switch
            {
                "x64" => "x64",
                "x86" => "x86",
                "arm64" => "arm64",
                "neutral" => "x64",
                var other => other,
            };
        }

        var displayName = props?.Elements().FirstOrDefault(e => e.Name.LocalName == "DisplayName")?.Value;
        var publisherName = props?.Elements().FirstOrDefault(e => e.Name.LocalName == "PublisherDisplayName")?.Value;
        result.ProductName = !string.IsNullOrWhiteSpace(displayName) && !displayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) ? displayName : result.PackageIdentityName;
        result.Manufacturer = !string.IsNullOrWhiteSpace(publisherName) && !publisherName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) ? publisherName : PublisherDisplay(result.PackagePublisher);
    }

    private static string PublisherDisplay(string publisher)
    {
        var cn = publisher.Split(',').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("CN=", StringComparison.OrdinalIgnoreCase));
        return cn is null ? publisher : cn[3..].Trim('"');
    }

    // ------------------------------------------------------------------ EXE

    private static void AnalyzeExe(string path, InstallerAnalysis result)
    {
        result.Kind = InstallerKind.Exe;
        var pe = PeInfo.TryRead(path);
        if (pe is not null)
        {
            result.ProductName = Clean(pe.Get("ProductName"));
            result.FileDescription = Clean(pe.Get("FileDescription"));
            result.CompanyName = Clean(pe.Get("CompanyName"));
            result.Manufacturer = result.CompanyName;
            result.FileVersion = CleanVersion(pe.Get("FileVersion")) is { Length: > 0 } fv ? fv : FixedVersion(pe.FileVersion);
            result.ProductVersion = CleanVersion(pe.Get("ProductVersion")) is { Length: > 0 } pv ? pv : FixedVersion(pe.ProductVersion);
            result.Architecture = pe.Architecture;
        }

        var scan = ScanText(path, pe?.OverlayOffset ?? 0);
        Detect(result, pe, scan);

        if (result.Architecture == "x86" && result.Framework is not InstallerFramework.Generic and not InstallerFramework.None)
        {
            result.Notes.Add("Installer bootstrappers are often 32-bit even when they install a 64-bit app. Check the app architecture.");
        }
    }

    private static string Clean(string value) => value.Replace("\0", string.Empty).Trim();

    private static string FixedVersion(Version? version) =>
        version is null || (version.Major == 0 && version.Minor == 0 && version.Build <= 0 && version.Revision <= 0)
            ? string.Empty
            : version.ToString();

    private static string CleanVersion(string value)
    {
        var v = Clean(value).Replace(", ", ".").Replace(',', '.');
        if (v.Length >= 2 && (v[0] is 'v' or 'V') && char.IsDigit(v[1]))
        {
            v = v[1..];
        }

        var end = 0;
        if (v.Length > 0 && char.IsAsciiDigit(v[0]))
        {
            while (end < v.Length && (char.IsAsciiDigit(v[end]) || v[end] == '.'))
            {
                end++;
            }
        }

        string cleaned;
        if (end > 0)
        {
            cleaned = v[..end].TrimEnd('.');
        }
        else
        {
            var embedded = Regex.Match(v, @"(?<!\d)\d+(?:\.\d+)+");
            cleaned = embedded.Success ? embedded.Value : string.Empty;
        }

        return cleaned.Length > 0 && cleaned.All(c => c is '0' or '.') ? string.Empty : cleaned;
    }

    /// <summary>Text pulled from the start and end of the file, in ASCII and UTF-16 form.</summary>
    internal sealed record ScanResult(string Ascii, string Unicode, bool HasNsisOverlay, bool Has7zSignature, bool ContainsMsi = false);

    private static ScanResult ScanText(string path, long overlayOffset)
    {
        using var fs = File.OpenRead(path);
        var head = new byte[(int)Math.Min(fs.Length, HeadScanBytes)];
        fs.ReadExactly(head);
        byte[] tail = [];
        if (fs.Length > HeadScanBytes)
        {
            var tailLen = (int)Math.Min(TailScanBytes, fs.Length - HeadScanBytes);
            tail = new byte[tailLen];
            fs.Position = fs.Length - tailLen;
            fs.ReadExactly(tail);
        }

        var hasNsis = false;
        var has7z = false;
        if (overlayOffset > 0 && overlayOffset < fs.Length - 16)
        {
            var overlay = new byte[(int)Math.Min(4096, fs.Length - overlayOffset)];
            fs.Position = overlayOffset;
            fs.ReadExactly(overlay);
            var o = Encoding.Latin1.GetString(overlay);
            hasNsis = o.Contains("NullsoftInst", StringComparison.Ordinal);
            has7z = o.Contains("7z¼¯'\u001C", StringComparison.Ordinal);
        }

        var bytes = tail.Length == 0 ? head : [.. head, .. tail];
        var ascii = Encoding.Latin1.GetString(bytes);
        var unicode = bytes.Length == 0
            ? string.Empty
            : Encoding.Unicode.GetString(bytes, 0, bytes.Length & ~1)
                + (bytes.Length > 1 ? Encoding.Unicode.GetString(bytes, 1, (bytes.Length - 1) & ~1) : string.Empty);
        var containsMsi = ascii.AsSpan(Math.Min(ascii.Length, 4096)).IndexOf(OleSignature, StringComparison.Ordinal) >= 0
            && (ascii.Contains("Windows Installer", StringComparison.Ordinal)
                || unicode.Contains("Windows Installer", StringComparison.Ordinal)
                || ascii.Contains(".msi", StringComparison.OrdinalIgnoreCase)
                || unicode.Contains(".msi", StringComparison.OrdinalIgnoreCase));
        return new ScanResult(ascii, unicode, hasNsis, has7z || ascii.Contains("7z¼¯'\u001C", StringComparison.Ordinal), containsMsi);
    }

    /// <summary>The compound file signature that starts every MSI, as Latin-1 text.</summary>
    private static readonly string OleSignature = Encoding.Latin1.GetString([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]);

    private static bool Has(ScanResult s, string text) =>
        s.Ascii.Contains(text, StringComparison.OrdinalIgnoreCase) || s.Unicode.Contains(text, StringComparison.OrdinalIgnoreCase);

    internal static void Detect(InstallerAnalysis r, PeInfo? pe, ScanResult s)
    {
        DetectFramework(r, pe, s);
        r.SwitchCandidates.Insert(0, new SwitchCandidate
        {
            Label = r.FrameworkDisplayName,
            Install = r.SilentInstallArgs,
            Uninstall = r.SilentUninstallArgs,
            Confidence = r.Confidence,
            Source = r.Framework == InstallerFramework.Generic ? SwitchSource.Common : SwitchSource.Framework,
            Reason = r.Framework == InstallerFramework.Generic
                ? "The switch most installers accept."
                : $"Every {r.FrameworkDisplayName} installer accepts these.",
        });

        if (r.Framework == InstallerFramework.Generic)
        {
            foreach (var (install, uninstall) in CommonSwitches.Where(c => c.Install != r.SilentInstallArgs))
            {
                r.SwitchCandidates.Add(new SwitchCandidate
                {
                    Label = install,
                    Install = install,
                    Uninstall = uninstall,
                    Confidence = Confidence.Low,
                    Source = SwitchSource.Common,
                    Reason = "Accepted by many installers.",
                });
            }
        }

        if (s.ContainsMsi && r.Framework is not InstallerFramework.WixBurn and not InstallerFramework.InstallShieldMsi and not InstallerFramework.AdvancedInstaller)
        {
            r.ContainsMsi = true;
            r.Notes.Add("This installer seems to carry an MSI inside it. If you can extract the MSI, package that instead: it installs silently and is easier to detect and uninstall.");
        }
        else if (s.ContainsMsi)
        {
            r.ContainsMsi = true;
        }

        AddMentionedSwitches(r, pe, s);
        KnownInstallers.Apply(r);
        SwitchSuggestions.Order(r);
    }

    /// <summary>Lists the switches the installer's own text mentions, such as the usage message many installers carry.</summary>
    private static void AddMentionedSwitches(InstallerAnalysis r, PeInfo? pe, ScanResult s)
    {
        var mentions = SwitchText.FromBinary([s.Ascii, s.Unicode], r.FileName, pe?.Get("OriginalFilename") ?? string.Empty, pe?.Get("InternalName") ?? string.Empty);
        if (!mentions.Any)
        {
            return;
        }

        r.MentionedSwitches = [.. mentions.Switches];
        r.Evidence.Add($"Its own text mentions {SwitchText.List(mentions.Switches)}.");
        var example = mentions.Lines.FirstOrDefault() ?? string.Empty;
        if (example.Length > 120)
        {
            example = example[..117].TrimEnd() + "...";
        }

        var reason = string.IsNullOrWhiteSpace(example)
            ? "The installer's own text mentions these switches."
            : $"The installer's own text mentions these switches: \"{example}\"";
        if (SwitchText.Suggest(mentions, SwitchSource.InstallerText, reason) is { } candidate)
        {
            SwitchSuggestions.Add(r, candidate, "The installer's own text mentions the same switches.");
        }
    }

    /// <summary>Switches to try, in order, when the framework isn't recognised.</summary>
    internal static readonly (string Install, string Uninstall)[] CommonSwitches =
    [
        ("/S", "/S"),
        ("/silent", "/silent"),
        ("/quiet /norestart", "/uninstall /quiet /norestart"),
        ("/VERYSILENT /NORESTART", "/VERYSILENT /NORESTART"),
        ("/s", "/s"),
        ("-s", "-s"),
        ("--silent", "--silent"),
        ("/q", "/q"),
    ];

    private static void DetectFramework(InstallerAnalysis r, PeInfo? pe, ScanResult s)
    {
        var manifest = pe?.Manifest ?? string.Empty;
        var company = pe?.Get("CompanyName") ?? string.Empty;
        var description = $"{pe?.Get("FileDescription")} {pe?.Get("Comments")} {pe?.Get("InternalName")} {pe?.Get("OriginalFilename")}";
        var sections = pe?.SectionNames ?? [];

        void Set(InstallerFramework fw, Confidence c, string install, string uninstall, string evidence, params string[] notes)
        {
            r.Framework = fw;
            r.Confidence = c;
            r.SilentInstallArgs = install;
            r.SilentUninstallArgs = uninstall;
            r.Evidence.Add(evidence);
            r.Notes.AddRange(notes);
        }

        void Alternative(string label, string install, string uninstall, string reason)
        {
            r.SwitchCandidates.Add(new SwitchCandidate
            {
                Label = label,
                Install = install,
                Uninstall = uninstall,
                Confidence = Confidence.Medium,
                Source = SwitchSource.Framework,
                Reason = reason,
            });
        }

        string Found(string text) => Has(s, text) ? $"The file contains \"{text}\"." : string.Empty;

        if (sections.Contains(".wixburn", StringComparer.OrdinalIgnoreCase))
        {
            Set(InstallerFramework.WixBurn, Confidence.High, "/quiet /norestart", "/uninstall /quiet /norestart",
                "It has the .wixburn section that every WiX bundle carries.",
                "WiX Burn bundles register their own uninstall entry. Uninstall by name with the same switches.");
            Alternative("Show progress only", "/passive /norestart", "/uninstall /passive /norestart", "Shows a progress bar but asks nothing.");
            return;
        }

        if (manifest.Contains("JR.Inno.Setup", StringComparison.OrdinalIgnoreCase) || Has(s, "Inno Setup Setup Data") || Has(s, "InnoSetupLdrWindow"))
        {
            var evidence = manifest.Contains("JR.Inno.Setup", StringComparison.OrdinalIgnoreCase)
                ? "Its manifest names JR.Inno.Setup, the Inno Setup loader."
                : FirstNonEmpty(Found("Inno Setup Setup Data"), Found("InnoSetupLdrWindow"));
            Set(InstallerFramework.InnoSetup, Confidence.High, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-", "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", evidence,
                "Add /ALLUSERS to force a per-machine install if the setup supports both modes.",
                "Optional: /DIR=\"path\" changes the install folder, /LOG=\"path\" writes a setup log.");
            Alternative("Inno Setup for all users", "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /ALLUSERS", "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", "Forces a per-machine install when the setup offers both.");
            Alternative("Inno Setup with progress", "/SILENT /SUPPRESSMSGBOXES /NORESTART /SP-", "/SILENT /SUPPRESSMSGBOXES /NORESTART", "Shows a progress window but asks nothing.");
            return;
        }

        if (s.HasNsisOverlay || manifest.Contains("Nullsoft.NSIS", StringComparison.OrdinalIgnoreCase) || Has(s, "Nullsoft Install System") || Has(s, "NullsoftInst"))
        {
            var evidence = s.HasNsisOverlay
                ? "Its data starts with the NullsoftInst marker that NSIS writes."
                : manifest.Contains("Nullsoft.NSIS", StringComparison.OrdinalIgnoreCase) ? "Its manifest names Nullsoft.NSIS." : FirstNonEmpty(Found("Nullsoft Install System"), Found("NullsoftInst"));
            var electron = Has(s, "electron") && (Has(s, "app-64.7z") || Has(s, "app-32.7z") || Has(s, "electron-builder"));
            if (electron)
            {
                Set(InstallerFramework.ElectronNsis, Confidence.Medium, "/S /allusers", "/S",
                    evidence + " It also packs an Electron app archive.",
                    "electron-builder installers install per user unless /allusers is passed.");
                Alternative("Per user", "/S", "/S", "Installs for the signed-in user only.");
            }
            else
            {
                Set(InstallerFramework.Nsis, Confidence.High, "/S", "/S", evidence,
                    "NSIS switches are case-sensitive: use /S, not /s. /D=path must be the last argument and unquoted.");
            }

            return;
        }

        if (Has(s, "TrolleyExpress"))
        {
            Set(InstallerFramework.CitrixSetup, Confidence.High, "/silent", "/silent /uninstall",
                "It contains TrolleyExpress, the name of Citrix's setup engine.",
                "Citrix setup takes its options after /silent as NAME=value, for example /silent AutoUpdateCheck=disabled. Read its help to see them all.");
            return;
        }

        if (company.Contains("Caphyon", StringComparison.OrdinalIgnoreCase) || Has(s, "Advanced Installer"))
        {
            Set(InstallerFramework.AdvancedInstaller, Confidence.Medium, "/exenoui /qn /norestart", "/x /exenoui /qn /norestart",
                company.Contains("Caphyon", StringComparison.OrdinalIgnoreCase) ? "It's signed by Caphyon, who make Advanced Installer." : Found("Advanced Installer"),
                "Extra MSI properties can be added after /qn, for example ALLUSERS=1.");
            Alternative("Extract the MSI", "/extract \"$($adtSession.DirFiles)\\Extracted\"", string.Empty, "Unpacks the MSI so you can package it directly.");
            return;
        }

        if (Has(s, "InstallShield") || company.Contains("Flexera", StringComparison.OrdinalIgnoreCase) || company.Contains("InstallShield", StringComparison.OrdinalIgnoreCase))
        {
            var evidence = Has(s, "InstallShield") ? Found("InstallShield") : $"It's published by {company.Trim()}, who make InstallShield.";
            var basicMsi = Has(s, "ISSetupPrerequisites") || Has(s, "Setup.ini") || Has(s, ".msi") || Has(s, "ISSetup.dll");
            if (basicMsi)
            {
                Set(InstallerFramework.InstallShieldMsi, Confidence.Medium, "/s /v\"/qn REBOOT=ReallySuppress\"", "/s /x /v\"/qn\"",
                    evidence + " It also refers to an MSI, so it's a Basic MSI setup.",
                    "Arguments inside /v\"...\" are passed to msiexec.",
                    "If this is an InstallScript setup instead, record a response file with setup.exe /r and install with /s /f1\"<path>\\setup.iss\".");
                Alternative("InstallScript with a response file", "/s /f1\"$($adtSession.DirSupportFiles)\\setup.iss\"", "/s /f1\"$($adtSession.DirSupportFiles)\\uninstall.iss\"", "For InstallScript setups. Record setup.iss with setup.exe /r first.");
            }
            else
            {
                Set(InstallerFramework.InstallShield, Confidence.Medium, "/s /f1\"$($adtSession.DirSupportFiles)\\setup.iss\"", "/s /f1\"$($adtSession.DirSupportFiles)\\uninstall.iss\"",
                    evidence,
                    "InstallScript setups need a response file: run setup.exe /r once, then put setup.iss in SupportFiles.");
                Alternative("Basic MSI setup", "/s /v\"/qn REBOOT=ReallySuppress\"", "/s /x /v\"/qn\"", "For InstallShield setups that wrap an MSI.");
            }

            return;
        }

        if (Has(s, "SquirrelSetup") || (Has(s, "Squirrel") && Has(s, "Update.exe")))
        {
            Set(InstallerFramework.Squirrel, Confidence.Medium, "--silent", "--uninstall -s",
                FirstNonEmpty(Found("SquirrelSetup"), "It refers to Squirrel and its Update.exe."),
                "Squirrel installs per user into %LocalAppData%. Consider the vendor's machine-wide installer instead.");
            return;
        }

        if (Has(s, "Qt Installer Framework") || Has(s, "QInstaller") || description.Contains("installerbase", StringComparison.OrdinalIgnoreCase))
        {
            Set(InstallerFramework.QtInstaller, Confidence.Medium, "install --accept-licenses --accept-obligations --default-answer --confirm-command", "purge --default-answer --confirm-command",
                FirstNonEmpty(Found("Qt Installer Framework"), Found("QInstaller"), "Its description names installerbase, the Qt installer."),
                "Uninstall by running the maintenance tool in the install folder with the uninstall switches.",
                "Add --root \"C:\\Program Files\\<App>\" to choose the install folder.");
            return;
        }

        if (Has(s, "install4j"))
        {
            Set(InstallerFramework.Install4j, Confidence.Medium, "-q", "-q", Found("install4j"),
                "Add -dir \"path\" to choose the install folder, or -varfile response.varfile to answer questions.");
            return;
        }

        if (Has(s, "InstallAnywhere") || Has(s, "Zero G Software"))
        {
            Set(InstallerFramework.InstallAnywhere, Confidence.Medium, "-i silent", "-i silent", FirstNonEmpty(Found("InstallAnywhere"), Found("Zero G Software")),
                "Answers can come from a response file: -f \"path\\installer.properties\".");
            return;
        }

        if (Has(s, "InstallBuilder") || company.Contains("BitRock", StringComparison.OrdinalIgnoreCase) || Has(s, "BitRock"))
        {
            Set(InstallerFramework.InstallBuilder, Confidence.Medium, "--mode unattended --unattendedmodeui none", "--mode unattended",
                FirstNonEmpty(Found("InstallBuilder"), Found("BitRock")));
            return;
        }

        if (Has(s, "InstallAware"))
        {
            Set(InstallerFramework.InstallAware, Confidence.Medium, "/s", "/s MODIFY=FALSE REMOVE=TRUE UNINSTALL=YES", Found("InstallAware"));
            return;
        }

        if (Has(s, "Setup Factory") || company.Contains("Indigo Rose", StringComparison.OrdinalIgnoreCase))
        {
            Set(InstallerFramework.SetupFactory, Confidence.Medium, "/S", "/S", FirstNonEmpty(Found("Setup Factory"), "It's published by Indigo Rose, who make Setup Factory."));
            return;
        }

        if (Has(s, "Smart Install Maker"))
        {
            Set(InstallerFramework.SmartInstallMaker, Confidence.Medium, "/s", "/s", Found("Smart Install Maker"));
            return;
        }

        if (Has(s, "Actual Installer"))
        {
            Set(InstallerFramework.ActualInstaller, Confidence.Medium, "/S", "/S", Found("Actual Installer"));
            return;
        }

        if (Has(s, "Clickteam") || Has(s, "Install Creator"))
        {
            Set(InstallerFramework.ClickteamInstallCreator, Confidence.Medium, "/S", "/S", FirstNonEmpty(Found("Clickteam"), Found("Install Creator")));
            return;
        }

        if (Has(s, "Wise Installation") || Has(s, "WiseMain"))
        {
            Set(InstallerFramework.WiseInstaller, Confidence.Medium, "/s", "/s", FirstNonEmpty(Found("Wise Installation"), Found("WiseMain")));
            return;
        }

        if (description.Contains("Wextract", StringComparison.OrdinalIgnoreCase) || Has(s, "Win32 Cabinet Self-Extractor") || (Has(s, "POSTRUNPROGRAM") && Has(s, "RUNPROGRAM") && Has(s, "CABINET")))
        {
            Set(InstallerFramework.IExpress, Confidence.Medium, "/Q", string.Empty,
                description.Contains("Wextract", StringComparison.OrdinalIgnoreCase)
                    ? "Its version details name Wextract, the IExpress self-extractor."
                    : FirstNonEmpty(Found("Win32 Cabinet Self-Extractor"), "It carries the CABINET and RUNPROGRAM resources IExpress writes."),
                "IExpress unpacks files and runs the program its author chose. /Q hides IExpress's own prompts, not the program's.",
                "To see what it runs, unpack it with /C /T:\"C:\\Temp\\Unpacked\" and package the inner installer if it has its own switches.");
            Alternative("Quiet, never restart", "/Q /R:N", string.Empty, "Hides IExpress's prompts and stops it restarting the computer.");
            return;
        }

        if (Has(s, "WinRAR SFX") || Has(s, "WinRAR self-extracting"))
        {
            Set(InstallerFramework.WinRarSfx, Confidence.Medium, "/S", string.Empty, FirstNonEmpty(Found("WinRAR SFX"), Found("WinRAR self-extracting")),
                "Self-extracting archive: it may only unpack files. Check what it runs after extraction.");
            return;
        }

        if (s.Has7zSignature && (Has(s, "7-Zip") || Has(s, "7zSD") || Has(s, "7zS.sfx")))
        {
            Set(InstallerFramework.SevenZipSfx, Confidence.Medium, "-y", string.Empty, "It carries a 7-Zip archive behind a 7-Zip self-extractor.",
                "7-Zip SFX archives extract with -y. Some run an installer afterwards; check its own switches.");
            return;
        }

        Set(InstallerFramework.Generic, Confidence.Low, "/S", "/S",
            "No installer framework markers were found.");
    }

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
}
