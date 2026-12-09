using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Ellipse = Microsoft.UI.Xaml.Shapes.Ellipse;
using Windows.Graphics;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace SSHDesk;

public sealed partial class MainWindow : Window
{
    private readonly ProfileStore store = new();
    private ProfileData profiles = new();
    private bool storeReady, started, shuttingDown;
    private readonly Dictionary<long, ServerState> states = [];
    private readonly Dictionary<long, RowView> rows = [];
    private readonly SemaphoreSlim dialogGate = new(1, 1);
    private readonly SemaphoreSlim sampleGate = new(4, 4);
    private DispatcherQueueTimer? timer;
    private ServerState? active;
    private string metricsScript = "";
    private bool homeRefreshing;
    private int homeDensity;

    private sealed class ServerState(ServerProfile profile)
    {
        public ServerProfile Profile = profile;
        public SshSession? Session;
        public bool Connecting, TrustBlocked, Sampling;
        public int Failures, ConnectionEpoch;
        public TaskCompletionSource<bool>? TrustPrompt;
        public DateTimeOffset NextRetry;
        public string Status = "未连接", Details = "";
        public Metrics? Reading;
        public readonly SemaphoreSlim InputGate = new(1, 1);
        public readonly object OutputSync = new();
        public readonly StringBuilder Pending = new(), History = new();
        public bool FlushScheduled;
    }
    private sealed record RowView(TextBlock Status, Ellipse Dot, TextBlock Cpu, TextBlock Memory,
        TextBlock Receive, TextBlock Transmit, TextBlock Updated, MenuFlyoutItem Connect);
    private sealed record Metrics(long Cpu, long Memory, long Receive, long Transmit, DateTimeOffset ReadAt);

    public MainWindow()
    {
        InitializeComponent();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "SSHDesk.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        try { AppWindow.Resize(new SizeInt32(1110, 760)); } catch { }
        Root.Loaded += RootLoaded;
        Root.ActualThemeChanged += (_, _) => { if (started) BuildRows(); };
        HomeScroll.SizeChanged += (_, e) =>
        {
            var width = e.NewSize.Width;
            if (width < 1) return;
            var density = width < 470 ? 2 : width < 790 ? 1 : 0;
            AddLabel.Visibility = width < 405 ? Visibility.Collapsed : Visibility.Visible;
            if (homeDensity != density)
            {
                homeDensity = density;
                if (started) BuildRows();
            }
        };
        Closed += (_, _) => {
            shuttingDown = true;
            timer?.Stop();
            foreach (var s in states.Values) ReleaseSession(s);
            try { WorkspaceWeb.Close(); } catch { }
        };
    }

