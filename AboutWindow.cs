using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RadioBroadcaster;

/// <summary>Okno „O programie”: wersja, data kompilacji, autor pomysłu i narzędzie, w którym powstał program.</summary>
internal sealed class AboutWindow : Window
{
    public AboutWindow(Window owner)
    {
        Title = Loc.T("O programie");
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

        var panel = new StackPanel { Margin = new Thickness(18) };

        panel.Children.Add(new TextBlock
        {
            Text = AppInfo.Name, FontSize = 22, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 2)
        });
        panel.Children.Add(Muted("Nadawanie radia internetowego na serwery Icecast", new Thickness(0, 0, 0, 14)));

        var grid = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AddRow(grid, "Wersja:", AppInfo.Version);
        AddRow(grid, "Data kompilacji:", AppInfo.BuildDateText);
        AddRow(grid, "Pomysł:", AppInfo.Idea);
        AddRow(grid, "Wykonano w:", AppInfo.MadeWith);
        panel.Children.Add(grid);

        // zamykanie tak samo jak w InputDialog: DialogResult zamyka okno; bez IsCancel + Close(), które zamykały je podwójnie
        var ok = new Button
        {
            Content = "OK", IsDefault = true, Width = 80, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0)
        };
        ok.Click += (_, _) => DialogResult = true;
        panel.Children.Add(ok);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            DialogResult = false;
        };

        Content = panel;
        Loaded += (_, _) => Loc.Apply(this);
    }

    private static TextBlock Muted(string text, Thickness margin)
    {
        var tb = new TextBlock { Text = text, Margin = margin, TextWrapping = TextWrapping.Wrap };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "MutedFg");
        return tb;
    }

    private static void AddRow(Grid grid, string label, string value)
    {
        int row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var l = Muted(label, new Thickness(0, 0, 14, 6));
        Grid.SetRow(l, row);
        grid.Children.Add(l);

        var v = new TextBlock { Text = value, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        Grid.SetRow(v, row);
        Grid.SetColumn(v, 1);
        grid.Children.Add(v);
    }
}
