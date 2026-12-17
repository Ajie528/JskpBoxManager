using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using JskpBoxManager.Core;
using Microsoft.Win32;

namespace JskpBoxManager.UI;

public partial class MainWindow : Window
{
    readonly ObservableCollection<BoxRow> _rows = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    int _autoFitRuns;
    bool _refreshing;
    bool _sbieRefreshing;
    int _busy;
    string _detailBox;
    Action _bannerAction;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"{AppInfo.ProductName} {AppInfo.VersionLabel}";
        FitToScreen();
        TxtVersion.Text = AppInfo.VersionLabel;
        Grid.ItemsSource = _rows;
        ChkGlobalKeep.IsChecked = Keepalive.Load().Enabled;
        SyncProtocolUi();
        SyncNotifyUi();
        LoadTrimConfig();
        // 1.5.63 起不再启动「主动探测」后台线程（AutoAuthKey 实测无寿命上限，探测纯烧额度）
        _timer.Tick += async (_, _) => { await RefreshAsync(); RefreshSbieStatus(); MaybeAutoTrim(); MaybeCheckNotify(); KeepAboveTopmost(); };
        Loaded += async (_, _) =>
        {
            AutoFitColumnWidths();
            await StartupAsync();
        };
        Closed += (_, _) => { try { ProtocolServer.StopCurrent(); } catch { } };

