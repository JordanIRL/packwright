using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

[Collection("Presentation")]
public sealed class PsadtDialogPreviewTests
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    public void WorkerScriptHasNoPowerShellSyntaxErrors()
    {
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(PsadtDialogPreviewWorker.Script));
    }

    [Fact]
    public async Task WorkerAnswersSkipNoiseTheReadyMessageAndAnswersToEarlierRequests()
    {
        const string prefix = PsadtDialogPreviewWorker.ResponsePrefix;
        var output = string.Join('\n',
            "WARNING: noise from Windows PowerShell",
            prefix + """{"ready":true,"layout":"V42"}""",
            prefix + """{"id":1,"progress":"old"}""",
            prefix + """{"id":2,"progress":"new"}""",
            prefix + """{"error":"Invalid JSON: unexpected end"}""");

        using var reader = new StringReader(output);
        using (var answer = await PsadtDialogPreviewRenderer.ReadResponseAsync(reader, expectedId: 2, CancellationToken.None))
        {
            Assert.Equal("new", answer!.RootElement.GetProperty("progress").GetString());
        }

        using (var error = await PsadtDialogPreviewRenderer.ReadResponseAsync(reader, expectedId: 3, CancellationToken.None))
        {
            Assert.StartsWith("Invalid JSON", error!.RootElement.GetProperty("error").GetString());
        }

        Assert.Null(await PsadtDialogPreviewRenderer.ReadResponseAsync(reader, expectedId: 4, CancellationToken.None));

        using var startup = new StringReader(string.Join('\n',
            prefix + """{"id":7,"progress":"stale"}""",
            prefix + """{"ready":false,"error":"Could not load PSADT.UserInterface.dll"}"""));
        using var ready = await PsadtDialogPreviewRenderer.ReadResponseAsync(startup, expectedId: null, CancellationToken.None);
        Assert.False(ready!.RootElement.GetProperty("ready").GetBoolean());
    }

    [Fact]
    public void DetectLayoutRecognisesToolkit41Toolkit42AndUnsupportedFolders()
    {
        using var temp = TestPaths.Temp();
        Assert.Equal(ToolkitUiLayout.Unsupported, PsadtDialogPreviewRenderer.DetectLayout(null));
        Assert.Equal(ToolkitUiLayout.Unsupported, PsadtDialogPreviewRenderer.DetectLayout(Path.Combine(temp, "missing")));

        var stubToolkit = TestPaths.CreateToolkit();
        Assert.Equal(ToolkitUiLayout.Unsupported, PsadtDialogPreviewRenderer.DetectLayout(stubToolkit));

        var v41Dir = Path.Combine(temp, "tk41");
        var v41Lib = Path.Combine(v41Dir, "PSAppDeployToolkit", "lib");
        Directory.CreateDirectory(v41Lib);
        File.WriteAllBytes(Path.Combine(v41Lib, "PSADT.UserInterface.dll"), [0]);
        File.WriteAllBytes(Path.Combine(v41Lib, "iNKORE.UI.WPF.Modern.dll"), [0]);
        Assert.Equal(ToolkitUiLayout.V41, PsadtDialogPreviewRenderer.DetectLayout(v41Dir));

        var v42Dir = Path.Combine(temp, "tk42");
        var v42Lib = Path.Combine(v42Dir, "PSAppDeployToolkit", "lib", "net472");
        Directory.CreateDirectory(v42Lib);
        File.WriteAllBytes(Path.Combine(v42Lib, "PSADT.UserInterface.dll"), [0]);
        File.WriteAllBytes(Path.Combine(v42Lib, "PSADT.UserInterface.Interfaces.dll"), [0]);
        File.WriteAllBytes(Path.Combine(v42Lib, "Fluence.Wpf.dll"), [0]);
        Assert.Equal(ToolkitUiLayout.V42, PsadtDialogPreviewRenderer.DetectLayout(v42Dir));
    }

    [Fact]
    public void RequestResolvesLocalizedStringsCustomWordingAssetsAndAccentColors()
    {
        using var temp = TestPaths.Temp();
        var toolkit = TestPaths.CreateToolkit();

        // Add a localized German strings.psd1 alongside the default English strings.psd1.
        var deDir = Path.Combine(toolkit, "Strings", "de");
        Directory.CreateDirectory(deDir);
        File.WriteAllText(Path.Combine(deDir, "strings.psd1"), """
@{
    ProgressPrompt = @{
        Message = @{
            Install = 'Installation läuft...'
            Repair = 'Reparatur läuft...'
            Uninstall = 'Deinstallation läuft...'
        }
        MessageDetail = @{
            Install = 'Dieses Fenster wird automatisch geschlossen.'
            Repair = 'Dieses Fenster wird automatisch geschlossen.'
            Uninstall = 'Dieses Fenster wird automatisch geschlossen.'
        }
        Subtitle = @{
            Install = '{Toolkit\CompanyName} - App-Installation'
            Repair = '{Toolkit\CompanyName} - App-Reparatur'
            Uninstall = '{Toolkit\CompanyName} - App-Deinstallation'
        }
    }
    RestartPrompt = @{
        Title = 'Neustart erforderlich'
        Message = @{
            Install = 'Starten Sie Ihren Computer neu.'
            Repair = 'Starten Sie Ihren Computer neu.'
            Uninstall = 'Starten Sie Ihren Computer neu.'
        }
        MessageTime = 'Bitte speichern Sie Ihre Arbeit.'
        MessageRestart = 'Ihr Computer wird automatisch neu gestartet.'
        TimeRemaining = 'Verbleibende Zeit:'
        ButtonRestartNow = 'Jetzt neu starten'
        ButtonRestartLater = 'Minimieren'
        ButtonCancel = 'Abbrechen'
        Subtitle = @{
            Install = '{Toolkit\CompanyName} - App-Installation'
            Repair = '{Toolkit\CompanyName} - App-Reparatur'
            Uninstall = '{Toolkit\CompanyName} - App-Deinstallation'
        }
    }
    CloseAppsPrompt = @{
        Fluent = @{
            DialogMessage = @{
                Install = 'Bitte speichern Sie Ihre Arbeit.'
                Repair = 'Bitte speichern Sie Ihre Arbeit.'
                Uninstall = 'Bitte speichern Sie Ihre Arbeit.'
            }
            DialogMessageNoProcesses = @{
                Install = 'Wählen Sie Installieren.'
                Repair = 'Wählen Sie Reparieren.'
                Uninstall = 'Wählen Sie Deinstallieren.'
            }
            AutomaticStartCountdown = 'Automatischer Start'
            DeferralsRemaining = 'Verbleibende Verschiebungen'
            DeferralDeadline = 'Frist'
            ButtonLeftText = @{
                Install = 'Schließen & Installieren'
                Repair = 'Schließen & Reparieren'
                Uninstall = 'Schließen & Deinstallieren'
            }
            ButtonLeftNoProcessesText = @{
                Install = 'Installieren'
                Repair = 'Reparieren'
                Uninstall = 'Deinstallieren'
            }
            ButtonRightText = 'Verschieben'
            Subtitle = @{
                Install = '{Toolkit\CompanyName} - App-Installation'
                Repair = '{Toolkit\CompanyName} - App-Reparatur'
                Uninstall = '{Toolkit\CompanyName} - App-Deinstallation'
            }
        }
    }
}
""");

        var defaultLogo = Path.Combine(temp, "default-logo.png");
        var defaultDarkLogo = Path.Combine(temp, "default-dark.png");
        File.WriteAllBytes(defaultLogo, PngSignature);
        File.WriteAllBytes(defaultDarkLogo, PngSignature);

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT").WithProgressWindow();
        project.Toolkit.LanguageOverride = "de";
        project.Toolkit.FluentAccentColor = "0xFF1E6B5A";
        project.Toolkit.FluentAccentColorDark = "0xFF46AE95";
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "winword.exe", Description = "Microsoft Word" });
        ExperiencePresets.Apply(project.Experience.InstallWelcome, ExperiencePreset.AlwaysAsk);
        project.Experience.WelcomeCustomMessage = "Support: ext. 1234";
        project.Experience.CompletionPrompt.Enabled = true;
        project.Experience.CompletionPrompt.Message = "Done!";
        project.Experience.CompletionPrompt.ButtonText = "Finish";
        project.Experience.RestartPrompt.Enabled = true;
        project.Experience.RestartPrompt.AllowCancel = true;

        var request = DialogPreviewRequest.FromProject(
            project,
            DeploymentType.Install,
            darkMode: true,
            toolkit,
            defaultLogoPath: defaultLogo,
            defaultDarkLogoPath: defaultDarkLogo);

        Assert.Equal("de", request.Language);
        Assert.Equal("Contoso IT · 2.4.1 · App-Installation", request.Subtitle);
        Assert.Equal(defaultLogo, request.AppIconPath);
        Assert.Equal(defaultDarkLogo, request.AppDarkIconPath);
        Assert.Equal(unchecked((int)0xFF1E6B5A), request.AccentColor);
        Assert.Equal(unchecked((int)0xFF46AE95), request.DarkAccentColor);

        Assert.NotNull(request.Welcome);
        Assert.Single(request.Welcome!.Processes);
        Assert.Equal("winword", request.Welcome.Processes[0].Name);
        Assert.Equal("Microsoft Word", request.Welcome.Processes[0].Description);
        Assert.Equal("Support: ext. 1234", request.Welcome.CustomMessage);
        Assert.Equal(3, request.Welcome.DeferralsRemaining);

        Assert.NotNull(request.Progress);
        Assert.Equal(64.0, request.Progress!.ProgressPercent);
        Assert.Contains("64%", request.Progress.StatusMessage);

        Assert.NotNull(request.Completion);
        Assert.Equal("Done!", request.Completion!.Message);
        Assert.Equal("Finish", request.Completion.ButtonText);

        Assert.NotNull(request.Restart);
        Assert.True(request.Restart!.AllowCancel);
        Assert.False(request.Restart.NoCountdown);
    }

    [Fact]
    public async Task UnsupportedToolkitReturnsErrorWithoutSpawningWorker()
    {
        var stubToolkit = TestPaths.CreateToolkit();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        var request = DialogPreviewRequest.FromProject(project, DeploymentType.Install, darkMode: false, stubToolkit);

        using var renderer = new PsadtDialogPreviewRenderer();
        var result = await renderer.RenderAsync(request);

        Assert.False(result.HasAnyImage);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void ExperiencePageFallsBackToMockupWhenToolkitHasNoCompiledUiAssemblies()
    {
        UiPlatform.Current = new QuietPlatform();
        using var temp = TestPaths.Temp();
        var library = new ToolkitLibrary(Path.Combine(temp, "toolkits"));
        library.Import(TestPaths.CreateToolkit());
        var settings = AppSettings.Load(Path.Combine(temp, "settings"));

        using var main = new MainWindowViewModel(new FakeDialogs { Answer = -1 }, settings, library);
        main.OpenSession(ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT").WithProgressWindow(), path: null);
        main.GoToSection("experience");

        var exp = Assert.IsType<ExperiencePageViewModel>(main.CurrentPage);
        Assert.False(exp.CanRenderRealPreview);
        Assert.False(exp.UsingRealPreview);
        Assert.False(exp.HasRealProgress);
        Assert.True(exp.ShowMockupProgress);
        Assert.Contains("Mockup preview", exp.PreviewStyleSubtitle, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ThePreviewWorkerStaysAwayFromPackwrightsFolderAndPowerShell7sModules()
    {
        var start = PsadtDialogPreviewRenderer.WorkerStart(@"C:\Temp\worker.ps1", @"C:\Toolkits\4.2.0", ToolkitUiLayout.V42);

        // The compiler would take .NET's WindowsBase.dll from Packwright's folder instead of .NET Framework's.
        Assert.Equal(Environment.SystemDirectory, start.WorkingDirectory);
        Assert.False(File.Exists(Path.Combine(start.WorkingDirectory, "WindowsBase.dll")));
        Assert.False(start.Environment.ContainsKey("PSModulePath"));
    }

    [Fact]
    public void PreviewHeadingSaysSoWhenAPackageShowsNoDialogs()
    {
        UiPlatform.Current = new QuietPlatform();
        using var temp = TestPaths.Temp();
        var library = new ToolkitLibrary(Path.Combine(temp, "toolkits"));
        library.Import(TestPaths.CreateToolkit());

        using var main = new MainWindowViewModel(new FakeDialogs { Answer = -1 }, AppSettings.Load(Path.Combine(temp, "settings")), library);
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        main.OpenSession(project, path: null);
        main.GoToSection("experience");

        var exp = Assert.IsType<ExperiencePageViewModel>(main.CurrentPage);
        Assert.Equal("No dialogs to preview", exp.PreviewStyleSubtitle);

        var headings = new List<string>();
        exp.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(exp.PreviewStyleSubtitle))
            {
                headings.Add(exp.PreviewStyleSubtitle);
            }
        };
        project.Experience.InstallProgress.Enabled = true;
        Assert.StartsWith("Mockup preview", headings[^1]);
        project.Experience.InstallProgress.Enabled = false;
        Assert.Equal("No dialogs to preview", headings[^1]);
    }

    [Fact]
    public async Task RendersRealDialogsFromInstalledToolkitsInLightDarkAndLocalizedModes()
    {
        var installed = new ToolkitLibrary().List()
            .Where(t => PsadtDialogPreviewRenderer.CanRenderToolkit(t.Path))
            .Select(t => t.Path)
            .ToList();
        if (Environment.GetEnvironmentVariable("PACKWRIGHT_TEST_EXTRA_TOOLKIT") is { Length: > 0 } extra
            && PsadtDialogPreviewRenderer.CanRenderToolkit(extra))
        {
            installed.Add(extra);
        }

        if (installed.Count == 0)
        {
            // Clean CI runners do not pre-download a PSADT template into LocalAppData.
            return;
        }

        using var renderer = new PsadtDialogPreviewRenderer();
        foreach (var toolkitPath in installed)
        {
            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT").WithProgressWindow();
            project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "winword", Description = "Microsoft Word" });
            ExperiencePresets.Apply(project.Experience.InstallWelcome, ExperiencePreset.AlwaysAsk);
            project.Experience.WelcomeCustomMessage = "Need help? Contact IT.";
            project.Experience.CompletionPrompt.Enabled = true;
            project.Experience.CompletionPrompt.Message = "Contoso Agent is ready.";
            project.Experience.RestartPrompt.Enabled = true;
            project.Experience.RestartPrompt.AllowCancel = true;

            // 1. Light mode, all 4 dialogs
            var lightReq = DialogPreviewRequest.FromProject(project, DeploymentType.Install, darkMode: false, toolkitPath);
            var light = await renderer.RenderAsync(lightReq);
            Assert.Null(light.Error);
            AssertPng(light.WelcomePng);
            AssertPng(light.ProgressPng);
            AssertPng(light.CompletionPng);
            AssertPng(light.RestartPng);

            // 2. Cached repeat should be near-instant and return identical bytes
            var sw = Stopwatch.StartNew();
            var cached = await renderer.RenderAsync(lightReq);
            sw.Stop();
            Assert.Null(cached.Error);
            Assert.Equal(light.ProgressPng, cached.ProgressPng);
            Assert.True(sw.ElapsedMilliseconds < 250, $"Expected cache hit in <250ms, took {sw.ElapsedMilliseconds}ms.");

            // 3. Dark mode should render distinct images
            var darkReq = DialogPreviewRequest.FromProject(project, DeploymentType.Install, darkMode: true, toolkitPath);
            var dark = await renderer.RenderAsync(darkReq);
            Assert.Null(dark.Error);
            AssertPng(dark.WelcomePng);
            AssertPng(dark.ProgressPng);
            AssertPng(dark.CompletionPng);
            AssertPng(dark.RestartPng);
            Assert.NotEqual(light.ProgressPng, dark.ProgressPng);
            AssertDarkCardSurface(dark.ProgressPng!);
            AssertLightCardSurface(light.ProgressPng!);

            // 4. Custom accent colour, then reset back to default accent
            project.Toolkit.FluentAccentColor = "0xFFA4262C";
            var redReq = DialogPreviewRequest.FromProject(project, DeploymentType.Install, darkMode: false, toolkitPath);
            var red = await renderer.RenderAsync(redReq);
            Assert.Null(red.Error);
            AssertPng(red.ProgressPng);
            Assert.NotEqual(light.ProgressPng, red.ProgressPng);

            // 5. Localized German strings + Restart NoCountdown + Indeterminate progress
            project.Toolkit.FluentAccentColor = string.Empty;
            project.Toolkit.LanguageOverride = "de";
            project.Experience.InstallProgress.LiveProgress = false;
            project.Experience.RestartPrompt.NoCountdown = true;
            var deReq = DialogPreviewRequest.FromProject(project, DeploymentType.Install, darkMode: false, toolkitPath);
            var de = await renderer.RenderAsync(deReq);
            Assert.Null(de.Error);
            AssertPng(de.WelcomePng);
            AssertPng(de.ProgressPng);
            AssertPng(de.RestartPng);
            Assert.NotEqual(light.WelcomePng, de.WelcomePng);
        }
    }

    [Fact]
    public async Task ExperiencePageShowsRealRenderedDialogsWhenInstalledToolkitSupportsThem()
    {
        var toolkit = new ToolkitLibrary().List()
            .FirstOrDefault(t => PsadtDialogPreviewRenderer.CanRenderToolkit(t.Path));
        if (toolkit is null)
        {
            return;
        }

        UiPlatform.Current = new QuietPlatform();
        using var temp = TestPaths.Temp();
        var settings = AppSettings.Load(Path.Combine(temp, "settings"));
        settings.DefaultToolkitVersion = toolkit.Version;

        using var main = new MainWindowViewModel(new FakeDialogs { Answer = -1 }, settings, new ToolkitLibrary());
        main.OpenSession(ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT").WithProgressWindow(), path: null);
        main.GoToSection("experience");

        var exp = Assert.IsType<ExperiencePageViewModel>(main.CurrentPage);
        Assert.True(exp.CanRenderRealPreview);

        await WaitUntilAsync(() => exp.UsingRealPreview && exp.HasRealProgress, TimeSpan.FromSeconds(25));
        Assert.True(exp.HasRealProgress);
        Assert.False(exp.ShowMockupProgress);
        AssertPng(exp.RealProgressPng);
        var lightBytes = exp.RealProgressPng;

        exp.PreviewDarkMode = true;
        await WaitUntilAsync(() => exp.RealProgressPng is not null && !exp.RealProgressPng.SequenceEqual(lightBytes!), TimeSpan.FromSeconds(15));
        AssertPng(exp.RealProgressPng);
    }

    private static void AssertPng(byte[]? bytes)
    {
        Assert.NotNull(bytes);
        Assert.True(bytes!.Length > 1000, $"Expected a rendered PNG larger than 1 KB, got {bytes.Length} bytes.");
        Assert.Equal(PngSignature, bytes[..PngSignature.Length]);
    }

    private static void AssertDarkCardSurface(byte[] pngBytes)
    {
        var luma = SampleCenterCardLuminance(pngBytes);
        Assert.True(luma < 90.0, $"Expected dark-themed dialog card surface (luminance < 90), got {luma:F1}.");
    }

    private static void AssertLightCardSurface(byte[] pngBytes)
    {
        var luma = SampleCenterCardLuminance(pngBytes);
        Assert.True(luma > 200.0, $"Expected light-themed dialog card surface (luminance > 200), got {luma:F1}.");
    }

    private static double SampleCenterCardLuminance(byte[] pngBytes)
    {
        // Minimal PNG decoder supporting 8-bit RGB/RGBA (what WPF PngBitmapEncoder emits).
        var width = 0;
        var height = 0;
        byte colorType = 0;
        using var idat = new MemoryStream();
        var pos = 8;
        while (pos + 12 <= pngBytes.Length)
        {
            var len = BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(pos, 4));
            var type = System.Text.Encoding.ASCII.GetString(pngBytes, pos + 4, 4);
            var dataStart = pos + 8;
            if (type == "IHDR" && len >= 13)
            {
                width = BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(dataStart, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(dataStart + 4, 4));
                colorType = pngBytes[dataStart + 9];
            }
            else if (type == "IDAT")
            {
                idat.Write(pngBytes, dataStart, len);
            }
            else if (type == "IEND")
            {
                break;
            }

            pos = dataStart + len + 4;
        }

        var bpp = colorType == 6 ? 4 : 3;
        var stride = width * bpp;
        idat.Position = 0;
        using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
        using var rawStream = new MemoryStream();
        zlib.CopyTo(rawStream);
        var raw = rawStream.ToArray();

        var prev = new byte[stride];
        var curr = new byte[stride];
        var targetX = (int)(width * 0.80);
        var targetY = (int)(height * 0.55);

        for (var y = 0; y <= targetY; y++)
        {
            var rowOffset = y * (stride + 1);
            var filter = raw[rowOffset];
            for (var i = 0; i < stride; i++)
            {
                var x = raw[rowOffset + 1 + i];
                var a = i >= bpp ? curr[i - bpp] : (byte)0;
                var b = prev[i];
                var c = i >= bpp ? prev[i - bpp] : (byte)0;
                curr[i] = filter switch
                {
                    0 => x,
                    1 => unchecked((byte)(x + a)),
                    2 => unchecked((byte)(x + b)),
                    3 => unchecked((byte)(x + ((a + b) >> 1))),
                    4 => unchecked((byte)(x + Paeth(a, b, c))),
                    _ => x,
                };
            }

            if (y == targetY)
            {
                var idx = targetX * bpp;
                return (0.2126 * curr[idx]) + (0.7152 * curr[idx + 1]) + (0.0722 * curr[idx + 2]);
            }

            (prev, curr) = (curr, prev);
        }

        throw new InvalidOperationException("PNG height was smaller than sample target.");
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(predicate(), "Timed out waiting for real dialog preview render.");
    }
}
