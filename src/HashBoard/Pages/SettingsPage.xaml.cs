using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using HashBoard.Core;
using HashBoard.Services;

namespace HashBoard.Pages;

public partial class SettingsPage : UserControl, IPage
{
    string _note = "";              // a message from the last thing done here, e.g. "Saved to ..."
    string _restorePath = "";
    BackupContents? _opened;        // a restore file that has been opened and checked
    string _openedPass = "";

    public SettingsPage()
    {
        InitializeComponent();
        var s = App.Host.Settings;
        CloseToTraySwitch.IsChecked = s.CloseToTray;
        StartMinSwitch.IsChecked = s.StartMinimized;
        foreach (var box in ToolBoxes()) box.IsChecked = s.Shows((string)box.Tag);
        VersionText.Text = $"HashBoard {AppHost.Version}";
        DataBox.Text = AppPaths.DataDir;
        BackupFolderBox.Text = s.Backup.Folder;
        SecondBackupBox.Text = s.Backup.SecondFolder;
        AutoBackupSwitch.IsChecked = s.Backup.Automatic;
        IsVisibleChanged += (_, _) => { if (IsVisible) { FillModules(); FillAgent(); } };
        App.Host.Agent.Changed += RefreshAgent;
    }

    // ------------------------------------------------------------------ the built-in agent

    void FillAgent()
    {
        var cfg = App.Host.Settings.Agent;
        AgentCapBox.Text = cfg.MonthlyCapUsd.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        AgentExpiresBox.Text = cfg.KeyExpires is DateTime e ? Ui.Date(e) : "";
        Ui.FillChips(AgentModelChips, ClaudeModels.All.Select(m => (m.Name, (object?)m.Id)), cfg.Model, v =>
        {
            cfg.Model = (string)v!;
            App.Host.SaveSettings();
            RefreshAgent();
        });
        Ui.FillChips(AgentEffortChips, new[] { ("Low", (object?)"low"), ("Medium", (object?)"medium"), ("High", (object?)"high") }, cfg.Effort, v =>
        {
            cfg.Effort = (string)v!;
            App.Host.SaveSettings();
        });
        RefreshAgent();
    }

    void RefreshAgent()
    {
        var cfg = App.Host.Settings.Agent;
        var agent = App.Host.Agent;
        AgentListenText.Text = agent.AgentStatusLine();
        AgentListenText.Foreground = Ui.Res(agent.Listening ? "Accent" : "Muted");
        AgentOpenBtn.Visibility = AgentRequests.IsSessionId(agent.SessionId) ? Visibility.Visible : Visibility.Collapsed;
        AgentSwitch.IsChecked = cfg.Enabled;
        AgentStatus.Text = agent.NotReady is string why ? why : $"Ready: {ClaudeModels.Find(cfg.Model)?.Name ?? cfg.Model}, {cfg.Effort} effort.";
        AgentStatus.Foreground = Ui.Res(agent.NotReady == null ? "Accent" : "Muted");
        AgentSpend.Text = agent.SpendLine(DateTime.Now);
        AgentKeyText.Text = agent.HasKey
            ? $"A key ending in ...{cfg.KeyHint} is saved{(cfg.KeySaved is DateTime d ? $" (since {d:d MMM})" : "")}{(cfg.KeyExpires is DateTime x ? $", expiring {x:d MMM yyyy} (on the Keys screen)" : "")}. It is kept encrypted on this PC and never shown."
              + (cfg.KeyRejected ? " Claude turned it down last time: save a new one." : "")
            : "No key saved. Make one in the Anthropic console (your bluesifer42 organisation), then paste it here.";
        AgentCheckBtn.IsEnabled = AgentForgetBtn.IsEnabled = agent.HasKey;
        var m = ClaudeModels.Find(cfg.Model);
        AgentModelText.Text = m == null ? "" : $"${m.InPerM:0.00} in / ${m.OutPerM:0.00} out per million tokens: {m.Note}.";
    }

