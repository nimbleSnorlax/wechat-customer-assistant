using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

// This adapter uses the same Windows desktop and logged-in client as the workbench.
internal static class MomentsPublisher
{
    private static int client;
    private static uint lastInput;
    private static bool clickedPublish;
    private static string stage;
    private static IntPtr fileWindow;
    private static IntPtr editorWindow;
    private static IntPtr audienceWindow;

    [STAThread]
    private static int Main(string[] args)
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            if (!SetProcessDpiAwarenessContext(new IntPtr(-4)))
                SetProcessDPIAware();
            stage = "account";
            if (args.Length != 3 || !int.TryParse(args[0], out client) || string.IsNullOrWhiteSpace(args[2])
                || (args[1] != "private" && args[1] != "public" && args[1] != "export"))
                throw new InvalidOperationException();
            var inputs = new List<string>();
            for (string line = Console.ReadLine(); line != null; line = Console.ReadLine())
                inputs.Add(Decode(line));
            using (var session = new Mutex(false, "Local\\WeChatAssistant.Moments." + client))
            {
                stage = "busy";
                if (!Enter(session))
                    throw new InvalidOperationException();
                try
                {
                    var root = OpenClient(args[2]);
                    if (args[1] == "export")
                        ExportMedia(root, inputs);
                    else
                    {
                        if (inputs.Count < 2 || inputs.Count > 10 ||
                            inputs.Skip(1).Any(file => !Path.IsPathRooted(file) || !File.Exists(file)))
                            throw new InvalidOperationException();
                        Publish(root, inputs[0], inputs.Skip(1).ToList(), args[1]);
                        Console.WriteLine("submitted");
                    }
                }
                finally { session.ReleaseMutex(); }
            }
        }
        catch (Exception error)
        {
            if (!clickedPublish)
                CancelOwnWindows();
            Console.WriteLine((clickedPublish ? "unknown:" : "blocked:") + stage);
            Console.Error.WriteLine(error.GetType().Name + (error is InvalidOperationException
                ? ": " + error.Message : ""));
        }
        return 0;
    }

    private static bool Enter(Mutex session)
    {
        try { return session.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    private static string Decode(string encoded)
    {
        return Encoding.UTF8.GetString(Convert.FromBase64String((encoded ?? "").TrimStart('\ufeff')));
    }

    private static AutomationElement OpenClient(string expectedName)
    {
        using (Process process = Process.GetProcessById(client))
        {
            stage = "account";
            if (process.ProcessName != "Weixin" && process.ProcessName != "WeChat")
                throw new InvalidOperationException();
            IntPtr[] candidates = ClientWindows(false).Where(window => RootMain(window) != null).ToArray();
            if (candidates.Length != 1)
                throw new InvalidOperationException("There must be one verified WeChat main window.");
            IntPtr main = candidates[0];
            VerifyAccount(main, expectedName);
            stage = "busy";
            if (ClientWindows().Any(window =>
                    WindowClass(window) == "#32770" || IsEditor(AutomationElement.FromHandle(window))))
                throw new InvalidOperationException();
            stage = "input_active";
            WaitUntilIdle();
            stage = "account";
            VerifyAccount(main, expectedName);
            stage = "foreground";
            Activate(main);
            stage = "account";
            return VerifyAccount(main, expectedName);
        }
    }

    private static AutomationElement VerifyAccount(IntPtr window, string expectedName)
    {
        AutomationElement root = Owner(window) == client ? RootMain(window) : null;
        var avatar = root == null ? null : Find(root, AutomationElement.ClassNameProperty, "mmui::ContactHeadView");
        if (avatar == null || avatar.Current.Name.Trim() != expectedName.Trim())
            throw new InvalidOperationException("Unable to confirm the original WeChat account.");
        return root;
    }

    private static void Publish(AutomationElement root, string caption, List<string> files, string visibility)
    {
        stage = "moments";
            AutomationElement camera = Camera(root);
            if (camera == null)
            {
                Click(Wait(() => Named(root, ControlType.Button, "发现"), 5));
                camera = Wait(() => Camera(root), 2);
                if (camera == null)
                {
                    var menu = Named(root, ControlType.List, "发现");
                    if (menu != null)
                    {
                        Click(Named(menu, ControlType.Button, "朋友圈"));
                        camera = Wait(() => Camera(root), 5);
                    }
                }
            }
            if (camera == null)
                throw new InvalidOperationException();

            stage = "files";
            if (files.Count == 0)
                throw new InvalidOperationException();
            Click(camera);
            AutomationElement dialog = Wait(() => ClientWindow(item =>
                item.Current.ClassName == "#32770" && item.Current.Name == "选择文件"), 6);
            fileWindow = Handle(dialog);
            var filename = Find(dialog, AutomationElement.AutomationIdProperty, "1148");
            var open = Find(dialog, AutomationElement.AutomationIdProperty, "1");
            string selection = files.Count == 1 ? files[0] : string.Join(" ", files.Select(file => "\"" + file + "\""));
            WaitForForeground(fileWindow);
            bool video = files.Count == 1 && Path.GetExtension(files[0]).Equals(".mp4", StringComparison.OrdinalIgnoreCase);
            if (video)
                SelectVideoFile(dialog, filename, files[0]);
            else
            {
                ((ValuePattern)filename.GetCurrentPattern(ValuePattern.Pattern)).SetValue(selection);
                if (ReadValue(filename) != selection)
                    throw new InvalidOperationException();
                Click(open);
            }

            stage = "editor";
            AutomationElement editor = Wait(() => ClientWindow(IsEditor), 20);
            if (editor == null)
                throw new InvalidOperationException("WeChat did not open the editor after accepting the material path.");
            editorWindow = Handle(editor);
            if (video)
            {
                var limit = ClientWindow(item => item.Current.ClassName == "mmui::XDialog" &&
                    Named(item, ControlType.Text, "不能分享长于30秒的视频") != null);
                if (limit != null)
                {
                    stage = "video_too_long";
                    RequireForeground(Handle(limit));
                    PostMessage(Handle(limit), 0x0010, IntPtr.Zero, IntPtr.Zero);
                    Thread.Sleep(200);
                    throw new InvalidOperationException("WeChat rejected the duration of the selected video.");
                }
            }
            stage = "caption";
            AutomationElement edit = Wait(() => First(editor, ControlType.Edit), 5);
            if (edit == null || ReadValue(edit) != "")
                throw new InvalidOperationException();
            if (caption.Length > 0)
            {
                Click(edit);
                if (!edit.Current.HasKeyboardFocus)
                    throw new InvalidOperationException();
                TypeText(caption, editorWindow);
            }
            if (Normalize(ReadValue(edit)) != Normalize(caption))
                throw new InvalidOperationException();

            stage = "audience";
            if (visibility == "private")
            {
                Click(Wait(() => Named(editor, ControlType.Button, "谁可以看"), 4));
                AutomationElement audience = Wait(() => ClientWindow(item =>
                    Named(item, ControlType.RadioButton, "私密") != null), 6);
                audienceWindow = Handle(audience);
                Click(Named(audience, ControlType.RadioButton, "私密"));
                Click(Named(audience, ControlType.Button, "确定"));
            }
            string audienceLabel = visibility == "private" ? "私密" : "公开";
            if (Wait(() => Named(editor, ControlType.Text, audienceLabel), 5) == null)
                throw new InvalidOperationException();

            stage = "attachments";
            int photos = files.Count(file => new[] { ".png", ".jpg", ".jpeg", ".bmp" }.Contains(
                Path.GetExtension(file).ToLowerInvariant()));
            int videos = files.Count - photos;
            if (Wait(() => MediaMatches(editor, photos, videos) ? editor : null, 8) == null)
                throw new InvalidOperationException();
            if (Normalize(ReadValue(edit)) != Normalize(caption) || Named(editor, ControlType.Text, audienceLabel) == null)
                throw new InvalidOperationException();

            stage = "submit";
            var publish = Named(editor, ControlType.Button, "发表");
            if (publish == null || !publish.Current.IsEnabled)
                throw new InvalidOperationException();
            Click(publish, true);
    }

    private static void SelectVideoFile(AutomationElement dialog, AutomationElement filename, string file)
    {
        var input = filename.Current.ControlType == ControlType.Edit ? filename : First(filename, ControlType.Edit);
        if (input == null) throw new InvalidOperationException("The native filename edit is unavailable.");
        input.SetFocus();
        Thread.Sleep(120);
        if (!input.Current.HasKeyboardFocus) throw new InvalidOperationException("The native filename edit did not get focus.");
        object pattern;
        if (!input.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
            throw new InvalidOperationException("The native filename edit cannot be changed.");
        ((ValuePattern)pattern).SetValue("");
        var directory = Path.GetDirectoryName(file);
        string folder = directory + Path.DirectorySeparatorChar;
        TypeText(folder, fileWindow);
        if (ReadValue(input) != folder) throw new InvalidOperationException("The video directory could not be confirmed.");
        PressKey(0x0D, fileWindow);

        string name = Path.GetFileName(file);
        string stem = Path.GetFileNameWithoutExtension(name);
        string folderName = Path.GetFileName(directory);
        var item = Wait(() =>
        {
            var controls = dialog.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>()
                .Where(element => !element.Current.IsOffscreen).ToArray();
            if (!controls.Any(element => element.Current.ControlType != ControlType.Edit &&
                element.Current.Name.IndexOf(folderName, StringComparison.OrdinalIgnoreCase) >= 0)) return null;
            var matches = controls.Where(element => (element.Current.ControlType == ControlType.ListItem ||
                element.Current.ControlType == ControlType.DataItem) &&
                (element.Current.Name == name || element.Current.Name == stem)).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }, 8);
        if (item == null) throw new InvalidOperationException("WeChat did not list the verified video's file.");
        WaitForForeground(fileWindow);
        if (item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern))
            ((SelectionItemPattern)pattern).Select();
        else
            Click(item);
        var current = AutomationElement.FromHandle(fileWindow);
        string selected = ReadValue(Find(current, AutomationElement.AutomationIdProperty, "1148"));
        if (selected != name && selected != stem) throw new InvalidOperationException("The selected video could not be confirmed.");
        var open = Find(current, AutomationElement.AutomationIdProperty, "1");
        if (open == null || !open.Current.IsEnabled) throw new InvalidOperationException("The file picker open button is unavailable.");
        WaitForForeground(fileWindow);
        if (open.TryGetCurrentPattern(InvokePattern.Pattern, out pattern))
            ((InvokePattern)pattern).Invoke();
        else
            Click(open);
    }

    private static AutomationElement OpenSourceChat(AutomationElement root, string name)
    {
        stage = "source_chat";
        var active = VerifiedSourceChat(root, name);
        if (active != null)
            return active;
        var sessions = Find(root, AutomationElement.AutomationIdProperty, "session_list");
        if (sessions == null || sessions.Current.IsOffscreen)
        {
            Click(Wait(() => Named(root, ControlType.Button, "微信"), 4));
            sessions = Wait(() =>
            {
                var list = Find(root, AutomationElement.AutomationIdProperty, "session_list");
                return list != null && !list.Current.IsOffscreen ? list : null;
            }, 4);
        }
        if (sessions == null)
            throw new InvalidOperationException("Cannot identify the WeChat conversation list.");
        var session = sessions.FindAll(TreeScope.Children,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
            .Cast<AutomationElement>().Where(item => item.Current.Name.Split('\n')[0].Trim() == name
                && !item.Current.IsOffscreen).ToArray();
        if (session.Length == 1)
        {
            object pattern;
            RequireForeground(Handle(root));
            if (session[0].TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern))
            {
                ((SelectionItemPattern)pattern).Select();
                active = Wait(() => VerifiedSourceChat(root, name), 2);
                if (active != null)
                    return active;
            }
            Click(session[0]);
            active = Wait(() => VerifiedSourceChat(root, name), 3);
            if (active != null)
                return active;
        }

        var search = Named(root, ControlType.Edit, "搜索");
        Click(search);
        if (!search.Current.HasKeyboardFocus)
            throw new InvalidOperationException("WeChat search does not have focus.");
        SetValueOrType(search, name, Handle(root));
        var result = Wait(() =>
        {
            var list = Find(root, AutomationElement.AutomationIdProperty, "search_list") ??
                ClientWindow(window => window.Current.Name == "Weixin" &&
                    Find(window, AutomationElement.AutomationIdProperty, "search_list") != null);
            return list == null ? null : FindGroupSearchResult(list, name);
        }, 6);
        Click(result);
        return Wait(() => VerifiedSourceChat(root, name), 5);
    }

    private static AutomationElement VerifiedSourceChat(AutomationElement root, string name)
    {
        var title = Find(root, AutomationElement.AutomationIdProperty,
            "content_view.top_content_view.title_h_view.left_v_view.left_content_v_view.left_ui_.big_title_line_h_view");
        if (title == null || title.Current.IsOffscreen)
            return null;
        var labels = title.FindAll(TreeScope.Children, new PropertyCondition(
            AutomationElement.ControlTypeProperty, ControlType.Text));
        if (labels.Count != 2 || labels[0].Current.Name.Trim() != name ||
            !Regex.IsMatch(labels[1].Current.Name.Trim(), @"^[(（]\d+[)）]$"))
            return null;
        var messages = Find(root, AutomationElement.AutomationIdProperty, "chat_message_list");
        return messages != null && !messages.Current.IsOffscreen ? messages : null;
    }

    private static AutomationElement FindGroupSearchResult(AutomationElement root, string name)
    {
        var list = root.Current.AutomationId == "search_list"
            ? root : Find(root, AutomationElement.AutomationIdProperty, "search_list");
        if (list == null)
            return null;
        var options = list.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, name))
            .Cast<AutomationElement>().Where(item => !item.Current.IsOffscreen &&
                item.Current.ControlType == ControlType.ListItem).ToArray();
        return options.Length == 1 ? options[0] : null;
    }

    private static void SetValueOrType(AutomationElement edit, string text, IntPtr window)
    {
        object pattern;
        RequireForeground(window);
        if (edit.TryGetCurrentPattern(ValuePattern.Pattern, out pattern) && !((ValuePattern)pattern).Current.IsReadOnly)
            ((ValuePattern)pattern).SetValue(text);
        else if (ReadValue(edit) == "")
            TypeText(text, window);
        if (ReadValue(edit) != text)
            throw new InvalidOperationException("Chat search text could not be verified.");
    }

    private static void ExportMedia(AutomationElement root, List<string> inputs)
    {
        if (inputs.Count < 3 || inputs.Count > 11 || !Directory.Exists(inputs[1]))
            throw new InvalidOperationException();
        string target = inputs[1];
        var hashes = inputs.Skip(2).Select(line => new HashSet<string>(
            line.Split(',').Where(value => Regex.IsMatch(value, "^[0-9a-f]{32}$", RegexOptions.IgnoreCase)),
            StringComparer.OrdinalIgnoreCase)).ToArray();
        if (hashes.Any(values => values.Count == 0))
            throw new InvalidOperationException();
        AutomationElement list = OpenSourceChat(root, inputs[0]);
        if (list == null)
            throw new InvalidOperationException("The selected source group could not be confirmed in WeChat.");
        stage = "source_media";
        var visited = new HashSet<string>();
        var found = new bool[hashes.Length];
        var clipboard = Clipboard.GetDataObject();
        uint copied = 0;
        int exported = 0;
        try
        {
            for (int page = 0; page < 5 && found.Any(value => !value); page++)
            {
                var bubbles = list.FindAll(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
                    .Cast<AutomationElement>().Where(item => !item.Current.IsOffscreen && IsMediaBubble(item))
                    .Reverse().ToArray();
                foreach (AutomationElement bubble in bubbles)
                {
                    if (!visited.Add(string.Join(".", bubble.GetRuntimeId())))
                        continue;
                    foreach (string file in CopyMediaBubble(bubble, list, ref copied))
                    {
                        exported++;
                        string suffix = Path.GetExtension(file).ToLowerInvariant();
                        if (!File.Exists(file) || !new[] { ".jpg", ".jpeg", ".png", ".bmp", ".mp4" }.Contains(suffix))
                            continue;
                        string digest;
                        using (var md5 = MD5.Create())
                        using (var data = File.OpenRead(file))
                            digest = BitConverter.ToString(md5.ComputeHash(data)).Replace("-", "");
                        for (int i = 0; i < hashes.Length; i++)
                        {
                            if (found[i] || !hashes[i].Contains(digest))
                                continue;
                            string asset = "source-" + i.ToString("D2") + suffix;
                            File.Copy(file, Path.Combine(target, asset));
                            found[i] = true;
                            Console.WriteLine("asset:" + i + ":" + asset);
                        }
                    }
                    if (found.All(value => value))
                        return;
                }
                if (!ScrollEarlier(list, Handle(root)))
                    break;
                Thread.Sleep(250);
            }
        }
        finally
        {
            Console.Error.WriteLine("Source assets: " + visited.Count + " bubbles, " + exported +
                " copied files, " + found.Count(value => value) + " exact matches.");
            if (copied != 0 && copied == GetClipboardSequenceNumber() && LatestInput() == lastInput)
            {
                if (clipboard != null)
                    Clipboard.SetDataObject(clipboard, true);
                else
                    Clipboard.Clear();
            }
        }
    }

    private static bool ScrollEarlier(AutomationElement list, IntPtr window)
    {
        RequireForeground(window);
        object pattern;
        if (list.TryGetCurrentPattern(ScrollPattern.Pattern, out pattern))
        {
            var scroll = (ScrollPattern)pattern;
            if (!scroll.Current.VerticallyScrollable || scroll.Current.VerticalScrollPercent <= 0)
                return false;
            scroll.ScrollVertical(ScrollAmount.LargeDecrement);
            return true;
        }

        var bounds = list.Current.BoundingRectangle;
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
            return false;
        var point = new Point { X = (int)(bounds.Left + bounds.Width / 2), Y = (int)(bounds.Top + bounds.Height / 2) };
        if (GetAncestor(WindowFromPoint(point), 2) != window || !SetCursorPos(point.X, point.Y))
            return false;
        mouse_event(0x0800, 0, 0, 480, UIntPtr.Zero);
        lastInput = LatestInput();
        return true;
    }

    private static bool IsMediaBubble(AutomationElement item)
    {
        string kind = item.Current.ClassName;
        string label = item.Current.Name;
        return kind == "mmui::ChatImageGroupItemView" || kind == "mmui::ChatImageItemView" ||
            IsVideoBubble(item) || (kind == "mmui::ChatBubbleReferItemView" && label.StartsWith("图片"));
    }

    private static bool IsVideoBubble(AutomationElement item)
    {
        string label = item.Current.Name;
        return label.StartsWith("视频", StringComparison.Ordinal) && !label.StartsWith("视频号", StringComparison.Ordinal);
    }

    private static bool DownloadVideo(AutomationElement bubble, Point point)
    {
        string label = bubble.Current.Name;
        if (label.Contains("下载") && !label.Contains("进度"))
        {
            ClickAt(bubble, point, false, false);
            if (Wait(() => bubble.Current.Name == label ? null : bubble, 2) == null)
                return false;
        }
        return Wait(() =>
        {
            string current = bubble.Current.Name;
            return current.Contains("下载") || current.Contains("进度") ? null : bubble;
        }, 30) != null;
    }

    private static string[] CopyMediaBubble(AutomationElement bubble, AutomationElement list, ref uint copied)
    {
        var bounds = bubble.Current.BoundingRectangle;
        var viewport = list.Current.BoundingRectangle;
        double inset = Math.Min(130, bounds.Width / 3);
        double y = Math.Max(bounds.Top + Math.Min(60, bounds.Height / 2), viewport.Top + 3);
        if (y >= viewport.Bottom || y >= bounds.Bottom)
            return new string[0];
        foreach (double x in new[] { bounds.Left + inset, bounds.Right - inset })
        {
            if (x <= viewport.Left || x >= viewport.Right)
                continue;
            var point = new Point { X = (int)x, Y = (int)y };
            if (IsVideoBubble(bubble) && !DownloadVideo(bubble, point))
                continue;
            ClickAt(bubble, point, false, true);
            var copy = Wait(() => ClientWindow(window => window.Current.Name == "Weixin" &&
                Named(window, ControlType.MenuItem, "复制") != null), 1);
            if (copy == null)
            {
                PressEscape();
                continue;
            }
            uint before = GetClipboardSequenceNumber();
            Click(Named(copy, ControlType.MenuItem, "复制"));
            var wait = Stopwatch.StartNew();
            do
            {
                uint after = GetClipboardSequenceNumber();
                if (after != before)
                {
                    copied = after;
                    if (Clipboard.ContainsFileDropList())
                        return Clipboard.GetFileDropList().Cast<string>().ToArray();
                }
                Thread.Sleep(120);
            } while (wait.Elapsed.TotalSeconds < 3);
        }
        return new string[0];
    }

    private static void PressEscape()
    {
        PressKey(0x1B, IntPtr.Zero);
    }

    private static void PressKey(ushort key, IntPtr window)
    {
        RequireForeground(window);
        var keys = new[] { new Input { Type = 1, Data = new InputData { Key = new Key { Vk = key } } },
                           new Input { Type = 1, Data = new InputData { Key = new Key { Vk = key, Flags = 2 } } } };
        if (SendInput((uint)keys.Length, keys, Marshal.SizeOf(typeof(Input))) != keys.Length)
            throw new InvalidOperationException("The key input could not be delivered to WeChat.");
        lastInput = LatestInput();
    }

    private static string Normalize(string value)
    {
        return value.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    private static AutomationElement Camera(AutomationElement root)
    {
        var toolbar = Find(root, AutomationElement.AutomationIdProperty, "sns_window_tool_bar");
        return toolbar != null && toolbar.Current.ClassName == "mmui::SNSWindowToolBar"
            ? Named(toolbar, ControlType.Button, "发表")
            : null;
    }

    private static bool MediaMatches(AutomationElement editor, int photos, int videos)
    {
        var items = editor.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
            .Cast<AutomationElement>().Where(item => !item.Current.IsOffscreen).ToArray();
        if (photos == 0 && videos == 1 && items.Length == 0)
        {
            var containers = editor.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ClassNameProperty, "mmui::PublishComponent"));
            var previews = containers.Cast<AutomationElement>().Where(item => !item.Current.IsOffscreen && item.Current.Name == "")
                .SelectMany(item => item.FindAll(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ClassNameProperty, "mmui::XImageView")).Cast<AutomationElement>())
                .Count(item => !item.Current.IsOffscreen && item.Current.ControlType == ControlType.Button);
            var publish = Named(editor, ControlType.Button, "发表");
            return previews == 1 && publish != null && publish.Current.IsEnabled;
        }
        return items.Count(item => item.Current.Name == "图片") == photos
            && items.Count(item => item.Current.Name == "视频") == videos;
    }

    private static bool IsEditor(AutomationElement item)
    {
        return item.Current.AutomationId == "SnsPublishPanel" && item.Current.Name == "朋友圈";
    }

    private static AutomationElement RootMain(IntPtr window)
    {
        try
        {
            var item = AutomationElement.FromHandle(window);
            return item.Current.ClassName == "mmui::MainWindow" ? item : null;
        }
        catch (ElementNotAvailableException) { return null; }
    }

    private static AutomationElement First(AutomationElement root, ControlType type)
    {
        return Find(root, AutomationElement.ControlTypeProperty, type);
    }

    private static AutomationElement Find(AutomationElement root, AutomationProperty property, object value)
    {
        return root.FindFirst(TreeScope.Descendants, new PropertyCondition(property, value));
    }

    private static AutomationElement Named(AutomationElement root, ControlType type, string name)
    {
        return root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, type))
            .Cast<AutomationElement>().FirstOrDefault(item => !item.Current.IsOffscreen && item.Current.Name.Trim() == name);
    }

    private static AutomationElement Wait(Func<AutomationElement> read, int seconds)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            try
            {
                AutomationElement item = read();
                if (item != null)
                    return item;
            }
            catch (ElementNotAvailableException) { }
            Thread.Sleep(140);
        } while (timer.Elapsed.TotalSeconds < seconds);
        return null;
    }

    private static string ReadValue(AutomationElement item)
    {
        object value;
        if (item.TryGetCurrentPattern(ValuePattern.Pattern, out value))
            return ((ValuePattern)value).Current.Value ?? "";
        if (item.TryGetCurrentPattern(TextPattern.Pattern, out value))
            return ((TextPattern)value).DocumentRange.GetText(-1) ?? "";
        throw new InvalidOperationException();
    }

    private static AutomationElement ClientWindow(Predicate<AutomationElement> matches)
    {
        foreach (IntPtr window in ClientWindows())
        {
            try
            {
                var item = AutomationElement.FromHandle(window);
                if (matches(item))
                    return item;
            }
            catch (ElementNotAvailableException) { }
        }
        return null;
    }

    private static List<IntPtr> ClientWindows(bool visible = true)
    {
        var windows = new List<IntPtr>();
        EnumWindows((window, _) =>
        {
            if (Owner(window) == client && (!visible || IsWindowVisible(window)))
                windows.Add(window);
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private static string WindowClass(IntPtr window)
    {
        var result = new StringBuilder(256);
        GetClassName(window, result, result.Capacity);
        return result.ToString();
    }

    private static IntPtr Handle(AutomationElement element)
    {
        return new IntPtr(element.Current.NativeWindowHandle);
    }

    private static int Owner(IntPtr window)
    {
        int pid;
        GetWindowThreadProcessId(window, out pid);
        return pid;
    }

    private static uint LatestInput()
    {
        var info = new InputInfo { Size = Marshal.SizeOf(typeof(InputInfo)) };
        if (!GetLastInputInfo(ref info))
            throw new InvalidOperationException();
        return info.Time;
    }

    private static void WaitUntilIdle()
    {
        var wait = Stopwatch.StartNew();
        do
        {
            lastInput = LatestInput();
            if (unchecked((uint)Environment.TickCount - lastInput) >= 1500)
                return;
            Thread.Sleep(150);
        } while (wait.Elapsed.TotalSeconds < 24);
        throw new InvalidOperationException();
    }

    private static void RequireForeground(IntPtr expected)
    {
        IntPtr active = GetForegroundWindow();
        if (Owner(active) != client)
            throw new InvalidOperationException("WeChat does not have foreground focus.");
        if (expected != IntPtr.Zero && active != expected)
            throw new InvalidOperationException("A different WeChat window has foreground focus.");
        if (LatestInput() != lastInput)
            throw new InvalidOperationException("Desktop input changed.");
    }

    private static void WaitForForeground(IntPtr expected)
    {
        for (int attempt = 0; attempt < 18 && GetForegroundWindow() != expected; attempt++)
        {
            if (LatestInput() != lastInput) throw new InvalidOperationException("Desktop input changed.");
            Thread.Sleep(100);
        }
        if (GetForegroundWindow() != expected && Owner(GetForegroundWindow()) == client && Owner(expected) == client)
            Activate(expected);
        RequireForeground(expected);
    }

    private static void Activate(IntPtr window)
    {
        if (GetForegroundWindow() == window)
            return;
        if (LatestInput() != lastInput)
            throw new InvalidOperationException("Desktop input changed.");
        if (IsIconic(window) || !IsWindowVisible(window))
            ShowWindowAsync(window, 9);
        SetForegroundWindow(window);
        if (GetForegroundWindow() != window)
        {
            int unused;
            Message message;
            PeekMessage(out message, IntPtr.Zero, 0, 0, 0);
            uint thread = GetCurrentThreadId();
            uint foreground = GetWindowThreadProcessId(GetForegroundWindow(), out unused);
            uint wechat = GetWindowThreadProcessId(window, out unused);
            bool foregroundAttached = foreground != 0 && foreground != thread && AttachThreadInput(thread, foreground, true);
            bool wechatAttached = wechat != 0 && wechat != thread && wechat != foreground
                && AttachThreadInput(thread, wechat, true);
            try
            {
                BringWindowToTop(window);
                SetForegroundWindow(window);
                SetActiveWindow(window);
            }
            finally
            {
                if (wechatAttached) AttachThreadInput(thread, wechat, false);
                if (foregroundAttached) AttachThreadInput(thread, foreground, false);
            }
        }
        if (GetForegroundWindow() != window && LatestInput() == lastInput)
        {
            try { AutomationElement.FromHandle(window).SetFocus(); }
            catch (InvalidOperationException) { }
        }
        Thread.Sleep(300);
        RequireForeground(window);
    }

    private static void Click(AutomationElement item, bool final = false)
    {
        if (item == null || !item.Current.IsEnabled || item.Current.IsOffscreen)
            throw new InvalidOperationException();
        var bounds = item.Current.BoundingRectangle;
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
            throw new InvalidOperationException();
        var point = new Point { X = (int)(bounds.Left + bounds.Width / 2), Y = (int)(bounds.Top + bounds.Height / 2) };
        ClickAt(item, point, final, false);
    }

    private static void ClickAt(AutomationElement item, Point point, bool final, bool right)
    {
        IntPtr target = GetAncestor(WindowFromPoint(point), 2);
        if (target == IntPtr.Zero || !Within(item, target))
            throw new InvalidOperationException();
        RequireForeground(GetWindow(target, 4) == GetForegroundWindow() ? IntPtr.Zero : target);
        if (!SetCursorPos(point.X, point.Y))
            throw new InvalidOperationException();
        // Mark the attempt before any publish input. An interruption after this point
        // requires a WeChat database receipt before the workbench can proceed.
        clickedPublish = clickedPublish || final;
        mouse_event(right ? 8u : 2u, 0, 0, 0, UIntPtr.Zero);
        mouse_event(right ? 16u : 4u, 0, 0, 0, UIntPtr.Zero);
        lastInput = LatestInput();
        Thread.Sleep(180);
    }

    private static bool Within(AutomationElement item, IntPtr target)
    {
        var tree = TreeWalker.RawViewWalker;
        for (var current = item; current != null; current = tree.GetParent(current))
        {
            if (Handle(current) == target)
                return true;
        }
        return false;
    }

    private static void TypeText(string text, IntPtr window)
    {
        RequireForeground(window);
        var strokes = new List<Input>();
        foreach (char character in text)
        {
            ushort code = character == '\n' ? (ushort)'\r' : character;
            strokes.Add(new Input { Type = 1, Data = new InputData { Key = new Key { Scan = code, Flags = 4 } } });
            strokes.Add(new Input { Type = 1, Data = new InputData { Key = new Key { Scan = code, Flags = 6 } } });
        }
        if (SendInput((uint)strokes.Count, strokes.ToArray(), Marshal.SizeOf(typeof(Input))) != strokes.Count)
            throw new InvalidOperationException();
        lastInput = LatestInput();
        Thread.Sleep(200);
    }

    private static void CancelOwnWindows()
    {
        try
        {
            IntPtr window = GetForegroundWindow();
            if (LatestInput() != lastInput || Owner(window) != client)
                return;
            if (fileWindow != IntPtr.Zero && GetWindow(window, 4) == fileWindow)
            {
                PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero);
                Thread.Sleep(200);
                window = GetForegroundWindow();
            }
            if (window == audienceWindow || window == editorWindow || window == fileWindow)
                PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero);
            else if (fileWindow != IntPtr.Zero && Owner(fileWindow) == client && WindowClass(fileWindow) == "#32770")
                PostMessage(fileWindow, 0x0010, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception) { }
    }

    private delegate bool WindowCallback(IntPtr window, IntPtr data);
    [StructLayout(LayoutKind.Sequential)] private struct InputInfo { public int Size; public uint Time; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public Point Position;
        public uint Private;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputData
    {
        [FieldOffset(0)] public Key Key;
        [FieldOffset(0)] public Mouse Mouse;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Key { public ushort Vk, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Mouse { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Message message, IntPtr window, uint from, uint to, uint flags);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint source, uint target, bool attach);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref InputInfo info);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder text, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
}
