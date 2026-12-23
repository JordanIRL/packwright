using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Packwright.App.ViewModels;
using Packwright.Core.Models;

namespace Packwright.WinUI;

/// <summary>Implemented by page views cached per session so x:Bind trackers are stopped cleanly on teardown.</summary>
public interface IStoppableView
{
    void StopTracking();
}

/// <summary>Small pure helpers for x:Bind, in place of inline logic or custom markup extensions.</summary>
public static class Bind
{
    public static bool Not(bool value) => !value;

    public static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility Collapsed(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility VisibleAll(bool a, bool b) => a && b ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility VisibleAny(bool a, bool b) => a || b ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility VisibleAny(bool a, bool b, bool c) => a || b || c ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility VisibleAny(bool a, bool b, bool c, bool d) => a || b || c || d ? Visibility.Visible : Visibility.Collapsed;

    public static Style ButtonStyle(bool primary) =>
        (Style)Application.Current.Resources[primary ? "AccentButtonStyle" : "DefaultButtonStyle"];

    public static Style ButtonStyleWhenFalse(bool value) => ButtonStyle(!value);

    public static string OnAccentWhenTrue(bool primary) => primary ? "OnAccent" : "Default";

    public static string OnAccentWhenFalse(bool value) => value ? "Default" : "OnAccent";

    public static double StepOpacity(bool isDisabled) => isDisabled ? 0.55 : 1.0;

    public static double MutedOpacity(bool isMuted) => isMuted ? 0.65 : 1.0;

    public static Thickness StepBorderThickness(bool isSelected) => new(1);

    public static FontFamily CodeFont(bool isCode) =>
        (FontFamily)Application.Current.Resources[isCode ? "CodeFontFamily" : "ContentControlThemeFontFamily"];

    public static string FormatToolkit(string? display) =>
        string.IsNullOrEmpty(display) ? string.Empty : $"PSAppDeployToolkit {display}";

    public static string DownloadLabel(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "Download" : $"Download {value}";

    public static string RemoveLabel(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "Remove" : $"Remove {value}";

    public static string ShowFilesLabel(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "Show the files" : $"Show files for {value}";

    public static string OpenFolderLabel(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "Open folder" : $"Open folder for {value}";

    public static string AccentOrWarning(bool attention) => attention ? "Warning" : "Accent";

    public static string WarningOrMuted(bool isWarning) => isWarning ? "Warning" : "Muted";

    public static string SoftAccentOrWarning(bool attention) => attention ? "WarningSoft" : "AccentSoft";

    public static string SoftTone(string tone) => tone switch
    {
        "Success" => "SuccessSoft",
        "Warning" => "WarningSoft",
        "Error" => "ErrorSoft",
        "Accent" => "AccentSoft",
        _ => "Default",
    };

    public static string StatusIcon(string tone) => tone switch
    {
        "Success" => "circle-check",
        "Warning" => "triangle-alert",
        "Error" => "circle-x",
        "Accent" => "circle-dot",
        _ => "circle-minus",
    };

    public static string ToneOf(bool isError, bool isWarning) => isError ? "Error" : isWarning ? "Warning" : "Default";

    public static string SourceTone(SourceState state) => state switch
    {
        SourceState.Found => "Success",
        SourceState.Busy => "Accent",
        SourceState.Problem => "Warning",
        _ => "Muted",
    };

    public static string CheckTone(bool isPassed, bool isWarning, bool isFailed) =>
        isPassed ? "Success" : isWarning ? "Warning" : isFailed ? "Error" : "Muted";

    public static string PhaseTone(Phase phase) => phase switch
    {
        Phase.Pre => "PhasePre",
        Phase.Main => "PhaseMain",
        _ => "PhasePost",
    };

    public static string PhaseSoftTone(Phase phase) => phase switch
    {
        Phase.Pre => "PhasePreSoft",
        Phase.Main => "PhaseMainSoft",
        _ => "PhasePostSoft",
    };

    public static string PhaseRingTone(Phase phase) => phase switch
    {
        Phase.Pre => "PhasePreRing",
        Phase.Main => "PhaseMainRing",
        _ => "PhasePostRing",
    };

    public static string StepTone(bool isSelected) => isSelected ? "SelectedCard" : "UnselectedStep";

    public static Microsoft.UI.Xaml.Controls.InfoBarSeverity SeverityOf(bool isError, bool isWarning) =>
        isError ? Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error
        : isWarning ? Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning
        : Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational;
}