    void AgentErr(string? text)
    {
        AgentError.Text = text ?? "";
        AgentError.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void AgentOpen_Click(object sender, RoutedEventArgs e) => AgentListenText.Text = App.Host.Agent.OpenSession();

    void AgentSwitch_Click(object sender, RoutedEventArgs e)
    {
        var cfg = App.Host.Settings.Agent;
        cfg.Enabled = AgentSwitch.IsChecked == true;
        App.Host.SaveSettings();
        RefreshAgent();
    }

    void AgentKeySave_Click(object sender, RoutedEventArgs e)
    {
        var key = AgentKeyBox.Password.Trim();
        if (key.Length < 20 || key.Any(char.IsWhiteSpace)) { AgentErr("That doesn't look like an API key. Copy the whole key from the Anthropic console."); return; }
        DateTime? expires = null;
        if (AgentExpiresBox.Text.Trim().Length > 0)
        {
            if (!Ui.TryDate(AgentExpiresBox.Text, out var ex)) { AgentErr("Write the expiry date as dd/mm/yyyy, or leave it empty."); return; }
            if (ex.Date <= DateTime.Today) { AgentErr("That date has already passed."); return; }
            expires = ex.Date;
        }
        try { App.Host.Agent.SaveKey(key, expires); }
        catch (Exception ex) { AgentErr("The key couldn't be saved: " + ex.Message); return; }
        AgentKeyBox.Clear();
        AgentErr(null);
        RefreshAgent();
    }

    async void AgentKeyCheck_Click(object sender, RoutedEventArgs e)
    {
        AgentCheckBtn.IsEnabled = false;
        AgentKeyText.Text = "Asking Claude (no tokens are used)...";
        var answer = await App.Host.Agent.CheckKey();
        RefreshAgent();
        AgentKeyText.Text += " " + answer;
    }

    void AgentKeyForget_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Forget the built-in agent's API key?\n\nThe agent stops until you save a key again. The key itself is not changed at Anthropic.")) return;
        App.Host.Agent.ForgetKey();
        RefreshAgent();
    }

