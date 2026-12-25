using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Controls;

/// <summary>Picks the input template for a step field from its kind.</summary>
public sealed partial class FieldTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Text { get; set; }
    public DataTemplate? Path { get; set; }
    public DataTemplate? Number { get; set; }
    public DataTemplate? MultiLine { get; set; }
    public DataTemplate? Code { get; set; }
    public DataTemplate? Script { get; set; }
    public DataTemplate? Switch { get; set; }
    public DataTemplate? Choice { get; set; }
    public DataTemplate? PackageFile { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => SelectFor(item);

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectFor(item);

    private DataTemplate? SelectFor(object item)
    {
        if (item is not FieldViewModel field)
        {
            return Text;
        }

        return field.TemplateKey switch
        {
            "Path" => Path ?? Text,
            "Number" => Number ?? Text,
            "MultiLine" => MultiLine ?? Text,
            "Code" => Code ?? Text,
            "Script" => Script ?? Text,
            "Switch" => Switch ?? Text,
            "Choice" => Choice ?? Text,
            "PackageFile" => PackageFile ?? Text,
            _ => Text,
        };
    }
}
