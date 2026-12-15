// PicoClickFix — 去掉 PICO 全反控下对“第三方注入点击”(如 Steam Input) 的重复回放。
//
// 现象: Steam Input 注入一次点击 (dwExtraInfo=0)，PICO 的反控钩子把它放行给系统的同时
//       又转发给头显，头显再回放一次 (dwExtraInfo=0x91C0)，系统收到两次点击 → 双击。
// 做法: 低级鼠标钩子。看到第三方注入的按键 DOWN 后，时间窗内到达的同一按键、带 PICO 标记的
//       DOWN 视为重复回放并吞掉，随后对应的回放 UP 也吞掉。实体鼠标、滚轮、移动、
//       头显自己发起的点击一律不动。该逻辑与本钩子和 PICO 钩子的先后顺序无关。
//
// 编译: 运行 .\build.ps1 (使用 Windows 自带的 .NET Framework 4.x 编译器 csc.exe, 见 README)
//
// 命令行参数 (一般不需要):
//   --autostart        由计划任务启动时使用 (按设置决定是否只显示托盘图标)
//   --selftest         运行内置测试并退出 (用  .\PicoClickFix.exe --selftest | Out-Host  查看输出)
//   --selftest --no-hook  只运行逻辑测试, 跳过真实钩子测试 (CI 等无交互桌面的环境)
//   --quit             通知正在运行的实例退出
//   --make-icon <ico>  生成程序图标文件 (build.ps1 使用)
//   --snapshot <png>   截取主窗口并导出控件位置 (界面调试用)
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;

static class Native
{
    public const int WH_MOUSE_LL = 14;
    public const int HC_ACTION = 0;
    public const uint WM_QUIT = 0x0012, WM_TIMER = 0x0113, WM_APP_REHOOK = 0x8001;
    public const uint WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;
    public const uint WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205;
    public const uint WM_MBUTTONDOWN = 0x0207, WM_MBUTTONUP = 0x0208;
    public const uint WM_XBUTTONDOWN = 0x020B, WM_XBUTTONUP = 0x020C;
    public const uint LLMHF_INJECTED = 0x01;

    public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public UIntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; public uint lPrivate; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public UIntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT { public uint type; public MOUSEINPUT mi; }   // x64 下 40 字节, 与 Win32 INPUT 一致

    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc fn, IntPtr hMod, uint threadId);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] public static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint ms, IntPtr fn);
    [DllImport("user32.dll")] public static extern bool PostThreadMessage(uint tid, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint n, INPUT[] inputs, int cb);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    public static readonly IntPtr DPI_AWARENESS_CONTEXT_SYSTEM_AWARE = new IntPtr(-2);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
}

// ============================================================ 去重状态机
class Deduper
{
    public volatile bool Enabled = true;
    public ulong Marker = 0x91C0;
    public long WindowMs = 300;
    public const long UpGraceMs = 1000;        // 第三方 UP 之后最多等多久的回放 UP
    public const long PhysicalEchoMs = 600;    // 实体点击之后多久内的回放, 视为它的回放

    static readonly string[] Names = { "左键", "右键", "中键", "侧键X1", "侧键X2" };
    readonly long[] foreignDownAt = { -1, -1, -1, -1, -1 };
    readonly long[] physicalDownAt = { -1, -1, -1, -1, -1 };
    readonly bool[] foreignHeld = new bool[5];
    readonly bool[] dropNextEchoUp = new bool[5];
    readonly long[] dropUpDeadline = new long[5];

    // 统计 (仅钩子线程写入, 界面线程读取)
    public int ForeignDown, EchoDown, PhysicalDown, DroppedDown, DroppedUp;
    public int AheadEvidence, UnexplainedEcho;   // 用于推断本钩子在 PICO 钩子之前还是之后

    public void ResetPositionEvidence() { AheadEvidence = 0; UnexplainedEcho = 0; }

    static int ButtonIndex(uint msg, uint mouseData, out bool isDown)
    {
        isDown = false;
        switch (msg)
        {
            case Native.WM_LBUTTONDOWN: isDown = true; return 0;
            case Native.WM_LBUTTONUP: return 0;
            case Native.WM_RBUTTONDOWN: isDown = true; return 1;
            case Native.WM_RBUTTONUP: return 1;
            case Native.WM_MBUTTONDOWN: isDown = true; return 2;
            case Native.WM_MBUTTONUP: return 2;
            case Native.WM_XBUTTONDOWN: isDown = true; return (mouseData >> 16) == 2 ? 4 : 3;
            case Native.WM_XBUTTONUP: return (mouseData >> 16) == 2 ? 4 : 3;
        }
        return -1;
    }

    /// 返回 true 表示吞掉该事件。note 仅用于日志 (非按键事件时为 null)。
    public bool ShouldDrop(uint msg, uint mouseData, uint flags, ulong extra, long nowMs, out string note)
    {
        note = null;
        bool isDown;
        int b = ButtonIndex(msg, mouseData, out isDown);
        if (b < 0) return false;                                   // 移动/滚轮等: 不动
        string ev = Names[b] + (isDown ? "按下" : "释放");

        if ((flags & Native.LLMHF_INJECTED) == 0)                  // 实体鼠标
        {
            if (isDown) { PhysicalDown++; physicalDownAt[b] = nowMs; }
            note = ev + "  实体鼠标 → 放行";
            return false;
        }

        if (extra != Marker)                                       // 第三方注入 (Steam Input 等)
        {
            if (isDown) { ForeignDown++; foreignDownAt[b] = nowMs; foreignHeld[b] = true; dropNextEchoUp[b] = false; }
            else
            {
                foreignHeld[b] = false;
                if (dropNextEchoUp[b]) dropUpDeadline[b] = nowMs + UpGraceMs;
            }
            note = string.Format("{0}  第三方注入(extra=0x{1:X}) → 放行", ev, extra);
            return false;
        }

        // PICO 回放
        if (isDown)
        {
            EchoDown++;
            long since = foreignDownAt[b] < 0 ? -1 : nowMs - foreignDownAt[b];
            if (since >= 0 && since <= WindowMs)
            {
                foreignDownAt[b] = -1;
                if (!Enabled) { note = string.Format("{0}  PICO回放, 距第三方按下 {1}ms → 去重已停用, 放行", ev, since); return false; }
                dropNextEchoUp[b] = true;
                dropUpDeadline[b] = foreignHeld[b] ? long.MaxValue : nowMs + UpGraceMs;
                DroppedDown++;
                note = string.Format("{0}  PICO回放, 距第三方按下 {1}ms → 去除重复", ev, since);
                return true;
            }
            long sincePhys = physicalDownAt[b] < 0 ? -1 : nowMs - physicalDownAt[b];
            if (sincePhys >= 0 && sincePhys <= PhysicalEchoMs)
            {
                physicalDownAt[b] = -1;
                AheadEvidence++;
                note = string.Format("{0}  PICO回放(对应 {1}ms 前的实体点击, 说明本钩子先于 PICO 钩子) → 放行", ev, sincePhys);
                return false;
            }
            UnexplainedEcho++;
            note = ev + "  PICO回放(未看到对应的实体/第三方按下) → 放行";
            return false;
        }
        if (dropNextEchoUp[b])
        {
            dropNextEchoUp[b] = false;
            if (nowMs <= dropUpDeadline[b]) { DroppedUp++; note = ev + "  PICO回放(与已去除的按下配对) → 去除重复"; return true; }
            note = ev + "  PICO回放(超过等待时间) → 放行";
            return false;
        }
        note = ev + "  PICO回放 → 放行";
        return false;
    }
}

