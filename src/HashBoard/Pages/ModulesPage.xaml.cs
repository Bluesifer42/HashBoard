using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HashBoard.Core;
using HashBoard.Services;

namespace HashBoard.Pages;

/// <summary>
/// The module store, inside HashBoard: Browse what the trusted sources offer, the Installed modules (add them to the
/// sidebar or take them away, roll back, remove), Updates, and the Sources themselves. Every change lands at the next
/// start, so a banner offers the restart.
/// </summary>
public partial class ModulesPage : UserControl, IPage
{
    string _tab = "browse";
    SourceIndex? _preview;
    string _previewLocation = "";
    bool _busy;

    public ModulesPage()
    {
        InitializeComponent();
        App.Host.Store.Changed += Rebuild;
        App.Host.Modules.Changed += Rebuild;
        IsVisibleChanged += (_, _) => { if (IsVisible) Rebuild(); };
        Rebuild();
    }

    public void Refresh() { }      // rebuilt when the store or modules change, not every second

    StoreTabs Tab => _tab switch { "installed" => StoreTabs.Installed, "updates" => StoreTabs.Updates, "sources" => StoreTabs.Sources, _ => StoreTabs.Browse };
    enum StoreTabs { Browse, Installed, Updates, Sources }

    /// <summary>Shows a tab: browse, installed, updates or sources.</summary>
    public void ShowTab(string tab) { _tab = tab; Rebuild(); }

    public void Rebuild()
    {
        var store = App.Host.Store;
        int updates = store.Updates().Count;
        Ui.FillChips(Tabs, new (string, object?)[]
        {
            ("Browse", "browse"), ($"Installed ({ModuleLoader.Loaded.Count})", "installed"),
            (updates > 0 ? $"Updates ({updates})" : "Updates", "updates"), ($"Sources ({store.Sources.Count})", "sources"),
        }, _tab, t => { _tab = (string)t!; Say(null); Rebuild(); });
        BrowseView.Visibility = Tab == StoreTabs.Browse ? Visibility.Visible : Visibility.Collapsed;
        InstalledView.Visibility = Tab == StoreTabs.Installed ? Visibility.Visible : Visibility.Collapsed;
        UpdatesView.Visibility = Tab == StoreTabs.Updates ? Visibility.Visible : Visibility.Collapsed;
        SourcesView.Visibility = Tab == StoreTabs.Sources ? Visibility.Visible : Visibility.Collapsed;

        var pending = store.Pending.ToList();
        RestartBanner.Visibility = pending.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RestartTitle.Text = pending.Count == 0 ? "" : "Restart HashBoard to finish: " + string.Join(", ", pending.Select(id => ModuleService.Find(id)?.Name ?? store.FindOffer(id)?.Module.Name ?? id)) + ".";

        switch (Tab)
        {
            case StoreTabs.Browse: FillBrowse(); break;
            case StoreTabs.Installed: FillInstalled(); break;
            case StoreTabs.Updates: FillUpdates(); break;
            case StoreTabs.Sources: FillSources(); break;
        }
    }

    void Say(string? error, string? info = null)
    {
        ErrorText.Text = error ?? "";
        ErrorText.Visibility = string.IsNullOrEmpty(error) ? Visibility.Collapsed : Visibility.Visible;
        InfoText.Text = info ?? "";
        InfoText.Visibility = string.IsNullOrEmpty(info) ? Visibility.Collapsed : Visibility.Visible;
    }

    // ------------------------------------------------------------------ a module's card

