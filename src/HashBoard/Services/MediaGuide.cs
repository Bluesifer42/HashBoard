using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>
/// Media server setup as a setup guide: Jellyfin, the service that runs it, the firewall, the network and Tailscale.
/// The checks and the admin script are the media setup's own (MediaSetup); this turns them into the setup window's
/// rows, buttons, options and the phones card.
/// </summary>
public sealed class MediaGuide : SetupGuide
{
    readonly AppHost _host;
    readonly SetupOption _tidy = new("tidy", "Also remove the older Jellyfin rules (HashBoard's rules replace them)", true);
    readonly Dictionary<int, SetupOption> _private = new();

    public MediaGuide(AppHost host) => _host = host;

    /// <summary>Each real check's result (the Media page shows the latest).</summary>
    public static event Action<MediaReport>? Reported;

    public MediaReport? Report { get; private set; }

    public override string Id => "media";
    public override string Title => "Media server setup";
    public override string Intro => "Jellyfin for your TVs, phones and tablets: at home over your own network, and anywhere over Tailscale, your private network. "
        + "Nothing is opened to the internet. HashBoard checks each part and fixes what it can; the firewall parts need your OK in one Windows prompt.";
    public override bool UsesAdmin => true;

    public override async Task RefreshAsync()
    {
        var r = await MediaSetupService.CheckAsync(_host);
        Use(r);
        Reported?.Invoke(r);
    }

    /// <summary>Shows a report without checking (the screen check's made-up one).</summary>
    public void Use(MediaReport r)
    {
        Report = r;
        CheckedAt = r.CheckedAt;
    }

    public override IReadOnlyList<SetupCheck> Checks() =>
        Report is { } r ? MediaSetup.Rows(r).Select(row => ToCheck(row, r)).ToList() : Array.Empty<SetupCheck>();

    SetupCheck ToCheck(MediaRow row, MediaReport r)
    {
        var c = new SetupCheck(row.State switch { SetupState.Ok => CheckState.Ok, SetupState.Warn => CheckState.Warn, SetupState.Bad => CheckState.Bad, _ => CheckState.Info }, row.Title, row.Detail);
        foreach (var act in row.Actions)
        {
            switch (act)
            {
                case MediaAction.GetJellyfin: c.Open("Open jellyfin.org", MediaSetupService.JellyfinDownloads); break;
                case MediaAction.GetTailscale: c.Open("Get Tailscale", MediaSetupService.TailscaleDownloads); break;
                case MediaAction.OpenTailscale: c.Actions.Add(new SetupAction { Label = "Open Tailscale", Recheck = false, Run = _ => { MediaSetupService.OpenTailscale(); return Task.FromResult<string?>(null); } }); break;
                case MediaAction.OpenJellyfin: c.Open("Open Jellyfin", $"http://localhost:{r.Port}"); break;
                case MediaAction.InstallZip:
                    c.Do("Install from the .zip...", ctx =>
                    {
                        var zip = ctx.PickFile("The Jellyfin .zip you downloaded (Windows, portable)", "Zip files (*.zip)|*.zip");
                        if (zip == null) return Task.FromResult<string?>(null);
                        var target = MediaSetupService.DefaultBase;
                        if (!ctx.Confirm($"Unpack Jellyfin into {target}\\server and let HashBoard run it?\n\nIts settings and library database go in {target}\\data. Your films and shows stay where they are: you point Jellyfin at them in its first-run setup."))
                            return Task.FromResult<string?>(null);
                        var (exe, err) = MediaSetupService.InstallFromZip(zip, target);
                        return Task.FromResult(err ?? MediaSetupService.SetUpService(_host, exe!, r.Port));
                    }, settleMs: 4000);
                    break;
                case MediaAction.SetUpService: c.Do("Set it up", _ => Task.FromResult(MediaSetupService.SetUpService(_host, r.JellyfinExe!, r.Port)), settleMs: 4000); break;
                case MediaAction.AutoStartService: c.Do("Start it with HashBoard", _ => Task.FromResult(MediaSetupService.AutoStartService(_host))); break;
                case MediaAction.StartService: c.Do("Start it", _ => Task.FromResult(MediaSetupService.StartService(_host)), settleMs: 4000); break;
                case MediaAction.TurnOnSignIn: c.Do("Turn it on", _ => { Autostart.Set(true); return Task.FromResult<string?>(null); }); break;
            }
        }
        return c;
    }