// ============================================================ 钩子线程
class HookEngine
{
    public readonly Deduper D = new Deduper();
    public readonly ConcurrentQueue<string> Events = new ConcurrentQueue<string>();
    public int RehookMinutes = 10;
    public volatile bool Installed;
    public DateTime InstalledAt;
    public int InstallCount;
    public string LastError = "";
    public long CallbackCount;

    readonly Native.LowLevelMouseProc proc;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly ManualResetEvent started = new ManualResetEvent(false);
    Thread thread;
    uint tid;
    IntPtr hook = IntPtr.Zero;
    public string LogPath;

    public HookEngine() { proc = Callback; }

    public void Start()
    {
        thread = new Thread(Run);
        thread.IsBackground = true;
        thread.Name = "MouseHook";
        thread.Start();
        started.WaitOne(3000);
    }

    public void Stop()
    {
        if (tid != 0) Native.PostThreadMessage(tid, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        if (thread != null) thread.Join(2000);
    }

    public void RequestRehook() { if (tid != 0) Native.PostThreadMessage(tid, Native.WM_APP_REHOOK, IntPtr.Zero, IntPtr.Zero); }

    /// 详细日志: 每一次钩子回调 (移动/按键/滚轮…) 的完整信息都写入界面列表与日志文件。
    /// 关闭时 (默认) 两处都只记录启动、设置变更、钩子重装与汇总。
    public volatile bool VerboseLog;

    static string Stamp() { return DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture); }

    /// detail=true 的记录只在详细日志开启时记录 (界面与文件同时)
    public void Post(string s, bool detail = false)
    {
        if (detail && !VerboseLog) return;
        string line = Stamp() + "  " + s;
        Events.Enqueue(line);
        if (LogPath != null) { logQ.Enqueue(line); EnsureLogWriter(); }
    }

    /// 同步写入日志文件 (用于退出时, 确保写完)
    public void LogSync(string s)
    {
        if (LogPath == null) return;
        logQ.Enqueue(Stamp() + "  " + s);
        FlushLog();
    }

    public string Summary()
    {
        return string.Format("累计: 回调 {0}, 第三方注入按下 {1}, PICO 回放按下 {2}, 实体按下 {3}, 已去除重复 按下 {4}/释放 {5}",
                             Interlocked.Read(ref CallbackCount), D.ForeignDown, D.EchoDown, D.PhysicalDown, D.DroppedDown, D.DroppedUp);
    }

    // ---- 日志文件: 后台线程每 300ms 批量写一次, 钩子回调里不做任何文件操作
    public const long LogMaxBytes = 10L * 1024 * 1024;   // 超过后轮换为 .old.log, 最多占用约 20 MB
    readonly ConcurrentQueue<string> logQ = new ConcurrentQueue<string>();
    readonly object logLock = new object();
    int logWriterStarted;

    void EnsureLogWriter()
    {
        if (Interlocked.Exchange(ref logWriterStarted, 1) != 0) return;
        var t = new Thread(() => { while (true) { Thread.Sleep(300); FlushLog(); } });
        t.IsBackground = true; t.Name = "LogWriter"; t.Start();
    }

    public void FlushLog()
    {
        if (logQ.IsEmpty || LogPath == null) return;
        lock (logLock)
        {
            try
            {
                var fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > LogMaxBytes)
                {
                    string old = Path.ChangeExtension(LogPath, ".old.log");
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(LogPath, old);
                }
                string day = DateTime.Now.ToString("yyyy-MM-dd ", CultureInfo.InvariantCulture);
                using (var w = new StreamWriter(LogPath, true, new UTF8Encoding(false)))
                {
                    string line;
                    while (logQ.TryDequeue(out line)) { w.Write(day); w.WriteLine(line); }
                }
            }
            catch { }
        }
    }

    static string MsgName(uint msg, uint mouseData)
    {
        switch (msg)
        {
            case 0x0200: return "移动";
            case Native.WM_LBUTTONDOWN: return "左键按下";
            case Native.WM_LBUTTONUP: return "左键释放";
            case Native.WM_RBUTTONDOWN: return "右键按下";
            case Native.WM_RBUTTONUP: return "右键释放";
            case Native.WM_MBUTTONDOWN: return "中键按下";
            case Native.WM_MBUTTONUP: return "中键释放";
            case Native.WM_XBUTTONDOWN: return "侧键X" + (mouseData >> 16) + "按下";
            case Native.WM_XBUTTONUP: return "侧键X" + (mouseData >> 16) + "释放";
            case 0x020A: return string.Format("滚轮 {0:+0;-0}", (short)(mouseData >> 16));
            case 0x020E: return string.Format("横向滚轮 {0:+0;-0}", (short)(mouseData >> 16));
        }
        return string.Format("消息0x{0:X4}", msg);
    }

    /// 一次回调的完整描述: 先写判定 (人看), 再写原始字段 (排查用)
    string Describe(uint msg, Native.MSLLHOOKSTRUCT s, ulong extra, bool drop, string note)
    {
        if (note == null)
        {
            string src = (s.flags & Native.LLMHF_INJECTED) == 0 ? "实体鼠标"
                       : extra == D.Marker ? "PICO回放" : string.Format("第三方注入(extra=0x{0:X})", extra);
            note = MsgName(msg, s.mouseData) + "  " + src + (drop ? " → 去除" : " → 放行");
        }
        string fl = string.Format("0x{0:X}", s.flags);
        if ((s.flags & 0x3) != 0)
            fl += (s.flags & 0x2) != 0 ? "(注入,低完整性)" : "(注入)";
        return string.Format("{0}  | msg=0x{1:X4} pt=({2},{3}) data=0x{4:X8} flags={5} time={6} extra=0x{7:X}",
                             note, msg, s.pt.x, s.pt.y, s.mouseData, fl, s.time, extra);
    }

    void Run()
    {
        tid = Native.GetCurrentThreadId();
        Install();
        started.Set();
        if (RehookMinutes > 0) Native.SetTimer(IntPtr.Zero, UIntPtr.Zero, (uint)(RehookMinutes * 60000), IntPtr.Zero);
        Native.MSG msg;
        while (Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
        {
            if ((msg.message == Native.WM_TIMER && msg.hwnd == IntPtr.Zero) || msg.message == Native.WM_APP_REHOOK)
                Install();
        }
        if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
        hook = IntPtr.Zero;
        Installed = false;
    }

    void Install()
    {
        IntPtr h = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, proc, Native.GetModuleHandle(null), 0);
        if (h == IntPtr.Zero)
        {
            LastError = "SetWindowsHookEx 失败, error=" + Marshal.GetLastWin32Error();
            Post(LastError);
            return;
        }
        if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
        hook = h;
        Installed = true;
        InstalledAt = DateTime.Now;
        InstallCount++;
        D.ResetPositionEvidence();
        Post(InstallCount == 1 ? "钩子已安装 (此刻位于钩子链最前)" : "钩子已重新安装 (此刻位于钩子链最前); " + Summary());
    }

    IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode == Native.HC_ACTION)
            {
                Interlocked.Increment(ref CallbackCount);
                var s = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                uint msg = (uint)wParam.ToInt64();
                ulong extra = s.dwExtraInfo.ToUInt64();
                string note;
                bool drop = D.ShouldDrop(msg, s.mouseData, s.flags, extra, clock.ElapsedMilliseconds, out note);
                if (VerboseLog) Post(Describe(msg, s, extra, drop, note), true);
                if (drop) return (IntPtr)1;
            }
        }
        catch { }
        return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }
}