    void AgentCap_Click(object sender, RoutedEventArgs e)
    {
        if (!decimal.TryParse(AgentCapBox.Text.Trim().TrimStart('$'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var cap) || cap < 0 || cap > 1000)
        { AgentErr("Give the cap in dollars, from 0 to 1000 (0 stops the agent)."); return; }
        App.Host.Settings.Agent.MonthlyCapUsd = Math.Round(cap, 2);
        App.Host.SaveSettings();
        AgentErr(null);
        RefreshAgent();
    }

    public void Refresh()
    {
        if (!AutostartSwitch.IsKeyboardFocusWithin) AutostartSwitch.IsChecked = Autostart.Enabled;
        RefreshBackup();
        RefreshPhone();
        RefreshAgent();
    }

    // ------------------------------------------------------------------ phone
    string? _dnsName, _tsWhy;
    bool? _serving;
    bool _tsBusy;
    DateTime _tsCheckedAt = DateTime.MinValue;
    string _phonesSig = "";

    void RefreshPhone()
    {
        var ph = App.Host.Phone;
        var cfg = App.Host.Settings.Phone;
        var now = DateTime.Now;
        PhoneSwitch.IsChecked = cfg.Enabled;
        PhoneStatus.Text = !cfg.Enabled ? "Off. Nothing is listening."
            : ph.Running ? $"On, listening on this PC only (http://127.0.0.1:{ph.Port})." : ph.Error ?? "Starting...";
        PhoneStatus.Foreground = Ui.Res(cfg.Enabled && !ph.Running && ph.Error != null ? "Danger" : "Text");
        // Asking Tailscale runs its command line, so only now and then, and never on the screen's own thread.
        if (cfg.Enabled && !_tsBusy && now - _tsCheckedAt > TimeSpan.FromSeconds(30)) CheckTailnet();
        TailnetStatus.Text = !cfg.Enabled ? ""
            : _tsCheckedAt == DateTime.MinValue ? "Checking Tailscale..."
            : _dnsName == null ? "Not reachable from your phone: " + (_tsWhy ?? "Tailscale isn't available.")
            : _serving == true ? $"Reachable from your phone at https://{_dnsName}:{ph.Port} (your tailnet only)."
            : "Not reachable from your phone yet. Press the button below to let your tailnet reach it.";
        ServeOnBtn.Visibility = cfg.Enabled && _dnsName != null && _serving == false ? Visibility.Visible : Visibility.Collapsed;
        ServeOffBtn.Visibility = _serving == true ? Visibility.Visible : Visibility.Collapsed;
        PairBtn.Visibility = cfg.Enabled && ph.Running && _serving == true ? Visibility.Visible : Visibility.Collapsed;
        int waiting = ph.Pairing.Waiting(now);
        CancelCodesBtn.Visibility = waiting > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (waiting == 0) { PairPanel.Visibility = Visibility.Collapsed; PairText.Visibility = Visibility.Collapsed; }
        else if (PairPanel.Visibility != Visibility.Visible)
        {
            PairText.Text = $"{waiting} pairing code{(waiting == 1 ? " is" : "s are")} waiting, until {ph.Pairing.CodeExpires:HH:mm}. Each works once.";
            PairText.Visibility = Visibility.Visible;
        }

        var sig = string.Join("|", ph.Book.Phones.Select(p => p.Id + p.LastSeen?.ToString("HH:mm")));
        if (sig == _phonesSig) return;
        _phonesSig = sig;
        PhoneList.Children.Clear();
        if (ph.Book.Phones.Count == 0) PhoneList.Children.Add(Ui.Muted("None yet."));
        foreach (var p in ph.Book.Phones)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var remove = Ui.Ghost("Remove", (_, _) =>
            {
                if (Ui.Confirm($"Remove \"{p.Name}\"?\n\nIt will no longer be able to use the phone dashboard. You can pair it again later.")) App.Host.Phone.Remove(p);
            });
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = p.Name, FontWeight = FontWeights.SemiBold });
            text.Children.Add(Ui.Muted($"paired {p.Paired:d MMM yyyy}{(p.LastSeen is DateTime seen ? ", last used " + TimeText.Relative(seen, now) : "")}"));
            row.Children.Add(text);
            PhoneList.Children.Add(row);
        }
    }

    async void CheckTailnet()
    {
        _tsBusy = true;
        int port = App.Host.Phone.Port;
        var (dns, why, serving) = await Task.Run(() =>
        {
            var d = Tailscale.DnsName(out var w);
            return (d, w, d != null && Tailscale.Serving(port));
        });
        _dnsName = dns; _tsWhy = why; _serving = dns == null ? null : serving;
        _tsCheckedAt = DateTime.Now;
        _tsBusy = false;
        if (IsVisible) RefreshPhone();
    }

    void ShowPhoneError(string? text)
    {
        PhoneError.Text = text ?? "";
        PhoneError.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void Phone_Click(object sender, RoutedEventArgs e)
    {
        ShowPhoneError(null);
        App.Host.Settings.Phone.Enabled = PhoneSwitch.IsChecked == true;
        App.Host.SaveSettings();
        if (App.Host.Settings.Phone.Enabled) App.Host.Phone.Start(); else App.Host.Phone.Stop();
        _tsCheckedAt = DateTime.MinValue;
        RefreshPhone();
    }

    async void ServeOn_Click(object sender, RoutedEventArgs e)
    {
        int port = App.Host.Phone.Port;
        if (!Ui.Confirm($"Let your phone reach the phone dashboard over Tailscale?\n\nThis runs:  tailscale serve --bg --https={port} http://127.0.0.1:{port}\n\n"
            + "Only devices signed in to your own Tailscale account can reach it (this is not Funnel, so nothing on the open internet can), "
            + "and only phones you pair here can do anything with it. \"Stop tailnet access\" undoes it.")) return;
        ShowPhoneError(null);
        ServeOnBtn.IsEnabled = false;
        var (ok, message) = await Task.Run(() => Tailscale.ServeOn(port));
        ServeOnBtn.IsEnabled = true;
        Log.Write("tailscale serve on: " + (ok ? "done" : "failed: " + message));
        if (!ok) ShowPhoneError("Tailscale said no: " + message);
        _tsCheckedAt = DateTime.MinValue;
        CheckTailnet();
    }

    async void ServeOff_Click(object sender, RoutedEventArgs e)
    {
        int port = App.Host.Phone.Port;
        ShowPhoneError(null);
        ServeOffBtn.IsEnabled = false;
        var (ok, message) = await Task.Run(() => Tailscale.ServeOff(port));
        ServeOffBtn.IsEnabled = true;
        Log.Write("tailscale serve off: " + (ok ? "done" : "failed: " + message));
        if (!ok) ShowPhoneError("Tailscale said no: " + message);
        App.Host.Phone.Pairing.Cancel();
        _tsCheckedAt = DateTime.MinValue;
        CheckTailnet();
    }

    void CancelCodes_Click(object sender, RoutedEventArgs e)
    {
        App.Host.Phone.Pairing.Cancel();
        Log.Write("phone: waiting pairing codes cancelled from Settings");
        RefreshPhone();
    }

    void Pair_Click(object sender, RoutedEventArgs e)
    {
        if (_dnsName == null) return;
        var code = App.Host.Phone.Pairing.NewCode(DateTime.Now);
        var url = $"https://{_dnsName}:{App.Host.Phone.Port}/pair#{code}";
        PairQr.Source = QrImage.Render(QrCode.Encode(url));
        PairPanel.Visibility = Visibility.Visible;
        PairText.Text = $"Scan this with the phone's camera (Tailscale must be on there). The code works once, until {App.Host.Phone.Pairing.CodeExpires:HH:mm}. Or type this address on the phone: {url}";
        PairText.Visibility = Visibility.Visible;
    }

    void RefreshBackup()
    {
        var b = App.Host.Backup;
        var st = b.State;
        var lines = new List<string>();
        if (_note.Length > 0) lines.Add(_note);
        lines.Add(st.LastBackup is DateTime t
            ? $"Last saved {Ui.LongDate(t)} at {t:HH:mm} to {st.LastFile}."
            : "No backup saved yet.");
        lines.Add(b.Passphrase switch
        {
            PassphraseStatus.Set => "Passphrase: set on this PC.",
            PassphraseStatus.Unreadable => "Passphrase: the one saved on this PC can't be read (this happens after a Windows reinstall). Set it again.",
            _ => "Passphrase: not set yet.",
        });
        lines.Add(!b.Config.Automatic ? "Automatic saving is off."
            : string.IsNullOrWhiteSpace(b.Config.Folder) ? "Automatic saving waits for a folder."
            : "Automatic saving is on.");
        if (st.LastError.Length > 0) lines.Add("The last attempt failed: " + st.LastError);
        if (!string.IsNullOrWhiteSpace(b.Config.SecondFolder))
            lines.Add(st.SecondaryPending ? "Second copy: waiting. " + st.SecondaryError + " It will be tried again on the next check."
                : st.LastSecondaryFile.Length > 0 ? "Second copy: kept in " + Path.GetDirectoryName(st.LastSecondaryFile) + "."
                : "Second copy: not saved yet.");
        BackupStatus.Text = string.Join("\n", lines);
        // No usable passphrase yet: that button is the one to press, so it is the green one (and Back up now steps back).
        bool needPass = b.Passphrase != PassphraseStatus.Set;
        PassphraseBtn.Style = Ui.Style(needPass ? "BtnPrimary" : "BtnGhost");
        PassphraseBtn.Content = needPass ? "Set a passphrase" : "Change passphrase";
        BackupNowBtn.Style = Ui.Style(needPass ? "BtnGhost" : "BtnBase");     // never null: that drops the theme
    }

    void Autostart_Click(object sender, RoutedEventArgs e)
    {
        RunError.Visibility = Visibility.Collapsed;
        try { Autostart.Set(AutostartSwitch.IsChecked == true); }
        catch (Exception ex)
        {
            RunError.Text = "Couldn't change the start-up setting: " + ex.Message;
            RunError.Visibility = Visibility.Visible;
        }
        AutostartSwitch.IsChecked = Autostart.Enabled;
    }

    void Setting_Click(object sender, RoutedEventArgs e)
    {
        var s = App.Host.Settings;
        s.CloseToTray = CloseToTraySwitch.IsChecked == true;
        s.StartMinimized = StartMinSwitch.IsChecked == true;
        App.Host.SaveSettings();
    }

    IEnumerable<CheckBox> ToolBoxes() => new[] { ToolForYou, ToolProjects, ToolServices, ToolMedia, ToolJiggler, ToolScheduler, ToolKeys, ToolNotes };

    // ------------------------------------------------------------------ modules

    bool _modulesHooked;

    void FillModules()
    {
        if (!_modulesHooked) { App.Host.Modules.Changed += FillModules; _modulesHooked = true; }
        ModulesCard.Visibility = ModuleService.Catalog.Count == 0 && ModuleLoader.Problems.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ModulesPanel.Children.Clear();
        ModulesPanel.Children.Add(Ui.Muted($"Installed modules are separate builds in {ModuleLoader.Folder}, each in its own folder. They run with HashBoard's rights, so only put your own there.", 4));
        foreach (var problem in ModuleLoader.Problems)
            ModulesPanel.Children.Add(new TextBlock { Style = Ui.Style("Error"), Text = problem, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        foreach (var m in ModuleService.Catalog)
        {
            bool added = App.Host.Modules.IsAdded(m.Id);
            var box = new CheckBox { Style = Ui.Style("Switch"), Margin = new Thickness(0, 14, 0, 0), IsChecked = added, Tag = m.Id,
                Content = m.Name + (m.Private ? "  (private: never shared)" : "") };
            box.Click += Module_Click;
            ModulesPanel.Children.Add(box);
            ModulesPanel.Children.Add(Ui.Muted(m.Description, 4));
            var svcs = App.Host.Modules.ServicesOf(m.Id);
            if (added && svcs.Count > 0)
                ModulesPanel.Children.Add(Ui.Muted("Its services: " + string.Join(", ", svcs.Select(s => $"{s.Def.Name} ({ServiceRules.StateText(s.State)})")), 2));
        }
    }

    async void Module_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string id } box) return;
        var m = ModuleService.Find(id);
        if (m == null) return;
        string? error;
        if (box.IsChecked == true) error = App.Host.Modules.Add(id);
        else
        {
            var svcs = App.Host.Modules.ServicesOf(id);
            var up = svcs.Where(s => ServiceRules.IsUp(s.State)).Select(s => s.Def.Name).ToList();
            if (!Ui.Confirm($"Remove the {m.Name} module?\n\n"
                    + (up.Count > 0 ? $"Running now, and will be stopped: {string.Join(", ", up)}.\n" : "")
                    + "Its services and page are put away with their settings; adding the module again brings them back. Its own files are not touched."))
            {
                box.IsChecked = true;
                return;
            }
            box.IsEnabled = false;
            error = await App.Host.Modules.Remove(id);
        }
        ModulesError.Text = error ?? "";
        ModulesError.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        FillModules();
        (Application.Current.MainWindow as MainWindow)?.ApplyTools();
    }

    void Tool_Click(object sender, RoutedEventArgs e)
    {
        var s = App.Host.Settings;
        s.HiddenTools = ToolBoxes().Where(b => b.IsChecked != true).Select(b => (string)b.Tag).ToList();
        App.Host.SaveSettings();
        (Application.Current.MainWindow as MainWindow)?.ApplyTools();
    }

    void OpenData_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.DataDir}\"") { UseShellExecute = true }); }
        catch (Exception ex) { Log.Write("open data folder failed: " + ex.Message); }
    }

    /// <summary>
    /// Moves the data folder (for example to another drive, if you reinstall Windows often) and restarts HashBoard
    /// there. Running services keep running, and a running jiggler carries on.
    /// </summary>
    void MoveData_Click(object sender, RoutedEventArgs e)
    {
        DataError.Visibility = Visibility.Collapsed;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose an empty folder for HashBoard's data" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var target = dialog.FolderName;
        if (!Ui.Confirm($"Move HashBoard's data to:\n{target}\n\nHashBoard copies its settings, services, schedules, key dates, notes and night scripts there, "
                        + "checks the copies, then closes and opens again. Running services keep running. The old copy stays where it is until you delete it yourself."))
            return;
        try { DataLocation.MoveTo(target); }
        catch (Exception ex) when (ex is BackupException or IOException or UnauthorizedAccessException)
        {
            DataError.Text = "Couldn't move the data: " + ex.Message;
            DataError.Visibility = Visibility.Visible;
            return;
        }
        App.Host.Restart();
    }

    void Quit_Click(object sender, RoutedEventArgs e)
    {
        App.Host.RequestQuit();
    }

    // ------------------------------------------------------------------ backup

    void BackupFolder_LostFocus(object sender, RoutedEventArgs e)
    {
        var folder = BackupFolderBox.Text.Trim();
        if (folder == App.Host.Settings.Backup.Folder) return;
        App.Host.Settings.Backup.Folder = folder;
        App.Host.SaveSettings();
        RefreshBackup();
    }

    void BackupBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose where the backup is kept" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        BackupFolderBox.Text = dialog.FolderName;
        BackupFolder_LostFocus(sender, e);
    }

    void SecondBackupFolder_LostFocus(object sender, RoutedEventArgs e)
    {
        try
        {
            var second = SecondBackupBox.Text.Trim();
            var primary = BackupFolderBox.Text.Trim();
            if (second.Length > 0 && primary.Length > 0
                && string.Equals(Path.GetFullPath(second).TrimEnd('\\'), Path.GetFullPath(primary).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                ShowBackupError("The second copy needs a different folder from the first one.");
                SecondBackupBox.Text = App.Host.Settings.Backup.SecondFolder;
                return;
            }
            if (second == App.Host.Settings.Backup.SecondFolder) return;
            App.Host.Settings.Backup.SecondFolder = second;
            App.Host.SaveSettings();
            RefreshBackup();
        }
        catch (ArgumentException)
        {
            ShowBackupError("That isn't a valid folder path.");
            SecondBackupBox.Text = App.Host.Settings.Backup.SecondFolder;
        }
    }

    void SecondBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the second place to keep a copy" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        SecondBackupBox.Text = dialog.FolderName;
        SecondBackupFolder_LostFocus(sender, e);
    }

    void AutoBackup_Click(object sender, RoutedEventArgs e)
    {
        App.Host.Settings.Backup.Automatic = AutoBackupSwitch.IsChecked == true;
        App.Host.SaveSettings();
        RefreshBackup();
    }

    async void BackupNow_Click(object sender, RoutedEventArgs e)
    {
        HideBackupError();
        BackupNowBtn.IsEnabled = false;
        try
        {
            var result = await Task.Run(() => App.Host.Backup.Run(manual: true));
            _note = $"Saved to {result.File} ({result.Count} files)."
                  + (result.SecondaryFile != null ? $" Second copy saved to {result.SecondaryFile}." : "")
                  + (result.SecondaryError != null ? " " + result.SecondaryError : "");
        }
        catch (BackupException ex) { ShowBackupError(ex.Message); }
        finally { BackupNowBtn.IsEnabled = true; RefreshBackup(); }
    }

    void Passphrase_Click(object sender, RoutedEventArgs e)
    {
        HideBackupError();
        PassPanel.Visibility = Visibility.Visible;
        PassBox.Focus();
    }

    void SavePassphrase_Click(object sender, RoutedEventArgs e)
    {
        HideBackupError();
        try
        {
            var pass = PassBox.Password;
            if (pass.Length < JwickFile.MinPassphraseLength)
                throw new BackupException($"Use at least {JwickFile.MinPassphraseLength} characters.");
            if (pass != PassBox2.Password) throw new BackupException("The two passphrases don't match.");
            App.Host.Backup.SetPassphrase(pass);
            _note = "Passphrase saved on this PC.";
            ClosePassPanel();
        }
        catch (BackupException ex) { ShowBackupError(ex.Message); }
        RefreshBackup();
    }

    void CancelPassphrase_Click(object sender, RoutedEventArgs e) => ClosePassPanel();

    void ClosePassPanel()
    {
        PassBox.Clear();
        PassBox2.Clear();
        PassPanel.Visibility = Visibility.Collapsed;
    }

    void Associate_Click(object sender, RoutedEventArgs e)
    {
        HideBackupError();
        try
        {
            JwickAssociation.Register(Environment.ProcessPath ?? "");
            _note = "Double-clicking a .jwick file now opens HashBoard's restore screen.";
        }
        catch (Exception ex) { ShowBackupError("Couldn't link .jwick files: " + ex.Message); }
        RefreshBackup();
    }

    void ShowBackupError(string message)
    {
        BackupError.Text = message;
        BackupError.Visibility = Visibility.Visible;
    }

    void HideBackupError() => BackupError.Visibility = Visibility.Collapsed;

    // ------------------------------------------------------------------ restore

    void RestorePick_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a HashBoard backup",
            Filter = "HashBoard backup (*.jwick)|*.jwick|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) OfferRestore(dialog.FileName);
    }

    /// <summary>Opens the restore panel for a backup file, from the button or from double-clicking a .jwick.</summary>
    public void OfferRestore(string path)
    {
        ResetRestore();
        _restorePath = path;
        RestoreFileText.Text = path;
        RestorePanel.Visibility = Visibility.Visible;
        RestorePass.Focus();
    }

    void RestoreClose_Click(object sender, RoutedEventArgs e)
    {
        ResetRestore();
        RestorePanel.Visibility = Visibility.Collapsed;
    }

    void ResetRestore()
    {
        _opened = null;
        _openedPass = "";
        RestorePass.Clear();
        RestoreSummary.Text = "";
        RestoreGoBtn.Visibility = Visibility.Collapsed;
        RememberPass.Visibility = Visibility.Collapsed;
        RestoreError.Visibility = Visibility.Collapsed;
    }

    void RestoreCheck_Click(object sender, RoutedEventArgs e)
    {
        RestoreError.Visibility = Visibility.Collapsed;
        var pass = RestorePass.Password;
        try
        {
            _opened = BackupService.OpenFile(_restorePath, pass);
            _openedPass = pass;
            RestorePass.Clear();
            RestoreSummary.Text = Describe(_opened);
            RememberPass.Visibility = Visibility.Visible;
            RestoreGoBtn.Visibility = Visibility.Visible;
        }
        catch (BackupException ex)
        {
            _opened = null;
            RestoreGoBtn.Visibility = Visibility.Collapsed;
            RememberPass.Visibility = Visibility.Collapsed;
            ShowRestoreError(ex.Message);
        }
    }

    void RestoreGo_Click(object sender, RoutedEventArgs e)
    {
        var contents = _opened;
        if (contents is null) return;
        var host = App.Host;
        string jig = host.Jiggle.Snapshot().Running ? "\n\nThe jiggler is running and will stop, so this PC can go to sleep." : "";
        if (!Ui.Confirm("Restore from this backup?\n\nYour current settings, services, schedules, key dates and notes are replaced. "
                        + "They are copied to a before-restore folder first.\n\nHashBoard closes and opens again. Running services keep running." + jig))
            return;
        try
        {
            if (RememberPass.IsChecked == true) host.Backup.SetPassphrase(_openedPass);
            host.Backup.StageRestore(contents, _restorePath);
        }
        catch (Exception ex) when (ex is BackupException or IOException or UnauthorizedAccessException)
        {
            ShowRestoreError(ex.Message);
            return;
        }
        host.Restart();
    }

    void ShowRestoreError(string message)
    {
        RestoreError.Text = message;
        RestoreError.Visibility = Visibility.Visible;
    }

    /// <summary>What a backup holds, in plain words, before the owner confirms the restore.</summary>
    static string Describe(BackupContents c)
    {
        int Count(string name)
        {
            if (!c.Files.TryGetValue(name, out var bytes)) return 0;
            try
            {
                using var doc = JsonDocument.Parse(bytes);
                return doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.GetArrayLength() : 0;
            }
            catch (JsonException) { return 0; }
        }
        int scripts = c.Files.Keys.Count(k => k.StartsWith("night-scripts/", StringComparison.Ordinal));
        return string.Join("\n", new[]
        {
            $"Made {Ui.LongDate(c.Created.ToLocalTime())} by HashBoard {c.HashBoard}. It holds:",
            $"  settings and notes:  {(c.Files.ContainsKey("settings.json") ? "yes" : "no")}",
            $"  services:            {Count("services.json")}",
            $"  scheduled items:     {Count("schedule.json")}",
            $"  key dates:           {Count("keys.json")}",
            $"  night scripts:       {scripts}",
        });
    }
}