    private void RootLoaded(object sender, RoutedEventArgs e)
    {
        if (started) return;
        started = true;
        if (typeof(MainWindow).Assembly.GetName().Version is { } version)
            AppVersionCaption.Text = $"V{version.Major}.{version.Minor}.{Math.Max(0,version.Build)}";
        try
        {
            profiles = store.Load();
            foreach (var p in profiles.Servers) states[p.Id] = new ServerState(p);
            storeReady = true;
        }
        catch
        {
            AddButton.IsEnabled = false;
            ShowNotice("无法解锁配置", "原加密配置已保留。本次不写回文件。请在原 Windows 用户下启动。", InfoBarSeverity.Error);
        }
        try { metricsScript = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "HomeMetrics.sh")).Trim().Replace("\r\n", "\n"); }
        catch (IOException) { ShowNotice("监控资源缺失", "终端仍可使用；请使用完整应用目录。", InfoBarSeverity.Warning); }
        ApplyTheme();
        BuildRows();
        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(4);
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Tick();
    }

    private void Tick()
    {
        if (shuttingDown) return;
        var now = DateTimeOffset.Now;
        foreach (var state in states.Values.ToArray())
        {
            if (state.Session?.IsConnected == true)
            {
                if (Home.Visibility == Visibility.Visible &&
                    (state.Reading is null || now - state.Reading.ReadAt > TimeSpan.FromSeconds(9)))
                    _ = SampleAsync(state);
                else UpdateRow(state);
            }
            else if (state.Profile.AutoConnect && !state.Profile.Paused && !state.TrustBlocked &&
                     state.Profile.Fingerprint.Length != 0 && now >= state.NextRetry)
                _ = ConnectAsync(state, false);
        }
    }

    private void ApplyTheme()
    {
        Root.RequestedTheme = profiles.Theme switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
    }

    private void ShowNotice(string title, string text, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        if (shuttingDown) return;
        Notice.Title = title;
        Notice.Message = text;
        Notice.Severity = severity;
        Notice.IsOpen = true;
    }

    private bool SaveProfiles()
    {
        if (!storeReady) return false;
        try { store.Save(profiles); return true; }
        catch
        {
            ShowNotice("配置未保存", "Windows 加密存储暂时不可写。原配置未被替换。", InfoBarSeverity.Error);
            return false;
        }
    }

    private static Style Skin(string key) => (Style)Application.Current.Resources[key];

    private static TextBlock Label(string text, double size, double opacity = 1) => new()
    {
        Text = text, FontSize = size,
        Style = Skin(opacity >= .9 ? "DeskPrimaryLabel" : opacity >= .64 ? "DeskSecondaryLabel" : "DeskQuietLabel"),
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static PathIcon ServerMark()
    {
        var g = new GeometryGroup { FillRule = FillRule.EvenOdd };
        foreach (var y in new[] { 2, 11 })
        {
            g.Children.Add(new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, y, 18, 7) });
            g.Children.Add(new RectangleGeometry { Rect = new Windows.Foundation.Rect(1.15, y + 1.15, 15.7, 4.7) });
            g.Children.Add(new RectangleGeometry { Rect = new Windows.Foundation.Rect(3, y + 3, 2, 1) });
            g.Children.Add(new RectangleGeometry { Rect = new Windows.Foundation.Rect(11, y + 3, 4, 1) });
        }
        return new PathIcon { Width = 17, Height = 18, Data = g, Opacity = .78,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    }

    private static SolidColorBrush StatusBrush(string status) => new(status switch
    {
        "已连接" => ColorHelper.FromArgb(255, 46, 160, 96),
        "连接中" => ColorHelper.FromArgb(255, 74, 143, 217),
        "核对指纹" => ColorHelper.FromArgb(255, 183, 133, 43),
        "连接失败" or "指纹不符" => ColorHelper.FromArgb(255, 214, 87, 81),
        _ => ColorHelper.FromArgb(255, 119, 131, 145)
    });

    private void BuildRows()
    {
        rows.Clear();
        ServerRows.Children.Clear();
        EmptyState.Visibility = states.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.IsEnabled = states.Count != 0 && !homeRefreshing;
        var compact = homeDensity > 0;
        var narrow = homeDensity > 1;
        foreach (var p in profiles.Servers)
        {
            var s = states[p.Id];
            var card = new Grid { ColumnSpacing = 9, RowSpacing = 8, Padding = new Thickness(12, 8, 8, 8), MinHeight = 78 };
            card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (!compact) card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(425) });
            card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (compact)
            {
                card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }

            var ident = new Grid { ColumnSpacing = 10, VerticalAlignment = VerticalAlignment.Center };
            ident.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ident.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1,GridUnitType.Star) });
            ident.Children.Add(new Border
            {
                Style = Skin("DeskGlyphTile"), Width = 37, Height = 37, Child = ServerMark(), VerticalAlignment = VerticalAlignment.Center
            });

            var identity = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var title = Label(p.Name,15);
            title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            ToolTipService.SetToolTip(title,p.Name);
            var endpoint = Label(p.Target,12,.75);
            endpoint.FontFamily = new FontFamily("Consolas");
            ToolTipService.SetToolTip(endpoint,p.Target);
            var status = Label("未连接",11,.74);
            var dot = new Ellipse { Width = 6, Height = 6, Fill = StatusBrush("未连接"), VerticalAlignment = VerticalAlignment.Center };
            var statusLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            statusLine.Children.Add(dot);
            statusLine.Children.Add(status);
            statusLine.Children.Add(Label("·",11,.55));
            statusLine.Children.Add(Label(p.AuthType == "privateKey" ? "密钥" : "密码",11,.55));
            identity.Children.Add(title); identity.Children.Add(endpoint); identity.Children.Add(statusLine);
            Grid.SetColumn(identity,1); ident.Children.Add(identity);
            card.Children.Add(ident);

            var metricGrid = new Grid { ColumnSpacing = 12, RowSpacing = 6 };
            int cols = narrow ? 2 : 4;
            for (var i = 0; i < cols; i++) metricGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1,GridUnitType.Star) });
            if (narrow)
            {
                metricGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                metricGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            var metric = new TextBlock[4];
            string[] labels = ["CPU","内存","下载","上传"];
            for (var i = 0; i < labels.Length; i++)
            {
                var col = new StackPanel { Spacing = 3 };
                var value = Label("—",14);
                value.FontFamily = new FontFamily("Consolas");
                value.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                col.Children.Add(Label(labels[i],11,.74)); col.Children.Add(value);
                metric[i] = value;
                Grid.SetColumn(col,i % cols); Grid.SetRow(col,i / cols); metricGrid.Children.Add(col);
            }

            var readings = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            readings.Children.Add(metricGrid);
            var updated = Label("",10,.53); readings.Children.Add(updated);
            var readBorder = new Border
            {
                Style = Skin("DeskRule"), Child = readings, BorderThickness = compact ? new Thickness(0,1,0,0) : new Thickness(1,0,0,0),
                Padding = compact ? new Thickness(0,7,2,0) : new Thickness(12,0,2,0)
            };
            if (compact) { Grid.SetRow(readBorder,1); Grid.SetColumnSpan(readBorder,2); }
            else Grid.SetColumn(readBorder,1);
            card.Children.Add(readBorder);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var open = new Button { Content = new FontIcon { Glyph = "", Style = Skin("DeskMonochromeIcon") },
                Style = Skin("DeskPlainButton") };
            open.Click += async (_, _) => await OpenWorkspaceAsync(s);
            AutomationProperties.SetName(open,$"打开 {p.Name} 的终端和监控");
            ToolTipService.SetToolTip(open,"打开终端和监控");
            var details = new Button { Content = new FontIcon { Glyph = "", Style = Skin("DeskMonochromeIcon") },
                Style = Skin("DeskPlainButton") };
            var flyout = new MenuFlyout();
            var connect = new MenuFlyoutItem { Text = "连接" };
            connect.Click += async (_, _) => await ToggleConnectionAsync(s);
            var edit = new MenuFlyoutItem { Text = "编辑" };
            edit.Click += async (_, _) => await EditProfileAsync(s);
            var forget = new MenuFlyoutItem { Text = "忘记主机指纹", IsEnabled = p.Fingerprint.Length != 0 };
            forget.Click += async (_, _) => await ForgetFingerprintAsync(s);
            var delete = new MenuFlyoutItem { Text = "删除" };
            delete.Click += async (_, _) => await DeleteAsync(s);
            flyout.Items.Add(connect); flyout.Items.Add(edit); flyout.Items.Add(forget); flyout.Items.Add(new MenuFlyoutSeparator()); flyout.Items.Add(delete);
            details.Flyout = flyout;
            AutomationProperties.SetName(details,$"{p.Name} 的更多选项");
            ToolTipService.SetToolTip(details,"更多操作");
            actions.Children.Add(open); actions.Children.Add(details);
            Grid.SetColumn(actions,compact ? 1 : 2); card.Children.Add(actions);
            ServerRows.Children.Add(new Border { Style = Skin("DeskRow"), Child = card });
            rows[p.Id] = new RowView(status,dot,metric[0],metric[1],metric[2],metric[3],updated,connect);
            UpdateRow(s);
        }
        UpdateHomeStatus();
    }

    private static string Percent(long n) => n < 0 ? "—" : $"{n}%";
    private static string Rate(long n) => n switch {
        < 0 => "—",
        < 1024 => $"{n} B/s",
        < 1048576 => $"{(n / 1024d):0.0} KiB/s",
        _ => $"{(n / 1048576d):0.0} MiB/s"
    };
    private void UpdateRow(ServerState s)
    {
        if (rows.TryGetValue(s.Profile.Id, out var r))
        {
            var status = s.Status == "未连接" && s.Profile.Paused ? "已暂停" : s.Status;
            r.Status.Text = status;
            ToolTipService.SetToolTip(r.Status, s.Details.Length > 0 ? s.Details : status);
            r.Dot.Fill = StatusBrush(status);
            if (s.Reading is { } m)
            {
                r.Cpu.Text = Percent(m.Cpu); r.Memory.Text = Percent(m.Memory);
                r.Receive.Text = Rate(m.Receive); r.Transmit.Text = Rate(m.Transmit);
                r.Updated.Text = (DateTimeOffset.Now - m.ReadAt > TimeSpan.FromSeconds(25) ? "上次有效采样 " : "采样 ") + m.ReadAt.ToString("HH:mm:ss");
            }
            else
            {
                r.Cpu.Text = r.Memory.Text = r.Receive.Text = r.Transmit.Text = "—";
                r.Updated.Text = s.Status == "已连接" ? "等待采样" : "";
            }
            r.Connect.Text = s.Connecting || s.Session?.IsConnected == true ? "断开并暂停自动连接" : "连接";
        }
        if (ReferenceEquals(active, s))
            WorkspaceConnectionButton.Content = s.Connecting || s.Session?.IsConnected == true ? "断开" : "连接";
    }
    private void UpdateHomeStatus()
    {
        var count = states.Count;
        var connected = states.Values.Count(s => s.Session?.IsConnected == true);
        HomeCaption.Text = count == 0 ? "0 台服务器" : $"{count} 台服务器  ·  {connected} 台已连接";
        HomeStatus.Text = count == 0 ? "本机加密保存配置" : homeRefreshing ? "正在刷新监控…" : "只自动连接已信任且未暂停的服务器";
    }

    private static Metrics? ParseMetrics(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            var fields = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 5 || fields[0] != "SSH_METRICS") continue;
            var n = new long[4];
            var valid = true;
            for (int i = 0; i < 4; i++)
            {
                if (fields[i + 1] == "-") n[i] = -1;
                else if (!long.TryParse(fields[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out n[i]) || n[i] < 0 ||
                    (i < 2 && n[i] > 100)) { valid = false; break; }
            }
            if (valid && n.Any(v => v >= 0)) return new(n[0],n[1],n[2],n[3],DateTimeOffset.Now);
        }
        return null;
    }

    private async Task SampleAsync(ServerState s)
    {
        var transport = s.Session;
        if (s.Sampling || transport?.IsConnected != true || metricsScript.Length == 0) return;
        s.Sampling = true;
        await sampleGate.WaitAsync();
        try
        {
            if (shuttingDown || !ReferenceEquals(s.Session, transport) || !transport.IsConnected) return;
            var value = ParseMetrics(await transport.ExecAsync(metricsScript));
            if (value is not null && ReferenceEquals(s.Session, transport)) s.Reading = value;
        }
        catch { }
        finally { sampleGate.Release(); s.Sampling = false; if (!shuttingDown) UpdateRow(s); }
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        if (homeRefreshing) return;
        homeRefreshing = true;
        RefreshButton.IsEnabled = false;
        UpdateHomeStatus();
        try { await Task.WhenAll(states.Values.ToArray().Select(SampleAsync)); }
        finally
        {
            homeRefreshing = false;
            RefreshButton.IsEnabled = states.Count != 0;
            UpdateHomeStatus();
        }
    }
    private async void OnAdd(object sender, RoutedEventArgs e) => await EditProfileAsync(null);

    private async Task ConnectAsync(ServerState s, bool interactive)
    {
        if (shuttingDown || s.Connecting || s.Session?.IsConnected == true ||
            (!interactive && (s.Profile.Fingerprint.Length == 0 || s.Profile.Paused || s.TrustBlocked))) return;
        if (interactive) { s.TrustBlocked = false; s.Profile.Paused = false; SaveProfiles(); }
        // Explicit retry starts a fresh transport; automatic retry also recreates it after its own backoff.
        ReleaseSession(s);
        var p = s.Profile;
        var epoch = s.ConnectionEpoch;
        var t = new SshSession(p.Host, p.Port, p.User, p.Password,
            p.AuthType == "privateKey" ? p.PrivateKey : "",
            p.AuthType == "privateKey" ? p.Passphrase : "",
            pin => VerifyFingerprintAsync(s, epoch, pin, interactive));
        s.Session = t;
        s.Connecting = true;
        s.Status = "连接中";
        s.Details = "";
        t.Status += status => DispatcherQueue.TryEnqueue(() => OnTransportStatus(s, t, status));
        t.Output += text => CaptureOutput(s, t, text);
        UpdateRow(s);
        PostStatus(s);
        try
        {
            await t.ConnectAsync();
            if (!ReferenceEquals(s.Session,t) || shuttingDown) return;
            s.Failures = 0;
            s.NextRetry = DateTimeOffset.MinValue;
            s.Status = "已连接";
            if (ReferenceEquals(active,s) && WorkspaceReady) _ = StartShellAsync(s);
            else _ = SampleAsync(s);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(s.Session,t) || shuttingDown) return;
            if (!s.TrustBlocked) {
                s.Status = "连接失败";
                s.Details = SafeError(ex, s.Profile);
            }
            var delay = Math.Min(60, 4 * (1 << Math.Min(s.Failures++, 4)));
            s.NextRetry = DateTimeOffset.Now.AddSeconds(delay);
        }
        finally
        {
            if (ReferenceEquals(s.Session,t)) {
                s.Connecting = false;
                UpdateRow(s); UpdateHomeStatus(); PostStatus(s);
            }
        }
    }

    private void OnTransportStatus(ServerState s, SshSession t, string status)
    {
        if (shuttingDown || !ReferenceEquals(s.Session,t)) return;
        if (status == "shell-closed")
        {
            CaptureOutput(s,t,"\r\n[终端已退出；输入内容可打开新的 Shell]\r\n");
            return;
        }
        if (status == "disconnected" && !s.Connecting)
        {
            s.Status = "未连接";
            s.Details = "连接中断；已启用自动连接的服务器会自动重试。";
            s.NextRetry = DateTimeOffset.Now.AddSeconds(3);
            ReleaseSession(s);
            UpdateRow(s); UpdateHomeStatus(); PostStatus(s);
        }
    }

    private static string SafeError(Exception ex, ServerProfile p)
    {
        var error = ex.Message;
        foreach (var credential in new[] {p.Password,p.Passphrase,p.PrivateKey})
            if (!string.IsNullOrEmpty(credential)) error = error.Replace(credential,"•••",StringComparison.Ordinal);
        error = error.ReplaceLineEndings(" ").Trim();
        return error.Length > 270 ? error[..270] : error;
    }

    private void ReleaseSession(ServerState s)
    {
        var old = s.Session;
        s.ConnectionEpoch++;
        s.TrustPrompt?.TrySetResult(false);
        s.TrustPrompt = null;
        s.Session = null;
        s.Connecting = false;
        if (old is not null) _ = Task.Run(() => { try { old.Dispose(); } catch { } });
    }

    private async Task ToggleConnectionAsync(ServerState s)
    {
        if (s.Connecting || s.Session?.IsConnected == true)
        {
            s.Profile.Paused = true; SaveProfiles();
            ReleaseSession(s);
            s.Status = "未连接";
            s.Details = "";
            UpdateRow(s); UpdateHomeStatus(); PostStatus(s);
        }
        else await ConnectAsync(s, true);
    }

    private Task<bool> VerifyFingerprintAsync(ServerState s, int epoch, string fingerprint, bool interactive)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (shuttingDown || s.ConnectionEpoch != epoch || s.Profile.Paused || !states.TryGetValue(s.Profile.Id,out var current) || !ReferenceEquals(current,s)) { done.TrySetResult(false); return; }
                var p = s.Profile;
                if (p.Fingerprint.Length != 0)
                {
                    var matches = string.Equals(p.Fingerprint, fingerprint, StringComparison.Ordinal);
                    if (!matches)
                    {
                        s.TrustBlocked = true;
                        s.Status = "指纹不符"; s.Details = "已拒绝连接。请先通过其他可信渠道核对主机指纹。";
                        ShowNotice("主机指纹变化，已拒绝连接", $"{p.Name}（{p.Endpoint}）：已保存 {p.Fingerprint}；本次 {fingerprint}。核实是换钥后，可在服务器菜单忘记旧指纹。", InfoBarSeverity.Error);
                        UpdateRow(s); PostStatus(s);
                    }
                    done.TrySetResult(matches);
                    return;
                }
                if (!interactive) { done.TrySetResult(false); return; }
                s.TrustPrompt = done;
                s.Status = "核对指纹"; UpdateRow(s); PostStatus(s);
                await dialogGate.WaitAsync();
                try
                {
                    if (shuttingDown || s.ConnectionEpoch != epoch || s.Profile.Paused || !ReferenceEquals(p,s.Profile)) { done.TrySetResult(false); return; }
                    var desc = new StackPanel { Spacing = 9, MaxWidth = 510 };
                    desc.Children.Add(new TextBlock { Text = $"第一次连接 {p.Name}（{p.Endpoint}）。请向服务器管理员核对下面的完整指纹，再选择信任。", TextWrapping = TextWrapping.Wrap });
                    desc.Children.Add(new TextBlock {
                        Text = fingerprint, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    });
                    var d = NewDialog("核对服务器指纹", desc, "信任并连接", "取消");
                    var accept = await d.ShowAsync() == ContentDialogResult.Primary;
                    if (!accept || shuttingDown || s.ConnectionEpoch != epoch || s.Profile.Paused || !ReferenceEquals(p,s.Profile)) { done.TrySetResult(false); return; }
                    p.Fingerprint = fingerprint;
                    if (!SaveProfiles()) { p.Fingerprint = ""; done.TrySetResult(false); return; }
                    BuildRows();
                    done.TrySetResult(true);
                }
                finally { if (ReferenceEquals(s.TrustPrompt,done)) s.TrustPrompt = null; dialogGate.Release(); }
            }
            catch { done.TrySetResult(false); }
        })) done.TrySetResult(false);
        return done.Task;
    }

    private ContentDialog NewDialog(string title, object content, string confirm, string close) => new()
    {
        XamlRoot = Root.XamlRoot, Title = title, Content = content, PrimaryButtonText = confirm,
        CloseButtonText = close, DefaultButton = ContentDialogButton.Close
    };

    private async Task<bool> ConfirmAsync(string title, string text, string confirm)
    {
        await dialogGate.WaitAsync();
        try {
            if (shuttingDown) return false;
            return await NewDialog(title,new TextBlock { Text = text, MaxWidth = 470, TextWrapping = TextWrapping.Wrap },confirm,"取消").ShowAsync() == ContentDialogResult.Primary;
        }
        finally { dialogGate.Release(); }
    }
    private async Task ForgetFingerprintAsync(ServerState s)
    {
        if (!await ConfirmAsync("忘记已信任的指纹？","只有确认服务器重装或换钥后再继续。下次连接需要重新核对。","忘记")) return;
        var oldPin = s.Profile.Fingerprint;
        var oldPaused = s.Profile.Paused;
        s.Profile.Fingerprint = ""; s.Profile.Paused = true;
        if (!SaveProfiles()) { s.Profile.Fingerprint = oldPin; s.Profile.Paused = oldPaused; return; }
        ReleaseSession(s);
        s.TrustBlocked = false; s.Status = "未连接"; s.Details = "";
        BuildRows(); PostStatus(s);
    }
    private async Task DeleteAsync(ServerState s)
    {
        if (!await ConfirmAsync("删除服务器配置？",$"将删除 {s.Profile.Name} 的本地配置并断开会话，不会删除服务器上的文件。","删除")) return;
        var index = profiles.Servers.IndexOf(s.Profile);
        profiles.Servers.RemoveAt(index);
        if (!SaveProfiles()) { profiles.Servers.Insert(index,s.Profile); return; }
        if (ReferenceEquals(active,s)) GoHome();
        ReleaseSession(s); states.Remove(s.Profile.Id); BuildRows();
    }

    private async void OnSettings(object sender, RoutedEventArgs e)
    {
        await dialogGate.WaitAsync();
        try
        {
            if (shuttingDown) return;
            var modes = new[] { "system", "light", "dark" };
            var labels = new[] { "跟随系统", "浅色", "深色" };
            var panel = new StackPanel { Spacing = 10, MinWidth = 270, MaxWidth = 420 };
            var title = Label("外观",14);
            title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            panel.Children.Add(title);
            var choices = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
            var selection = new RadioButton[modes.Length];
            for (var i = 0; i < modes.Length; i++)
            {
                var option = new RadioButton { Content = labels[i], GroupName = "SSHDeskTheme",
                    IsChecked = string.Equals(profiles.Theme,modes[i],StringComparison.Ordinal), MinWidth = 0 };
                choices.Children.Add(option);
                selection[i] = option;
            }
            panel.Children.Add(choices);
            panel.Children.Add(new Border { Style = Skin("DeskRule"), BorderThickness = new Thickness(0,1,0,0) });
            var hintTitle = Label("自动连接",14);
            hintTitle.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            panel.Children.Add(hintTitle);
            var note = Label("只会自动连接已信任、未手动暂停的服务器。每台服务器可在编辑时单独设置。",12,.74);
            note.TextWrapping = TextWrapping.Wrap;
            note.TextTrimming = TextTrimming.None;
            panel.Children.Add(note);
            var d = NewDialog("设置",panel,"保存","取消");
            if (await d.ShowAsync() != ContentDialogResult.Primary) return;
            var previous = profiles.Theme;
            var index = Array.FindIndex(selection, o => o.IsChecked == true);
            profiles.Theme = modes[Math.Max(0,index)];
            if (SaveProfiles()) ApplyTheme(); else profiles.Theme = previous;
        }
        finally { dialogGate.Release(); }
    }

    private async Task EditProfileAsync(ServerState? old)
    {
        if (!storeReady) return;
        await dialogGate.WaitAsync();
        try
        {
            if (shuttingDown) return;
            var p = old?.Profile.Clone() ?? new ServerProfile();
            var name = new TextBox { Header = "显示名称", Text = p.Name, PlaceholderText = "例如：开发机", MaxLength = 80 };
            var host = new TextBox { Header = "地址", Text = p.Host, PlaceholderText = "域名或 IP，不含端口", MaxLength = 255 };
            var port = new TextBox { Header = "端口", Text = p.Port.ToString(CultureInfo.InvariantCulture), MaxLength = 5 };
            var user = new TextBox { Header = "用户名", Text = p.User, MaxLength = 120 };
            var auth = new ComboBox { Header = "认证方式", ItemsSource = new[] {"密码","SSH 私钥"}, SelectedIndex = p.AuthType == "privateKey" ? 1 : 0 };
            var password = new PasswordBox { Header = "密码", Password = p.Password, MaxLength = 8192 };
            var passphrase = new PasswordBox { Header = "私钥口令（如有）", Password = p.Passphrase, MaxLength = 8192 };
            var keyFile = new Button { Content = "选择私钥文件" };
            var keyLabel = Label(p.KeyLabel.Length == 0 ? "从本地文件导入" : p.KeyLabel, 12, .75);
            var privatePanel = new StackPanel { Spacing = 7 };
            privatePanel.Children.Add(keyFile); privatePanel.Children.Add(keyLabel); privatePanel.Children.Add(passphrase);
            var auto = new ToggleSwitch { Header = "已信任时自动连接", IsOn = p.AutoConnect };
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(ColorHelper.FromArgb(255,195,68,65)), Visibility = Visibility.Collapsed };
            void Error(string text) { error.Text = text; error.Visibility = Visibility.Visible; }
            void SyncAuth() {
                privatePanel.Visibility = auth.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
                password.Visibility = auth.SelectedIndex == 1 ? Visibility.Collapsed : Visibility.Visible;
            }
            SyncAuth(); auth.SelectionChanged += (_, _) => SyncAuth();
            keyFile.Click += async (_, _) => {
                try {
                    var pick = new FileOpenPicker();
                    InitializeWithWindow.Initialize(pick, WindowNative.GetWindowHandle(this));
                    pick.FileTypeFilter.Add("*");
                    var file = await pick.PickSingleFileAsync();
                    if (file is null) return;
                    await using var stream = await file.OpenStreamForReadAsync();
                    if (stream.Length > 1024 * 1024) { Error("私钥文件超过 1 MB。"); return; }
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    var key = await reader.ReadToEndAsync();
                    if (string.IsNullOrWhiteSpace(key)) { Error("文件为空。"); return; }
                    p.PrivateKey = key;
                    p.KeyLabel = file.Name;
                    keyLabel.Text = p.KeyLabel; error.Visibility = Visibility.Collapsed;
                }
                catch { Error("未能读取所选私钥文件。"); }
            };
            var endpoint = new Grid { ColumnSpacing = 7 };
            endpoint.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1,GridUnitType.Star) });
            endpoint.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
            Grid.SetColumn(port,1); endpoint.Children.Add(host); endpoint.Children.Add(port);
            var panel = new StackPanel { Spacing = 9, MinWidth = 330, MaxWidth = 490 };
            foreach (var item in new UIElement[] { name, endpoint, user, auth, password, privatePanel, auto, error }) panel.Children.Add(item);
            var scroll = new ScrollViewer { Content = panel, MaxHeight = Math.Max(290,Root.ActualHeight - 185), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var dialog = NewDialog(old is null ? "添加服务器" : "编辑服务器",scroll,"保存","取消");
            dialog.PrimaryButtonClick += (_, ev) =>
            {
                var h = host.Text.Trim().Trim('[',']');
                var u = user.Text.Trim();
                if (Uri.CheckHostName(h) == UriHostNameType.Unknown || u.Length == 0 ||
                    !int.TryParse(port.Text,NumberStyles.None,CultureInfo.InvariantCulture,out var portNo) || portNo is < 1 or > 65535)
                {
                    ev.Cancel = true; Error("请填写有效域名或 IP、1–65535 端口及用户名。"); return;
                }
                if (auth.SelectedIndex == 1 && p.PrivateKey.Length == 0) { ev.Cancel = true; Error("请选择 SSH 私钥文件。"); return; }
                if (auth.SelectedIndex == 0 && password.Password.Length == 0) { ev.Cancel = true; Error("请填写密码。"); return; }
                if (!string.Equals(p.Host,h,StringComparison.OrdinalIgnoreCase) || p.Port != portNo) p.Fingerprint = "";
                p.Host = h; p.Port = portNo; p.User = u; p.Name = string.IsNullOrWhiteSpace(name.Text) ? h : name.Text.Trim();
                p.AuthType = auth.SelectedIndex == 1 ? "privateKey" : "password";
                p.Password = p.AuthType == "password" ? password.Password : "";
                p.Passphrase = p.AuthType == "privateKey" ? passphrase.Password : "";
                if (p.AuthType == "password") { p.PrivateKey = ""; p.KeyLabel = ""; }
                if (auto.IsOn && !p.AutoConnect) p.Paused = false;
                p.AutoConnect = auto.IsOn;
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (old is null)
            {
                do { p.Id = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)) & long.MaxValue; } while (p.Id == 0 || states.ContainsKey(p.Id));
                profiles.Servers.Add(p);
                if (!SaveProfiles()) { profiles.Servers.Remove(p); return; }
                states.Add(p.Id,new ServerState(p));
            }
            else
            {
                var original = old.Profile;
                var index = profiles.Servers.IndexOf(original);
                profiles.Servers[index] = p;
                if (!SaveProfiles()) { profiles.Servers[index] = original; return; }
                var authChanged = original.Host != p.Host || original.Port != p.Port || original.User != p.User ||
                    original.Password != p.Password || original.PrivateKey != p.PrivateKey || original.Passphrase != p.Passphrase;
                old.Profile = p;
                if (authChanged) {
                    ReleaseSession(old); old.TrustBlocked = false; old.Status = "未连接"; old.Details = "";
                    old.Reading = null; old.NextRetry = DateTimeOffset.MinValue; ClearScrollback(old);
                }
            }
            BuildRows();
            Tick();
        }
        catch (Exception ex) { ShowNotice("无法编辑服务器",ex.Message,InfoBarSeverity.Error); }
        finally { dialogGate.Release(); }
    }
}