// ============================================================ 设置
class Settings
{
    public bool StartMinimized;
    public bool Enabled = true;
    public ulong Marker = 0x91C0;
    public long WindowMs = 300;
    public bool TrayHintShown;
    public bool VerboseLog;

    public static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PicoClickFix"); } }
    static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

    public static Settings Load()
    {
        var s = new Settings();
        try
        {
            if (!File.Exists(FilePath)) return s;
            foreach (var raw in File.ReadAllLines(FilePath, Encoding.UTF8))
            {
                int i = raw.IndexOf('=');
                if (i <= 0) continue;
                string k = raw.Substring(0, i).Trim(), v = raw.Substring(i + 1).Trim();
                if (k == "StartMinimized") s.StartMinimized = v == "1";
                else if (k == "Enabled") s.Enabled = v != "0";
                else if (k == "Marker") s.Marker = Program.ParseULong(v);
                else if (k == "WindowMs") s.WindowMs = long.Parse(v);
                else if (k == "TrayHintShown") s.TrayHintShown = v == "1";
                else if (k == "VerboseLog") s.VerboseLog = v == "1";
            }
        }
        catch { }
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllLines(FilePath, new[] {
                "StartMinimized=" + (StartMinimized ? "1" : "0"),
                "Enabled=" + (Enabled ? "1" : "0"),
                "Marker=0x" + Marker.ToString("X"),
                "WindowMs=" + WindowMs,
                "TrayHintShown=" + (TrayHintShown ? "1" : "0"),
                "VerboseLog=" + (VerboseLog ? "1" : "0"),
            }, Encoding.UTF8);
        }
        catch { }
    }
}

// ============================================================ 开机启动 (计划任务, 最高权限)
static class AutoStart
{
    public const string TaskName = "PicoClickFix";

    static int RunHidden(string file, string args, out string output)
    {
        var psi = new ProcessStartInfo(file, args);
        psi.UseShellExecute = false; psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.Default;
        using (var p = Process.Start(psi))
        {
            output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return p.ExitCode;
        }
    }

    /// 0 = 未设置, 1 = 已设置且指向本程序, 2 = 已设置但指向其他路径
    public static int Query()
    {
        try
        {
            string xml;
            if (RunHidden("schtasks.exe", "/Query /TN \"" + TaskName + "\" /XML", out xml) != 0) return 0;
            return xml.IndexOf(SecurityElement.Escape(Application.ExecutablePath), StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 2;
        }
        catch { return 0; }
    }

    static string BuildXml()
    {
        string user = SecurityElement.Escape(WindowsIdentity.GetCurrent().Name);
        string exe = SecurityElement.Escape(Application.ExecutablePath);
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
"<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
"  <RegistrationInfo><Description>PicoClickFix: 去除 PICO 全反控下 Steam 手柄点击的重复回放</Description></RegistrationInfo>\r\n" +
"  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + user + "</UserId><Delay>PT5S</Delay></LogonTrigger></Triggers>\r\n" +
"  <Principals><Principal id=\"Author\"><UserId>" + user + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n" +
"  <Settings>\r\n" +
"    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
"    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
"    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
"    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
"    <Priority>4</Priority>\r\n" +
"  </Settings>\r\n" +
"  <Actions Context=\"Author\"><Exec><Command>" + exe + "</Command><Arguments>--autostart</Arguments></Exec></Actions>\r\n" +
"</Task>\r\n";
    }

    /// 创建/删除计划任务。非管理员时通过 UAC 提权运行 schtasks。返回错误信息, 成功为 null。
    public static string Set(bool enable, bool isAdmin)
    {
        string args;
        string xmlPath = null;
        if (enable)
        {
            xmlPath = Path.Combine(Path.GetTempPath(), "PicoClickFix_task.xml");
            File.WriteAllText(xmlPath, BuildXml(), Encoding.Unicode);
            args = "/Create /TN \"" + TaskName + "\" /XML \"" + xmlPath + "\" /F";
        }
        else args = "/Delete /TN \"" + TaskName + "\" /F";

        try
        {
            if (isAdmin)
            {
                string output;
                int code = RunHidden("schtasks.exe", args, out output);
                return code == 0 ? null : output.Trim();
            }
            var psi = new ProcessStartInfo("schtasks.exe", args);
            psi.UseShellExecute = true; psi.Verb = "runas"; psi.WindowStyle = ProcessWindowStyle.Hidden;
            using (var p = Process.Start(psi))
            {
                p.WaitForExit(15000);
                return p.ExitCode == 0 ? null : "schtasks 返回 " + p.ExitCode;
            }
        }
        catch (Win32Exception e) { return e.NativeErrorCode == 1223 ? "已取消 UAC 授权" : e.Message; }
        catch (Exception e) { return e.Message; }
        finally { if (xmlPath != null) try { File.Delete(xmlPath); } catch { } }
    }
}

// ============================================================ 界面
class MainForm : Form
{
    readonly HookEngine engine;
    readonly Settings settings;
    readonly bool isAdmin;
    bool exiting, suppress, allowShow;