        // 窗口被挡住有两个独立原因，必须同时处理：
        //
        // ① Windows 前台锁：非前台进程的 SetForegroundWindow 会被静默丢弃，
        //    表现是「点了只闪一下任务栏图标」。→ 见 Win32.ActivateWindow。
        //
        // ② 对方是置顶窗口（WS_EX_TOPMOST）。Cursor 主窗口就带着这个标志，
        //    只要它置顶，无论怎么激活，我们的窗口都会画在它**下面**。
        //    这时唯一有效的办法是让我们自己也置顶——两个置顶窗口之间按激活顺序排前后，
        //    于是「谁在用谁就在最上面」。
        //
        // 所以策略是：窗口**获得焦点时置顶**，失去焦点时立即取消置顶。
        // 既保证点它一定看得见，又不会长期赖在所有窗口之上。
        Activated += (_, _) => { _lastActivate = DateTime.Now; BecomeTopmost(true); };
        Deactivated += (_, _) => { BecomeTopmost(false); };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) { BecomeTopmost(false); return; }
            RevealToFront();
        };

        UpdateDetail(true);
    }

    DateTime _lastActivate = DateTime.MinValue;

    /// <summary>
    /// 窗口在前台时，确保它真的画在所有窗口之上。
    ///
    /// Cursor 主窗口带 <c>WS_EX_TOPMOST</c>（置顶）。用户点我们的窗口，
    /// 激活虽然成功了，但只要我们自己不置顶，画面仍然被 Cursor 盖住——
    /// 看起来就是「点了没反应、还是被 Cursor 挡着」。
    ///
    /// 这里每 5 秒跟着刷新定时器检查一次：只要本窗口仍是前台/活动状态，
    /// 就补上置顶。切走后由 <c>Deactivated</c> 立刻撤销，不会长期赖在最上面。
    /// </summary>
    void KeepAboveTopmost()
    {
        try
        {
            if (!IsActive || WindowState == WindowState.Minimized) return;
            if (!Topmost) Topmost = true;
        }
        catch { }
    }

    /// <summary>切换本窗口的置顶状态（用于盖过同样置顶的 Cursor 等窗口）。</summary>
    void BecomeTopmost(bool on)
    {
        try
        {
            if (Topmost == on) return;
            Topmost = on;
        }
        catch { }
    }

    /// <summary>把本窗口可靠地拉到前台（见 Win32.ActivateWindow 的说明）。</summary>
    void RevealToFront()
    {
        try
        {
            var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (h == IntPtr.Zero) return;
            // 先置顶再激活：顺序很重要，反过来的话激活成功的瞬间
            // 窗口仍会被置顶的 Cursor 压住，看起来像「点了没反应」。
            BecomeTopmost(true);
            Win32.ActivateWindow(h);
            Activate();
        }
        catch { }
    }

    // ---------- 启动检查 ----------

    /// <summary>
    /// 按屏幕工作区自适应窗口大小。
    ///
    /// 原来在 XAML 里写死 1680×900：
    ///   · 在 1366×768 的笔记本上直接超出屏幕，底部按钮点不到；
    ///   · 在 2560×1440 的大屏上又只占中间一小块，表格列挤在一起。
    /// 现在取工作区的 88%（不超过 1680×900、不小于 MinWidth/MinHeight），
    /// 并居中显示。用户之后手动拖动分隔条或改窗口大小都会保留。
    /// </summary>
    void FitToScreen()
    {
        try
        {
            var wa = SystemParameters.WorkArea;
            // 88% 留出四周余量，同时不超过设计基准尺寸
            double w = Math.Min(wa.Width * 0.88, Math.Max(Width, 1580));
            double h = Math.Min(wa.Height * 0.88, Math.Max(Height, 880));
            // 不能小于 XAML 里的 MinWidth / MinHeight
            w = Math.Max(w, MinWidth);
            h = Math.Max(h, MinHeight);
            // 双屏/任务栏占位时保证不越界
            w = Math.Min(w, wa.Width);
            h = Math.Min(h, wa.Height);
            Width = w;
            Height = h;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        catch { /* 取不到屏幕信息就用 XAML 默认值 */ }
    }

    /// <summary>
    /// 列宽兜底：只在「表头被裁」时把列加宽，**永不缩窄 XAML 里设的值**。
    ///
    /// 之前（v1.5.46）这里无条件用表头宽度覆盖列宽，结果 XAML 里精心设的
    /// 「角色 132 / 攻击力 82」全被改回 96 / 66，用户看到的仍是挤在一起的窄列。
    /// 现在改成「只增不减」：量出表头需要多宽，只有比当前宽时才加。
    ///
    /// 内容靠 Wrap 换行解决，不靠撑列宽——所以这里不量内容。
    /// </summary>
    void AutoFitColumnWidths()
    {
        try
        {
            const double HeaderPadding = 26;   // Padding=12,8 两侧 + 余量

            foreach (var col in Grid.Columns)
            {
                var header = col.Header as string ?? "";
                if (header.Length == 0) continue;
                // 「提示」列是弹性填充列（用来吃掉右侧剩余宽度、避免出现无名空白带），
                // 不参与表头量宽——否则它会被撑得很大、⚠ 图标跑到最右边去。
                if (header == "提示") continue;

                double need = Math.Ceiling(MeasureText(header, bold: true) + HeaderPadding);

                if (col.Width.IsStar)
                {
                    // 弹性列：保证表头放得下即可（宽度仍按比例伸缩）
                    if (col.MinWidth < need) col.MinWidth = need;
                }
                else if (col.Width.IsAbsolute)
                {
                    // 固定列：只增不减。XAML 里设的宽度是设计值，这里只在表头放不下时才加宽。
                    if (col.ActualWidth > 0 && col.ActualWidth < need - 0.5)
                        col.Width = new DataGridLength(need);
                    else if (col.ActualWidth <= 0 && col.Width.Value < need - 0.5)
                        col.Width = new DataGridLength(need);
                }
            }
        }
        catch (Exception ex) { Log.App("自动列宽失败：" + ex.Message); }
    }

    /// <summary>用与表格相同的字体量一段文字的渲染宽度。</summary>
    double MeasureText(string text, bool bold)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var tf = new Typeface(Grid.FontFamily, FontStyles.Normal,
            bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
        var ft = new FormattedText(text, System.Globalization.CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, tf, Grid.FontSize, System.Windows.Media.Brushes.Black,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        return ft.Width;
    }

    async Task StartupAsync()
    {
        SetStatus("正在识别 Sandboxie 和 QQ 浏览器…");
        await Task.Run(EnvDetect.Reload);
        UpdateEnvText();
        _ = CheckUpdateAsync();
        if (!CheckEnvBanner()) { _timer.Start(); SetStatus("缺少必要软件，见上方提示"); return; }

        // 升级后给所有已有沙箱套上「禁用搜狗 / 微软拼音」策略（只在配置有变时写 ini）
        try
        {
            int n = await Task.Run(BoxSetup.ApplyImePolicyToAllBoxes);
            if (n > 0) SetStatus($"已为 {n} 个沙箱禁用搜狗输入法（改用微软拼音）");
        }
        catch { }

        await RefreshAsync();
        _timer.Start();
        TryStartProtocolServer();
        if (_updatedFrom != null)
        {
            SetStatus($"已从 v{_updatedFrom} 更新到 {AppInfo.VersionLabel}");
            ShowBanner($"已从 v{_updatedFrom} 更新到 {AppInfo.VersionLabel}。", "看看更新了什么", () => { HideBanner(); About_Click(null, null); });
            return;
        }

        if (!Migration.AlreadyMigrated && !Migration.HasOwnData)
        {
            var cands = await Task.Run(Migration.FindCandidates);
            if (cands.Count > 0)
            {
                SetStatus("就绪");
                ShowBanner($"发现旧版程序的数据：{cands[0].Dir}（{cands[0].Boxes} 个沙箱）。导入后旧版保存的登录可以直接用，不用重新扫码。",
                    "导入旧版数据", () => Import_Click(null, null));
                return;
            }
        }
        await CheckTasksAsync();
        SetStatus("就绪");
    }

    void UpdateEnvText()
    {
        var sb = EnvDetect.SbieOk ? $"Sandboxie {EnvDetect.SbieVersion()}" : "Sandboxie 未找到";
        var qq = EnvDetect.QqOk ? $"QQ浏览器 {EnvDetect.QqVersion()}" : "QQ浏览器 未找到";
        TxtEnv.Text = $"{sb}  ·  {qq}";
        TxtEnv.ToolTip = $"Sandboxie：{EnvDetect.SbieStart}\nQQ 浏览器：{EnvDetect.QqCoreExe()}\n沙箱目录：{EnvDetect.SandboxRoot}\n程序目录：{AppPaths.AppDir}";
        RefreshSbieStatus();
    }

    /// <summary>把 SbieSvc 当前占用画在按钮上，超阈值标红提示该重启了。</summary>
    async void RefreshSbieStatus()
    {
        // 定时器 5 秒一次、UpdateEnvText 也会调，避免上一次还没回来就又发一次
        if (_sbieRefreshing) return;
        _sbieRefreshing = true;
        try
        {
            // GetProcessesByName 要遍历进程表（实测十几毫秒），别放在 UI 线程上——
            // 这个函数每 5 秒被定时器调一次，卡一下就是肉眼可见的表格停顿。
            Sandboxie.ServiceStats st;
            try { st = await Task.Run(Sandboxie.Snapshot); }
            catch { return; }

            if (!st.Found)
            {
                BtnRestartSbie.Content = "重启 Sandboxie 服务（未运行）";
                BtnRestartSbie.Foreground = new SolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5));
                return;
            }

            bool bad = st.MemoryMb >= BoxRuntime.SbieMemoryWarnMb;
            // 正常时按钮朴素一点；超阈值才用红色，避免常驻在顶栏抢注意力
            BtnRestartSbie.Content = bad
                ? $"重启 Sandboxie 服务 ⚠ {st.MemoryMb}MB"
                : $"重启 Sandboxie 服务 · {st.MemoryMb}MB";
            BtnRestartSbie.Foreground = bad
                ? new SolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5))
                : new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            BtnRestartSbie.ToolTip =
                $"SbieSvc 当前：{st.Text}（正常 10~20MB，超过 {BoxRuntime.SbieMemoryWarnMb}MB 会拖垮沙箱启动）\n"
                + "重启可把它重置回基线，修复「启动后永远卡在游戏中心」。\n"
                + "⚠ 会杀掉所有沙箱内进程，挂机的游戏会掉线。需要管理员权限。\n"
                + "按住 Shift 点击 = 强制重启（沙箱里有进程也照停）。";
        }
        finally { _sbieRefreshing = false; }
    }

    /// <summary>
    /// 手动重启 Sandboxie 服务。这是「卡在游戏中心」最快的自救手段：
    /// 服务内存是已分配不归还的，只能靠重启进程释放（详见 Sandboxie.RestartService 的说明）。
    /// </summary>
    async void RestartSbie_Click(object sender, RoutedEventArgs e)
    {
        if (!Sandboxie.IsElevated)
        {
            ShowBanner("重启 Sandboxie 服务需要管理员权限。请关掉本程序，右键「以管理员身份运行」后再试；或者直接重启电脑。",
                "知道了", HideBanner);
            return;
        }

        bool force = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        var running = await Task.Run(() => Sandboxie.RunningBoxes());
        var st = await Task.Run(Sandboxie.Snapshot);

        var tip = $"当前 SbieSvc：{st.Text}\n";
        if (running.Count > 0)
            tip += $"\n⚠ 这些沙箱里还有进程在跑，停服务会把它们全部杀掉（挂机的游戏会掉线）：\n    {string.Join("、", running)}\n";
        tip += force
            ? "\n已按住 Shift：即使有沙箱在跑也会强制重启。确定继续？"
            : "\n确定重启 Sandboxie 服务？";

        if (MessageBox.Show(this, tip, "重启 Sandboxie 服务", MessageBoxButton.YesNo,
                running.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        var (ok, msg) = await RunBusy("正在重启 Sandboxie 服务…", () => BoxRuntime.RestartSandboxieService(force));
        RefreshSbieStatus();
        SetStatus(ok ? "Sandboxie 服务已重启：" + msg : msg);
        if (ok)
            ShowBanner("Sandboxie 服务已重置：" + msg + "。现在可以重新「启动游戏」了。", "知道了", HideBanner);
        else
            MessageBox.Show(this, msg, "重启 Sandboxie 服务失败", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    bool CheckEnvBanner()
    {
        if (!EnvDetect.SbieOk)
        {
            ShowBanner("没有找到 Sandboxie-Plus。请先安装 Sandboxie-Plus；已经装了的话，点右边手动选择它的 Start.exe。", "选择 Start.exe", () =>
            {
                var dlg = new OpenFileDialog { Title = "选择 Sandboxie-Plus 的 Start.exe", Filter = "Start.exe|Start.exe" };
                if (dlg.ShowDialog(this) != true) return;
                EnvDetect.SaveConfigValue("sbieStart", dlg.FileName);
                RecheckEnv();
            });
            return false;
        }
        if (!EnvDetect.QqOk)
        {
            ShowBanner("没有找到 QQ 浏览器。请先安装 QQ 浏览器；已经装了的话，点右边手动选择 QQBrowser.exe。", "选择 QQBrowser.exe", () =>
            {
                var dlg = new OpenFileDialog { Title = "选择 QQ 浏览器的 QQBrowser.exe", Filter = "QQBrowser.exe|QQBrowser.exe|可执行文件|*.exe" };
                if (dlg.ShowDialog(this) != true) return;
                EnvDetect.SaveConfigValue("qqExe", dlg.FileName);
                RecheckEnv();
            });
            return false;
        }
        HideBanner();
        return true;
    }

    async void RecheckEnv()
    {
        await Task.Run(EnvDetect.Reload);
        UpdateEnvText();
        if (CheckEnvBanner()) await RefreshAsync();
    }

    /// <summary>保活计划任务还指向旧版 PowerShell 或别的目录（比如程序被挪了位置）时提醒修复。</summary>
    async Task CheckTasksAsync()
    {
        var keep = Keepalive.Load();
        var boxes = _rows.Where(r => r.Summary != null && r.Summary.Login != LoginLevel.None && keep.EnabledFor(r.Box)).Select(r => r.Box).ToList();
        if (boxes.Count == 0) return;
        var wrong = await Task.Run(() => boxes.Where(b => !Keepalive.TaskPointsHere(b)).ToList());
        if (wrong.Count == 0) return;
        // 只列前 6 个，其余用「等 N 个」概括。
        // 原来把 16 个箱名全拼进去，一句就 200+ 字，横幅被撑成好几行、
        // 窄窗口下更是一两个字一行，用户根本读不完。
        var names = wrong.Count <= 6
            ? string.Join("、", wrong)
            : $"{string.Join("、", wrong.Take(6))} 等 {wrong.Count} 个";
        ShowBanner($"有 {wrong.Count} 个沙箱的保活计划任务没指向本程序（{names}），"
            + "可能是旧版留下或程序挪了位置，到点不会按新版执行。",
            "修复计划任务", async () =>
            {
                var errors = await RunBusy("正在更新计划任务…", () => Keepalive.SyncAll(wrong));
                if (errors.Count > 0) MessageBox.Show(this, string.Join("\n", errors), "部分计划任务没更新成功", MessageBoxButton.OK, MessageBoxImage.Warning);
                HideBanner();
                SetStatus("计划任务已更新");
            });
    }

    void ShowBanner(string text, string button, Action action)
    {
        BannerText.Text = text;
        BannerBtn.Content = button;
        _bannerAction = action;
        Banner.Visibility = Visibility.Visible;
    }

    void HideBanner()
    {
        Banner.Visibility = Visibility.Collapsed;
        _bannerAction = null;
    }

    void BannerBtn_Click(object sender, RoutedEventArgs e) => _bannerAction?.Invoke();

    // ---------- 列表刷新 ----------

    async Task RefreshAsync()
    {
        if (_refreshing || !EnvDetect.SbieOk) return;
        _refreshing = true;
        try
        {
            var list = await Task.Run(() =>
            {
                var boxes = Sandboxie.QueryBoxes();
                var notes = Notes.Load();
                var keep = Keepalive.Load();
                var ev = BoxSummary.LastRefreshEvents();
                var rev = BoxSummary.LastRevokeEvents();
                var chains = AuthChain.Load();
                // 首次运行：把现有证据（事件日志 / 旧版日志 / prevAt 回溯）固化成基准文件，
                // 之后即使事件日志滚掉，授权窗口也能一直算准。
                ScanBaseline.BackfillAll(boxes, chains);
                var res = boxes.Select(b => BoxSummary.Build(b, notes, keep, ev, chains, rev)).ToList();
                BoxSummary.MarkDuplicates(res);
                BoxSummary.MarkLongestChain(res);
                BoxSummary.MarkAuthRejects(res);
                return res;
            });
            var names = list.Select(s => s.Box).ToHashSet();
            foreach (var r in _rows.Where(r => !names.Contains(r.Box)).ToList()) _rows.Remove(r);
            for (int i = 0; i < list.Count; i++)
            {
                var row = _rows.FirstOrDefault(r => r.Box == list[i].Box);
                if (row == null)
                {
                    row = new BoxRow(list[i].Box);
                    _rows.Insert(Math.Min(i, _rows.Count), row);
                }
                row.Update(list[i]);
            }
            if (Grid.SelectedItems.Count == 0 && _rows.Count > 0) Grid.SelectedIndex = 0;
            UpdateDetail(false);
            // 数据到位后再量一次列宽（首次量的时候 Items 还是空的）。
            // 只在启动后的前几次刷新里做，避免内容微变导致列宽反复跳动。
            if (_autoFitRuns < 2) { _autoFitRuns++; AutoFitColumnWidths(); }
            if (Environment.GetEnvironmentVariable("JSKP_DIAG_COLS") == "1")
                SetStatus("列宽：" + string.Join("  ",
                    Grid.Columns.Where(c => c.Header is string h && h.Length > 0)
                                .Select(c => $"{c.Header}={c.ActualWidth:F0}")));
        }
        catch (Exception ex)
        {
            SetStatus("刷新失败：" + ex.Message);
        }
        finally { _refreshing = false; }
    }

    async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await Task.Run(EnvDetect.Reload);
        UpdateEnvText();
        CheckEnvBanner();
        await RefreshAsync();
        SetStatus("已刷新");
    }

    List<BoxRow> Selected => Grid.SelectedItems.Cast<BoxRow>().OrderBy(r => Sandboxie.BoxNumber(r.Box)).ToList();
    BoxRow Current => Grid.SelectedItem as BoxRow;

    void Grid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateDetail(true);

    void Grid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Current != null) Start_Click(null, null);
    }

    /// <summary>selectionChanged=true 时才重填可编辑的框（备注、保活设置），避免定时刷新冲掉正在输入的内容。</summary>
    void UpdateDetail(bool selectionChanged)
    {
        var sel = Selected;
        var cur = Current;
        bool any = sel.Count > 0;
        foreach (var b in new[] { BtnStart, BtnStop, BtnMem, BtnDeepMem, BtnKeepSave }) b.IsEnabled = any && _busy == 0;
        BtnClear.IsEnabled = BtnDelete.IsEnabled = sel.Count == 1 && _busy == 0;
        BtnNote.IsEnabled = TxtNote.IsEnabled = sel.Count == 1;
        if (!any || cur == null)
        {
            DetailTitle.Text = "请选择一个沙箱";
            DetailSub.Text = "";
            TxtCred.Text = "";
            TxtLog.Text = "";
            _detailBox = null;
            return;
        }
        var s = cur.Summary;
        if (sel.Count > 1)
        {
            DetailTitle.Text = $"已选 {sel.Count} 个沙箱";
            DetailSub.Text = string.Join("、", sel.Select(r => r.Box)) + "\n启动 / 停止 / 保活设置会对它们一起生效";
        }
        else
        {
            DetailTitle.Text = s != null && s.Note.Length > 0 ? $"{cur.Box} · {s.Note}" : cur.Box;
            DetailSub.Text = s == null ? "" : s.PhaseText;
        }
        if (selectionChanged || _detailBox != cur.Box)
        {
            _detailBox = cur.Box;
            TxtNote.Text = sel.Count == 1 ? s?.Note ?? "" : "";
            var keep = Keepalive.Load();
            var pol = keep.For(cur.Box);
            ChkKeep.IsChecked = pol.Enabled;
            ChkResidentKeep.IsChecked = pol.ResidentKeepalive;
            ChkProtocolRenew.IsChecked = pol.ProtocolRenew;
            TxtHours.Text = pol.IntervalHours.ToString();
            TxtMaxRotations.Text = pol.MaxRotationsPerDay.ToString();
            TxtForceHours.Text = pol.ForceRenewHours.ToString("0.#");
            TxtMinKeyAge.Text = pol.MinKeyAgeHours.ToString("0.#");
            SyncQuotaNow(pol);
            var hm = pol.DailyTime.Split(':');
            TxtHour.Text = hm[0];
            TxtMinute.Text = hm.Length > 1 ? hm[1] : "00";
            RadDaily.IsChecked = pol.Schedule != "interval";
            RadInterval.IsChecked = pol.Schedule == "interval";
            Sched_Changed(null, null);
        }
        TxtCred.Text = s == null ? "" : CredentialText(s);
        TxtRole.Text = s == null ? "" : RoleDetail(s);
        // 定时刷新只更新「今天换了几次」这行实时提示，不动用户正在编辑的输入框
        SyncQuotaNow();
        BtnRole.IsEnabled = sel.Count == 1 && s != null && s.InGame && _busy == 0;
        var lines = Log.Tail(AppPaths.BoxLog(cur.Box), 40);
        var text = string.Join("\n", lines.Select(l => l.Length > 20 ? l[11..] : l));
        if (TxtLog.Text != text)
        {
            TxtLog.Text = text;
            TxtLog.ScrollToEnd();
        }
    }

    static string RoleDetail(BoxSummary s)
    {
        var r = s.Role;
        if (r == null || !r.HasName)
            return s.InGame ? "正在从游戏里读取角色名和攻击力…（进入主界面后一般 1 分钟内出来）" : "还没读到。进一次游戏后自动读取。";
        var lines = new List<string> { $"{r.Name}" };
        var meta = new List<string>();
        if (r.Level.Length > 0) meta.Add($"等级 {r.Level}");
        if (r.ServerName.Length > 0) meta.Add(r.ServerName);
        if (meta.Count > 0) lines.Add(string.Join("  ·  ", meta));
        lines.Add(r.HasAttack ? $"攻击力 {r.Attack}（{r.AttackAt:MM-dd HH:mm} 读取）" : "攻击力：还没读到（进游戏后一般几十秒内出来）");
        return string.Join("\n", lines);
    }

    async void Role_Click(object sender, RoutedEventArgs e)
    {
        var cur = Current;
        if (cur == null) return;
        var msg = await RunBusy($"正在从 {cur.Box} 的游戏里读取角色和攻击力…", () =>
        {
            try { return RoleCapture.ReadOnce(cur.Box).Message; }
            catch (Exception ex) { return "读取失败：" + ex.Message; }
        });
        SetStatus($"{cur.Box}：{msg}");
    }

    static string CredentialText(BoxSummary s)
    {
        var lines = new List<string>();
        if (s.Live.Valid || s.Vault.Valid)
        {
            var best = s.Live.Valid && s.Live.WriteUtc >= s.Vault.WriteUtc ? s.Live : s.Vault;
            lines.Add($"微信身份：{best.Uin}");
            lines.Add($"最近一次免扫换新：{best.WriteLocal}（{BoxRow.Ago(best.WriteUtc)}）");
            if (s.Chain != null) lines.Add("免扫链寿命：" + s.Chain.Text);
            if (s.ScanAgeTip.Length > 0) lines.Add("扫码授权窗口：" + s.ScanAgeTip.Replace("\n", "；"));
            lines.Add(s.Vault.Valid ? $"金库备份：{s.Vault.WriteLocal}" : "金库备份：还没有（进一次游戏后自动保存）");
            if (s.Live.Valid && s.Vault.Valid && s.Live.KeyHash != s.Vault.KeyHash && s.Live.WriteUtc > s.Vault.WriteUtc)
                lines.Add("沙箱里有更新的凭证，下次停止/保活时会存进金库");
        }
        else lines.Add("还没有登录过。点「启动游戏」后用微信扫码一次，之后都免扫。");
        if (s.Login == LoginLevel.NeedScan)
            lines.Add("⚠ 服务器要求重新扫码：通常是这个微信号在别的电脑/沙箱扫码登录过（后扫码的会顶掉先登录的）。点「启动游戏」扫一次即可恢复。");
        if (s.Warning.Length > 0) lines.Add("⚠ " + s.Warning);
        if (s.LastRevoke.Length > 0) lines.Add("上次被顶/失效：" + s.LastRevoke);
        if (s.LastRefresh.Length > 0) lines.Add($"上次保活：{s.LastRefresh}");
        return string.Join("\n", lines);
    }

    // ---------- 操作 ----------

    void SetStatus(string text) => TxtStatus.Text = $"{DateTime.Now:HH:mm:ss}  {text}";
    async Task<T> RunBusy<T>(string message, Func<T> work)
    {
        _busy++;
        Busy.Visibility = Visibility.Visible;
        SetStatus(message);
        UpdateDetail(false);
        try { return await Task.Run(work); }
        finally
        {
            _busy--;
            if (_busy == 0) Busy.Visibility = Visibility.Collapsed;
            UpdateDetail(false);
            _ = RefreshAsync();
        }
    }

    async Task RunBusy(string message, Action work) => await RunBusy<int>(message, () => { work(); return 0; });

    async void Start_Click(object sender, RoutedEventArgs e)
    {
        var boxes = Selected.Select(r => r.Box).ToList();
        if (boxes.Count == 0) return;
        var dup = Selected.Where(r => r.Summary?.Warning.Length > 0).Select(r => r.Box).ToList();
        if (dup.Count > 1 && MessageBox.Show(this, $"{string.Join("、", dup)} 登录的是同一个微信号，同时打开会互相顶掉。仍然启动？",
                "同一个微信号", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        // 启动前先看 Sandboxie 服务。**这一步比什么都重要**：
        // 2026-12-08 qb12 卡在游戏中心一小时，根因就是 SbieSvc 涨到 174.8MB——
        // 运行时只建得出 network+gpu，renderer 和 ILinkServiceHost 一个都起不来。
        // 这里不自动重启（用户可能正有别的号在挂机），只给一次明确的提醒和选择。
        if (!await WarnIfSbieUnhealthyAsync()) return;

        _ = Task.Run(() =>
        {
            for (int i = 0; i < boxes.Count; i++)
            {
                // 多个沙箱同时冷启动容易触发 SBIE2112/1231，依次错开
                if (i > 0) Thread.Sleep(15000);
                LaunchProcess("launch", boxes[i]);
            }
        });
        SetStatus(boxes.Count == 1 ? $"正在启动 {boxes[0]}，几秒后会出现游戏窗口；需要扫码时会弹出二维码" : $"将依次启动 {boxes.Count} 个沙箱（每个间隔 15 秒）");
        foreach (var r in Selected) BoxStatusFile.Write(r.Box, BoxPhase.Starting, "正在启动…");
    }

    /// <summary>
    /// SbieSvc 内存超标或 RPC 堵塞时提醒一次。
    /// 「是」= 立刻重启服务（可带 force），成功后允许继续启动；「否」= 取消本次启动。
    ///
    /// <para>
    /// ★ 2026-12-17：以前只看内存。qb1 当天 SbieSvc 已回到 11MB，但 RpcSs 仍堵塞，
    /// 预检放行后三次冷启全部白屏刷 SBIE2203。现在内存和 listpids 延迟都查。
    /// </para>
    /// </summary>
    async Task<bool> WarnIfSbieUnhealthyAsync()
    {
        string probeBox = Selected.FirstOrDefault()?.Box ?? Sandboxie.QueryBoxes().FirstOrDefault() ?? "qb1";
        BoxRuntime.SbieHealthKind health;
        long mb = 0;
        long rpcMs = 0;
        try
        {
            (health, mb, rpcMs) = await Task.Run(() =>
            {
                var st = Sandboxie.Snapshot();
                long mem = st.Found ? st.MemoryMb : 0;
                long ms = Sandboxie.ProbeListPidsMs(probeBox);
                var kind = mem >= BoxRuntime.SbieMemoryWarnMb ? BoxRuntime.SbieHealthKind.MemoryHigh
                    : ms > Sandboxie.RpcSlowMs ? BoxRuntime.SbieHealthKind.RpcSlow
                    : BoxRuntime.SbieHealthKind.Ok;
                return (kind, mem, ms);
            });
        }
        catch { return true; }
        if (health == BoxRuntime.SbieHealthKind.Ok) return true;

        SetStatus("Sandboxie 异常，正在检查有哪些沙箱在跑…");
        List<string> running;
        try { running = await Task.Run(Sandboxie.RunningBoxes); }
        catch { running = new List<string>(); }
        SetStatus("就绪");

        var reason = health == BoxRuntime.SbieHealthKind.MemoryHigh
            ? $"服务内存已涨到 {mb}MB（正常 10~20MB）"
            : $"RPC 响应过慢（listpids {rpcMs}ms，正常通常 <200ms）";

        var text = $"Sandboxie 当前异常：{reason}。\n\n"
                 + "这种状态下沙箱里的浏览器/微信运行时建不出子进程，"
                 + "表现就是白屏、卡在游戏中心，并刷 SBIE2203。继续启动只会越卡越死。\n\n"
                 + (running.Count > 0
                     ? $"现在还有 {running.Count} 个沙箱在跑（{string.Join("、", running)}），重启服务会把它们全部杀掉，挂机的游戏会掉线。\n\n"
                     : "现在没有沙箱在跑，可以直接重启。\n\n")
                 + "点「是」= 立即重启 Sandboxie 服务，然后继续启动游戏。\n"
                 + "点「否」= 取消本次启动。";

        var r = MessageBox.Show(this, text, "Sandboxie 异常，建议先重启服务",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r != MessageBoxResult.Yes) return false;

        bool force = running.Count > 0;
        if (force)
        {
            var confirm = MessageBox.Show(this,
                $"将强制重启服务并杀掉这些沙箱进程：{string.Join("、", running)}。\n挂机的游戏会掉线。确定？",
                "确认强制重启", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return false;
        }

        var (ok, msg) = await RunBusy("正在重启 Sandboxie 服务…",
            () => BoxRuntime.RestartSandboxieService(force));
        SetStatus(ok ? "Sandboxie 服务已重启：" + msg : msg);
        if (!ok)
        {
            MessageBox.Show(this, msg, "重启 Sandboxie 服务失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        ShowBanner("Sandboxie 服务已重置：" + msg + "。正在继续启动…", "知道了", HideBanner);
        return true;
    }

    static void LaunchProcess(string verb, string box)
    {
        var psi = new ProcessStartInfo(AppInfo.ExePath) { UseShellExecute = false, WorkingDirectory = AppPaths.AppDir };
        psi.ArgumentList.Add(verb);
        psi.ArgumentList.Add(box);
        Process.Start(psi);
    }

    async void Stop_Click(object sender, RoutedEventArgs e)
    {
        var boxes = Selected.Select(r => r.Box).ToList();
        if (boxes.Count == 0) return;
        if (MessageBox.Show(this, $"将保存登录后关闭 {string.Join("、", boxes)} 里的所有程序（游戏会退出）。确定？", "停止沙箱",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await RunBusy($"正在停止 {string.Join("、", boxes)}…", () => { foreach (var b in boxes) BoxRuntime.StopForce(b, true); });
        SetStatus($"已停止 {string.Join("、", boxes)}");
    }

    async void Mem_Click(object sender, RoutedEventArgs e)
    {
        var boxes = Selected.Select(r => r.Box).ToList();
        var msgs = await RunBusy("正在释放浏览器内存…", () => boxes.Select(b => b + "：" + BoxRuntime.ReleaseBrowserMemory(b)).ToList());
        SetStatus(string.Join("  ", msgs));
    }

    async void DeepMem_Click(object sender, RoutedEventArgs e)
    {
        var boxes = Selected.Select(r => r.Box).ToList();
        if (boxes.Count == 0) return;
        var msgs = await RunBusy("正在深度压缩内存（含游戏）…", () => boxes.Select(b => b + "：" + BoxRuntime.DeepTrimMemory(b)).ToList());
        SetStatus(string.Join("  ", msgs));
    }

    // ---------- 自动深度压缩（仅界面开着时生效） ----------

    DateTime _lastAutoTrim = DateTime.Now;

    void LoadTrimConfig()
    {
        var c = JsonFile.ReadObject(AppPaths.TrimJson);
        ChkAutoTrim.IsChecked = JsonFile.Bool(c, "enabled") ?? false;
        TxtTrimMin.Text = (JsonFile.Int(c, "minutes") ?? 10).ToString();
    }

    void AutoTrim_Click(object sender, RoutedEventArgs e)
    {
        int m = int.TryParse(TxtTrimMin.Text.Trim(), out var v) && v >= 1 ? Math.Min(v, 240) : 10;
        TxtTrimMin.Text = m.ToString();
        JsonFile.WriteObject(AppPaths.TrimJson, new System.Text.Json.Nodes.JsonObject
        {
            ["enabled"] = ChkAutoTrim.IsChecked == true,
            ["minutes"] = m,
        });
        _lastAutoTrim = DateTime.Now;
        SetStatus(ChkAutoTrim.IsChecked == true ? $"自动压内存已开：每 {m} 分钟压一次在跑的沙箱（仅 QQ 浏览器，不含游戏）" : "自动压内存已关");
    }

    void MaybeAutoTrim()
    {
        if (ChkAutoTrim.IsChecked != true) return;
        if (!int.TryParse(TxtTrimMin.Text.Trim(), out var m) || m < 1) m = 10;
        if ((DateTime.Now - _lastAutoTrim).TotalMinutes < m) return;
        _lastAutoTrim = DateTime.Now;
        var boxes = _rows.Where(r => r.Summary != null && r.Summary.Running).Select(r => r.Box).ToList();
        if (boxes.Count == 0) return;
        _ = Task.Run(() => { foreach (var b in boxes) { try { BoxRuntime.AutoTrimMemory(b); } catch { } } });
        SetStatus($"自动压内存 {boxes.Count} 个在跑的沙箱（仅 QQ 浏览器，不含游戏，{DateTime.Now:HH:mm}）");
    }

    DateTime _lastNotifyCheck = DateTime.MinValue;

    /// <summary>
    /// 界面每 5 秒刷新一次，但过期提醒每 10 分钟才检查一次（同账号另有 RepeatHours 限流）。
    /// 保活计划任务也会调用 Notifier，两处都靠 notify-state.json 去重。
    /// </summary>
    void MaybeCheckNotify()
    {
        if ((DateTime.Now - _lastNotifyCheck).TotalMinutes < 10) return;
        var cfg = NotifyConfig.Load();
        if (!cfg.Ready) return;
        _lastNotifyCheck = DateTime.Now;
        var boxes = _rows.Select(r => r.Box).ToList();
        if (boxes.Count == 0) return;
        _ = Task.Run(() =>
        {
            var res = Notifier.Check(boxes, cfg);
            if (res.Sent > 0) Dispatcher.Invoke(() => SetStatus($"已推送 {res.Sent} 个超期未续期提醒（{cfg.Describe()}）"));
            else if (res.Failed) Dispatcher.Invoke(() => SetStatus("过期提醒推送失败：" + res.Error));
        });
    }

    void Tools_Click(object sender, RoutedEventArgs e)
    {
        var cur = Current;
        if (cur == null) { SetStatus("请先选择一个沙箱"); return; }
        var w = new ToolsWindow(cur.Box) { Owner = this };
        w.Show();
    }

    async void Clear_Click(object sender, RoutedEventArgs e)
    {
        var cur = Current;
        if (cur == null || Selected.Count != 1) return;
        var who = cur.Summary?.Note is { Length: > 0 } n ? $"{cur.Box}（{n}）" : cur.Box;
        if (MessageBox.Show(this,
                $"将删除 {who} 保存的微信登录，下次启动需要重新扫码。\n\n适用于：换一个微信号登录，或登录一直出错。\n游戏包和账号备注会保留，保活计划任务会被关掉。\n\n确定清除？",
                "清除登录", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunBusy($"正在清除 {cur.Box} 的登录…", () => BoxRuntime.ClearLogin(cur.Box));
        SetStatus($"已清除 {cur.Box} 的登录，下次启动扫码即可");
    }

    async void ScanFree_Click(object sender, RoutedEventArgs e)
    {
        var cur = Current;
        if (cur == null || Selected.Count != 1) return;
        var (ok, msg) = await RunBusy($"正在清缓存并还原 {cur.Box} 的免扫凭证…", () => BoxRuntime.ScanFreeRelogin(cur.Box));
        if (!ok) { SetStatus(msg); return; }
        BoxStatusFile.Write(cur.Box, BoxPhase.Starting, "免扫重试：正在重新进入…");
        _ = Task.Run(() => LaunchProcess("launch", cur.Box));
        SetStatus(msg + "（若仍弹扫码，说明是真被顶/过期，只能重新扫码）");
    }

    void Recover_Click(object sender, RoutedEventArgs e)
    {
        var cur = Current;
        if (cur == null || Selected.Count != 1) { SetStatus("请先选择一个沙箱"); return; }
        new RecoverWindow(cur.Box) { Owner = this }.Show();
    }

    async void ProtoRenew_Click(object sender, RoutedEventArgs e)
    {
        var cur = Current;
        if (cur == null || Selected.Count != 1) { SetStatus("请先选择一个沙箱"); return; }

        var pending = ProtocolRenew.LastAttemptAt(cur.Box);
        var (renewable, blocked) = ProtocolRenew.CheckRenewable(cur.Box);
        if (!renewable)
        {
            SetStatus(blocked.Split('\n')[0]);
            MessageBox.Show(this, blocked, "纯协议续期", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var warn = "这个操作会直接连微信服务器换新密钥：\n\n"
                 + "· 不启动浏览器，几秒完成\n"
                 + "· **服务端会立刻作废旧 key**，所以结果必须成功，否则该号要重新扫码\n"
                 + "· 已做「发送前先落盘」保护，断网也会留下标记，不会悄悄丢凭证\n";
        if (pending != null)
            warn += $"\n⚠ 上次续期（{pending:MM-dd HH:mm}）结果未知，标记还在。\n"
                  + "   如果那个号现在还能免扫，说明服务端没换掉，可以继续；\n"
                  + "   如果已经要扫码了，那把 key 多半已经作废。\n";
        warn += "\n确定对 " + cur.Box + " 执行？";

        if (MessageBox.Show(this, warn, "纯协议续期", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        var (ok, msg) = await RunBusy($"正在用协议给 {cur.Box} 续期…", () =>
        {
            var r = ProtocolRenew.Renew(cur.Box, afterRotate: () =>
            {
                // 运行中续期时，运行时可能立刻把旧 key 写回；这里立刻纠正一次再存金库
                Thread.Sleep(1500);
                ProtocolRenew.RestoreRotated(cur.Box, "after-protocol-renew");
                try { Ilink.Save(cur.Box, "protocol-renew"); } catch { }
            });
            return (r.Ok, r.Message);
        });
        await RefreshAsync();
        SetStatus(msg);
        if (ok) MessageBox.Show(this, msg, "续期成功", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    async void DeleteBox_Click(object sender, RoutedEventArgs e)
    {
        var cur = Current;
        if (cur == null || Selected.Count != 1) return;
        var who = cur.Summary?.Note is { Length: > 0 } n ? $"{cur.Box}（{n}）" : cur.Box;
        if (MessageBox.Show(this,
                $"将彻底删除沙箱 {who}：\n\n· 保存的微信登录\n· 下载的游戏包\n· 账号备注\n· 保活计划任务\n· Sandboxie 里的这个沙箱及其内容\n· 桌面快捷方式\n\n删除后无法恢复。确定删除？",
                "删除沙箱", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var gone = await RunBusy($"正在删除 {cur.Box}…", () => BoxSetup.RemoveBox(cur.Box));
        await RefreshAsync();
        SetStatus(gone
            ? $"已删除沙箱 {cur.Box}"
            : $"已清除 {cur.Box} 的数据，但 Sandboxie 配置未确认删除；如列表中仍存在，请重启 Sandboxie 服务后重试");
    }

    async void Note_Click(object sender, RoutedEventArgs e)
    {
        var cur = Current;
        if (cur == null) return;
        var note = TxtNote.Text.Trim();
        await RunBusy("正在保存备注…", () =>
        {
            Notes.Set(cur.Box, note);
            try { BoxSetup.CreateShortcut(cur.Box, note); } catch { }
        });
        SetStatus($"{cur.Box} 的备注已保存，桌面快捷方式已更新");
    }

    void TxtNote_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Note_Click(null, null);
    }

    void Sched_Changed(object sender, RoutedEventArgs e)
    {
        bool daily = RadDaily.IsChecked == true;
        TxtHours.IsEnabled = !daily;
        TxtHour.IsEnabled = TxtMinute.IsEnabled = daily;
    }

    /// <summary>详情面板里那行「这个号今天已经换了几次」的实时说明。</summary>
    void SyncQuotaNow(KeepPolicy pol = null)
    {
        if (TxtQuotaNow == null || _detailBox == null) return;
        pol ??= Keepalive.Load().For(_detailBox);
        try
        {
            int quota = pol.EffectiveMaxRotations;
            int used = CredentialProbe.RotationsToday(_detailBox);
            var age = ProtocolRenew.KeyAgeHours(_detailBox);
            var parts = new List<string>
            {
                $"今天已换 {used}/{quota} 次",
                used >= quota ? "额度用完，今天不再轮换" : $"还剩 {quota - used} 次",
            };
            if (age is double h) parts.Add($"密钥 {h:F1} 小时");
            if (pol.EffectiveMinKeyAgeHours > 0 && age is double a && a < pol.EffectiveMinKeyAgeHours)
                parts.Add($"还不到 {pol.EffectiveMinKeyAgeHours:0.#} 小时，保活会先跳过它");
            TxtQuotaNow.Text = string.Join(" · ", parts);
        }
        catch { TxtQuotaNow.Text = ""; }
    }

    async void KeepSave_Click(object sender, RoutedEventArgs e)
    {
        var boxes = Selected.Select(r => r.Box).ToList();
        if (boxes.Count == 0) return;
        if (!int.TryParse(TxtHours.Text.Trim(), out var hours) || hours < 1 || hours > 24)
        {
            MessageBox.Show(this, "间隔小时数请填 1～24。", "保活设置", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!int.TryParse(TxtHour.Text.Trim(), out var hh) || hh < 0 || hh > 23 || !int.TryParse(TxtMinute.Text.Trim(), out var mm) || mm < 0 || mm > 59)
        {
            MessageBox.Show(this, "每天的时刻请填 0～23 点、0～59 分。", "保活设置", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        // 轮换额度：0 = 用默认。上限 1～50，避免误填成 500 把授权链滚废。
        if (!int.TryParse(TxtMaxRotations.Text.Trim(), out var maxRot) || maxRot < 0 || maxRot > 50)
        {
            MessageBox.Show(this, "「每天最多换几次」请填 0～50。填 0 表示用默认 8 次。\n\n为什么要有上限：每次换 key 都是一次真实轮换，太频繁会被服务端把整条授权链判成异常。",
                "保活设置", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!double.TryParse(TxtForceHours.Text.Trim(), out var forceH) || forceH < 0 || forceH > 168)
        {
            MessageBox.Show(this, "「密钥满几小时强制续期」请填 0～168。填 0 表示用默认 20 小时。",
                "保活设置", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!double.TryParse(TxtMinKeyAge.Text.Trim(), out var minAgeH) || minAgeH < 0 || minAgeH > 168)
        {
            MessageBox.Show(this, "「密钥不到几小时就别动它」请填 0～168。填 0 表示用默认 6 小时。",
                "保活设置", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (forceH > 0 && minAgeH > 0 && minAgeH >= forceH)
        {
            MessageBox.Show(this, "「密钥不到 N 小时就别动它」必须小于「密钥满 M 小时强制续期」，否则永远都不会续。\n"
                + $"现在填的是 {minAgeH:0.#} ≥ {forceH:0.#}。",
                "保活设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        bool enabled = ChkKeep.IsChecked == true;
        bool resident = ChkResidentKeep.IsChecked == true;
        bool protoRenew = ChkProtocolRenew.IsChecked == true;
        bool daily = RadDaily.IsChecked == true;
        var errors = await RunBusy("正在保存保活设置并同步计划任务…", () =>
        {
            var cfg = Keepalive.Load();
            foreach (var b in boxes)
                cfg.Boxes[b] = new KeepPolicy
                {
                    Enabled = enabled, Schedule = daily ? "daily" : "interval",
                    IntervalHours = hours, DailyTime = $"{hh:D2}:{mm:D2}",
                    ResidentKeepalive = resident,
                    ProtocolRenew = protoRenew,
                    MaxRotationsPerDay = maxRot,
                    ForceRenewHours = Math.Round(forceH, 1),
                    MinKeyAgeHours = Math.Round(minAgeH, 1),
                };
            Keepalive.Save(cfg);
            var errs = new List<string>();
            foreach (var b in boxes)
                try { Keepalive.SyncTask(b, cfg); } catch (Exception ex) { errs.Add(b + "：" + ex.Message); }
            return errs;
        });
        if (errors.Count > 0) MessageBox.Show(this, string.Join("\n", errors), "部分计划任务没更新成功", MessageBoxButton.OK, MessageBoxImage.Warning);
        else if (!(ChkGlobalKeep.IsChecked ?? false)) SetStatus("已保存。注意：顶部「静默保活总开关」是关着的，打开后才会执行");
        else SetStatus(enabled ? $"已为 {string.Join("、", boxes)} 开启保活（{(daily ? $"每天 {hh:D2}:{mm:D2} 起错开" : $"每 {hours} 小时")}）" : $"已关闭 {string.Join("、", boxes)} 的保活");
    }

    async void GlobalKeep_Click(object sender, RoutedEventArgs e)
    {
        bool on = ChkGlobalKeep.IsChecked == true;
        var boxes = _rows.Select(r => r.Box).ToList();
        var errors = await RunBusy(on ? "正在开启静默保活…" : "正在关闭静默保活…", () =>
        {
            var cfg = Keepalive.Load();
            cfg.Enabled = on;
            Keepalive.Save(cfg);
            return Keepalive.SyncAll(boxes);
        });
        if (errors.Count > 0) MessageBox.Show(this, string.Join("\n", errors), "部分计划任务没更新成功", MessageBoxButton.OK, MessageBoxImage.Warning);
        SetStatus(on ? "静默保活已开启（各沙箱按自己的计划执行）" : "静默保活已全部关闭");
    }

    // ---------- 过期提醒 ----------

    /// <summary>右侧只显示一行摘要，详细配置在「高级工具 → 过期提醒」窗口里。</summary>
    void SyncNotifyUi()
    {
        var cfg = NotifyConfig.Load();
        if (!cfg.Ready)
        {
            TxtNotifySummary.Text = $"未配置。凭证超过 {cfg.WarnHours:0.#} 小时没续期时推送到微信。"
                + (cfg.Enabled && cfg.Token.Length == 0 ? "（已启用但没填密钥）" : "");
        }
        else
        {
            TxtNotifySummary.Text = $"已启用：{cfg.Describe()}。超过 {cfg.WarnHours:0.#} 小时推送，"
                + $"同一账号 {cfg.RepeatHours:0.#} 小时内不重复。";
        }
    }

    async void NotifyOpen_Click(object sender, RoutedEventArgs e)
    {
        var w = new NotifyWindow { Owner = this };
        w.ShowDialog();
        SyncNotifyUi();
        await RefreshAsync();
    }

    void SyncProtocolUi()
    {
        var cfg = ProtocolConfig.Load();
        ChkProtocol.IsChecked = cfg.Enabled;
        var cur = ProtocolServer.Current;
        if (cur != null && cur.Running)
            TxtProtocol.Text = cur.BaseUrl;
        else if (cfg.Enabled)
            TxtProtocol.Text = $"待启动 :{cfg.Port}";
        else
            TxtProtocol.Text = "未启用";
        TxtProtocol.ToolTip = ProtocolServer.StatusText()
            + "\n脚本取业务 token：GET " + cfg.BaseUrl + "/token?ref=qb1"
            + "\n请求头 Authorization: Bearer <令牌>（点「复制令牌」）";
    }

    void TryStartProtocolServer()
    {
        try
        {
            var cfg = ProtocolConfig.Load();
            if (!cfg.Enabled) { SyncProtocolUi(); return; }
            var srv = ProtocolServer.EnsureStarted();
            SyncProtocolUi();
            if (srv == null || !srv.Running)
                SetStatus("协议服务启用失败：" + (ProtocolServer.Current?.LastError ?? "未知错误"));
            else
                SetStatus($"协议服务已监听 {srv.BaseUrl}");
        }
        catch (Exception ex)
        {
            SyncProtocolUi();
            SetStatus("协议服务启动异常：" + ex.Message);
        }
    }

    void Protocol_Click(object sender, RoutedEventArgs e)
    {
        bool on = ChkProtocol.IsChecked == true;
        var cfg = ProtocolConfig.Load();
        cfg.Enabled = on;
        ProtocolConfig.EnsureToken(cfg);
        ProtocolConfig.Save(cfg);
        if (on) TryStartProtocolServer();
        else
        {
            ProtocolServer.StopCurrent();
            SyncProtocolUi();
            SetStatus("协议服务已关闭");
        }
    }

    void ProtocolToken_Click(object sender, RoutedEventArgs e)
    {
        var cfg = ProtocolConfig.EnsureToken(ProtocolConfig.Load());
        ProtocolConfig.Save(cfg);
        if (TrySetClipboard(cfg.Token))
            SetStatus("已复制协议令牌；脚本请设置 JSKP_PROTOCOL_TOKEN，请求头 Authorization: Bearer <令牌>");
        else
            ShowCopyableToken(cfg.Token);
    }

    /// <summary>
    /// 先走原生 Win32 剪贴板（输入法/剪贴板工具占用时更稳），失败再退回 WPF。
    /// 原因多为常驻的输入法（如搜狗）或剪贴板管理器长期占着剪贴板（CLIPBRD_E_CANT_OPEN）。
    /// </summary>
    bool TrySetClipboard(string text)
    {
        try { if (Win32.SetClipboardText(text)) return true; } catch { }
        for (int i = 0; i < 6; i++)
        {
            try { Clipboard.SetDataObject(text, false); return true; }
            catch { System.Threading.Thread.Sleep(80); }
        }
        return false;
    }

    /// <summary>复制失败时给一个只读可全选的框，方便手动复制。</summary>
    void ShowCopyableToken(string token)
    {
        var win = new Window
        {
            Title = "协议令牌（复制失败，请手动复制）",
            Owner = this,
            Width = 520,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
        };
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "剪贴板被其它程序占用，自动复制失败。请手动全选复制下面的令牌：",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
        });
        var box = new System.Windows.Controls.TextBox
        {
            Text = token, IsReadOnly = true, FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            TextWrapping = TextWrapping.Wrap, Padding = new Thickness(6),
        };
        box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        panel.Children.Add(box);
        win.Content = panel;
        win.ShowDialog();
    }

    async void NewBox_Click(object sender, RoutedEventArgs e)
    {
        var next = BoxSetup.NextBoxName(_rows.Select(r => r.Box));
        if (MessageBox.Show(this, $"将新建一个空沙箱 {next}，首次启动需要用微信扫码登录。\n\n提醒：一个微信号只登录在一个沙箱、一台电脑上，否则会互相顶掉。",
                "新建沙箱", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        var box = await RunBusy($"正在创建 {next}…", () => BoxSetup.CreateBox(_rows.Select(r => r.Box)));
        await RefreshAsync();
        var row = _rows.FirstOrDefault(r => r.Box == box);
        if (row != null) { Grid.SelectedItems.Clear(); Grid.SelectedItem = row; }
        SetStatus($"已创建 {box}，桌面已生成快捷方式 jskp-{box}；填上备注后会改成 jskp-备注");
    }

    void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        var cur = Current;
        if (cur == null) return;
        var p = AppPaths.BoxLog(cur.Box);
        if (File.Exists(p)) Process.Start(new ProcessStartInfo("notepad.exe", $"\"{p}\"") { UseShellExecute = true });
        else SetStatus("这个沙箱还没有日志");
    }

    async void Import_Click(object sender, RoutedEventArgs e)
    {
        var cands = await Task.Run(Migration.FindCandidates);
        string from = null;
        if (cands.Count > 0)
        {
            var c = cands[0];
            var r = MessageBox.Show(this,
                $"找到旧版程序目录：\n{c.Dir}\n（{c.Boxes} 个沙箱，最近修改 {c.LastWrite:yyyy-MM-dd HH:mm}）\n\n" +
                "点「是」导入这个目录；点「否」手动选择别的目录。\n\n" +
                "导入会：复制登录金库（profiles）、账号备注、保活设置；把保活计划任务改为由新版执行；重建桌面快捷方式。旧目录不会被修改。\n" +
                "导入前请先关闭旧版的「QQ多开管理」窗口，导入后不要再用旧版启动，避免两边同时操作同一个沙箱。",
                "导入旧版数据", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) return;
            if (r == MessageBoxResult.Yes) from = c.Dir;
        }
        if (from == null)
        {
            var dlg = new OpenFolderDialog { Title = "选择旧版程序目录（里面有 launch-qb-game.ps1 和 profiles 文件夹）" };
            if (dlg.ShowDialog(this) != true) return;
            from = dlg.FolderName;
            if (!Migration.IsLegacyDir(from))
            {
                MessageBox.Show(this, "这个目录里没有 launch-qb-game.ps1 和 profiles 文件夹，不是旧版程序目录。", "导入旧版数据", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }
        var progress = new Progress<string>(SetStatus);
        var msg = await RunBusy("正在导入旧版数据…", () => Migration.Import(from, progress));
        HideBanner();
        ChkGlobalKeep.IsChecked = Keepalive.Load().Enabled;
        await RefreshAsync();
        UpdateDetail(true);
        MessageBox.Show(this, msg, "导入完成", MessageBoxButton.OK, MessageBoxImage.Information);
        SetStatus("旧版数据已导入");
    }

    void Paths_Click(object sender, RoutedEventArgs e)
    {
        var w = new PathsWindow { Owner = this };
        if (w.ShowDialog() == true) RecheckEnv();
    }

    async void Diag_Click(object sender, RoutedEventArgs e)
    {
        var list = _rows.Where(r => r.Summary != null).Select(r => r.Summary).ToList();
        var zip = await RunBusy("正在导出诊断包…", () => Diagnostics.Export(list));
        SetStatus("诊断包已保存到桌面：" + Path.GetFileName(zip));
        Process.Start("explorer.exe", $"/select,\"{zip}\"");
    }

    /// <summary>采集一份「免扫状态截面」，方便横向对比哪个号先出问题。</summary>
    async void Samples_Click(object sender, RoutedEventArgs e)
    {
        var list = _rows.Where(r => r.Summary != null).Select(r => r.Summary).ToList();
        if (list.Count == 0) { SetStatus("还没有沙箱数据，等列表加载完再试"); return; }
        BoxSummary.MarkLongestChain(list);
        var cap = await RunBusy("正在采集数据样板…", () => Samples.Take(list));
        SetStatus($"数据样板已保存到 samples\\{Path.GetFileName(cap.Dir)}"
            + (cap.Findings.Count > 0 ? $"（体检发现 {cap.Findings.Count} 条，见摘要）" : ""));
        Process.Start("explorer.exe", $"/select,\"{Path.Combine(cap.Dir, "摘要.md")}\"");
    }

    void About_Click(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    // ---------- 自动更新 ----------

    UpdateInfo _update;
    string _updatedFrom;

    public void ShowUpdatedNotice(string fromVersion) => _updatedFrom = fromVersion;

    async Task CheckUpdateAsync()
    {
        try
        {
            var info = await Updater.CheckAutoAsync();
            if (info != null) ShowNewVersion(info);
        }
            catch (Exception ex) { Log.App("检查更新失败：" + ex.Message); }
    }

    public void ShowNewVersion(UpdateInfo info)
    {
        _update = info;
        BtnNewVersion.Content = $"● 有新版本 v{info.Version}";
        BtnNewVersion.Visibility = Visibility.Visible;
    }

    void NewVersion_Click(object sender, RoutedEventArgs e)
    {
        if (_update == null) return;
        new UpdateWindow(_update) { Owner = this }.ShowDialog();
    }

    /// <summary>--snapshot 参数：界面加载并刷新一轮后把窗口存成 png（写说明文档、远程排查用）。</summary>
    public async void SnapshotAfterLoad(string png)
    {
        await Task.Delay(8000);
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        var root = (FrameworkElement)Content;
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY,
            System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = File.Create(png);
        enc.Save(fs);
    }
}
