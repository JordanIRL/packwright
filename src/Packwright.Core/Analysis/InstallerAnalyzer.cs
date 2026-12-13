using System.Globalization;
using System.IO.Compression;
using System.Text;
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

        var msi = MsiReader.Open(path);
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
            result.Notes.Add("This MSI defaults to a per-user install. Add ALLUSERS=1 to install it for the whole device.");
        }
        else if (string.IsNullOrEmpty(result.AllUsers))
        {
            result.Notes.Add("ALLUSERS isn't set, so msiexec may install per user. Consider adding ALLUSERS=1.");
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

        using var zip = ZipFile.OpenRead(path);
        var manifest = zip.GetEntry("AppxManifest.xml");
        if (manifest is null)
        {
            var bundle = zip.GetEntry("AppxMetadata/AppxBundleManifest.xml");
            if (bundle is not null)
            {
                using var bs = bundle.Open();
                var bdoc = XDocument.Load(bs);
                var bid = bdoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Identity");
                result.PackageIdentityName = (string?)bid?.Attribute("Name") ?? string.Empty;
                result.PackagePublisher = (string?)bid?.Attribute("Publisher") ?? string.Empty;
                result.ProductVersion = (string?)bid?.Attribute("Version") ?? string.Empty;
                var archs = bdoc.Descendants().Where(e => e.Name.LocalName == "Package").Select(e => (string?)e.Attribute("Architecture")).Where(a => !string.IsNullOrEmpty(a)).Distinct().ToList();
                result.Architecture = archs.Contains("x64") ? "x64" : archs.FirstOrDefault() ?? string.Empty;
                result.ProductName = result.PackageIdentityName;
                result.Manufacturer = PublisherDisplay(result.PackagePublisher);

                // The display name lives in the inner package manifest.
                var inner = bdoc.Descendants().Where(e => e.Name.LocalName == "Package" && (string?)e.Attribute("Type") == "application")
                    .Select(e => (string?)e.Attribute("FileName")).FirstOrDefault(n => n is not null);
                if (inner is not null && zip.GetEntry(inner) is { } innerEntry)
                {
                    using var innerStream = innerEntry.Open();
                    using var ms = new MemoryStream();
                    innerStream.CopyTo(ms);
                    ms.Position = 0;
                    using var innerZip = new ZipArchive(ms);
                    if (innerZip.GetEntry("AppxManifest.xml") is { } innerManifest)
                    {
                        ReadAppxManifest(innerManifest, result, keepIdentity: true);
                    }
                }
            }

            return;
        }

        ReadAppxManifest(manifest, result, keepIdentity: false);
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
            result.FileVersion = CleanVersion(pe.Get("FileVersion")) is { Length: > 0 } fv ? fv : pe.FileVersion?.ToString() ?? string.Empty;
            result.ProductVersion = CleanVersion(pe.Get("ProductVersion")) is { Length: > 0 } pv ? pv : pe.ProductVersion?.ToString() ?? string.Empty;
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

    private static string CleanVersion(string value)
    {
        var v = Clean(value).Replace(", ", ".").Replace(',', '.');
        var end = 0;
        while (end < v.Length && (char.IsDigit(v[end]) || v[end] == '.'))
        {
            end++;
        }

        return end == 0 ? v : v[..end].TrimEnd('.');
    }

    /// <summary>Text pulled from the start and end of the file, in ASCII and UTF-16 form.</summary>
    internal sealed record ScanResult(string Ascii, string Unicode, bool HasNsisOverlay, bool Has7zSignature);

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
        var unicode = Encoding.Unicode.GetString(bytes, 0, bytes.Length & ~1) + Encoding.Unicode.GetString(bytes, 1, (bytes.Length - 1) & ~1);
        return new ScanResult(ascii, unicode, hasNsis, has7z || ascii.Contains("7z¼¯'\u001C", StringComparison.Ordinal));
    }

    private static bool Has(ScanResult s, string text) =>
        s.Ascii.Contains(text, StringComparison.OrdinalIgnoreCase) || s.Unicode.Contains(text, StringComparison.OrdinalIgnoreCase);

    internal static void Detect(InstallerAnalysis r, PeInfo? pe, ScanResult s)
    {
        var manifest = pe?.Manifest ?? string.Empty;
        var company = pe?.Get("CompanyName") ?? string.Empty;
        var description = $"{pe?.Get("FileDescription")} {pe?.Get("Comments")} {pe?.Get("InternalName")} {pe?.Get("OriginalFilename")}";
        var sections = pe?.SectionNames ?? [];

        void Set(InstallerFramework fw, Confidence c, string install, string uninstall, params string[] notes)
        {
            r.Framework = fw;
            r.Confidence = c;
            r.SilentInstallArgs = install;
            r.SilentUninstallArgs = uninstall;
            r.Notes.AddRange(notes);
        }

        if (sections.Contains(".wixburn"))
        {
            Set(InstallerFramework.WixBurn, Confidence.High, "/quiet /norestart", "/uninstall /quiet /norestart",
                "WiX Burn bundles register their own uninstall entry. Uninstall by name with the same switches.");
            return;
        }

        if (manifest.Contains("JR.Inno.Setup", StringComparison.OrdinalIgnoreCase) || Has(s, "Inno Setup Setup Data") || Has(s, "InnoSetupLdrWindow"))
        {
            Set(InstallerFramework.InnoSetup, Confidence.High, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-", "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                "Add /ALLUSERS to force a per-machine install if the setup supports both modes.",
                "Optional: /DIR=\"path\" changes the install folder, /LOG=\"path\" writes a setup log.");
            return;
        }

        if (s.HasNsisOverlay || manifest.Contains("Nullsoft.NSIS", StringComparison.OrdinalIgnoreCase) || Has(s, "Nullsoft Install System") || Has(s, "NullsoftInst"))
        {
            var electron = Has(s, "electron") && (Has(s, "app-64.7z") || Has(s, "app-32.7z") || Has(s, "electron-builder"));
            if (electron)
            {
                Set(InstallerFramework.ElectronNsis, Confidence.Medium, "/S /allusers", "/S /allusers",
                    "electron-builder installers install per user unless /allusers is passed.");
            }
            else
            {
                Set(InstallerFramework.Nsis, Confidence.High, "/S", "/S",
                    "NSIS switches are case-sensitive: use /S, not /s. /D=path must be the last argument and unquoted.");
            }

            return;
        }

        if (company.Contains("Caphyon", StringComparison.OrdinalIgnoreCase) || Has(s, "Advanced Installer"))
        {
            Set(InstallerFramework.AdvancedInstaller, Confidence.Medium, "/exenoui /qn /norestart", "/x /exenoui /qn /norestart",
                "Extra MSI properties can be added after /qn, for example ALLUSERS=1.");
            return;
        }

        if (Has(s, "InstallShield") || company.Contains("Flexera", StringComparison.OrdinalIgnoreCase) || company.Contains("InstallShield", StringComparison.OrdinalIgnoreCase))
        {
            var basicMsi = Has(s, "ISSetupPrerequisites") || Has(s, "Setup.ini") || Has(s, ".msi") || Has(s, "ISSetup.dll");
            if (basicMsi)
            {
                Set(InstallerFramework.InstallShieldMsi, Confidence.Medium, "/s /v\"/qn REBOOT=ReallySuppress\"", "/s /x /v\"/qn\"",
                    "Arguments inside /v\"...\" are passed to msiexec.",
                    "If this is an InstallScript setup instead, record a response file with setup.exe /r and install with /s /f1\"<path>\\setup.iss\".");
            }
            else
            {
                Set(InstallerFramework.InstallShield, Confidence.Medium, "/s /f1\"$($adtSession.DirSupportFiles)\\setup.iss\"", "/s /f1\"$($adtSession.DirSupportFiles)\\uninstall.iss\"",
                    "InstallScript setups need a response file: run setup.exe /r once, then put setup.iss in SupportFiles.");
            }

            return;
        }

        if (Has(s, "SquirrelSetup") || (Has(s, "Squirrel") && Has(s, "Update.exe")))
        {
            Set(InstallerFramework.Squirrel, Confidence.Medium, "--silent", "--uninstall -s",
                "Squirrel installs per user into %LocalAppData%. Consider the vendor's machine-wide installer instead.");
            return;
        }

        if (Has(s, "InstallAware"))
        {
            Set(InstallerFramework.InstallAware, Confidence.Medium, "/s", "/s MODIFY=FALSE REMOVE=TRUE UNINSTALL=YES");
            return;
        }

        if (Has(s, "Setup Factory") || company.Contains("Indigo Rose", StringComparison.OrdinalIgnoreCase))
        {
            Set(InstallerFramework.SetupFactory, Confidence.Medium, "/S", "/S");
            return;
        }

        if (Has(s, "Wise Installation") || Has(s, "WiseMain"))
        {
            Set(InstallerFramework.WiseInstaller, Confidence.Medium, "/s", "/s");
            return;
        }

        if (Has(s, "WinRAR SFX") || Has(s, "WinRAR self-extracting"))
        {
            Set(InstallerFramework.WinRarSfx, Confidence.Medium, "/S", string.Empty,
                "Self-extracting archive: it may only unpack files. Check what it runs after extraction.");
            return;
        }

        if (s.Has7zSignature && (Has(s, "7-Zip") || Has(s, "7zSD") || Has(s, "7zS.sfx")))
        {
            Set(InstallerFramework.SevenZipSfx, Confidence.Medium, "-y", string.Empty,
                "7-Zip SFX archives extract with -y. Some run an installer afterwards; check its own switches.");
            return;
        }

        var generic = description + " " + (pe?.Get("ProductName") ?? string.Empty);
        Set(InstallerFramework.Generic, Confidence.Low, "/S", "/S",
            "The installer framework wasn't recognised. Try setup.exe /? for its switches, or check the vendor's deployment guide.");
        if (generic.Contains("setup", StringComparison.OrdinalIgnoreCase) || generic.Contains("install", StringComparison.OrdinalIgnoreCase))
        {
            r.Notes.Add("Common switches to try: /S, /silent, /quiet, /q, -silent.");
        }
    }
}