    readonly NotifyIcon tray = new NotifyIcon();
    readonly Icon iconOn, iconOff;
    readonly ToolStripMenuItem trayEnable;

    readonly Label lblHook = new Label(), lblAdmin = new Label(), lblPos = new Label(), lblStats = new Label(), lblDropped = new Label();
    readonly CheckBox chkEnabled = new CheckBox(), chkAutoStart = new CheckBox(), chkStartMin = new CheckBox(), chkVerbose = new CheckBox();
    readonly TextBox txtMarker = new TextBox();
    readonly NumericUpDown numWindow = new NumericUpDown();
    readonly ListBox lstEvents = new ListBox();
    readonly System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();

    readonly float scale = 1f;   // 系统 DPI / 96
    int S(int v) { return (int)Math.Round(v * scale); }
    Padding Pad(int l, int t, int r, int b) { return new Padding(S(l), S(t), S(r), S(b)); }

    public MainForm(HookEngine engine, Settings settings, bool isAdmin, bool startHidden)
    {
        this.engine = engine; this.settings = settings; this.isAdmin = isAdmin;
        allowShow = !startHidden;

        // 不使用 WinForms 自动缩放 (实测会把部分控件的尺寸/边距放大两次)。
        // 坐标按 96 DPI 编写, 通过 S() 按系统 DPI 自行换算; 字体用 pt 指定, 会自动按实际 DPI 渲染。
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.None;
        Text = "PicoClickFix " + Program.Version + " — Steam 手柄点击去重";
        Font = new Font("Microsoft YaHei UI", 9f);
        ClientSize = new Size(S(640), S(588));
        StartPosition = FormStartPosition.CenterScreen;

        iconOn = MakeIcon(LogoGreen);
        iconOff = MakeIcon(Color.Gray);
        Icon = iconOn;

        // ---- 状态
        var gStatus = new GroupBox { Text = "状态", Left = S(10), Top = S(8), Width = S(620), Height = S(140), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        int y = 22;
        foreach (var l in new[] { lblHook, lblAdmin, lblPos, lblStats, lblDropped })
        {
            l.Left = S(12); l.Top = S(y); l.Width = S(596); l.Height = S(20); l.AutoEllipsis = true;
            l.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            gStatus.Controls.Add(l); y += 22;
        }
        Controls.Add(gStatus);

        // ---- 设置
        var gSet = new GroupBox { Text = "设置", Left = S(10), Top = S(154), Width = S(620), Height = S(178), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        chkEnabled.Text = "启用去重（去掉 Steam 等第三方注入点击被 PICO 重复回放的那一次）";
        chkEnabled.Left = S(12); chkEnabled.Top = S(22); chkEnabled.AutoSize = true;
        // 这一行用流式布局, 标签按文字自动大小, 控件依次排开不会互相遮挡
        var row = new FlowLayoutPanel { Left = S(12), Top = S(48), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                                        WrapContents = false, Margin = Padding.Empty, Padding = Padding.Empty };
        var lblM = new Label { Text = "PICO 回放标记 dwExtraInfo：", AutoSize = true, Anchor = AnchorStyles.Left, Margin = Pad(0, 0, 2, 0) };
        txtMarker.Width = S(90); txtMarker.Anchor = AnchorStyles.Left; txtMarker.Margin = Pad(0, 0, 18, 0);
        var lblW = new Label { Text = "时间窗 (ms)：", AutoSize = true, Anchor = AnchorStyles.Left, Margin = Pad(0, 0, 2, 0) };
        numWindow.Width = S(70); numWindow.Anchor = AnchorStyles.Left; numWindow.Margin = Pad(0, 0, 16, 0);
        numWindow.Minimum = 20; numWindow.Maximum = 2000; numWindow.Increment = 50;
        var btnApply = new Button { Text = "应用", Width = S(70), Height = S(27), Anchor = AnchorStyles.Left, Margin = Padding.Empty };
        row.Controls.AddRange(new Control[] { lblM, txtMarker, lblW, numWindow, btnApply });
        chkAutoStart.Text = "开机自动启动（计划任务，以最高权限运行，以便在管理员窗口中也生效）";
        chkAutoStart.Left = S(12); chkAutoStart.Top = S(86); chkAutoStart.AutoSize = true;
        chkStartMin.Text = "启动后最小化到托盘图标（不显示窗口）";
        chkStartMin.Left = S(12); chkStartMin.Top = S(114); chkStartMin.AutoSize = true;
        chkVerbose.Text = "记录详细日志（每一次鼠标回调的完整信息，含移动/滚轮，显示在下方列表并写入日志文件）";
        chkVerbose.Left = S(12); chkVerbose.Top = S(142); chkVerbose.AutoSize = true;
        gSet.Controls.AddRange(new Control[] { chkEnabled, row, chkAutoStart, chkStartMin, chkVerbose });
        Controls.Add(gSet);

        // ---- 按钮
        var btnRehook = new Button { Text = "重新安装钩子(置于最前)", Left = S(10), Top = S(340), Width = S(170), Height = S(28) };
        var btnAdmin = new Button { Text = "以管理员身份重启", Left = S(188), Top = S(340), Width = S(140), Height = S(28), Enabled = !isAdmin };
        var btnLog = new Button { Text = "打开日志", Left = S(336), Top = S(340), Width = S(90), Height = S(28) };
        var btnClear = new Button { Text = "清空列表", Left = S(434), Top = S(340), Width = S(90), Height = S(28) };
        Controls.AddRange(new Control[] { btnRehook, btnAdmin, btnLog, btnClear });

        // ---- 事件列表
        var gEv = new GroupBox { Text = "最近的事件", Left = S(10), Top = S(376), Width = S(620), Height = S(202), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
        lstEvents.Dock = DockStyle.Fill; lstEvents.IntegralHeight = false; lstEvents.HorizontalScrollbar = true;
        gEv.Controls.Add(lstEvents);
        Controls.Add(gEv);

        // ---- 托盘
        var menu = new ContextMenuStrip();
        menu.Items.Add("显示窗口", null, (s, e) => ShowMain());
        trayEnable = new ToolStripMenuItem("启用去重", null, (s, e) => { chkEnabled.Checked = !chkEnabled.Checked; });
        menu.Items.Add(trayEnable);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (s, e) => ExitApp());
        tray.ContextMenuStrip = menu;
        tray.Icon = iconOn;
        tray.Text = "PicoClickFix";
        tray.Visible = true;
        tray.MouseDoubleClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowMain(); };

        // ---- 初始值
        suppress = true;
        chkEnabled.Checked = settings.Enabled;
        txtMarker.Text = "0x" + settings.Marker.ToString("X");
        numWindow.Value = Math.Max(numWindow.Minimum, Math.Min(numWindow.Maximum, settings.WindowMs));
        chkStartMin.Checked = settings.StartMinimized;
        chkVerbose.Checked = settings.VerboseLog;
        int auto = AutoStart.Query();
        chkAutoStart.Checked = auto != 0;
        if (auto == 2) chkAutoStart.Text += "  [注意：任务指向其他路径的程序，请重新勾选]";
        suppress = false;

        // ---- 事件
        chkEnabled.CheckedChanged += (s, e) =>
        {
            engine.D.Enabled = chkEnabled.Checked; settings.Enabled = chkEnabled.Checked; settings.Save();
            engine.Post(chkEnabled.Checked ? "去重已启用" : "去重已停用（只观察，不拦截）");
            UpdateStatus();
        };
        btnApply.Click += (s, e) =>
        {
            try
            {
                ulong m = Program.ParseULong(txtMarker.Text);
                engine.D.Marker = m; engine.D.WindowMs = (long)numWindow.Value;
                settings.Marker = m; settings.WindowMs = (long)numWindow.Value; settings.Save();
                engine.Post(string.Format("设置已应用: 标记=0x{0:X}, 时间窗={1}ms", m, (long)numWindow.Value));
            }
            catch { MessageBox.Show(this, "标记格式不正确，例如 0x91C0", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        chkAutoStart.CheckedChanged += (s, e) =>
        {
            if (suppress) return;
            string err = AutoStart.Set(chkAutoStart.Checked, isAdmin);
            if (err != null)
            {
                MessageBox.Show(this, (chkAutoStart.Checked ? "设置开机启动失败：" : "取消开机启动失败：") + err, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            suppress = true; chkAutoStart.Checked = AutoStart.Query() != 0; suppress = false;
            engine.Post(chkAutoStart.Checked ? "开机自动启动：已开启" : "开机自动启动：已关闭");
        };
        chkStartMin.CheckedChanged += (s, e) => { if (suppress) return; settings.StartMinimized = chkStartMin.Checked; settings.Save(); };
        chkVerbose.CheckedChanged += (s, e) =>
        {
            if (suppress) return;
            engine.VerboseLog = chkVerbose.Checked; settings.VerboseLog = chkVerbose.Checked; settings.Save();
            engine.Post(chkVerbose.Checked ? "详细日志：已开启（记录每一次鼠标回调的完整信息）" : "详细日志：已关闭（只记录启动、设置变更、钩子重装与汇总）; " + engine.Summary());
        };
        btnRehook.Click += (s, e) => engine.RequestRehook();
        btnAdmin.Click += (s, e) => RestartAsAdmin();
        btnLog.Click += (s, e) => { try { Process.Start("notepad.exe", "\"" + engine.LogPath + "\""); } catch { } };
        btnClear.Click += (s, e) => lstEvents.Items.Clear();

        uiTimer.Interval = 500;
        uiTimer.Tick += (s, e) => { DrainEvents(); UpdateStatus(); };
        uiTimer.Start();
        UpdateStatus();

        ResumeLayout(false);
        PerformLayout();
        // 缩放完成后再设最小尺寸 (此时 Size 已是实际像素)
        MinimumSize = new Size(Width * 7 / 8, Height * 6 / 7);
    }

    public static readonly Color LogoGreen = Color.FromArgb(46, 160, 67);

    /// 图标图案: 圆底白色 "P"。按目标尺寸直接绘制, 小尺寸也清晰。
    public static Bitmap DrawLogo(int size, Color c)
    {
        var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            float m = Math.Max(0.5f, size / 32f);
            using (var br = new SolidBrush(c)) g.FillEllipse(br, m, m, size - 2 * m, size - 2 * m);
            using (var f = new Font("Segoe UI", size * 0.50f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("P", f, Brushes.White, new RectangleF(0, size * 0.02f, size, size), sf);
        }
        return bmp;
    }

    /// 生成多尺寸 .ico (PNG 压缩条目, Windows Vista 起支持), 编译时用 /win32icon 嵌入 EXE
    public static void WriteIco(string path)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };
        var pngs = new List<byte[]>();
        foreach (int sz in sizes)
            using (var bmp = DrawLogo(sz, LogoGreen))
            using (var ms = new MemoryStream()) { bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png); pngs.Add(ms.ToArray()); }
        using (var w = new BinaryWriter(File.Create(path)))
        {
            w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)0); w.Write((byte)0); w.Write((ushort)1); w.Write((ushort)32);
                w.Write(pngs[i].Length); w.Write(offset);
                offset += pngs[i].Length;
            }
            foreach (var p in pngs) w.Write(p);
        }
    }

    static Icon MakeIcon(Color c)
    {
        using (var bmp = DrawLogo(64, c))   // 高分辨率绘制, 由系统缩小到托盘/标题栏所需尺寸
        {
            IntPtr h = bmp.GetHicon();
            var icon = (Icon)Icon.FromHandle(h).Clone();
            Native.DestroyIcon(h);
            return icon;
        }
    }

    // 启动时只显示托盘: 拦截第一次可见
    protected override void SetVisibleCore(bool value)
    {
        if (!allowShow) { value = false; if (!IsHandleCreated) CreateHandle(); }
        base.SetVisibleCore(value);
    }

    public void ShowMain()
    {
        allowShow = true;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!settings.TrayHintShown)
            {
                tray.ShowBalloonTip(3000, "PicoClickFix 仍在运行", "已缩小到右下角托盘图标。右键图标可退出。", ToolTipIcon.Info);
                settings.TrayHintShown = true; settings.Save();
            }
            return;
        }
        base.OnFormClosing(e);
    }

