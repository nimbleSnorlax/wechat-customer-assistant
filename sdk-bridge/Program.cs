using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using FlaUI.Core.Definitions;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;
using Microsoft.Win32;
using WeAutoCommon.Utils;
using WeChatAuto.Components;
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
    if (args is ["--open-wechat"] or ["--open-wechat-safely"])
    {
        var (opened, state) = WeChatWindows.Open();
        Console.WriteLine("WECHAT_RESULT " + JsonSerializer.Serialize(new { opened, state }));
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
    private sealed record ClientWindow(int ProcessId, IntPtr SignedIn, IntPtr InactiveMainWindow);
    private static readonly string[] ClientNames = ["Weixin", "WeChat"];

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

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint source, uint target, bool attach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { internal uint Size, Time; }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInput info);

    internal static bool IsForeground() => IsForeground(null);

    internal static bool IsMainForeground(int processId, long? windowHandle) =>
        IsForeground(processId) && (windowHandle is not > 0 || GetForegroundWindow() == new IntPtr(windowHandle.Value));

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
        var signedIn = LoggedInProcesses();
        if (signedIn.Length > 1) return (false, "multiple_accounts");
        if (signedIn.Length == 1 && TryFocusLoggedIn(signedIn[0])) return (true, "restored");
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
            if (!IsClientName(process.ProcessName))
                return false;
            var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
            if (waitForIdle && (!GetLastInputInfo(ref input) || unchecked((uint)Environment.TickCount - input.Time) < 1500))
                return false;
            var inputAtStart = input.Time;
            bool InputUnchanged() => !waitForIdle || GetLastInputInfo(ref input) && input.Time == inputAtStart;
            using var automation = new UIA3Automation();
            var preferred = new IntPtr(confirmedWindow ?? 0);
            if (preferred == IntPtr.Zero || GetWindowThreadProcessId(preferred, out var owner) == 0 || owner != processId)
                preferred = process.MainWindowHandle;
            var window = WeChatAction.FindSignedInWindow(automation, processId, preferred)?.AsWindow();
            const int restoreWindow = 9;
            if (window is null && confirmedWindow == preferred.ToInt64() && preferred != IntPtr.Zero
                && WeChatAction.FindMainHwnd(processId) == preferred && (IsIconic(preferred) || !IsWindowVisible(preferred))
                && InputUnchanged())
            {
                // A minimized main window can hide its signed-in navigation from UI Automation.
                ShowWindowAsync(preferred, restoreWindow);
                for (var attempt = 0; attempt < 5 && window is null; attempt++)
                {
                    Thread.Sleep(100);
                    window = WeChatAction.FindSignedInWindow(automation, processId, preferred)?.AsWindow();
                }
            }
            if (window is null)
                return false;
            var handle = window.Properties.NativeWindowHandle.Value;
            if (!InputUnchanged()) return false;
            if (IsIconic(handle) || !IsWindowVisible(handle))
                ShowWindowAsync(handle, restoreWindow);
            SetForegroundWindow(handle);
            if (WaitForForeground(handle)) return true;
            if (waitForIdle && InputUnchanged() && AttachForForeground(handle) && WaitForForeground(handle)) return true;
            if (InputUnchanged()) Focus(window);
            return WaitForForeground(handle);
        }
        catch (Exception) { return false; }
    }

    private static bool AttachForForeground(IntPtr window)
    {
        var current = GetCurrentThreadId();
        var foreground = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        var target = GetWindowThreadProcessId(window, out _);
        var attachedForeground = foreground != 0 && foreground != current && AttachThreadInput(current, foreground, true);
        var attachedTarget = target != 0 && target != current && target != foreground && AttachThreadInput(current, target, true);
        try
        {
            BringWindowToTop(window);
            return SetForegroundWindow(window) || GetForegroundWindow() == window;
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(current, target, false);
            if (attachedForeground) AttachThreadInput(current, foreground, false);
        }
    }

    private static bool WaitForForeground(IntPtr window)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (GetForegroundWindow() == window) return true;
            Thread.Sleep(50);
        }
        return GetForegroundWindow() == window;
    }

    internal static int CountLoggedIn() => LoggedInProcesses().Length;

    internal static int? LoggedInProcess()
    {
        var processes = LoggedInProcesses();
        return processes.Length == 1 ? processes[0] : null;
    }

    internal static int[] LoggedInProcesses() => ClientWindows(includeInactive: false)
        .Where(client => client.SignedIn != IntPtr.Zero).Select(client => client.ProcessId).ToArray();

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
            clientProcessIds = clients.Select(client => client.ProcessId).ToArray(),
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
                    }
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                clients.Add(new ClientWindow(process.Id, signedIn, inactive));
            }
        }
        return clients;
    }
}


