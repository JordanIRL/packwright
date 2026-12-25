using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>Deployment steps saved to add to other packages. They're offered under Add step.</summary>
public sealed class StepGroupLibraryViewModel : SavedLibraryViewModel<StepGroup>
{
    public StepGroupLibraryViewModel(MainWindowViewModel main)
        : base(main, "StepGroups", new StepGroupFormat()) => Refresh();

    protected override FileType FileType => FileTypes.StepGroups;

    protected override string DeleteMessage => "Packages you added these steps to keep them. The group can't be brought back unless you exported it.";

    /// <summary>Saves the steps of a phase that were chosen in the dialog.</summary>
    internal async Task SaveFromAsync(PackageProject project, PhaseViewModel phase)
    {
        Refresh();
        var review = StepGroupReviewViewModel.ForSaving(project, phase.Steps.Select(s => s.Step).ToList(), Items);
        if (await Main.Dialogs.ShowAsync(review))
        {
            var result = review.Result;
            if (await TryAsync("Couldn't save the step group", () => Library.Save(result)))
            {
                Main.ShowToast($"Saved \"{result.Name}\". Find it under Add step.");
            }
        }
    }

    /// <summary>Shows what a group does in this package, then adds the steps that were kept. Cancelling adds nothing.</summary>
    internal async Task InsertAsync(StepGroup group, FlowPageViewModel page, PhaseViewModel phase)
    {
        var review = StepGroupReviewViewModel.ForAdding(group, page.Session, page.Type, phase);
        while (!await Main.Dialogs.ShowAsync(review))
        {
            // The dialog closes for the file picker, which can't open over it, and comes back afterwards.
            if (review.TakeWantedFile() is not { } wanted)
            {
                return;
            }

            var title = $"Choose {wanted.File.Name}";
            if (await (wanted.File.IsFolder ? Main.Dialogs.PickFolderAsync(title) : Main.Dialogs.OpenFileAsync(title, FileTypes.AllFiles)) is { } path
                && review.UseFile(wanted.Row, wanted.File, path) is { } problem)
            {
                await Main.Dialogs.AskAsync("Couldn't use that file", problem, "OK");
            }
        }

        // The package can be closed or changed while the dialog waits.
        if (Main.Session != page.Session)
        {
            return;
        }

        var steps = review.IncludedSteps;
        var files = review.IncludedFiles;
        try
        {
            page.InsertSteps(phase, steps, files);
        }
        catch (Exception ex)
        {
            await Main.Dialogs.AskAsync("Couldn't add the steps", $"Your package hasn't changed. {ex.Message}", "OK");
            return;
        }

        var added = $"Added {PackageWorkflow.Plural(steps.Count, "step")} from \"{group.Name}\"";
        Main.ShowToast(files.Count == 0 ? $"{added}." : $"{added} and {PackageWorkflow.Plural(files.Count, "file")}.");
    }

    protected override async Task<StepGroup?> ReviewImportAsync(StepGroup item)
    {
        var review = StepGroupReviewViewModel.ForImporting(item, Items);
        return await Main.Dialogs.ShowAsync(review) ? review.Result : null;
    }
}

/// <summary>A saved group in the Add step list.</summary>
public sealed partial class StepGroupRowViewModel(StepGroup group, StepPaletteViewModel palette) : ObservableObject
{
    public StepGroup Group { get; } = group;

    public string Name => Group.Name;

    public string Description => Group.Description.Length > 0 ? Group.Description : Group.Summary;

    public string CountText => PackageWorkflow.Plural(Group.Steps.Count, "step");

    public string AddLabel => $"Add {Name}, {CountText}";

    public string ActionsLabel => $"More actions for {Name}";

    private StepGroupLibraryViewModel Library => palette.Page.Main.StepGroups;

    [RelayCommand]
    private async Task Add()
    {
        if (palette.TargetPhase is { } phase)
        {
            await Library.InsertAsync(Group, palette.Page, phase);
        }
    }

    [RelayCommand]
    private Task Rename() => ThenRefresh(Library.RenameAsync(Group));

    [RelayCommand]
    private Task Duplicate() => ThenRefresh(Library.DuplicateAsync(Group));

    [RelayCommand]
    private Task Export() => ThenRefresh(Library.ExportAsync(Group));

    [RelayCommand]
    private Task Delete() => ThenRefresh(Library.DeleteAsync(Group));

    private async Task ThenRefresh(Task change)
    {
        await change;
        palette.Refresh();
    }
}