    public void ExitApp()
    {
        if (exiting) return;
        exiting = true;
        uiTimer.Stop();
        engine.Stop();
        engine.LogSync("退出; " + engine.Summary());
        tray.Visible = false;
        Close();
        Application.Exit();
    }

    void RestartAsAdmin()
    {
        try
        {
            var psi = new ProcessStartInfo(Application.ExecutablePath, "--wait-pid " + Process.GetCurrentProcess().Id);
            psi.UseShellExecute = true; psi.Verb = "runas";
            Process.Start(psi);
            ExitApp();
        }
        catch (Win32Exception) { /* 用户取消了 UAC */ }
    }

    void DrainEvents()
    {
        // 详细日志开启时每秒可能有上千条 (鼠标移动), 列表只保留最近 MaxListLines 条
        const int MaxListLines = 2000;
        var fresh = new List<string>();
        string line;
        while (engine.Events.TryDequeue(out line)) fresh.Add(line);
        if (fresh.Count == 0) return;
        if (fresh.Count > MaxListLines) fresh.RemoveRange(0, fresh.Count - MaxListLines);
        lstEvents.BeginUpdate();
        int overflow = lstEvents.Items.Count + fresh.Count - MaxListLines;
        if (overflow > 0)
        {
            // 重建比逐条 RemoveAt(0) 快得多
            var keep = new List<object>();
            for (int i = overflow; i < lstEvents.Items.Count; i++) keep.Add(lstEvents.Items[i]);
            lstEvents.Items.Clear();
            lstEvents.Items.AddRange(keep.ToArray());
        }
        lstEvents.Items.AddRange(fresh.ToArray());
        lstEvents.EndUpdate();
        if (Visible) lstEvents.TopIndex = Math.Max(0, lstEvents.Items.Count - 1);
    }

