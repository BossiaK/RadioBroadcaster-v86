using System.Windows;
using System.Windows.Controls;

namespace RadioBroadcaster;

/// <summary>Proste okienko z jednym polem tekstowym (nazwa playlisty).</summary>
internal sealed class InputDialog : Window
{
    private readonly TextBox _box;

    public InputDialog(Window owner, string title, string prompt, string initial)
    {
        Title = title;
        Owner = owner;
        Icon = owner.Icon;
        Width = 380;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextFg");
        ThemeManager.Track(this);

        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = prompt, Margin = new Thickness(0, 0, 0, 6) });

        _box = new TextBox { Text = initial, Padding = new Thickness(2), Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(_box);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "OK", IsDefault = true, Width = 80, Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = "Anuluj", IsCancel = true, Width = 80, Margin = new Thickness(0) };
        ok.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        Content = panel;
        Loaded += (_, _) => { Loc.Apply(this); _box.Focus(); _box.SelectAll(); };
    }

    public string Value => _box.Text.Trim();
}
