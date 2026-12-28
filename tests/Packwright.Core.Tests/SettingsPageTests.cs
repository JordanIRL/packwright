using System.Xml.Linq;
using Packwright.App.Services;
using Packwright.App.ViewModels;

namespace Packwright.Core.Tests;

public sealed class SettingsPageTests : IDisposable
{
    private readonly AppHarness _app = new();

    private SettingsPageViewModel Page => _app.Vm.SettingsPage;

    public void Dispose() => _app.Dispose();

    [Fact]
    public void SettingsOpensOnAboutAndLinksFromOtherPagesOpenTheirOwnTab()
    {
        _app.Vm.Navigate(Page);
        Assert.Same(Page, _app.Vm.CurrentPage);
        Assert.True(Page.IsAboutTab);

        // The next visit starts on About again, wherever the last one ended.
        Page.SelectedTab = SettingsTab.Branding;
        _app.Vm.Navigate(_app.Vm.Home);
        _app.Vm.Navigate(Page);
        Assert.True(Page.IsAboutTab);

        foreach (var (section, tab) in new[]
        {
            ("toolkit", SettingsTab.Toolkits),
            ("settings-general", SettingsTab.General),
            ("settings-templates", SettingsTab.Templates),
            ("settings-extensions", SettingsTab.Extensions),
        })
        {
            _app.Vm.Navigate(_app.Vm.Home);
            _app.Vm.GoToSection(section);
            Assert.Same(Page, _app.Vm.CurrentPage);
            Assert.Equal(tab, Page.SelectedTab);
        }
    }

    [Fact]
    public async Task AutomaticIntuneUpdatesStayOffUntilSomeoneAcceptsTheWarning()
    {
        Assert.False(new AppSettings().UpdateIntuneAutomatically);
        Assert.False(Page.UpdateIntuneAutomatically);

        // Cancelling, and closing the warning, leave it off.
        foreach (var answer in new[] { 1, -1 })
        {
            _app.Dialogs.Answer = answer;
            await Page.SetUpdateIntuneAutomaticallyAsync(true);
            Assert.False(Page.UpdateIntuneAutomatically);
            Assert.False(AppSettings.Load(_app.Work).UpdateIntuneAutomatically);
        }

        Assert.Equal(2, _app.Dialogs.Asked.Count);
        Assert.Contains("without asking", _app.Dialogs.Asked[^1].Message, StringComparison.Ordinal);

        _app.Dialogs.Answer = 0;
        await Page.SetUpdateIntuneAutomaticallyAsync(true);
        Assert.True(Page.UpdateIntuneAutomatically);
        Assert.True(AppSettings.Load(_app.Work).UpdateIntuneAutomatically);

        // Turning it off needs no question.
        await Page.SetUpdateIntuneAutomaticallyAsync(false);
        Assert.Equal(3, _app.Dialogs.Asked.Count);
        Assert.False(AppSettings.Load(_app.Work).UpdateIntuneAutomatically);
    }

    [Fact]
    public void AboutLinksToTheRepositoryPointAtFilesInIt()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Packwright.sln")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var links = Page.Guides.Concat(Page.ProjectLinks).Concat(Page.Notices).ToList();
        Assert.All(links, link => Assert.Equal(Uri.UriSchemeHttps, link.Uri.Scheme));
        var files = links.Where(l => l.Url.StartsWith(AboutLink.Files, StringComparison.Ordinal)).Select(l => l.Url[AboutLink.Files.Length..]).ToList();
        Assert.Contains("THIRD-PARTY-NOTICES.md", files);
        Assert.All(files, file => Assert.True(File.Exists(Path.Combine(root.FullName, file)), $"The repository has no {file}."));
    }

    [Fact]
    public void TheSettingsViewHasATabForEachSection()
    {
        var view = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Xaml", "Views", "SettingsPage.xaml"));
        var tabs = view.Descendants().Where(e => e.Name.LocalName == "SelectorBarItem").Select(e => e.Attribute("Tag")?.Value);
        Assert.Equal(Enum.GetNames<SettingsTab>(), tabs);
    }
}
