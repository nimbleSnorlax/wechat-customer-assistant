using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FlaUI.Core.Definitions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.UIA3;
using Microsoft.Win32;
using Microsoft.Extensions.DependencyInjection;
using WeAutoCommon.Utils;
using WeChatAuto.Components;
using WeChatAuto.Services;
using WeChatAuto.Utils;

if (args is ["--group-worker", var port] && int.TryParse(port, out var portNumber))
{
    return await GroupWorker.Run(portNumber);
}
if (args is ["--background-worker", var backgroundPort] && int.TryParse(backgroundPort, out var backgroundPortNumber))
{
    return await GroupWorker.Run(backgroundPortNumber, background: true);
}
try
{
    if (args is ["--activate-uia", var targetPid] && int.TryParse(targetPid, out var uiaPid))
    {
        var candidates = WeChatWindows.AccessibilityCandidates();
        if (candidates.Length != 1 || candidates[0] != uiaPid)
            throw new InvalidOperationException("The WeChat window is no longer uniquely identifiable.");
        using var services = WeAutomation.Initialize(new ServiceCollection(), options =>
        {
            options.ConfigureDesktopEnvironment = false;
            options.IsForceOpenUITree = false;
            options.EnableOCR = false;
        }).BuildServiceProvider();
        var result = services.GetRequiredService<ForceOpenUITree>().ForceOpen(uiaPid, checkOnly: false, verifyUia: false);
        Console.WriteLine("WECHAT_RESULT " + JsonSerializer.Serialize(new { state = result.State }));
        return 0;
    }
    if (args is ["--open-wechat"] or ["--open-wechat-safely"])
    {
        var (opened, state) = WeChatWindows.Open();
        Console.WriteLine("WECHAT_RESULT " + JsonSerializer.Serialize(new { opened, state }));
        return 0;
    }
    if (args is ["--restore-wechat-window", var pid, var hwnd]
        && int.TryParse(pid, out var processId) && long.TryParse(hwnd, out var windowHandle))
    {
        var restored = WeChatWindows.TryFocusLoggedIn(processId, windowHandle, waitForIdle: true);
        Console.WriteLine("WECHAT_RESULT " + JsonSerializer.Serialize(new { restored }));
        return 0;
    }
    if (args is ["--account"])
    {
        using var session = BridgeSession.Open();
        Console.WriteLine("WECHAT_RESULT " + JsonSerializer.Serialize(new
        { name = session.Client.NickName, alias = session.Client.Alias, processId = session.Client.MainWindow.Properties.ProcessId.Value }));
        return 0;
    }
    if (args is ["--tag-directory"])
    {
        using var session = BridgeSession.Open();
        Console.WriteLine("WECHAT_RESULT " + JsonSerializer.Serialize(await session.ReadTagDirectory()));
        return 0;
    }
    if (args is ["--contacts", _] or ["--current-contact"])
    {
        using var session = BridgeSession.Open();
        Console.WriteLine("WECHAT_RESULT " + JsonSerializer.Serialize(
            await session.SearchContacts(args.Length == 2 ? args[1] : null)));
        return 0;
    }
    Console.WriteLine("WECHAT_RESULT " + JsonSerializer.Serialize(WeChatWindows.ConnectionStatus()));
    return 0;
}
catch (Exception error)
{
    var frame = new StackTrace(error).GetFrame(0)?.GetMethod()?.Name;
    var reason = (error as WeChatClientFactory.AccountVerificationException)?.Reason;
    Console.WriteLine("WECHAT_RESULT " + JsonSerializer.Serialize(new { error = error.GetType().Name, stage = frame, reason }));
    return 1;
}

internal static class WeChatWindows
{
    private sealed record ClientWindow(int ProcessId, IntPtr SignedIn, IntPtr InactiveMainWindow, bool TrayOnly);
    private static readonly string[] ClientNames = ["Weixin", "WeChat"];
    private static readonly string[] TaskbarClasses = ["Shell_TrayWnd", "Shell_SecondaryTrayWnd"];
    private static readonly string[] OverflowClasses = ["TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow"];
    private const uint RequiredIdleMilliseconds = 1500;

