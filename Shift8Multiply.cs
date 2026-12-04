using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Shift8Multiply
{
    internal enum WorkMode
    {
        ChineseOnly = 0,
        AlwaysMultiply = 1,
        Paused = 2
    }

    internal static class Program
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYUP = 0x0105;
        private const int WM_IME_CONTROL = 0x0283;
        private const int IMC_GETCONVERSIONMODE = 0x0001;
        private const int IMC_GETOPENSTATUS = 0x0005;
        private const int IME_CMODE_NATIVE = 0x0001;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint LLKHF_INJECTED = 0x10;

        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_UNICODE = 0x0004;
        private const uint KEYEVENTF_KEYUP = 0x0002;

        private const int VK_8 = 0x38;
        private const int VK_LSHIFT = 0xA0;
        private const int VK_RSHIFT = 0xA1;
        private const int VK_LCONTROL = 0xA2;
        private const int VK_RCONTROL = 0xA3;
        private const int VK_LMENU = 0xA4;
        private const int VK_RMENU = 0xA5;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;

        private const string RegSettingsPath = @"Software\Shift8Multiply";
        private const string RegModeValue = "Mode";
        private const string RegRunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RegRunValue = "Shift8Multiply";
        private const int MaxLogEntries = 10;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        // Keep delegate alive in a static field to prevent GC collection.
        private static LowLevelKeyboardProc _hookProc = HookCallback;
        private static IntPtr _hookId = IntPtr.Zero;
        private static bool _swallowedEight = false;

        private static WorkMode _mode = WorkMode.ChineseOnly;
        private static Control _invoker = null;
        private static NotifyIcon _trayIcon = null;
        private static IntPtr _currentHicon = IntPtr.Zero;

        private static ToolStripMenuItem _itemChineseOnly = null;
        private static ToolStripMenuItem _itemAlwaysMultiply = null;
        private static ToolStripMenuItem _itemPaused = null;
        private static ToolStripMenuItem _itemAutoStart = null;

        private static readonly object _logLock = new object();
        private static readonly Queue<string> _recentLogs = new Queue<string>();

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GUITHREADINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public RECT rcCaret;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUTUNION U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)]
            public MOUSEINPUT mi;
            [FieldOffset(0)]
            public KEYBDINPUT ki;
            [FieldOffset(0)]
            public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("imm32.dll")]
        private static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd,
            uint Msg,
            IntPtr wParam,
            IntPtr lParam,
            uint fuFlags,
            uint uTimeout,
            out IntPtr lpdwResult);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--selftest")
            {
                string reportPath = args.Length > 1 ? args[1] : null;
                return RunSelfTest(reportPath);
            }

            bool createdNew;
            using (Mutex mutex = new Mutex(true, @"Local\Shift8Multiply_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show(
                        "Shift8Multiply 已在运行，请查看右下角托盘图标。",
                        "Shift8Multiply",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return 0;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                _mode = LoadMode();

                _invoker = new Control();
                IntPtr invokerHandle = _invoker.Handle;
                if (invokerHandle == IntPtr.Zero)
                {
                    MessageBox.Show("初始化消息窗口失败。", "Shift8Multiply", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }

                SetupTray();

                if (!InstallHook())
                {
                    int err = Marshal.GetLastWin32Error();
                    MessageBox.Show(
                        string.Format("安装键盘钩子失败，错误码：{0}", err),
                        "Shift8Multiply",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                    Cleanup();
                    return 1;
                }

                try
                {
                    Application.Run();
                }
                finally
                {
                    Cleanup();
                }
            }

            return 0;
        }

        private static int RunSelfTest(string reportPath)
        {
            List<string> notes = new List<string>();
            bool ok = true;

            int expectedSize = IntPtr.Size == 8 ? 40 : 28;
            int actualSize = Marshal.SizeOf(typeof(INPUT));
            notes.Add(string.Format("INPUT_SIZE={0} (expected {1})", actualSize, expectedSize));
            if (actualSize != expectedSize)
            {
                ok = false;
            }

            IntPtr hIcon = IntPtr.Zero;
            try
            {
                using (Icon icon = CreateModeIcon(WorkMode.ChineseOnly, out hIcon))
                {
                    bool iconValid = icon != null && hIcon != IntPtr.Zero;
                    notes.Add(string.Format("ICON_OK={0}", iconValid));
                    if (!iconValid)
                    {
                        ok = false;
                    }
                }
            }
            catch (Exception ex)
            {
                notes.Add("ICON_ERR=" + ex.Message);
                ok = false;
            }
            finally
            {
                if (hIcon != IntPtr.Zero)
                {
                    bool destroyed = DestroyIcon(hIcon);
                    notes.Add(string.Format("DESTROY_ICON={0}", destroyed));
                    if (!destroyed)
                    {
                        ok = false;
                    }
                }
            }

            IntPtr testHook = IntPtr.Zero;
            try
            {
                using (Process curProc = Process.GetCurrentProcess())
                using (ProcessModule curMod = curProc.MainModule)
                {
                    testHook = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, GetModuleHandle(curMod.ModuleName), 0);
                }
                int hookErr = Marshal.GetLastWin32Error();
                notes.Add(string.Format("HOOK_HANDLE=0x{0:X}", testHook.ToInt64()));
                if (testHook == IntPtr.Zero)
                {
                    notes.Add(string.Format("HOOK_ERR={0}", hookErr));
                    ok = false;
                }
                else
                {
                    bool unhooked = UnhookWindowsHookEx(testHook);
                    notes.Add(string.Format("UNHOOK_OK={0}", unhooked));
                    if (!unhooked)
                    {
                        ok = false;
                    }
                }
            }
            catch (Exception ex)
            {
                notes.Add("HOOK_EXC=" + ex.Message);
                ok = false;
            }

            string summary = (ok ? "SELFTEST_OK " : "SELFTEST_FAIL ") + string.Join("; ", notes.ToArray());
            if (!string.IsNullOrEmpty(reportPath))
            {
                File.WriteAllText(reportPath, summary + Environment.NewLine, Encoding.UTF8);
            }
            else
            {
                Console.WriteLine(summary);
            }

            return ok ? 0 : 1;
        }

        private static WorkMode LoadMode()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegSettingsPath, false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue(RegModeValue);
                        if (val is int)
                        {
                            int intVal = (int)val;
                            if (Enum.IsDefined(typeof(WorkMode), intVal))
                            {
                                return (WorkMode)intVal;
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return WorkMode.ChineseOnly;
        }

        private static void SaveMode(WorkMode mode)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RegSettingsPath))
                {
                    if (key != null)
                    {
                        key.SetValue(RegModeValue, (int)mode, RegistryValueKind.DWord);
                    }
                }
            }
            catch
            {
            }
        }

        private static bool IsAutoStartEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegRunPath, false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue(RegRunValue);
                        return val is string && !string.IsNullOrEmpty((string)val);
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static void ToggleAutoStart()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RegRunPath))
                {
                    if (key == null)
                    {
                        return;
                    }
                    if (IsAutoStartEnabled())
                    {
                        key.DeleteValue(RegRunValue, false);
                    }
                    else
                    {
                        key.SetValue(RegRunValue, "\"" + Application.ExecutablePath + "\"", RegistryValueKind.String);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("设置开机自启失败：" + ex.Message, "Shift8Multiply", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            UpdateMenuChecks();
        }

        private static void SetupTray()
        {
            ContextMenuStrip menu = new ContextMenuStrip();

            _itemChineseOnly = new ToolStripMenuItem("中文出 × / 英文出 *");
            _itemChineseOnly.Click += delegate { SetMode(WorkMode.ChineseOnly); };

            _itemAlwaysMultiply = new ToolStripMenuItem("全部出 ×（星号用小键盘）");
            _itemAlwaysMultiply.Click += delegate { SetMode(WorkMode.AlwaysMultiply); };

            _itemPaused = new ToolStripMenuItem("暂停");
            _itemPaused.Click += delegate { SetMode(WorkMode.Paused); };

            _itemAutoStart = new ToolStripMenuItem("开机自动启动");
            _itemAutoStart.Click += delegate { ToggleAutoStart(); };

            ToolStripMenuItem itemReloadHook = new ToolStripMenuItem("重载键盘钩子");
            itemReloadHook.Click += delegate { ReloadHook(); };

            ToolStripMenuItem itemViewLog = new ToolStripMenuItem("查看最近触发日志");
            itemViewLog.Click += delegate { ShowRecentLogs(); };

            ToolStripMenuItem itemExit = new ToolStripMenuItem("退出");
            itemExit.Click += delegate { Application.Exit(); };

            menu.Items.Add(_itemChineseOnly);
            menu.Items.Add(_itemAlwaysMultiply);
            menu.Items.Add(_itemPaused);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_itemAutoStart);
            menu.Items.Add(itemReloadHook);
            menu.Items.Add(itemViewLog);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(itemExit);

            _trayIcon = new NotifyIcon();
            _trayIcon.ContextMenuStrip = menu;
            _trayIcon.DoubleClick += delegate { ShowCurrentModeBalloon(); };

            ApplyModeUi();
            _trayIcon.Visible = true;
        }

        private static void SetMode(WorkMode mode)
        {
            _mode = mode;
            SaveMode(mode);
            ApplyModeUi();
        }

        private static void ApplyModeUi()
        {
            UpdateMenuChecks();

            if (_trayIcon == null)
            {
                return;
            }

            string text;
            if (_mode == WorkMode.ChineseOnly)
            {
                text = "Shift+8 乘号：中文出 × / 英文出 *";
            }
            else if (_mode == WorkMode.AlwaysMultiply)
            {
                text = "Shift+8 乘号：全部出 ×（小键盘出 *）";
            }
            else
            {
                text = "Shift+8 乘号：已暂停";
            }
            _trayIcon.Text = text;

            IntPtr oldHicon = _currentHicon;
            Icon oldIcon = _trayIcon.Icon;

            IntPtr newHicon;
            Icon newIcon = CreateModeIcon(_mode, out newHicon);
            _trayIcon.Icon = newIcon;
            _currentHicon = newHicon;

            if (oldIcon != null)
            {
                oldIcon.Dispose();
            }
            if (oldHicon != IntPtr.Zero)
            {
                DestroyIcon(oldHicon);
            }
        }

        private static void UpdateMenuChecks()
        {
            if (_itemChineseOnly != null)
            {
                _itemChineseOnly.Checked = (_mode == WorkMode.ChineseOnly);
            }
            if (_itemAlwaysMultiply != null)
            {
                _itemAlwaysMultiply.Checked = (_mode == WorkMode.AlwaysMultiply);
            }
            if (_itemPaused != null)
            {
                _itemPaused.Checked = (_mode == WorkMode.Paused);
            }
            if (_itemAutoStart != null)
            {
                _itemAutoStart.Checked = IsAutoStartEnabled();
            }
        }

        private static void ShowCurrentModeBalloon()
        {
            if (_trayIcon == null)
            {
                return;
            }
            string msg;
            if (_mode == WorkMode.ChineseOnly)
            {
                msg = "当前模式：中文出 × / 英文出 *（右键图标可切换）";
            }
            else if (_mode == WorkMode.AlwaysMultiply)
            {
                msg = "当前模式：全部出 ×（星号请用小键盘）";
            }
            else
            {
                msg = "当前模式：已暂停（右键图标可恢复）";
            }
            _trayIcon.ShowBalloonTip(2000, "Shift8Multiply", msg, ToolTipIcon.Info);
        }

        private static Icon CreateModeIcon(WorkMode mode, out IntPtr hIcon)
        {
            Color bg;
            if (mode == WorkMode.ChineseOnly)
            {
                bg = Color.FromArgb(0x00, 0x78, 0xD7);
            }
            else if (mode == WorkMode.AlwaysMultiply)
            {
                bg = Color.FromArgb(0x10, 0x7C, 0x10);
            }
            else
            {
                bg = Color.FromArgb(0x80, 0x80, 0x80);
            }

            using (Bitmap bmp = new Bitmap(32, 32))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                using (SolidBrush bgBrush = new SolidBrush(bg))
                {
                    g.FillEllipse(bgBrush, 1, 1, 30, 30);
                }

                using (Pen pen = new Pen(Color.White, 3.2f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.DrawLine(pen, 9, 9, 23, 23);
                    g.DrawLine(pen, 23, 9, 9, 23);
                }

                hIcon = bmp.GetHicon();
                return Icon.FromHandle(hIcon);
            }
        }

        private static bool InstallHook()
        {
            if (_hookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }

            using (Process curProcess = Process.GetCurrentProcess())
            using (ProcessModule curModule = curProcess.MainModule)
            {
                _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, GetModuleHandle(curModule.ModuleName), 0);
            }

            return _hookId != IntPtr.Zero;
        }

        private static void ReloadHook()
        {
            if (InstallHook())
            {
                if (_trayIcon != null)
                {
                    _trayIcon.ShowBalloonTip(1500, "Shift8Multiply", "键盘钩子已重载", ToolTipIcon.Info);
                }
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                MessageBox.Show(
                    string.Format("重载键盘钩子失败，错误码：{0}", err),
                    "Shift8Multiply",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                KBDLLHOOKSTRUCT kb = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                if ((kb.flags & LLKHF_INJECTED) == 0 && kb.vkCode == VK_8)
                {
                    int msg = wParam.ToInt32();
                    if (msg == WM_KEYUP || msg == WM_SYSKEYUP)
                    {
                        if (_swallowedEight)
                        {
                            _swallowedEight = false;
                            return (IntPtr)1;
                        }
                    }
                    else if (msg == WM_KEYDOWN)
                    {
                        if (_mode != WorkMode.Paused)
                        {
                            bool shiftDown = IsKeyPressed(VK_LSHIFT) || IsKeyPressed(VK_RSHIFT);
                            bool ctrlDown = IsKeyPressed(VK_LCONTROL) || IsKeyPressed(VK_RCONTROL);
                            bool altDown = IsKeyPressed(VK_LMENU) || IsKeyPressed(VK_RMENU);
                            bool winDown = IsKeyPressed(VK_LWIN) || IsKeyPressed(VK_RWIN);

                            if (shiftDown && !ctrlDown && !altDown && !winDown)
                            {
                                string diag;
                                bool shouldReplace;
                                if (_mode == WorkMode.AlwaysMultiply)
                                {
                                    shouldReplace = true;
                                    diag = "mode=Always";
                                }
                                else
                                {
                                    shouldReplace = IsChineseImeActive(out diag);
                                }

                                AddLog(string.Format(
                                    "{0} | {1} | -> {2}",
                                    DateTime.Now.ToString("HH:mm:ss.fff"),
                                    diag,
                                    shouldReplace ? "×" : "*"));

                                if (shouldReplace)
                                {
                                    _swallowedEight = true;
                                    if (_invoker != null && _invoker.IsHandleCreated)
                                    {
                                        try
                                        {
                                            _invoker.BeginInvoke(new MethodInvoker(SendMultiplyChar));
                                        }
                                        catch
                                        {
                                        }
                                    }
                                    return (IntPtr)1;
                                }
                            }
                        }
                    }
                }
            }

            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private static bool IsKeyPressed(int vKey)
        {
            return (GetAsyncKeyState(vKey) & 0x8000) != 0;
        }

        private static bool IsChineseImeActive(out string diag)
        {
            IntPtr fg = GetForegroundWindow();
            GUITHREADINFO gti = new GUITHREADINFO();
            gti.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
            bool hasGti = GetGUIThreadInfo(0, ref gti);

            IntPtr target = IntPtr.Zero;
            if (hasGti && gti.hwndFocus != IntPtr.Zero)
            {
                target = gti.hwndFocus;
            }
            else if (hasGti && gti.hwndActive != IntPtr.Zero)
            {
                target = gti.hwndActive;
            }
            else
            {
                target = fg;
            }

            if (target == IntPtr.Zero)
            {
                diag = "proc=none hkl=0 open=0 conv=0x0";
                return false;
            }

            uint pid;
            uint tid = GetWindowThreadProcessId(target, out pid);
            string procName = GetProcessNameSafe(pid);

            IntPtr hkl = GetKeyboardLayout(tid);
            int langId = (int)(hkl.ToInt64() & 0xFFFF);
            if ((langId & 0x03FF) != 0x0004)
            {
                diag = string.Format("proc={0} hkl=0x{1:X} (non-zh)", procName, hkl.ToInt64());
                return false;
            }

            IntPtr imeWnd = ImmGetDefaultIMEWnd(target);
            if (imeWnd == IntPtr.Zero && fg != IntPtr.Zero && fg != target)
            {
                imeWnd = ImmGetDefaultIMEWnd(fg);
            }

            if (imeWnd == IntPtr.Zero)
            {
                diag = string.Format("proc={0} hkl=0x{1:X} ime=0", procName, hkl.ToInt64());
                return false;
            }

            IntPtr openRes;
            IntPtr convRes;
            SendMessageTimeout(imeWnd, WM_IME_CONTROL, (IntPtr)IMC_GETOPENSTATUS, IntPtr.Zero, SMTO_ABORTIFHUNG, 40, out openRes);
            SendMessageTimeout(imeWnd, WM_IME_CONTROL, (IntPtr)IMC_GETCONVERSIONMODE, IntPtr.Zero, SMTO_ABORTIFHUNG, 40, out convRes);

            bool isOpen = openRes != IntPtr.Zero;
            bool isNative = (((int)convRes.ToInt64()) & IME_CMODE_NATIVE) != 0;

            diag = string.Format(
                "proc={0} hkl=0x{1:X} open={2} conv=0x{3:X}",
                procName,
                hkl.ToInt64(),
                isOpen ? 1 : 0,
                convRes.ToInt64());

            return isOpen && isNative;
        }

        private static string GetProcessNameSafe(uint pid)
        {
            if (pid == 0)
            {
                return "?";
            }
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                {
                    return p.ProcessName;
                }
            }
            catch
            {
                return pid.ToString();
            }
        }

        private static void SendMultiplyChar()
        {
            INPUT[] inputs = new INPUT[2];

            inputs[0].type = INPUT_KEYBOARD;
            inputs[0].U.ki.wVk = 0;
            inputs[0].U.ki.wScan = 0x00D7;
            inputs[0].U.ki.dwFlags = KEYEVENTF_UNICODE;
            inputs[0].U.ki.time = 0;
            inputs[0].U.ki.dwExtraInfo = UIntPtr.Zero;

            inputs[1].type = INPUT_KEYBOARD;
            inputs[1].U.ki.wVk = 0;
            inputs[1].U.ki.wScan = 0x00D7;
            inputs[1].U.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
            inputs[1].U.ki.time = 0;
            inputs[1].U.ki.dwExtraInfo = UIntPtr.Zero;

            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        }

        private static void AddLog(string line)
        {
            lock (_logLock)
            {
                _recentLogs.Enqueue(line);
                while (_recentLogs.Count > MaxLogEntries)
                {
                    _recentLogs.Dequeue();
                }
            }
        }

        private static void ShowRecentLogs()
        {
            string[] lines;
            lock (_logLock)
            {
                lines = _recentLogs.ToArray();
            }

            string content = lines.Length == 0
                ? "暂无触发记录。请先切换到任意输入框按几次 Shift+8 再查看。"
                : string.Join(Environment.NewLine, lines);

            MessageBox.Show(content, "Shift8Multiply 最近触发日志（最多 10 条）", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static void Cleanup()
        {
            if (_hookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }

            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                if (_trayIcon.Icon != null)
                {
                    _trayIcon.Icon.Dispose();
                    _trayIcon.Icon = null;
                }
                _trayIcon.Dispose();
                _trayIcon = null;
            }

            if (_currentHicon != IntPtr.Zero)
            {
                DestroyIcon(_currentHicon);
                _currentHicon = IntPtr.Zero;
            }

            if (_invoker != null)
            {
                _invoker.Dispose();
                _invoker = null;
            }
        }
    }
}
