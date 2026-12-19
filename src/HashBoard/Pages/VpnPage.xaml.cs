using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HashBoard.Core;
using HashBoard.Services;

namespace HashBoard.Pages;

public partial class VpnPage : UserControl, IPage
{
    string _chipSig = "", _usersSig = "", _looked = "";
    bool _busy, _looking;

    public VpnPage()
    {
        InitializeComponent();
        AdapterBox.Text = App.Host.Settings.Vpn.Adapter;
    }

    static VpnService V => App.Host.Vpn;

    public void Refresh()
    {
        var v = V; var c = v.Control; var s = c.Settings; var st = c.Last;
        bool on = st.Connected, busy = !st.Hung && (c.Busy.Length > 0 || st.Connecting);

        Dot.Fill = (Brush)FindResource(on ? "Accent" : busy ? "Warn" : "Border");
        StateText.Text = v.Headline();
        AutoText.Text = c.AutoNote();
        var problem = c.Problem();
        ProblemText.Text = problem;
        ProblemText.Visibility = problem.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AllowanceText.Text = v.Allowance();
        AllowanceText.Visibility = AllowanceText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        LookRow.Visibility = s.Provider == "windscribe" && st.Installed ? Visibility.Visible : Visibility.Collapsed;
        LookBtn.IsEnabled = !_looking;
        LookedText.Text = _looked;
        AppText.Text = s.Provider switch
        {
            "windscribe" => !st.Installed ? "Windscribe isn't installed."
                : $"Windscribe {(st.AppRunning ? "is running" : "is closed")}"
                  + (st.LoggedIn == true ? ", signed in" : st.LoggedIn == false ? ", NOT signed in" : "")
                  + (st.Protocol.Length > 0 ? " · " + st.Protocol : "") + (st.Route != null ? " · adapter " + st.Route.Adapter : ""),
            "adapter" => st.Route != null ? $"Adapter \"{st.Route.Adapter}\" is up." : $"Watching for an adapter called \"{s.Adapter}\".",
            _ => "No VPN is chosen: anything that needs one is refused.",
        };
        ProofText.Text = c.Proof is { } p ? $"Last check {p.At:HH:mm}: {p.Detail}" : on ? "Checking where the route leaves from..." : "";
        ProofText.Visibility = ProofText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        bool canSwitch = s.Provider == "windscribe" && st.Installed;
        SwitchBtn.Visibility = canSwitch ? Visibility.Visible : Visibility.Collapsed;
        SwitchBtn.Content = on ? "Disconnect" : busy ? "Connecting..." : s.Location.Length > 0 ? $"Connect ({s.Location})" : "Connect";
        SwitchBtn.Style = (Style)FindResource(on ? "BtnBase" : "BtnPrimary");
        SwitchBtn.IsEnabled = !_busy && !busy && (on || s.Location.Length > 0);
        CheckBtn.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        CheckBtn.IsEnabled = !_busy;

        ProxyRun.Text = v.Proxy;
        ListenText.Text = v.Gate.Listening ? $"Listening on this PC only. {v.Gate.OpenConnections} connection{(v.Gate.OpenConnections == 1 ? "" : "s")} open now."
            : $"Not listening yet: another program holds port {v.Port} (Archivist's old route, until it is updated). It tries again every 30 seconds.";
        if (v.Gate.LastRefusal.Length > 0 && DateTime.Now - v.Gate.LastRefusalAt < TimeSpan.FromHours(1))
            ListenText.Text += $" At {v.Gate.LastRefusalAt:HH:mm} it refused {v.Gate.LastRefusal}.";
        FillUsers(v);
        JackettText.Text = !v.Jackett.Installed ? "" : v.Jackett.Problem() is { Length: > 0 } jp ? jp : "Jackett is set to go online only through the VPN route.";
        JackettText.Visibility = JackettText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        JackettText.Foreground = (Brush)FindResource(v.Jackett.Problem().Length > 0 ? "Warn" : "Muted");

        AdapterPanel.Visibility = s.Provider == "adapter" ? Visibility.Visible : Visibility.Collapsed;
        WindscribePanel.Visibility = s.Provider == "windscribe" ? Visibility.Visible : Visibility.Collapsed;
        FillChips(v, s);
        AutoSwitch.IsChecked = s.Automatic;
        FirewallText.Text = st.Firewall.Length > 0 ? $"Windscribe's firewall: {st.Firewall}." + (st.Firewall.Equals("On", StringComparison.OrdinalIgnoreCase)
            ? " While it's on, your home network (the TV, the phone at home) can't reach this PC." : "") : "";
        FirewallText.Visibility = FirewallText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        FirewallBtn.Visibility = st.Firewall.Equals("On", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
    }

    void FillChips(VpnService v, VpnSettings s)
    {
        var places = v.Pickable();
        var sig = $"{s.Provider}|{s.Location}|{s.LingerMinutes}|{string.Join(",", places.Select(l => l.Value))}";
        if (sig == _chipSig) return;
        _chipSig = sig;
        Ui.FillChips(ProviderChips, new (string, object?)[] { ("Windscribe", "windscribe"), ("Another VPN", "adapter"), ("None", "none") }, s.Provider, picked =>
        {
            App.Host.Settings.Vpn.Provider = (string)picked!;
            V.SaveSettings();
            _chipSig = "";
            Refresh();
        });
        Ui.FillChips(LocationChips, places.Select(l => ($"{l.City}", (object?)l.Value)), s.Location, picked =>
        {
            App.Host.Settings.Vpn.Location = (string)picked!;
            V.SaveSettings();
            _chipSig = "";
            Refresh();
        });
        WhereNote.Text = places.Count == 0 ? (v.LocationsProblem.Length > 0 ? v.LocationsProblem : "Fetching Windscribe's list of places...")
            : (v.Control.Last.DataLimit != null ? "Places on your free plan, nearest first. " : "Nearest first. ")
              + "The UK isn't listed: getting past its blocks is what the VPN is for." + (v.LocationsProblem.Length > 0 ? " " + v.LocationsProblem : "");
        Ui.FillChips(LingerChips, VpnSettings.LingerChoices.Select(m => ($"{m} min", (object?)m)), s.LingerMinutes, picked =>
        {
            App.Host.Settings.Vpn.LingerMinutes = (int)picked!;
            V.SaveSettings();
            _chipSig = "";
        });
    }

    void FillUsers(VpnService v)
    {
        var users = v.Gate.Users();
        var askers = v.Control.Askers().Where(a => !users.Any(u => u.Name.Equals(a.Who, StringComparison.OrdinalIgnoreCase))).ToList();
        var lines = users.Select(u => $"{u.Name}|{u.Connections} connection{(u.Connections == 1 ? "" : "s")}"
                                       + (u.Open > 0 ? $", {u.Open} open" : "") + $" · {VpnService.Size(u.BytesDown)} in, {VpnService.Size(u.BytesUp)} out · last {u.LastUsed:HH:mm}")
                         .Concat(askers.Select(a => $"{a.Who}|asked for the VPN at {a.At:HH:mm}")).ToList();
        var sig = string.Join("\n", lines);
        if (sig == _usersSig) return;
        _usersSig = sig;
        UsersPanel.Children.Clear();
        if (lines.Count == 0) { UsersPanel.Children.Add(Ui.Muted("Nothing has used it since HashBoard started.")); return; }
        foreach (var l in lines)
        {
            var parts = l.Split('|', 2);
            var row = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
            row.Inlines.Add(new System.Windows.Documents.Run(parts[0]) { FontWeight = FontWeights.SemiBold });
            row.Inlines.Add(new System.Windows.Documents.Run("  " + parts[1]) { Foreground = (Brush)FindResource("Muted") });
            UsersPanel.Children.Add(row);
        }
    }

    async void Switch_Click(object sender, RoutedEventArgs e)
    {
        var c = V.Control;
        if (c.Last.Connected && c.Askers().Any(a => DateTime.Now - a.At < TimeSpan.FromMinutes(c.Settings.LingerMinutes)) || V.Gate.OpenConnections > 0)
        {
            if (c.Last.Connected && !Ui.Confirm("Something is using the VPN right now. Switch it off anyway? It stays off until something new needs it.")) return;
        }
        await Run(c.Last.Connected ? V.DisconnectAsync() : V.ConnectAsync());
    }

    async void Check_Click(object sender, RoutedEventArgs e)
    {
        _busy = true; Refresh();
        try { await V.CheckAsync(); } finally { _busy = false; Refresh(); }
    }

    /// <summary>
    /// "Check now": read the VPN's figures at once instead of at the next look. It reads what the Windscribe app
    /// itself knows (its command line has no "ask your servers again"), which is said here once it has been pressed.
    /// </summary>
    async void Look_Click(object sender, RoutedEventArgs e)
    {
        _looking = true; _looked = "Checking..."; Refresh();
        bool ok;
        try { ok = await V.LookNowAsync(); }
        finally { _looking = false; }
        var st = V.Control.Last;
        _looked = !ok ? "Windscribe didn't answer in time. HashBoard keeps asking by itself."
            : !st.AppRunning ? $"Checked {DateTime.Now:HH:mm}. Windscribe is closed, so there are no figures to read."
            : st.DataUsed == null ? $"Checked {DateTime.Now:HH:mm}. Windscribe gave no figures" + (st.LoggedIn == false ? " (it isn't signed in)." : ".")
            : $"Checked {DateTime.Now:HH:mm}. These are the Windscribe app's own figures: if they look out of date after an upgrade, sign out and back in there.";
        Refresh();
    }

    async void Firewall_Click(object sender, RoutedEventArgs e) => await Run(V.SetFirewallAsync(false));

    void Refetch_Click(object sender, RoutedEventArgs e)
    {
        V.LoadLocations(true);
        _chipSig = "";
    }

    void Auto_Click(object sender, RoutedEventArgs e) => V.SetAutomatic(AutoSwitch.IsChecked == true);

    void Adapter_LostFocus(object sender, RoutedEventArgs e)
    {
        var text = AdapterBox.Text.Trim();
        if (text == App.Host.Settings.Vpn.Adapter) return;
        App.Host.Settings.Vpn.Adapter = text;
        V.SaveSettings();
    }

    async Task Run(Task<(bool Ok, string Text)> work)
    {
        _busy = true; ActionError.Visibility = Visibility.Collapsed; Refresh();
        try
        {
            var (ok, text) = await work;
            if (!ok) { ActionError.Text = text; ActionError.Visibility = Visibility.Visible; }
        }
        finally { _busy = false; Refresh(); }
    }
}