    private static bool IsClientName(string name) =>
        ClientNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<Process> ClientProcesses()
    {
        using var current = Process.GetCurrentProcess();
        var sessionId = current.SessionId;
        foreach (var process in ClientNames.SelectMany(Process.GetProcessesByName))
        {
            bool sameSession;
            try { sameSession = process.SessionId == sessionId; }
            catch (InvalidOperationException) { sameSession = false; }
            if (sameSession)
                yield return process;
            else
                process.Dispose();
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);

    private delegate bool WindowEnumerator(IntPtr window, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowEnumerator callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int size);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr window);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint source, uint target, bool attach);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out NativeMessage message, IntPtr window, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr window);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { internal uint Size, Time; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        internal IntPtr Window;
        internal uint Message;
        internal UIntPtr WParam;
        internal IntPtr LParam;
        internal uint Time;
        internal Point Cursor;
        internal uint Private;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInput info);

    internal static bool IsForeground() => IsForeground(null);

    internal static bool IsMainForeground(int processId, long? windowHandle) =>
        IsForeground(processId) && (windowHandle is not > 0 || GetForegroundWindow() == new IntPtr(windowHandle.Value));

    private static uint? LastInputTime()
    {
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref input) ? input.Time : null;
    }

    private static bool DesktopIdle(uint? lastInput) => lastInput is uint stamp
        && unchecked((uint)Environment.TickCount - stamp) >= RequiredIdleMilliseconds;

    internal static bool IsDesktopIdle() => DesktopIdle(LastInputTime());

    internal static Rectangle ExpandedBounds(Rectangle bounds, Rectangle workArea, uint dpi, bool fillWorkArea)
    {
        var targetWidth = fillWorkArea ? workArea.Width : (int)(1050 * Math.Max(96u, dpi) / 96);
        var targetHeight = (int)(650 * Math.Max(96u, dpi) / 96);
        var width = Math.Min(workArea.Width, Math.Max(bounds.Width, targetWidth));
        var height = Math.Min(workArea.Height, Math.Max(bounds.Height, targetHeight));
        return new Rectangle(Math.Clamp(bounds.Left, workArea.Left, workArea.Right - width),
            Math.Clamp(bounds.Top, workArea.Top, workArea.Bottom - height), width, height);
    }

    internal static bool TryExpandCompactWindow(int processId, bool fillWorkArea = false, bool requireCompactChat = false)
    {
        using var automation = new UIA3Automation();
        var handle = GetForegroundWindow();
        var input = LastInputTime();
        if (!DesktopIdle(input) || handle == IntPtr.Zero || IsIconic(handle) || IsZoomed(handle))
            return false;
        var signedIn = WeChatAction.FindSignedInWindow(automation, processId, handle);
        if (signedIn?.Properties.NativeWindowHandle.ValueOrDefault != handle) return false;
        if (requireCompactChat)
        {
            var list = signedIn.FindFirstDescendant(cf => cf.ByAutomationId("session_list"));
            var compact = signedIn.FindFirstDescendant(cf => cf.ByClassName("mmui::ChatBackwardView"));
            if (list?.Properties.IsOffscreen.ValueOrDefault == false
                || compact?.Properties.IsOffscreen.ValueOrDefault != false)
                return false;
        }
        var bounds = signedIn.BoundingRectangle;
        var workArea = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        if (bounds.IsEmpty || workArea.IsEmpty || GetForegroundWindow() != handle || LastInputTime() != input)
            return false;
        var target = ExpandedBounds(bounds, workArea, GetDpiForWindow(handle), fillWorkArea);
        if (target.Width <= bounds.Width && target.Height <= bounds.Height) return false;
        SupperMouseKey.CheckDesktopInput();
        const uint preserveFocusAndOrder = 0x0014;
        return SetWindowPos(handle, IntPtr.Zero, target.X, target.Y, target.Width, target.Height, preserveFocusAndOrder);
    }

    internal static bool IsForeground(int? expectedProcess)
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out var processId) == 0)
            return false;
        if (expectedProcess is int expected && processId != expected)
            return false;
        try
        {
            using var process = Process.GetProcessById(processId);
            return IsClientName(process.ProcessName);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    internal static (bool Opened, string State) Open()
    {
        using var launchLock = new Mutex(false, @"Local\WeChatAssistant.OpenWeChat");
        bool entered;
        try { entered = launchLock.WaitOne(0); }
        catch (AbandonedMutexException) { entered = true; }
        if (!entered) return (false, "opening");
        try { return OpenCore(); }
        finally { launchLock.ReleaseMutex(); }
    }

    private static bool HasRunningClient()
    {
        var running = false;
        foreach (var process in ClientProcesses())
        {
            using (process)
                running = true;
        }
        return running;
    }

    private static (bool Opened, string State) RestoreRunningClient()
    {
        var clients = ClientWindows(includeInactive: true);
        var signedIn = clients.Where(client => client.SignedIn != IntPtr.Zero).ToArray();
        if (signedIn.Length > 1) return (false, "multiple_accounts");
        var candidates = signedIn.Length == 1 ? signedIn : clients
            .Where(client => client.InactiveMainWindow != IntPtr.Zero || client.TrayOnly).ToArray();
        if (candidates.Length > 1) return (false, "multiple_accounts");
        if (candidates.Length == 1)
        {
            var client = candidates[0];
            var handle = client.SignedIn != IntPtr.Zero ? client.SignedIn : client.InactiveMainWindow;
            if (TryFocusLoggedIn(client.ProcessId, handle.ToInt64())) return (true, "restored");
        }
        return (false, "already_running");
    }

    private static (bool Opened, string State) OpenCore()
    {
        if (HasRunningClient()) return RestoreRunningClient();

        IEnumerable<string?> Locations()
        {
            foreach (var registry in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                foreach (var name in ClientNames)
                {
                    using var app = registry.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + name + ".exe");
                    yield return app?.GetValue(null) as string;
                }
                foreach (var key in new[] { @"SOFTWARE\Tencent\Weixin", @"SOFTWARE\Tencent\WeChat",
                    @"SOFTWARE\WOW6432Node\Tencent\Weixin", @"SOFTWARE\WOW6432Node\Tencent\WeChat" })
                {
                    using var item = registry.OpenSubKey(key);
                    var folder = item?.GetValue("InstallPath") as string;
                    if (!string.IsNullOrWhiteSpace(folder))
                        foreach (var name in ClientNames)
                            yield return Path.Combine(folder, name + ".exe");
                }
            }
            foreach (var location in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.LocalApplicationData })
            {
                var root = Environment.GetFolderPath(location);
                if (!string.IsNullOrWhiteSpace(root))
                {
                    foreach (var name in ClientNames)
                        yield return Path.Combine(root, "Tencent", name, name + ".exe");
                    yield return Path.Combine(root, "Tencent", "Weixin", "WeChat", "Weixin.exe");
                }
            }
        }
        var path = Locations().Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => Environment.ExpandEnvironmentVariables(item!.Trim('"')))
            .FirstOrDefault(item => Path.IsPathFullyQualified(item) &&
                string.Equals(Path.GetExtension(item), ".exe", StringComparison.OrdinalIgnoreCase)
                && IsClientName(Path.GetFileNameWithoutExtension(item)) && File.Exists(item));
        if (HasRunningClient()) return RestoreRunningClient();
        if (path is null) return (false, "not_installed");
        using var launched = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        return launched is not null ? (true, "launched") : (false, "unavailable");
    }

    private static void Focus(Window window)
    {
        var pattern = window.Patterns.Window.PatternOrDefault;
        if (pattern?.WindowVisualState.Value == WindowVisualState.Minimized)
            pattern.SetWindowVisualState(WindowVisualState.Normal);
        window.Focus();
    }

    internal static bool TryFocusLoggedIn(int processId, long? confirmedWindow = null, bool waitForIdle = false)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            var input = LastInputTime();
            if (!IsClientName(process.ProcessName) || waitForIdle && !DesktopIdle(input)) return false;
            bool InputUnchanged() => input is not null && LastInputTime() == input;
            using var automation = new UIA3Automation();
            var preferred = new IntPtr(confirmedWindow ?? 0);
            var known = preferred != IntPtr.Zero && GetWindowThreadProcessId(preferred, out var owner) != 0 && owner == processId;
            if (!known) preferred = process.MainWindowHandle;

            Window? FindSignedIn() => WeChatAction.FindSignedInWindow(automation, processId, preferred)?.AsWindow();
            const int restore = 9;
            for (var attempt = 0; attempt < 3 && InputUnchanged(); attempt++)
            {
                var window = FindSignedIn();
                var handle = window?.Properties.NativeWindowHandle.ValueOrDefault ?? IntPtr.Zero;
                if (handle == IntPtr.Zero && known && WeChatAction.FindMainHwnd(processId) == preferred
                    && IsIconic(preferred) && InputUnchanged())
                {
                    ShowWindowAsync(preferred, restore);
                }
                else if (handle != IntPtr.Zero && InputUnchanged())
                {
                    if (IsIconic(handle)) ShowWindowAsync(handle, restore);
                    if (!IsWindowVisible(handle)) continue;
                    switch (attempt)
                    {
                        case 0: SetForegroundWindow(handle); break;
                        case 1: AttachForForeground(handle); break;
                        default:
                            try { Focus(window!); }
                            catch (Exception error) when (error is InvalidOperationException or COMException or FlaUI.Core.Exceptions.FlaUIException) { }
                            break;
                    }
                    if (WaitForForeground(handle, InputUnchanged)) return true;
                }
                Thread.Sleep(150);
            }
            if (!InputUnchanged() || !DesktopIdle(input)) return false;
            var activeHandle = FindSignedIn()?.Properties.NativeWindowHandle.ValueOrDefault ?? IntPtr.Zero;
            if (activeHandle != IntPtr.Zero && GetForegroundWindow() == activeHandle
                && IsWindowVisible(activeHandle) && !IsIconic(activeHandle))
                return true;
            var clients = ClientWindows(includeInactive: true);
            var possible = clients.Where(client => client.SignedIn != IntPtr.Zero || client.InactiveMainWindow != IntPtr.Zero
                || client.TrayOnly).ToArray();
            if (possible.Length != 1 || possible[0].ProcessId != processId) return false;
            if (!TryClickWeChatTrayIcon(automation, InputUnchanged)) return false;
            var trayClick = LastInputTime();
            bool TrayInputUnchanged() => trayClick is not null && LastInputTime() == trayClick;
            var activationAttempted = false;
            for (var attempt = 0; attempt < 15 && TrayInputUnchanged(); attempt++)
            {
                var handle = FindSignedIn()?.Properties.NativeWindowHandle.ValueOrDefault ?? IntPtr.Zero;
                if (handle != IntPtr.Zero && !IsIconic(handle) && IsWindowVisible(handle))
                {
                    if (GetForegroundWindow() == handle) return true;
                    if (!activationAttempted && attempt > 1 && TrayInputUnchanged())
                    {
                        activationAttempted = true;
                        AttachForForeground(handle);
                    }
                }
                Thread.Sleep(120);
            }
            return false;
        }
        catch (Exception) { return false; }
    }

    internal static bool IsWeChatTrayName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var label = name.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return label is "微信" or "微信 (WeChat)" || ClientNames.Contains(label, StringComparer.OrdinalIgnoreCase);
    }

    internal static bool IsHiddenIconsButton(string? className, string? automationId, string? name) =>
        className == "SystemTray.ChevronIconView" || automationId is "SystemTrayIconChevron" or "ChevronButton"
        || name is "Show hidden icons" or "Hidden icons" or "Notification Chevron" or "通知 V 形"
            or "显示隐藏的图标" or "显示隐藏图标"
            or "顯示隱藏的圖示" or "顯示隱藏圖示" or "顯示隱藏的圖標";

    private static IntPtr[] FindTopLevelWindows(Func<IntPtr, string, bool> matches)
    {
        var windows = new List<IntPtr>();
        var name = new StringBuilder(256);
        EnumWindows((window, _) =>
        {
            if (GetClassName(window, name, name.Capacity) != 0 && matches(window, name.ToString()))
                windows.Add(window);
            return true;
        }, IntPtr.Zero);
        return windows.ToArray();
    }

    private static IntPtr[] ShellWindows(string[] names) => FindTopLevelWindows((window, name) =>
    {
        if (!names.Contains(name) || !IsWindowVisible(window)
            || GetWindowThreadProcessId(window, out var owner) == 0) return false;
        try
        {
            using var explorer = Process.GetProcessById(owner);
            return string.Equals(explorer.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    });

    private static bool TryClickWeChatTrayIcon(UIA3Automation automation, Func<bool> inputUnchanged)
    {
        var walker = automation.TreeWalkerFactory.GetControlViewWalker();
        bool Usable(AutomationElement item) => item.IsEnabled && !item.Properties.IsOffscreen.ValueOrDefault
            && !item.BoundingRectangle.IsEmpty;
        bool Chevron(AutomationElement item) =>
            IsHiddenIconsButton(item.Properties.ClassName.ValueOrDefault, item.Properties.AutomationId.ValueOrDefault, item.Name)
            || item.Properties.AutomationId.ValueOrDefault == "1502" && InNotificationArea(item);

        (IntPtr Window, AutomationElement Item)[] Find(IntPtr[] windows, Func<AutomationElement, bool> matches) =>
            windows.SelectMany(window => automation.FromHandle(window).FindAllDescendants(cf =>
                    cf.ByControlType(ControlType.Button).Or(cf.ByControlType(ControlType.ListItem)))
                .Where(item => matches(item) && Usable(item))
                .Select(item => (window, item))).Take(2).ToArray();

        bool Icon(AutomationElement item) => IsWeChatTrayName(item.Name);
        bool InNotificationArea(AutomationElement item)
        {
            for (var parent = item; parent is not null; parent = walker.GetParent(parent))
            {
                var name = parent.Properties.ClassName.ValueOrDefault ?? "";
                if (name is "TrayNotifyWnd" or "SysPager" || name.StartsWith("SystemTray.", StringComparison.Ordinal))
                    return true;
                if (name is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") break;
            }
            return false;
        }
        bool Click((IntPtr Window, AutomationElement Item) target, Func<bool> matchesInput)
        {
            var bounds = target.Item.BoundingRectangle;
            var point = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            const uint rootWindow = 2;
            if (!Usable(target.Item) || GetAncestor(WindowFromPoint(point), rootWindow) != target.Window
                || !matchesInput()) return false;
            var hit = automation.FromPoint(point);
            for (var level = 0; level < 4 && hit is not null && !hit.Equals(target.Item); level++)
                hit = walker.GetParent(hit);
            if (hit is null || !hit.Equals(target.Item) || !matchesInput()) return false;
            Mouse.Click(point);
            return true;
        }

        var overflow = ShellWindows(OverflowClasses);
        var taskbars = ShellWindows(TaskbarClasses);
        var icons = Find(overflow, Icon).Concat(Find(taskbars, item => Icon(item) && InNotificationArea(item))).Take(2).ToArray();
        if (icons.Length != 0) return icons.Length == 1 && Click(icons[0], inputUnchanged);
        if (overflow.Length != 0) return false;
        // Use the primary taskbar when Windows repeats the button on multiple monitors.
        var chevrons = Find(ShellWindows(["Shell_TrayWnd"]), Chevron);
        if (chevrons.Length != 1 || !inputUnchanged()) return false;
        var chevron = chevrons[0];
        Func<bool> mayClickIcon = inputUnchanged;
        if (chevron.Item.Patterns.Invoke.TryGetPattern(out var invoke))
            invoke.Invoke();
        else
        {
            if (!Click(chevron, inputUnchanged)) return false;
            var ownClick = LastInputTime();
            mayClickIcon = () => ownClick is not null && LastInputTime() == ownClick;
        }
        for (var attempt = 0; attempt < 12 && mayClickIcon(); attempt++)
        {
            overflow = ShellWindows(OverflowClasses);
            if (overflow.Length != 0)
            {
                icons = Find(overflow, Icon);
                if (icons.Length != 0) return icons.Length == 1 && Click(icons[0], mayClickIcon);
            }
            Thread.Sleep(100);
        }
        return false;
    }

    private static bool AttachForForeground(IntPtr window)
    {
        // AttachThreadInput needs a message queue even in this console process.
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
        var current = GetCurrentThreadId();
        var foreground = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        var target = GetWindowThreadProcessId(window, out _);
        var attachedForeground = foreground != 0 && foreground != current && AttachThreadInput(current, foreground, true);
        var attachedTarget = target != 0 && target != current && target != foreground && AttachThreadInput(current, target, true);
        try
        {
            BringWindowToTop(window);
            SetForegroundWindow(window);
            if (attachedTarget || target == current || target == foreground && attachedForeground)
                SetActiveWindow(window);
            return GetForegroundWindow() == window;
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(current, target, false);
            if (attachedForeground) AttachThreadInput(current, foreground, false);
        }
    }

    private static bool WaitForForeground(IntPtr window, Func<bool> inputUnchanged)
    {
        for (var attempt = 0; attempt < 5 && inputUnchanged(); attempt++)
        {
            if (GetForegroundWindow() == window && !IsIconic(window) && IsWindowVisible(window)) return true;
            Thread.Sleep(90);
        }
        return false;
    }

    internal static int CountLoggedIn() => LoggedInProcesses().Length;

    internal static int? LoggedInProcess()
    {
        var processes = LoggedInProcesses();
        return processes.Length == 1 ? processes[0] : null;
    }

    internal static int[] LoggedInProcesses() => ClientWindows(includeInactive: false)
        .Where(client => client.SignedIn != IntPtr.Zero).Select(client => client.ProcessId).ToArray();

    internal static int[] AccessibilityCandidates()
    {
        var candidates = new List<int>();
        foreach (var process in ClientProcesses())
        {
            using (process)
            {
                try
                {
                    var handle = WeChatAction.FindMainHwnd(process.Id);
                    if (handle != IntPtr.Zero && IsWindowVisible(handle) && !IsIconic(handle)
                        && GetWindowThreadProcessId(handle, out var owner) != 0 && owner == process.Id)
                        candidates.Add(process.Id);
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
        return candidates.ToArray();
    }

    internal static object ConnectionStatus()
    {
        var clients = ClientWindows(includeInactive: true);
        var signedIn = clients.Where(client => client.SignedIn != IntPtr.Zero).ToArray();
        var detected = signedIn.Length == 1 ? signedIn[0] : null;
        return new
        {
            windows = signedIn.Length,
            processId = detected?.ProcessId,
            windowHandle = detected?.SignedIn.ToInt64(),
            inForeground = detected is not null && GetForegroundWindow() == detected.SignedIn,
            clientProcessIds = clients.Select(client => client.ProcessId).ToArray(),
            accessibilityCandidates = signedIn.Length == 0 ? AccessibilityCandidates() : Array.Empty<int>(),
            trayOnlyProcessIds = clients.Where(client => client.TrayOnly).Select(client => client.ProcessId).ToArray(),
            inactiveMainWindows = clients.Where(client => client.InactiveMainWindow != IntPtr.Zero)
                .Select(client => new { processId = client.ProcessId, windowHandle = client.InactiveMainWindow.ToInt64() })
                .ToArray()
        };
    }

    private static List<ClientWindow> ClientWindows(bool includeInactive)
    {
        using var automation = new UIA3Automation();
        var clients = new List<ClientWindow>();
        foreach (var process in ClientProcesses())
        {
            using (process)
            {
                var signedIn = IntPtr.Zero;
                var inactive = IntPtr.Zero;
                var trayOnly = false;
                try
                {
                    var signedInWindow = WeChatAction.FindSignedInWindow(automation, process.Id, process.MainWindowHandle);
                    if (signedInWindow is not null)
                        signedIn = signedInWindow.Properties.NativeWindowHandle.ValueOrDefault;
                    if (includeInactive && signedIn == IntPtr.Zero)
                    {
                        var handle = WeChatAction.FindMainHwnd(process.Id);
                        if (handle != IntPtr.Zero && GetWindowThreadProcessId(handle, out var owner) != 0 &&
                            owner == process.Id && (IsIconic(handle) || !IsWindowVisible(handle)))
                            inactive = handle;
                        trayOnly = handle == IntPtr.Zero && WeChatAction.FindTrayMsgHwnd(process.Id) != IntPtr.Zero;
                    }
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                clients.Add(new ClientWindow(process.Id, signedIn, inactive, trayOnly));
            }
        }
        return clients;
    }
}