    void UpdateStatus()
    {
        var d = engine.D;
        lblHook.Text = engine.Installed
            ? string.Format("钩子：已安装（{0:HH:mm:ss} 安装，每 {1} 分钟自动重装；回调 {2} 次）", engine.InstalledAt, engine.RehookMinutes, Interlocked.Read(ref engine.CallbackCount))
            : "钩子：未安装  " + engine.LastError;
        lblHook.ForeColor = engine.Installed ? SystemColors.ControlText : Color.Firebrick;

        lblAdmin.Text = isAdmin ? "运行权限：管理员（在所有窗口中生效）"
                                : "运行权限：普通 — 前台是管理员窗口时收不到事件，建议“以管理员身份重启”或开启开机启动";
        lblAdmin.ForeColor = isAdmin ? SystemColors.ControlText : Color.DarkOrange;

        string pos;
        if (d.AheadEvidence > 0)
            pos = string.Format("钩子顺序：本钩子在 PICO 钩子之前（已观察到 {0} 次实体点击先到本钩子）", d.AheadEvidence);
        else if (d.UnexplainedEcho >= 3)
            pos = string.Format("钩子顺序：可能在 PICO 钩子之后（{0} 次回放前没看到实体点击；若是头显手柄点击则不算）", d.UnexplainedEcho);
        else
            pos = "钩子顺序：数据不足 — 在全反控下用实体鼠标在电脑屏幕上点几下即可判断（去重功能与顺序无关）";
        lblPos.Text = pos;

        lblStats.Text = string.Format("按下次数：第三方注入 {0}　PICO 回放 {1}　实体鼠标 {2}", d.ForeignDown, d.EchoDown, d.PhysicalDown);
        lblDropped.Text = string.Format("已去除的重复回放：按下 {0}　释放 {1}{2}", d.DroppedDown, d.DroppedUp, d.Enabled ? "" : "　（去重已停用）");

        var ic = d.Enabled && engine.Installed ? iconOn : iconOff;
        if (tray.Icon != ic) { tray.Icon = ic; Icon = ic; }
        tray.Text = d.Enabled ? string.Format("PicoClickFix：已去除 {0} 次", d.DroppedDown) : "PicoClickFix：去重已停用";
        trayEnable.Checked = d.Enabled;
    }

    /// 调试用: 从真实屏幕抓取窗口 (DrawToBitmap 的控件叠放顺序与屏幕不一致, 不可靠)
    public void SaveSnapshot(string path)
    {
        TopMost = true;
        Activate();
        Refresh();
        Application.DoEvents();
        Thread.Sleep(200);
        var r = Bounds;
        using (var bmp = new Bitmap(r.Width, r.Height))
        {
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(r.Location, Point.Empty, r.Size);
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
        var sb = new StringBuilder();
        DumpBounds(this, 0, sb);
        File.WriteAllText(path + ".txt", sb.ToString(), Encoding.UTF8);
    }

    static void DumpBounds(Control c, int depth, StringBuilder sb)
    {
        sb.AppendLine(string.Format("{0}{1} \"{2}\" {3} font={4}pt", new string(' ', depth * 2), c.GetType().Name,
            c.Text.Length > 12 ? c.Text.Substring(0, 12) : c.Text, c.Bounds, c.Font.SizeInPoints));
        foreach (Control ch in c.Controls) DumpBounds(ch, depth + 1, sb);
    }
}

// ============================================================ 入口
static class Program
{
    const string MutexName = @"Local\PicoClickFix.Instance";
    const string ShowEventName = @"Local\PicoClickFix.Show";
    const string QuitEventName = @"Local\PicoClickFix.Quit";

    public static ulong ParseULong(string s)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return ulong.Parse(s.Substring(2), NumberStyles.HexNumber);
        return ulong.Parse(s);
    }

    static bool SignalEvent(string name)
    {
        try { EventWaitHandle.OpenExisting(name).Set(); return true; }
        catch { return false; }
    }

    /// 声明 HiDPI 感知 (必须在创建任何窗口之前调用)。
    /// 选用“系统 DPI 感知”: .NET Framework 的 WinForms 在没有 app.config 的情况下不会在
    /// 跨显示器 DPI 变化时重排控件, 声明 PerMonitorV2 反而会出现错位; 系统感知在主显示器
    /// DPI 下清晰渲染, 拖到 DPI 不同的显示器上时由系统位图缩放。
    static void EnableHiDpi()
    {
        try { if (Native.SetProcessDpiAwarenessContext(Native.DPI_AWARENESS_CONTEXT_SYSTEM_AWARE)) return; }
        catch (EntryPointNotFoundException) { }   // Windows 10 1703 之前没有该 API
        try { Native.SetProcessDPIAware(); } catch { }
    }

