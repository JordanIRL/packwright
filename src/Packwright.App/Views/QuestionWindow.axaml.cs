using Avalonia.Controls;
using Avalonia.Input;

namespace Packwright.App.Views;

/// <summary>A short question with up to three answers. Returns the index of the chosen answer.</summary>
public sealed partial class QuestionWindow : Window
{
    public QuestionWindow()
    {
        InitializeComponent();
    }

    public QuestionWindow(string title, string message, IReadOnlyList<string> buttons)
        : this()
    {
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        for (var i = 0; i < buttons.Count; i++)
        {
            var index = i;
            var button = new Button { Content = buttons[i], MinWidth = 88, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center };
            if (i == 0)
            {
                button.Classes.Add("primary");
                button.IsDefault = true;
            }

            if (i == buttons.Count - 1 && buttons.Count > 1)
            {
                button.IsCancel = true;
            }

            button.Click += (_, _) => Close(index);
            Buttons.Children.Add(button);
        }

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close(buttons.Count > 1 ? buttons.Count - 1 : -1);
            }
        };
    }
}