    Border Card(string glyph, string title, string meta, string description, IEnumerable<string> adds, IEnumerable<string> changes, Panel buttons, string? note = null)
    {
        var body = new StackPanel();
        var head = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        head.Children.Add(buttons);
        var name = new StackPanel { Orientation = Orientation.Horizontal };
        if (glyph.Length > 0) name.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 18, Width = 30, VerticalAlignment = VerticalAlignment.Center, Foreground = Ui.Res("Accent") });
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        titles.Children.Add(new TextBlock { Text = meta, Style = Ui.Style("MutedText"), TextWrapping = TextWrapping.Wrap });
        name.Children.Add(titles);
        head.Children.Add(name);
        body.Children.Add(head);
        if (description.Length > 0) body.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        var addList = adds.Where(a => a.Trim().Length > 0).ToList();
        if (addList.Count > 0) body.Children.Add(Ui.Muted("Adds: " + string.Join("; ", addList), 6));
        var changeList = changes.Where(c => c.Trim().Length > 0).Take(4).ToList();
        if (changeList.Count > 0)
        {
            body.Children.Add(new TextBlock { Text = "WHAT'S NEW", Style = Ui.Style("Label"), Margin = new Thickness(0, 10, 0, 2) });
            foreach (var c in changeList) body.Children.Add(new TextBlock { Text = "•  " + c, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        }
        if (note != null) body.Children.Add(new TextBlock { Text = note, Foreground = Ui.Res("Warn"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        return new Border { Style = Ui.Style("Card"), Margin = new Thickness(0, 12, 0, 0), Child = body };
    }

    static StackPanel Buttons() => new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };

    Button Btn(string text, string style, Func<Task> act)
    {
        var b = new Button { Content = text, Style = Ui.Style(style), Margin = new Thickness(8, 0, 0, 0), IsEnabled = !_busy };
        b.Click += async (_, _) =>
        {
            if (_busy) return;
            _busy = true;
            try { await act(); }
            catch (Exception ex) { Say("That stopped: " + ex.Message); }
            finally { _busy = false; Rebuild(); }
        };
        return b;
    }

    // ------------------------------------------------------------------ Browse

    void Search_Changed(object sender, TextChangedEventArgs e) { if (Tab == StoreTabs.Browse) FillBrowse(); }

    void FillBrowse()
    {
        var store = App.Host.Store;
        BrowseList.Children.Clear();
        if (store.Sources.Count == 0)
        {
            BrowseList.Children.Add(Ui.Muted("No sources yet. Add one on the Sources tab: a web address or a folder that holds a module list.", 14));
            return;
        }
        var q = SearchBox.Text.Trim();
        var offers = store.Offers().Where(o => q.Length == 0 || $"{o.Module.Name} {o.Module.Description} {string.Join(" ", o.Module.Adds)}".Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (offers.Count == 0)
            BrowseList.Children.Add(Ui.Muted(q.Length > 0 ? "Nothing matches that." : "The sources offer nothing yet, or haven't been read: press Check the sources.", 14));
        foreach (var o in offers) BrowseList.Children.Add(OfferCard(o));
    }

    Border OfferCard(ModuleStore.Offer o)
    {
        var m = o.Module;
        var store = App.Host.Store;
        var installed = ModuleStore.InstalledVersion(m.Id);
        var buttons = Buttons();
        string? note = null;
        if (!KitVersion.Supports(m.Kit)) note = $"Needs module kit {m.Kit}; this HashBoard has {KitVersion.Text}. Update HashBoard first.";
        else if (store.Pending.Contains(m.Id)) buttons.Children.Add(new TextBlock { Text = "Changes at the next start", Style = Ui.Style("MutedText"), VerticalAlignment = VerticalAlignment.Center });
        else if (installed == null) buttons.Children.Add(Btn("Install", "BtnPrimary", () => Install(o)));
        else if (installed.Length > 0 && ModuleSourceRules.CompareVersions(m.Version, installed) > 0) buttons.Children.Add(Btn($"Update to {m.Version}", "BtnPrimary", () => Install(o)));
        else buttons.Children.Add(new TextBlock { Text = "Installed", Style = Ui.Style("MutedText"), VerticalAlignment = VerticalAlignment.Center });
        string meta = $"{m.Version} · {(m.Publisher.Length > 0 ? m.Publisher : "unknown publisher")} · from {o.Source.Name} · {KitUi.Size(m.Size)}"
            + (installed is { Length: > 0 } v && v != m.Version ? $" · you have {v}" : "") + (m.Private ? " · private" : "");
        return Card(m.Glyph, m.Name, meta, m.Description, m.Adds, m.Changes, buttons, note);
    }

    async Task Install(ModuleStore.Offer o)
    {
        Say(null, $"Getting {o.Module.Name} {o.Module.Version}...");
        var err = await App.Host.Store.InstallAsync(o);
        if (err != null) Say(err);
        else Say(null, $"{o.Module.Name} {o.Module.Version} is ready. It goes in when HashBoard restarts (the button above).");
    }

    // ------------------------------------------------------------------ Installed

    void FillInstalled()
    {
        var host = App.Host;
        var store = host.Store;
        ProblemsPanel.Children.Clear();
        foreach (var p in ModuleLoader.Problems)
            ProblemsPanel.Children.Add(new TextBlock { Style = Ui.Style("Error"), Text = p, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) });
        InstalledList.Children.Clear();
        if (ModuleLoader.Loaded.Count == 0) InstalledList.Children.Add(Ui.Muted("No modules are installed. Browse shows what your sources offer.", 14));
        foreach (var mod in ModuleLoader.Loaded)
        {
            var info = mod.Info;
            var manifest = ModuleLoader.ManifestOf(info.Id);
            var version = manifest?.Version ?? "";
            var offer = store.FindOffer(info.Id);
            bool added = host.Modules.IsAdded(info.Id);
            var buttons = Buttons();
            if (offer != null && version.Length > 0 && ModuleSourceRules.CompareVersions(offer.Module.Version, version) > 0 && !store.Pending.Contains(info.Id))
                buttons.Children.Add(Btn($"Update to {offer.Module.Version}", "BtnPrimary", () => Install(offer)));
            buttons.Children.Add(Btn(added ? "Take off the sidebar" : "Add to the sidebar", "BtnBase", () => ToggleAdded(info)));
            if (store.CanRollBack(info.Id) && !store.Pending.Contains(info.Id))
                buttons.Children.Add(Btn($"Roll back to {ModuleStore.PreviousVersion(info.Id)}", "BtnBase", () => RollBack(info)));
            if (!store.Pending.Contains(info.Id) && ModuleLoader.FolderOf(info.Id) is { } folder && folder.StartsWith(store.ModulesRoot, StringComparison.OrdinalIgnoreCase))
                buttons.Children.Add(Btn("Remove", "BtnGhost", () => Uninstall(info)));
            var svcs = host.Modules.ServicesOf(info.Id);
            string meta = (version.Length > 0 ? version : "a local build") + " · " + (added ? "in the sidebar" : "not added")
                + (offer != null ? $" · from {offer.Source.Name}" : " · not from a source") + (info.Private ? " · private: never shared" : "")
                + (store.Pending.Contains(info.Id) ? " · changes at the next start" : "");
            var adds = new List<string>(manifest?.Adds ?? new());
            if (added && svcs.Count > 0) adds.Add("its services now: " + string.Join(", ", svcs.Select(s => $"{s.Def.Name} ({ServiceRules.StateText(s.State)})")));
            InstalledList.Children.Add(Card(info.Glyph, info.Name, meta, info.Description, adds, Array.Empty<string>(), buttons));
        }
    }

    async Task ToggleAdded(ModuleInfo m)
    {
        var host = App.Host;
        string? error;
        if (!host.Modules.IsAdded(m.Id)) error = host.Modules.Add(m.Id);
        else
        {
            var up = host.Modules.ServicesOf(m.Id).Where(s => ServiceRules.IsUp(s.State)).Select(s => s.Def.Name).ToList();
            if (!Ui.Confirm($"Take {m.Name} off the sidebar?\n\n" + (up.Count > 0 ? $"Running now, and will be stopped: {string.Join(", ", up)}.\n" : "")
                    + "Its services and page are put away with their settings; adding it again brings them back. Its files stay installed.")) return;
            error = await host.Modules.Remove(m.Id);
        }
        (Application.Current.MainWindow as MainWindow)?.ApplyTools();
        Say(error);
    }

    Task RollBack(ModuleInfo m)
    {
        var prev = ModuleStore.PreviousVersion(m.Id);
        if (!Ui.Confirm($"Put {m.Name} {prev} back, in place of the version you have now?\n\nIt goes in when HashBoard restarts. The version you have now is kept, so you can go forward again the same way."))
            return Task.CompletedTask;
        var err = App.Host.Store.RollBack(m.Id);
        Say(err, err == null ? $"{m.Name} {prev} goes back in when HashBoard restarts." : null);
        return Task.CompletedTask;
    }

    async Task Uninstall(ModuleInfo m)
    {
        var host = App.Host;
        var up = host.Modules.ServicesOf(m.Id).Where(s => ServiceRules.IsUp(s.State)).Select(s => s.Def.Name).ToList();
        if (!Ui.Confirm($"Remove {m.Name}?\n\n" + (up.Count > 0 ? $"Running now, and will be stopped: {string.Join(", ", up)}.\n" : "")
                + "Its services are put away, its page leaves the sidebar, and its files go when HashBoard restarts.")) return;
        var data = AppPaths.File(Path.Combine("modules", m.Id));
        bool deleteData = Directory.Exists(data) && Ui.Confirm($"Also delete its own data (its settings and state in {data})?\n\nYes: it goes to the Recycle Bin.\nNo: it stays, so installing it again picks up where it left off.");
        var err = await host.Store.UninstallAsync(m.Id, deleteData);
        (Application.Current.MainWindow as MainWindow)?.ApplyTools();
        Say(err, err == null ? $"{m.Name} is removed; its files go when HashBoard restarts." : null);
    }

    // ------------------------------------------------------------------ Updates

    void FillUpdates()
    {
        var updates = App.Host.Store.Updates().Where(u => !App.Host.Store.Pending.Contains(u.Module.Id)).ToList();
        UpdateAllBtn.Visibility = updates.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        UpdatesList.Children.Clear();
        if (updates.Count == 0) UpdatesList.Children.Add(Ui.Muted("Everything is up to date." + (App.Host.Settings.Store.LastCheck is { } t ? $" The sources were read {TimeText.Relative(t, DateTime.Now)}." : ""), 14));
        foreach (var u in updates) UpdatesList.Children.Add(OfferCard(u));
    }

    async void UpdateAll_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        var errors = new List<string>();
        try
        {
            foreach (var u in App.Host.Store.Updates().Where(u => !App.Host.Store.Pending.Contains(u.Module.Id)).ToList())
                if (await App.Host.Store.InstallAsync(u) is string err) errors.Add($"{u.Module.Name}: {err}");
        }
        finally { _busy = false; }
        Say(errors.Count > 0 ? string.Join("\n", errors) : null, errors.Count == 0 ? "The updates are ready; they go in when HashBoard restarts." : null);
        Rebuild();
    }

    // ------------------------------------------------------------------ Sources

    void FillSources()
    {
        var store = App.Host.Store;
        SourcesList.Children.Clear();
        if (store.Sources.Count == 0) SourcesList.Children.Add(Ui.Muted("No sources yet.", 14));
        foreach (var s in store.Sources)
        {
            var idx = store.IndexOf(s);
            var buttons = Buttons();
            buttons.Children.Add(Btn("Remove", "BtnGhost", () =>
            {
                if (Ui.Confirm($"Stop trusting \"{s.Name}\"?\n\nModules you installed from it stay installed, but they won't get updates from it. Adding it again shows its key once more."))
                    store.RemoveSource(s);
                return Task.CompletedTask;
            }));
            string meta = (s.Official ? "official · " : "") + s.Location;
            var lines = new List<string> { $"key {ModuleSourceRules.Fingerprint(s.Key)}" };
            if (idx != null) lines.Add($"{idx.Modules.Count} module{(idx.Modules.Count == 1 ? "" : "s")}" + (idx.Publisher.Length > 0 ? $", run by {idx.Publisher}" : ""));
            if (s.LastRead is { } r) lines.Add($"read {TimeText.Relative(r, DateTime.Now)}");
            SourcesList.Children.Add(Card("", s.Name, meta, idx?.About ?? "", lines, Array.Empty<string>(), buttons, s.LastError.Length > 0 ? "Last time: " + s.LastError : null));
        }
    }

    void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFolderDialog { Title = "The folder that holds the source's index.json" };
        if (d.ShowDialog(Window.GetWindow(this)) == true) SourceBox.Text = d.FolderName;
    }

    async void Preview_Click(object sender, RoutedEventArgs e) => await PreviewSource(SourceBox.Text);

    /// <summary>Reads a source before it is added and shows its key (public for the screen check).</summary>
    public async Task PreviewSource(string location)
    {
        Say(null);
        PreviewCard.Visibility = Visibility.Collapsed;
        var (idx, fp, err) = await App.Host.Store.PreviewAsync(location);
        if (idx == null) { Say(err); return; }
        _preview = idx;
        _previewLocation = location.Trim().Trim('"');
        PreviewTitle.Text = $"\"{idx.Name}\"" + (idx.Publisher.Length > 0 ? $", run by {idx.Publisher}" : "");
        PreviewText.Text = $"{idx.Modules.Count} module{(idx.Modules.Count == 1 ? "" : "s")}: {string.Join(", ", idx.Modules.Select(m => m.Name))}." + (idx.About.Length > 0 ? " " + idx.About : "");
        PreviewKey.Text = fp;
        PreviewCard.Visibility = Visibility.Visible;
    }

    void Trust_Click(object sender, RoutedEventArgs e) => TrustPreview();

    /// <summary>Adds the source being previewed (public for the screen check).</summary>
    public void TrustPreview()
    {
        if (_preview == null) return;
        var s = App.Host.Store.AddSource(_previewLocation, _preview);
        _preview = null;
        PreviewCard.Visibility = Visibility.Collapsed;
        SourceBox.Text = "";
        Say(null, $"Added \"{s.Name}\". Browse shows what it offers.");
        Rebuild();
    }

    void CancelPreview_Click(object sender, RoutedEventArgs e) { _preview = null; PreviewCard.Visibility = Visibility.Collapsed; }

    // ------------------------------------------------------------------ header

    async void Check_Click(object sender, RoutedEventArgs e)
    {
        CheckBtn.IsEnabled = false;
        try { Say(null, await App.Host.Store.CheckAsync(announce: false)); }
        finally { CheckBtn.IsEnabled = true; Rebuild(); }
    }

    void Restart_Click(object sender, RoutedEventArgs e) => App.Host.Store.RestartNow();
}
