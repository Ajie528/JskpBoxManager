using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace JskpBoxManager.Core;

[ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), ClassInterface(ClassInterfaceType.None)]
class CoTaskbarList { }

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("56FDF342-FD6D-11d0-958A-006097C9A090")]
interface ITaskbarList
{
    void HrInit();
    void AddTab(IntPtr hwnd);
    void DeleteTab(IntPtr hwnd);
    void ActivateTab(IntPtr hwnd);
    void SetActiveAlt(IntPtr hwnd);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
interface IPropertyStore
{
    void GetCount(out uint c);
    void GetAt(uint i, out PropertyKey key);
    void GetValue(ref PropertyKey key, out PropVariant pv);
    void SetValue(ref PropertyKey key, ref PropVariant pv);
    void Commit();
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
struct PropertyKey { public Guid fmtid; public uint pid; }

[StructLayout(LayoutKind.Explicit, Size = 24)]
struct PropVariant
{
    [FieldOffset(0)] public ushort vt;
    [FieldOffset(8)] public IntPtr ptr;
}

public static class Win32
{
    public const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4, SW_SHOW = 5, SW_SHOWMINNOACTIVE = 7, SW_RESTORE = 9, SW_FORCEMINIMIZE = 11;
    const int GWL_EXSTYLE = -20;
    const long WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000;
    public const uint WM_CLOSE = 0x0010;
    const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20, SWP_HIDEWINDOW = 0x80;
    static readonly IntPtr HWND_MESSAGE = new(-3);

    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc lp, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool MoveWindow(IntPtr h, int x, int y, int w, int ht, bool repaint);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(int f, int dx, int dy, int d, IntPtr e);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
    [DllImport("psapi.dll")] public static extern bool EmptyWorkingSet(IntPtr process);
    [DllImport("shell32.dll")] static extern int SHGetPropertyStoreForWindow(IntPtr h, ref Guid iid, out IPropertyStore ps);
    [DllImport("kernel32.dll")] public static extern bool AttachConsole(int pid);
    [DllImport("kernel32.dll")] public static extern bool AllocConsole();
    [DllImport("kernel32.dll")] public static extern bool FreeConsole();

    static bool _cliConsoleReady;

