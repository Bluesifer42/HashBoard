using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace HashBoard.Kit;

/// <summary>
/// Small helpers for module pages, so they look like the rest of HashBoard. HashBoard's theme styles are found by
/// name: "Card", "H1", "H2", "Label", "MutedText", "Error", "Selectable", "BtnBase", "BtnPrimary", "BtnGhost",
/// "BtnDanger", "Switch", "Chip", "NavBtn"; brushes: "Bg", "Surface", "Text", "Muted", "Accent", "Warn", "Danger".
/// </summary>
public static class KitUi
{
    public static Brush Res(string key) => (Brush)Application.Current.FindResource(key);
    public static Style Style(string key) => (Style)Application.Current.FindResource(key);

    /// <summary>A row of either/or chips. <paramref name="picked"/> runs only when the owner picks one, not while filling.</summary>
    public static void FillChips(Panel panel, IEnumerable<(string Label, object? Tag)> items, object? selected, Action<object?> picked)
    {
        panel.Children.Clear();
        string group = "chips-" + Guid.NewGuid().ToString("N");
        foreach (var (label, tag) in items)
        {
            var rb = new RadioButton { Style = Style("Chip"), GroupName = group, Content = label, Tag = tag, IsChecked = Equals(tag, selected) };
            rb.Checked += (_, _) => picked(tag);
            panel.Children.Add(rb);
        }
    }

    public static TextBlock Muted(string text, double top = 0) =>
        new() { Text = text, Style = Style("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };

    public static TextBlock Heading(string text, double top = 0) =>
        new() { Text = text, Style = Style("H2"), Margin = new Thickness(0, top, 0, 0) };

    public static Button Button(string text, RoutedEventHandler click, string style = "BtnBase", object? tag = null, string? tip = null)
    {
        var b = new Button { Content = text, Style = Style(style), Tag = tag, VerticalAlignment = VerticalAlignment.Center, ToolTip = tip };
        b.Click += click;
        return b;
    }

    public static Button Ghost(string text, RoutedEventHandler click, object? tag = null, string? tip = null) => Button(text, click, "BtnGhost", tag, tip);
    public static Button Primary(string text, RoutedEventHandler click, object? tag = null, string? tip = null) => Button(text, click, "BtnPrimary", tag, tip);

    /// <summary>A card (HashBoard's rounded panel) holding <paramref name="content"/>.</summary>
    public static Border Card(UIElement content, double top = 14) =>
        new() { Style = Style("Card"), Child = content, Margin = new Thickness(0, top, 0, 0) };

    /// <summary>A thin progress bar in HashBoard's look (0..1; null = not known yet, shown empty).</summary>
    public static FrameworkElement Bar(double? fraction, bool dim = false, double height = 6)
    {
        double f = Math.Clamp(fraction ?? 0, 0, 1);
        var grid = new Grid { Height = height };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, f), GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, 1 - f), GridUnitType.Star) });
        var done = new Border { Background = Res(dim ? "Muted" : "Accent"), CornerRadius = new CornerRadius(height / 2) };
        var rest = new Border { Background = Res("Field"), CornerRadius = new CornerRadius(height / 2) };
        Grid.SetColumn(rest, 1);
        grid.Children.Add(done);
        grid.Children.Add(rest);
        return grid;
    }

    /// <summary>A coloured dot: "Accent" (good), "Warn", "Danger", "Muted".</summary>
    public static System.Windows.Shapes.Ellipse Dot(string brush, double size = 10) =>
        new() { Width = size, Height = size, Fill = Res(brush), VerticalAlignment = VerticalAlignment.Center };

    /// <summary>Opens a link, a folder or a program with whatever Windows uses for it. Returns null, or what went wrong.</summary>
    public static string? Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); return null; }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>Puts text on the clipboard. Returns false if the clipboard was busy.</summary>
    public static bool Copy(string text)
    {
        try { Clipboard.SetText(text); return true; } catch { return false; }
    }

    /// <summary>Shows rows in a list, but only rebuilds it when something changed (so buttons don't vanish mid-click).</summary>
    public static void SetRows<T>(ItemsControl list, List<T> rows)
    {
        if (list.ItemsSource is List<T> old && old.SequenceEqual(rows)) return;
        list.ItemsSource = rows;
    }

    static MessageBoxResult Box(string question, string title, MessageBoxButton buttons, MessageBoxResult fallback, Window? owner = null)
    {
        owner ??= Application.Current.MainWindow is { IsVisible: true } m ? m : null;
        return owner is { IsVisible: true }
            ? MessageBox.Show(owner, question, title, buttons, MessageBoxImage.Question, fallback)
            : MessageBox.Show(question, title, buttons, MessageBoxImage.Question, fallback, MessageBoxOptions.DefaultDesktopOnly);
    }

    public static bool Confirm(string question, string title = "HashBoard", Window? owner = null) =>
        Box(question, title, MessageBoxButton.YesNo, MessageBoxResult.No, owner) == MessageBoxResult.Yes;

    /// <summary>True = yes, false = no, null = cancel.</summary>
    public static bool? YesNoCancel(string question, string title = "HashBoard", Window? owner = null) =>
        Box(question, title, MessageBoxButton.YesNoCancel, MessageBoxResult.Cancel, owner) switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null,
        };

    /// <summary>"about 12 min left" / "about 2 h 5 min left" / "almost done".</summary>
    public static string Left(TimeSpan left) =>
        left.TotalMinutes < 1 ? "almost done"
        : left.TotalHours < 1 ? $"about {Math.Ceiling(left.TotalMinutes):0} min left"
        : $"about {(int)left.TotalHours} h {left.Minutes} min left";

    /// <summary>"1.2 GB", "512 MB", "34 KB".</summary>
    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 40 => $"{bytes / (double)(1L << 40):0.00} TB",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} B",
    };
}