    /// 版本号: CI 编译时由 build.ps1 -Version 写入程序集信息; 本地编译为 "dev"
    public static string Version
    {
        get
        {
            var a = (System.Reflection.AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(
                typeof(Program).Assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
            return a != null ? "v" + a.InformationalVersion : "dev";
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        EnableHiDpi();
        bool autostart = false, selftest = false, quit = false, noHook = false;
        int waitPid = 0;
        string snapshot = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].ToLowerInvariant();
            if (a == "--autostart") autostart = true;
            else if (a == "--selftest") selftest = true;
            else if (a == "--no-hook") noHook = true;
            else if (a == "--quit") quit = true;
            else if (a == "--wait-pid" && i + 1 < args.Length) waitPid = int.Parse(args[++i]);
            else if (a == "--snapshot" && i + 1 < args.Length) snapshot = args[++i];
            else if (a == "--make-icon" && i + 1 < args.Length) { MainForm.WriteIco(args[++i]); return 0; }
        }
        if (selftest) return SelfTest.Run(noHook);
        if (quit) return SignalEvent(QuitEventName) ? 0 : 1;

        if (waitPid != 0) { try { Process.GetProcessById(waitPid).WaitForExit(5000); } catch { } }

        Mutex mutex = null;
        bool owned = snapshot != null;   // 截图调试模式不参与单实例
        if (!owned)
        {
            try
            {
                mutex = new Mutex(false, MutexName);
                try { owned = mutex.WaitOne(waitPid != 0 ? 5000 : 0); } catch (AbandonedMutexException) { owned = true; }
            }
            catch (UnauthorizedAccessException) { mutex = null; }   // 已有以管理员身份运行的实例
        }
        if (!owned)
        {
            if (!SignalEvent(ShowEventName) && !autostart)
                MessageBox.Show("PicoClickFix 已经在运行（可能是以管理员身份运行的），请从右下角托盘图标打开。", "PicoClickFix");
            return 1;
        }

        bool isAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        var settings = Settings.Load();
        var engine = new HookEngine();
        engine.D.Enabled = settings.Enabled;
        engine.D.Marker = settings.Marker;
        engine.D.WindowMs = settings.WindowMs;
        engine.VerboseLog = settings.VerboseLog;
        try { Directory.CreateDirectory(Settings.Dir); engine.LogPath = Path.Combine(Settings.Dir, "PicoClickFix.log"); } catch { }
        engine.Post(string.Format("启动 " + Program.Version + ": 管理员={0}, 标记=0x{1:X}, 时间窗={2}ms, 去重={3}, 详细日志={4}", isAdmin, settings.Marker, settings.WindowMs, settings.Enabled ? "启用" : "停用", settings.VerboseLog ? "开启" : "关闭"));
        engine.Start();

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        bool startHidden = settings.StartMinimized && snapshot == null;
        var form = new MainForm(engine, settings, isAdmin, startHidden);

        if (snapshot == null) StartSignalWatcher(form);

        if (snapshot != null)
        {
            var t = new System.Windows.Forms.Timer { Interval = 1500 };
            t.Tick += (s, e) => { t.Stop(); form.SaveSnapshot(snapshot); form.ExitApp(); };
            t.Start();
        }

        Application.Run(form);
        engine.Stop();
        if (mutex != null) try { mutex.ReleaseMutex(); } catch { }
        return 0;
    }

    static void StartSignalWatcher(MainForm form)
    {
        var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
        var watcher = new Thread(() =>
        {
            var handles = new WaitHandle[] { showEvent, quitEvent };
            while (true)
            {
                int idx = WaitHandle.WaitAny(handles);
                try
                {
                    if (idx == 0) form.BeginInvoke(new Action(form.ShowMain));
                    else { form.BeginInvoke(new Action(form.ExitApp)); return; }
                }
                catch { return; }
            }
        });
        watcher.IsBackground = true;
        watcher.Start();
    }
}

// ============================================================ 自测
static class SelfTest
{
    struct Ev
    {
        public long t; public uint msg, data, flags; public ulong extra; public bool expectDrop; public string desc;
        public Ev(long t, uint msg, uint data, uint flags, ulong extra, bool expectDrop, string desc)
        { this.t = t; this.msg = msg; this.data = data; this.flags = flags; this.extra = extra; this.expectDrop = expectDrop; this.desc = desc; }
    }