    public override IReadOnlyList<SetupOption> AdminOptions()
    {
        if (Report is not { } r) return Array.Empty<SetupOption>();
        var list = new List<SetupOption>();
        if (MediaSetup.OldRules(r.Rules).Count > 0) list.Add(_tidy);
        foreach (var net in r.Networks.Where(n => n.IsPublic && !n.Alias.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)))
        {
            if (!_private.TryGetValue(net.Index, out var o))
                _private[net.Index] = o = new SetupOption("private-" + net.Index, $"\"{net.Name}\" ({net.Alias}) is my home network: make it private", false);
            list.Add(o);
        }
        return list;
    }

    public override IReadOnlyList<AdminChange> AdminChanges() =>
        Report is { } r
            ? MediaSetup.AdminSteps(r, _tidy.On, _private.Where(p => p.Value.On).Select(p => p.Key)).Select(s => new AdminChange(s.What, s.Script)).ToList()
            : Array.Empty<AdminChange>();

    public override string Describe() => Report is { } r ? MediaSetupService.Describe(r) : "Not checked yet.";

    // ------------------------------------------------------------------ phones, tablets and TVs

    public override string? ExtraHeading => "PHONES, TABLETS AND TVS";

    /// <summary>For the screen check: the QR code's caption, or "" when there isn't one.</summary>
    public string QrCaption { get; private set; } = "";

    public override FrameworkElement? ExtraContent()
    {
        if (Report is not { } r) return null;
        var panel = new StackPanel();
        var (home, anywhere) = MediaSetup.Addresses(r);
        void Address(string label, IReadOnlyList<string> urls)
        {
            if (urls.Count == 0) return;
            panel.Children.Add(new TextBlock { Text = label, Style = Ui.Style("Label"), Margin = new Thickness(0, 12, 0, 2) });
            foreach (var u in urls)
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
                var copy = Ui.Ghost("Copy", (_, _) => Ui.Copy(u));
                DockPanel.SetDock(copy, Dock.Right);
                row.Children.Add(copy);
                row.Children.Add(new TextBox { Text = u, Style = Ui.Style("Selectable"), FontFamily = new FontFamily("Consolas"), VerticalAlignment = VerticalAlignment.Center });
                panel.Children.Add(row);
            }
        }
        Address("AT HOME, ON YOUR OWN NETWORK", home);
        Address("ANYWHERE, WITH TAILSCALE ON", anywhere);
        if (home.Count + anywhere.Count == 0) panel.Children.Add(Ui.Muted("The addresses show here once Jellyfin and Tailscale are set up.", 10));

        string name = r.Answer?.ServerName is { Length: > 0 } n ? n : "your Jellyfin server";
        var steps = new[]
        {
            "Phone or tablet: install Tailscale from the app store and sign in with the same account as this PC (needed away from home), then install the Jellyfin app and add the server with an address above.",
            "Fire TV, Android TV, Google TV: install the Jellyfin app; at home it finds the server by itself.",
            $"A TV without the Jellyfin app: look for \"{name}\" in its media or DLNA sources (at home only).",
            "Before using it away from home, make sure Jellyfin's admin password is your own (Jellyfin: Dashboard > Users). HashBoard never handles it.",
        };
        for (int i = 0; i < steps.Length; i++)
            panel.Children.Add(new TextBlock { Text = $"{i + 1}.  {steps[i]}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, i == 0 ? 14 : 6, 0, 0) });

        var qrUrl = anywhere.FirstOrDefault() ?? home.FirstOrDefault();
        QrCaption = "";
        if (qrUrl == null) return panel;
        QrCaption = anywhere.Count > 0 ? "Scan with the phone's camera: the anywhere address" : "Scan with the phone's camera: the home address";
        var qr = new StackPanel { Margin = new Thickness(18, 0, 0, 0), Width = 164 };
        qr.Children.Add(new Border
        {
            Background = Brushes.White, Padding = new Thickness(7), HorizontalAlignment = HorizontalAlignment.Center,
            Child = new Image { Width = 150, Height = 150, Source = QrImage.Render(QrCode.Encode(qrUrl), 4) },
        });
        RenderOptions.SetBitmapScalingMode(((Border)qr.Children[0]).Child, BitmapScalingMode.NearestNeighbor);
        qr.Children.Add(new TextBlock { Text = QrCaption, Style = Ui.Style("MutedText"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 6, 0, 0) });
        var dock = new DockPanel();
        DockPanel.SetDock(qr, Dock.Right);
        dock.Children.Add(qr);
        dock.Children.Add(panel);
        return dock;
    }
}
