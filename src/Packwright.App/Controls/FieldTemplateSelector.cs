using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Metadata;
using Packwright.App.ViewModels;

namespace Packwright.App.Controls;

/// <summary>Picks the input for a step field from its kind: text, switch, choice, file and so on.</summary>
public sealed class FieldTemplateSelector : IDataTemplate
{
    [Content]
    public Dictionary<string, IDataTemplate> Templates { get; } = [];

    public Control? Build(object? param)
    {
        if (param is not FieldViewModel field)
        {
            return null;
        }

        return Templates.TryGetValue(field.TemplateKey, out var template)
            ? template.Build(param)
            : Templates.TryGetValue("Text", out var fallback) ? fallback.Build(param) : null;
    }

    public bool Match(object? data) => data is FieldViewModel;
}