    public static int Run(bool noHook = false)
    {
        const uint INJ = Native.LLMHF_INJECTED;
        const ulong M = 0x91C0;
        int fail = 0;
        Func<string, Ev[], Deduper> run = (title, evs) =>
        {
            var d = new Deduper();
            Console.WriteLine("== " + title);
            foreach (var e in evs)
            {
                string note;
                bool got = d.ShouldDrop(e.msg, e.data, e.flags, e.extra, e.t, out note);
                bool ok = got == e.expectDrop;
                if (!ok) fail++;
                Console.WriteLine(string.Format("  {0} {1,7}ms {2,-30} {3}", ok ? "PASS" : "FAIL", e.t, e.desc, note));
            }
            return d;
        };

        run("Steam 左键单击(实测时序)", new[] {
            new Ev(142041, Native.WM_LBUTTONDOWN, 0, INJ, 0, false, "Steam L_DOWN"),
            new Ev(142079, Native.WM_LBUTTONDOWN, 0, INJ, M, true,  "PICO 回放 L_DOWN"),
            new Ev(142170, Native.WM_LBUTTONUP,   0, INJ, 0, false, "Steam L_UP"),
            new Ev(142193, Native.WM_LBUTTONUP,   0, INJ, M, true,  "PICO 回放 L_UP"),
            new Ev(142570, Native.WM_LBUTTONDOWN, 0, INJ, 0, false, "Steam L_DOWN (第二次)"),
            new Ev(142592, Native.WM_LBUTTONDOWN, 0, INJ, M, true,  "PICO 回放 L_DOWN"),
            new Ev(142702, Native.WM_LBUTTONUP,   0, INJ, 0, false, "Steam L_UP"),
            new Ev(142726, Native.WM_LBUTTONUP,   0, INJ, M, true,  "PICO 回放 L_UP"),
        });
        run("Steam 侧键 X2(实测时序) 与 X1 互不干扰", new[] {
            new Ev(165513, Native.WM_XBUTTONDOWN, 2u << 16, INJ, 0, false, "Steam X2_DOWN"),
            new Ev(165524, Native.WM_XBUTTONDOWN, 2u << 16, INJ, M, true,  "PICO 回放 X2_DOWN"),
            new Ev(165530, Native.WM_XBUTTONDOWN, 1u << 16, INJ, M, false, "头显发起的 X1_DOWN"),
            new Ev(165648, Native.WM_XBUTTONUP,   2u << 16, INJ, 0, false, "Steam X2_UP"),
            new Ev(165669, Native.WM_XBUTTONUP,   2u << 16, INJ, M, true,  "PICO 回放 X2_UP"),
            new Ev(165700, Native.WM_XBUTTONUP,   1u << 16, INJ, M, false, "头显发起的 X1_UP"),
        });
        run("极短轻点: Steam 的 UP 早于回放 DOWN", new[] {
            new Ev(1000, Native.WM_RBUTTONDOWN, 0, INJ, 0, false, "Steam R_DOWN"),
            new Ev(1010, Native.WM_RBUTTONUP,   0, INJ, 0, false, "Steam R_UP"),
            new Ev(1040, Native.WM_RBUTTONDOWN, 0, INJ, M, true,  "PICO 回放 R_DOWN"),
            new Ev(1060, Native.WM_RBUTTONUP,   0, INJ, M, true,  "PICO 回放 R_UP"),
        });
        var dPhys = run("实体鼠标 + PICO 回放 (不能吞, 且应判定本钩子在前)", new[] {
            new Ev(2000, Native.WM_LBUTTONDOWN, 0, 0,   0, false, "实体 L_DOWN (PICO 会拦截)"),
            new Ev(2040, Native.WM_LBUTTONDOWN, 0, INJ, M, false, "PICO 回放 L_DOWN"),
            new Ev(2100, Native.WM_LBUTTONUP,   0, 0,   0, false, "实体 L_UP"),
            new Ev(2140, Native.WM_LBUTTONUP,   0, INJ, M, false, "PICO 回放 L_UP"),
        });
        if (dPhys.AheadEvidence != 1) { fail++; Console.WriteLine("  FAIL 钩子顺序证据应为 1, 实际 " + dPhys.AheadEvidence); }
        else Console.WriteLine("  PASS 钩子顺序判定: 在 PICO 之前");
        run("头显手柄发起的点击 (不能吞)", new[] {
            new Ev(3000, Native.WM_MBUTTONDOWN, 0, INJ, M, false, "PICO M_DOWN"),
            new Ev(3100, Native.WM_MBUTTONUP,   0, INJ, M, false, "PICO M_UP"),
        });
        run("全反控关闭/鼠标在头显窗口: Steam 单击无回放, 之后头显点击 (不能吞)", new[] {
            new Ev(4000, Native.WM_LBUTTONDOWN, 0, INJ, 0, false, "Steam L_DOWN"),
            new Ev(4100, Native.WM_LBUTTONUP,   0, INJ, 0, false, "Steam L_UP"),
            new Ev(6000, Native.WM_LBUTTONDOWN, 0, INJ, M, false, "PICO L_DOWN (2 秒后)"),
            new Ev(6100, Native.WM_LBUTTONUP,   0, INJ, M, false, "PICO L_UP"),
        });
        run("滚轮与移动 (不动)", new[] {
            new Ev(5000, 0x020A, unchecked((uint)(-120 << 16)), INJ, 0, false, "Steam WHEEL"),
            new Ev(5010, 0x0200, 0, INJ, M, false, "PICO MOVE"),
        });

        // 详细日志开关: 关闭时逐次按键记录不写文件, 普通记录照写; 打开后都写
        {
            string tmp = Path.Combine(Path.GetTempPath(), "PicoClickFix_selftest_" + Guid.NewGuid().ToString("N") + ".log");
            var le = new HookEngine();
            le.LogPath = tmp;
            le.VerboseLog = false;
            le.Post("普通记录A");
            le.Post("按键记录B", true);
            le.VerboseLog = true;
            le.Post("按键记录C", true);
            le.FlushLog();
            string content = File.Exists(tmp) ? File.ReadAllText(tmp, Encoding.UTF8) : "";
            try { File.Delete(tmp); } catch { }
            string ui = string.Join("\n", le.Events.ToArray());
            bool ok = content.Contains("普通记录A") && !content.Contains("按键记录B") && content.Contains("按键记录C")
                   && ui.Contains("普通记录A") && !ui.Contains("按键记录B") && ui.Contains("按键记录C");
            if (!ok) fail++;
            Console.WriteLine("== 详细日志开关: 关闭时界面与文件都不记逐次事件, 开启后都记 -> " + (ok ? "PASS" : "FAIL"));
        }

        if (noHook)
        {
            Console.WriteLine("== 真实钩子: 已跳过 (--no-hook)");
            Console.WriteLine(fail == 0 ? "ALL PASS" : ("FAILURES: " + fail));
            return fail == 0 ? 0 : 3;
        }

        // 真实钩子冒烟测试: 注入 +1/-1 像素移动, 确认回调被调用且事件被放行
        var engine = new HookEngine();
        engine.VerboseLog = true;
        engine.Start();
        long before = Interlocked.Read(ref engine.CallbackCount);
        Thread.Sleep(200);
        var inputs = new Native.INPUT[2];
        inputs[0].type = 0; inputs[0].mi.dx = 1; inputs[0].mi.dwFlags = 0x0001; inputs[0].mi.dwExtraInfo = (UIntPtr)0x5E1F7E57u;
        inputs[1].type = 0; inputs[1].mi.dx = -1; inputs[1].mi.dwFlags = 0x0001; inputs[1].mi.dwExtraInfo = (UIntPtr)0x5E1F7E57u;
        uint sent = Native.SendInput(2, inputs, Marshal.SizeOf(typeof(Native.INPUT)));
        Thread.Sleep(400);
        long received = Interlocked.Read(ref engine.CallbackCount) - before;
        engine.Stop();
        string mine = null;
        foreach (var l in engine.Events.ToArray()) if (l.Contains("extra=0x5E1F7E57")) { mine = l; break; }
        bool hookOk = engine.InstallCount > 0 && sent == 2 && received >= 2 && mine != null
                      && mine.Contains("移动") && mine.Contains("第三方注入") && mine.Contains("flags=0x1(注入)");
        if (!hookOk) fail++;
        Console.WriteLine(string.Format("== 真实钩子: 安装={0}, SendInput={1}, 收到回调 {2} 次 -> {3}", engine.InstallCount > 0, sent, received, hookOk ? "PASS" : "FAIL"));
        Console.WriteLine("   详细记录样例: " + (mine ?? "(未找到)"));
        Console.WriteLine(fail == 0 ? "ALL PASS" : ("FAILURES: " + fail));
        return fail == 0 ? 0 : 3;
    }
}
