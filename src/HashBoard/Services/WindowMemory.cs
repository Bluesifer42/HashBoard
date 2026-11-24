using System.Windows;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>Where the main window was when HashBoard closed, and whether it was open.</summary>
public sealed class WindowPlace
{
    public bool Open { get; set; }
    public bool Minimized { get; set; }
    public bool Maximized { get; set; }
    public bool HasBounds { get; set; }
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public string Page { get; set; } = "home";
}

/// <summary>
/// Remembers the main window's place (screen, size, maximised, page) when HashBoard quits, so it opens where you
/// keep it. After an update (publish.ps1 starts it with --restore) it also comes back open, on the same page, if
/// it was open before - instead of disappearing into the tray.
/// </summary>
public static class WindowMemory
{
    static string PathOf => AppPaths.File("window.json");

    public static WindowPlace Load()
    {
        try { return JsonFile.Load<WindowPlace>(PathOf); } catch { return new WindowPlace(); }
    }

    public static void Save(MainWindow w)
    {
        try
        {
            var b = w.WindowState == System.Windows.WindowState.Normal ? new Rect(w.Left, w.Top, w.ActualWidth, w.ActualHeight) : w.RestoreBounds;
            var p = new WindowPlace
            {
                Open = w.IsVisible,
                Minimized = w.WindowState == System.Windows.WindowState.Minimized,
                Maximized = w.WindowState == System.Windows.WindowState.Maximized,
                Page = w.CurrentPage,
            };
            if (!b.IsEmpty && b.Width >= 300 && b.Height >= 200)
            {
                p.HasBounds = true; p.Left = b.Left; p.Top = b.Top; p.Width = b.Width; p.Height = b.Height;
            }
            JsonFile.Save(PathOf, p);
        }
        catch (Exception ex) { Log.Write("window place not saved: " + ex.Message); }
    }

    /// <summary>True when enough of the saved window would be on a screen that is connected now.</summary>
    public static bool OnScreen(WindowPlace p, Rect screens)
    {
        if (!p.HasBounds) return false;
        var r = new Rect(p.Left, p.Top, p.Width, p.Height);
        r.Intersect(screens);
        return !r.IsEmpty && r.Width >= 120 && r.Height >= 60;
    }

    public static Rect Screens => new(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
        SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);

    /// <summary>Puts the window back where it was (before it is shown), and on its page after an update.</summary>
    public static void Apply(MainWindow w, WindowPlace p, bool restorePage)
    {
        if (OnScreen(p, Screens))
        {
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Left = p.Left; w.Top = p.Top; w.Width = p.Width; w.Height = p.Height;
            if (p.Maximized) w.WindowState = System.Windows.WindowState.Maximized;   // after the bounds, so it fills that screen
        }
        if (restorePage && p.Page.Length > 0) w.Navigate(p.Page);
    }
}