    /// <summary>
    /// WinExe 默认没有控制台：先挂到父进程（PowerShell/cmd），失败再 AllocConsole 弹黑窗。
    /// 否则用户跑 capture/unpack 会以为「命令没启动」。
    /// </summary>
    public static void EnsureCliConsole()
    {
        if (_cliConsoleReady) return;
        try
        {
            if (System.Console.IsOutputRedirected)
            {
                // 被重定向（如「高级工具」用管道读）：重绑成 UTF-8，否则中文按 GBK 写出又按 UTF-8 读会乱码
                try
                {
                    System.Console.SetOut(new StreamWriter(System.Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
                    if (System.Console.IsErrorRedirected)
                        System.Console.SetError(new StreamWriter(System.Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
                }
                catch { }
                _cliConsoleReady = true;
                return;
            }
        }
        catch { }

        bool attached = false;
        try { attached = AttachConsole(-1); } catch { }
        if (!attached)
        {
            try { AllocConsole(); } catch { }
        }
        try
        {
            System.Console.OutputEncoding = Encoding.UTF8;
            System.Console.InputEncoding = Encoding.UTF8;
            // AllocConsole / AttachConsole 之后必须重绑，否则 WriteLine 仍打到空流
            System.Console.SetOut(new StreamWriter(System.Console.OpenStandardOutput(), Encoding.UTF8) { AutoFlush = true });
            System.Console.SetError(new StreamWriter(System.Console.OpenStandardError(), Encoding.UTF8) { AutoFlush = true });
        }
        catch { }
        _cliConsoleReady = true;
    }

    [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)] static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetClipboardData(uint format, IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalUnlock(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalFree(IntPtr h);

    const uint CF_UNICODETEXT = 13;
    const uint GMEM_MOVEABLE = 0x0002;

    /// <summary>
    /// 原生剪贴板写入，绕开 WPF/OLE。输入法或剪贴板工具常占住剪贴板导致 CLIPBRD_E_CANT_OPEN，
    /// 这里对 OpenClipboard 重试多次。成功返回 true。
    /// </summary>
    public static bool SetClipboardText(string text)
    {
        text ??= "";
        bool opened = false;
        for (int i = 0; i < 30; i++)
        {
            if (OpenClipboard(IntPtr.Zero)) { opened = true; break; }
            Thread.Sleep(60);
        }
        if (!opened) return false;
        try
        {
            EmptyClipboard();
            var bytes = Encoding.Unicode.GetBytes(text + "\0");
            IntPtr hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes.Length);
            if (hMem == IntPtr.Zero) return false;
            IntPtr dst = GlobalLock(hMem);
            if (dst == IntPtr.Zero) { GlobalFree(hMem); return false; }
            try { Marshal.Copy(bytes, 0, dst, bytes.Length); }
            finally { GlobalUnlock(hMem); }
            if (SetClipboardData(CF_UNICODETEXT, hMem) == IntPtr.Zero)
            {
                GlobalFree(hMem); // 失败时所有权仍在我们手里
                return false;
            }
            return true; // 成功后 hMem 所有权转给系统，不要释放
        }
        finally { CloseClipboard(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    public static string Title(IntPtr h)
    {
        var sb = new StringBuilder(512);
        GetWindowText(h, sb, 512);
        return sb.ToString();
    }

    public static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetClassName(h, sb, 256);
        return sb.ToString();
    }

    public static int PidOf(IntPtr h)
    {
        GetWindowThreadProcessId(h, out var pid);
        return (int)pid;
    }

    public static List<IntPtr> TopWindows()
    {
        var list = new List<IntPtr>();
        EnumWindows((h, _) => { list.Add(h); return true; }, IntPtr.Zero);
        return list;
    }

    static ITaskbarList _tb;
    static ITaskbarList Tb
    {
        get
        {
            if (_tb == null)
            {
                _tb = (ITaskbarList)new CoTaskbarList();
                _tb.HrInit();
            }
            return _tb;
        }
    }

    static long ExStyle(IntPtr h) => GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
    static void SetExStyle(IntPtr h, long v) => SetWindowLongPtr(h, GWL_EXSTYLE, new IntPtr(v));

    public static void RemoveTaskbarTab(IntPtr h)
    {
        if (h == IntPtr.Zero) return;
        try { Tb.DeleteTab(h); } catch { }
    }

    public static void RestoreTopLevel(IntPtr h)
    {
        if (h == IntPtr.Zero) return;
        try { SetParent(h, IntPtr.Zero); } catch { }
    }

    public static void SetAppUserModelId(IntPtr h, string id)
    {
        if (h == IntPtr.Zero || string.IsNullOrEmpty(id)) return;
        try
        {
            var iid = new Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");
            if (SHGetPropertyStoreForWindow(h, ref iid, out var store) != 0) return;
            var pv = new PropVariant { vt = 31, ptr = Marshal.StringToCoTaskMemUni(id) };
            var key = new PropertyKey { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };
            store.SetValue(ref key, ref pv);
            store.Commit();
            Marshal.FreeCoTaskMem(pv.ptr);
        }
        catch { }
    }

    /// <summary>Chrome 假最小化会把窗停在 x≈-32000，任务栏点了也看不见。拖回虚拟桌面。</summary>
    public static bool RescueIfOffscreen(IntPtr h)
    {
        if (h == IntPtr.Zero) return false;
        try { if (IsIconic(h)) return false; } catch { }
        if (!GetWindowRect(h, out var r)) return false;
        int w = r.Right - r.Left, ht = r.Bottom - r.Top;
        if (w < 80 || ht < 80) return false;
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
        if (vw <= 0 || vh <= 0) { vx = 0; vy = 0; vw = GetSystemMetrics(0); vh = GetSystemMetrics(1); }
        bool fakeMin = r.Left <= -10000 || r.Top <= -10000;
        bool noOverlap = r.Right <= vx || r.Bottom <= vy || r.Left >= vx + vw || r.Top >= vy + vh;
        if (!fakeMin && !noOverlap) return false;
        if (w > vw - 16) w = vw - 16;
        if (ht > vh - 48) ht = vh - 48;
        MoveWindow(h, vx + 8, vy + 8, w, ht, true);
        ShowWindow(h, SW_SHOWNOACTIVATE);
        return true;
    }

    /// <summary>游戏窗独立出现在任务栏。最小化保持不动；被藏进消息窗时恢复成最小化按钮。</summary>
    public static bool EnsureGameTaskbarButton(IntPtr h, string appId)
    {
        if (h == IntPtr.Zero) return false;
        SetAppUserModelId(h, appId);
        try
        {
            bool swallowed = GetParent(h) == HWND_MESSAGE;
            bool hidden = !IsWindowVisible(h) && !IsIconic(h);
            if (swallowed || hidden)
            {
                if (swallowed) SetParent(h, IntPtr.Zero);
                long v = ExStyle(h), nv = (v | WS_EX_APPWINDOW) & ~WS_EX_TOOLWINDOW;
                if (nv != v) SetExStyle(h, nv);
                ShowWindow(h, SW_SHOWMINNOACTIVE);
                try { Tb.AddTab(h); } catch { }
                return true;
            }
        }
        catch { }
        if (IsIconic(h))
        {
            try
            {
                long v = ExStyle(h), nv = (v | WS_EX_APPWINDOW) & ~WS_EX_TOOLWINDOW;
                if (nv != v) SetExStyle(h, nv);
            }
            catch { }
            return false;
        }
        try { RescueIfOffscreen(h); } catch { }
        try { if (GetParent(h) != IntPtr.Zero) SetParent(h, IntPtr.Zero); } catch { }
        bool changed = false;
        try
        {
            long v = ExStyle(h), nv = (v | WS_EX_APPWINDOW) & ~WS_EX_TOOLWINDOW;
            if (nv != v)
            {
                SetExStyle(h, nv);
                changed = true;
                SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                try { Tb.AddTab(h); } catch { }
            }
        }
        catch { }
        return changed;
    }

    public static void ForceHideBrowserChrome(IntPtr h)
    {
        if (h == IntPtr.Zero) return;
        RemoveTaskbarTab(h);
        try { SetParent(h, HWND_MESSAGE); } catch { }
        ForceHide(h);
    }

    public static void ForceHide(IntPtr h)
    {
        if (h == IntPtr.Zero) return;
        try
        {
            ShowWindow(h, SW_FORCEMINIMIZE);
            SetExStyle(h, (ExStyle(h) | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW);
            SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_HIDEWINDOW);
        }
        catch { }
        ShowWindow(h, SW_HIDE);
        ShowWindowAsync(h, SW_HIDE);
        SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_HIDEWINDOW);
        RemoveTaskbarTab(h);
    }

    /// <summary>让窗口出现在任务栏并还原显示（扫码页用）。</summary>
    public static void ShowAsAppWindow(IntPtr h)
    {
        if (h == IntPtr.Zero) return;
        RestoreTopLevel(h);
        try { SetExStyle(h, (ExStyle(h) | WS_EX_APPWINDOW) & ~WS_EX_TOOLWINDOW); } catch { }
        ShowWindow(h, SW_RESTORE);
        ShowWindowAsync(h, SW_SHOW);
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint attach, uint attachTo, bool fAttach);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);

    const int SW_RESTORE_ = 9;
    static readonly IntPtr HWND_TOPMOST2 = new(-1);
    static readonly IntPtr HWND_NOTOPMOST2 = new(-2);

    /// <summary>
    /// 把窗口**可靠地**拉到前台并激活。
    ///
    /// <para>
    /// 单纯调 <c>SetForegroundWindow</c> 经常无效，有两个独立原因：
    /// </para>
    ///
    /// <para>
    /// <b>前台锁</b>：只有当前持有前台的进程才能移交前台，否则请求被静默丢弃
    /// （只闪一下任务栏图标）。
    /// <b>对方置顶</b>：如果遮挡者是 <c>WS_EX_TOPMOST</c> 窗口（Cursor 就是这样），
    /// 那么无论激活是否成功，我们的窗口都会画在它下面——必须自己也置顶才行，
    /// 这一层由调用方（MainWindow）负责，这里只管激活。
    /// </para>
    ///
    /// <para>
    /// 按可靠性从高到低依次尝试：
    /// <list type="number">
    /// <item>窗口已最小化 → 先 <c>ShowWindow(SW_RESTORE)</c></item>
    /// <item><c>AttachThreadInput</c> 挂到当前前台线程，绕过前台锁后
    ///       <c>BringWindowToTop</c> + <c>SetForegroundWindow</c>，再解挂</item>
    /// <item>临时置顶（不改回，交调用方管理）跳到最前，再激活</item>
    /// <item>模拟按一下 ALT 解除前台锁，再试一次</item>
    /// </list>
    /// </para>
    /// </summary>
    public static void ActivateWindow(IntPtr h)
    {
        if (h == IntPtr.Zero || !IsWindow(h)) return;
        try
        {
            if (IsIconic(h)) ShowWindow(h, SW_RESTORE_);
            else ShowWindow(h, SW_SHOW);

            var fg = GetForegroundWindow();
            if (fg == h) return;

            // ① 挂接前台线程：最有效的一招
            uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
            uint myThread = GetWindowThreadProcessId(h, out _);
            bool attached = false;
            if (fgThread != 0 && myThread != 0 && fgThread != myThread)
                attached = AttachThreadInput(fgThread, myThread, true);
            try
            {
                BringWindowToTop(h);
                SetForegroundWindow(h);
            }
            finally
            {
                if (attached) AttachThreadInput(fgThread, myThread, false);
            }
            if (GetForegroundWindow() == h) return;

            // ② 置顶 + 激活。注意这里**不**取消置顶：
            // 若遮挡者是置顶窗口（Cursor），一取消就又会被压回去。
            // 置顶状态由调用方在失焦时统一撤销（MainWindow 的 Deactivated）。
            SetWindowPos(h, HWND_TOPMOST2, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
            BringWindowToTop(h);
            SetForegroundWindow(h);
            if (GetForegroundWindow() == h) return;

            // ③ 模拟 ALT：让系统认为用户有输入，从而解除前台锁
            const byte VK_MENU = 0x12, KEYEVENTF_KEYUP = 0x02;
            keybd_event(VK_MENU, 0, 0, IntPtr.Zero);
            keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, IntPtr.Zero);
            BringWindowToTop(h);
            SetForegroundWindow(h);
        }
        catch { }
    }

    public static void ClickScreen(int x, int y)
    {
        SetCursorPos(x, y);
        mouse_event(0x0002, 0, 0, 0, IntPtr.Zero);
        Thread.Sleep(40);
        mouse_event(0x0004, 0, 0, 0, IntPtr.Zero);
    }

    /// <summary>
    /// 后台点击：向指定窗口的**客户区坐标**投递鼠标消息，不移动真实光标、不需要窗口在前台。
    ///
    /// <para>
    /// 为什么需要它（2026-12-07）：原来的 <see cref="ClickScreen"/> 用
    /// <c>SetCursorPos</c> + <c>mouse_event</c>，是**真实鼠标事件**——
    /// 会抢走用户的鼠标、窗口被遮挡时点到别的程序上，游戏窗被 `HideBrowserKeepGame`
    /// 藏起来后更是必然落空。而「再次尝试」按钮就在那个被藏起来的微信小程序窗口里。
    /// </para>
    /// <para>
    /// Chromium 系（QQ浏览器 / WeChatAppEx）在 <c>--no-sandbox</c> 下能正常接收
    /// <c>WM_LBUTTONDOWN/UP</c>，所以直接 PostMessage 即可，不必 SetForegroundWindow。
    /// </para>
    /// </summary>
    /// <param name="h">目标窗口句柄。</param>
    /// <param name="clientX">客户区 X（不含标题栏/边框）。</param>
    /// <param name="clientY">客户区 Y。</param>
    public static bool PostClickClient(IntPtr h, int clientX, int clientY)
    {
        if (h == IntPtr.Zero || !IsWindow(h)) return false;
        // lParam: 低 16 位 X、高 16 位 Y
        IntPtr lp = (IntPtr)((clientY << 16) | (clientX & 0xFFFF));
        PostMessage(h, WM_MOUSEMOVE, IntPtr.Zero, lp);
        Thread.Sleep(30);
        PostMessage(h, WM_LBUTTONDOWN, (IntPtr)MK_LBUTTON, lp);
        Thread.Sleep(60);
        PostMessage(h, WM_LBUTTONUP, IntPtr.Zero, lp);
        return true;
    }

    /// <summary>
    /// 用 <c>PrintWindow</c> 抓取窗口画面，**不受遮挡/前台状态影响**。
    ///
    /// <para>
    /// 原来的 <c>Graphics.CopyFromScreen</c> 抓的是**屏幕上那块区域**——
    /// 窗口被别的程序挡住时抓到的是遮挡物，被 `ForceHide` 隐藏后更是抓不到内容。
    /// 实测 2026-12-07：游戏窗被藏起来后 CopyFromScreen 抓到了无关的编辑器界面。
    /// </para>
    /// <para>
    /// <c>PW_RENDERFULLCONTENT</c>(2) 是 Chromium/DWM 内容必需的 flag，
    /// 不加只能拿到白图。
    /// </para>
    /// </summary>
    /// <returns>成功返回位图，调用方负责 Dispose；失败返回 null。</returns>
    public static Bitmap GrabWindow(IntPtr h)
    {
        if (h == IntPtr.Zero || !IsWindow(h)) return null;
        if (!GetWindowRect(h, out var r)) return null;
        int w = r.Right - r.Left, ht = r.Bottom - r.Top;
        if (w <= 0 || ht <= 0 || w > 8192 || ht > 8192) return null;
        try
        {
            var bmp = new Bitmap(w, ht, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                var hdc = g.GetHdc();
                bool ok;
                try { ok = PrintWindow(h, hdc, PW_RENDERFULLCONTENT); }
                finally { g.ReleaseHdc(hdc); }
                if (!ok) { bmp.Dispose(); return null; }
            }
            return bmp;
        }
        catch { return null; }
    }

    const uint PW_RENDERFULLCONTENT = 2;
    const uint WM_MOUSEMOVE = 0x0200;
    const uint WM_LBUTTONDOWN = 0x0201;
    const uint WM_LBUTTONUP = 0x0202;
    const int MK_LBUTTON = 0x0001;

    public static bool ClickWindowRatio(IntPtr h, double rx, double ry)
    {
        if (h == IntPtr.Zero || !GetWindowRect(h, out var r)) return false;
        int x = (int)(r.Left + (r.Right - r.Left) * rx);
        int y = (int)(r.Top + (r.Bottom - r.Top) * ry);
        SetForegroundWindow(h);
        Thread.Sleep(200);
        ClickScreen(x, y);
        return true;
    }

    public static void PressEnter()
    {
        keybd_event(0x0D, 0, 0, IntPtr.Zero);
        Thread.Sleep(30);
        keybd_event(0x0D, 0, 2, IntPtr.Zero);
    }
}
