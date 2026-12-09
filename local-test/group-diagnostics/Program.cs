using System;
using System.Reflection;
using System.Drawing;
using System.Linq;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using WeChatAuto.Components;
using WeChatAuto.Extentions;
using WeChatAuto.Utils;
using WeAutoCommon.Models;
using WeAutoCommon.Enums;

// Inspect a pending rename confirmation without submitting it.
if (args.Length == 2 && args[0] == "--rename-confirm-probe")
{
    DpiProbe.EnablePerMonitorDpi();
    using var automation = new UIA3Automation();
    var dialog = automation.FromHandle(new IntPtr(long.Parse(args[1])));
    var buttons = dialog.FindAllDescendants(cf => cf.ByControlType(ControlType.Button).And(cf.ByName("修改")));
    var prompts = dialog.FindAllDescendants(cf => cf.ByControlType(ControlType.Text).And(cf.ByName("修改群聊名称？")));
    Console.WriteLine($"dialogClass={dialog.ClassName}; bounds={dialog.BoundingRectangle}; prompts={prompts.Length}; buttons={buttons.Length}");
    if (buttons.Length != 1 || prompts.Length != 1) { Environment.ExitCode = 1; return; }
    var button = buttons[0];
    Console.WriteLine($"buttonClass={button.ClassName}; bounds={button.BoundingRectangle}; enabled={button.IsEnabled}; offscreen={button.Properties.IsOffscreen.ValueOrDefault}; invokeSupported={button.Patterns.Invoke.IsSupported}");
    try { Console.WriteLine($"clickablePoint={button.GetClickablePoint()}"); }
    catch (Exception ex) { Console.WriteLine($"clickableError={ex.GetType().Name}"); }
    var verify = Assembly.Load("WeChatBridge").GetType("GroupWorker", throwOnError: true)!
        .GetMethod("VerifyRenameConfirmPoint", BindingFlags.Static | BindingFlags.NonPublic)!;
    var bounds = button.BoundingRectangle;
    var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
    var valid = (string)verify.Invoke(null, [dialog, button, center])!;
    var outside = (string)verify.Invoke(null, [dialog, button, new Point(bounds.Right + 1, center.Y)])!;
    Console.WriteLine($"confirmationChecks valid={valid}; outside={outside}");
    if (valid != "ok" || outside == "ok") Environment.ExitCode = 1;
    return;
}

// Exercise the production rename workflow on the selected authorized test group.
// All names are exact, and the production workflow verifies its live members before editing.
if (args.Length == 6 && args[0] == "--rename-group-test")
{
    DpiProbe.EnablePerMonitorDpi();
    var pid = int.Parse(args[1]);
    var bridge = Assembly.Load("WeChatBridge");
    var windowsType = bridge.GetType("WeChatWindows", throwOnError: true)!;
    var foreground = windowsType.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
        .Single(method => method.Name == "IsForeground" && method.GetParameters().Length == 1);
    SupperMouseKey.CanUseDesktopInput = () => (bool)foreground.Invoke(null, [pid])!;
    SupperMouseKey.CheckDesktopInput();
    var sessionType = bridge.GetType("BridgeSession", throwOnError: true)!;
    using var session = (IDisposable)sessionType.GetMethod("Open", BindingFlags.Static | BindingFlags.NonPublic)!
        .Invoke(null, [pid, null])!;
    var client = (WeChatClient)sessionType.GetProperty("Client", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(session)!;
    var title = await client.GetTitle();
    if (title.Title != args[2] || title.HeaderType != ChatType.群聊 || title.ChatNumber != 3)
        throw new InvalidOperationException("The selected chat does not match the authorized three-member test group.");
    Func<System.Threading.Tasks.Task<bool>> authorize = () => System.Threading.Tasks.Task.FromResult(
        (bool)foreground.Invoke(null, [pid])!);
    var method = bridge.GetType("GroupWorker", throwOnError: true)!
        .GetMethod("RenameVerifiedGroup", BindingFlags.Static | BindingFlags.NonPublic)!;
    var renamed = await (System.Threading.Tasks.Task<bool>)method.Invoke(null,
        [client, args[2], args[3], args[4], args[5], authorize])!;
    var finalTitle = await client.GetTitle();
    Console.WriteLine($"renameVerified={renamed}; title={finalTitle.Title}; members={finalTitle.ChatNumber}");
    if (!renamed || finalTitle.Title != args[3] || finalTitle.ChatNumber != 3) Environment.ExitCode = 1;
    return;
}

// Exercise the production rename workflow's information button on the already-open test group.
// This probe does not edit the name, send a message, or create a group.
if (args.Length == 3 && args[0] == "--rename-info-test")
{
    DpiProbe.EnablePerMonitorDpi();
    var pid = int.Parse(args[1]);
    var bridge = Assembly.Load("WeChatBridge");
    var windowsType = bridge.GetType("WeChatWindows", throwOnError: true)!;
    var foreground = windowsType.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
        .Single(method => method.Name == "IsForeground" && method.GetParameters().Length == 1);
    SupperMouseKey.CanUseDesktopInput = () => (bool)foreground.Invoke(null, [pid])!;
    SupperMouseKey.CheckDesktopInput();
    var sessionType = bridge.GetType("BridgeSession", throwOnError: true)!;
    using var session = (IDisposable)sessionType.GetMethod("Open", BindingFlags.Static | BindingFlags.NonPublic)!
        .Invoke(null, [pid, null])!;
    var client = (WeChatClient)sessionType.GetProperty("Client", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(session)!;
    var title = await client.GetTitle();
    if (title.Title != args[2] || title.HeaderType != ChatType.群聊 || title.ChatNumber != 3)
        throw new InvalidOperationException("The selected chat does not match the authorized three-member test group.");
    var window = client.MainWindow;
    var drawer = window.FindFirstDescendant(cf => cf.ByClassName("mmui::ChatRoomMemberInfoView"));
    if (drawer?.Properties.IsOffscreen.ValueOrDefault == false)
        throw new InvalidOperationException("Close the group information panel before this test.");
    var info = window.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(
        cf.ByAutomationId("content_view.top_content_view.title_h_view.right_v_view.right_content_h_view.right_content_v_view.right_ui_.more_button")))
        ?? throw new InvalidOperationException("Group information button was not found.");
    var method = bridge.GetType("GroupWorker", throwOnError: true)!
        .GetMethod("ClickGroupInfoForRename", BindingFlags.Static | BindingFlags.NonPublic)!;
    var clicked = (bool)method.Invoke(null, [window, info])!;
    await System.Threading.Tasks.Task.Delay(500);
    drawer = window.FindFirstDescendant(cf => cf.ByClassName("mmui::ChatRoomMemberInfoView"));
    var opened = drawer?.Properties.IsOffscreen.ValueOrDefault == false;
    Console.WriteLine($"renameInfoClick={clicked}; groupInfoOpened={opened}");
    if (!clicked || !opened) Environment.ExitCode = 1;
    return;
}

// Inspect the confirmation button only; never submit the test group.
if (args.Length == 2 && args[0] == "--picker-confirm-probe")
{
    DpiProbe.EnablePerMonitorDpi();
    using var automation = new UIA3Automation();
    var picker = automation.FromHandle(new IntPtr(long.Parse(args[1])));
    var buttons = picker.FindAllDescendants(cf => cf.ByControlType(ControlType.Button).And(cf.ByAutomationId("confirm_btn")));
    Console.WriteLine($"buttonCount={buttons.Length}; picker={picker.BoundingRectangle}; handle={picker.Properties.NativeWindowHandle.ValueOrDefault}");
    if (buttons.Length != 1) { Environment.ExitCode = 1; return; }
    var button = buttons[0];
    var bounds = button.BoundingRectangle;
    var point = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
    Console.WriteLine($"buttonClass={button.ClassName}; enabled={button.IsEnabled}; offscreen={button.Properties.IsOffscreen.ValueOrDefault}; bounds={bounds}");
    try { Console.WriteLine($"clickablePoint={button.GetClickablePoint()}"); }
    catch (Exception ex) { Console.WriteLine($"clickableError={ex.GetType().Name}"); }
    try { Console.WriteLine($"centerHit={automation.FromPoint(point).ControlType}"); }
    catch (Exception ex) { Console.WriteLine($"centerHitError={ex.GetType().Name}; hr={unchecked((uint)ex.HResult):X8}"); }
    var verify = typeof(OwnerGroup).GetMethod("VerifyPickerConfirmPoint", BindingFlags.Static | BindingFlags.NonPublic)!;
    var valid = (string)verify.Invoke(null, [picker, button, point])!;
    var outside = (string)verify.Invoke(null, [picker, button, new Point(bounds.Right + 1, point.Y)])!;
    Console.WriteLine($"confirmChecks valid={valid}; outside={outside}");
    if (valid != "ok" || outside == "ok") Environment.ExitCode = 1;
    foreach (var e in picker.FindAllDescendants().Where(e => !e.Properties.IsOffscreen.ValueOrDefault && e.BoundingRectangle.Contains(point)))
        Console.WriteLine($"overlap={e.ControlType}; class={e.ClassName}; id={e.Properties.AutomationId.ValueOrDefault}; bounds={e.BoundingRectangle}");
    return;
}

// Inspect the current test picker without selecting a contact or submitting it.
if (args.Length == 3 && args[0] == "--picker-contact-probe")
{
    DpiProbe.EnablePerMonitorDpi();
    using var automation = new UIA3Automation();
    var picker = automation.FromHandle(new IntPtr(long.Parse(args[1])));
    var list = picker.FindFirstDescendant(cf => cf.ByAutomationId("sp_search_result_list"));
    var matches = list?.FindAllChildren(cf => cf.ByControlType(ControlType.CheckBox))
        .Where(x => x.Name == args[2]).ToArray() ?? [];
    Console.WriteLine($"matchCount={matches.Length}; picker={picker.BoundingRectangle}; pickerHandle={picker.Properties.NativeWindowHandle.ValueOrDefault}; list={list?.BoundingRectangle}");
    if (matches.Length == 1)
    {
        var match = matches[0];
        Console.WriteLine($"bounds={match.BoundingRectangle}; class={match.ClassName}; enabled={match.IsEnabled}; offscreen={match.Properties.IsOffscreen.ValueOrDefault}");
        try { Console.WriteLine($"clickablePoint={match.GetClickablePoint()}"); }
        catch (Exception ex) { Console.WriteLine($"clickableError={ex.GetType().Name}"); }
        var bounds = match.BoundingRectangle;
        try { Console.WriteLine($"centerHit={automation.FromPoint(new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2)).ControlType}"); }
        catch (Exception ex) { Console.WriteLine($"centerHitError={ex.GetType().Name}; hr={unchecked((uint)ex.HResult):X8}"); }
        for (var node = match; node is not null; node = node.GetParent())
        {
            Console.WriteLine($"ancestor={node.ControlType}; class={node.ClassName}; bounds={node.BoundingRectangle}");
            if (node.Equals(picker)) break;
        }
        var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        var verify = typeof(OwnerGroup).GetMethod("VerifyPickerContactPoint", BindingFlags.Static | BindingFlags.NonPublic)!;
        var valid = (string)verify.Invoke(null, [picker, list, match, args[2], center])!;
        var wrongName = (string)verify.Invoke(null, [picker, list, match, args[2] + "_invalid", center])!;
        var outside = (string)verify.Invoke(null, [picker, list, match, args[2], new Point(bounds.Right + 1, center.Y)])!;
        Console.WriteLine($"pointChecks valid={valid}; wrongName={wrongName}; outside={outside}");
        if (valid != "ok" || wrongName != "match" || outside == "ok") Environment.ExitCode = 1;
        foreach (var e in picker.FindAllDescendants().Where(e => !e.Properties.IsOffscreen.ValueOrDefault && e.BoundingRectangle.Contains(center)))
            Console.WriteLine($"overlap={e.ControlType}; class={e.ClassName}; bounds={e.BoundingRectangle}");
    }
    return;
}

// Exercise the product's contact selection without confirming or creating a group.
if (args.Length == 4 && args[0] == "--select-picker-test")
{
    DpiProbe.EnablePerMonitorDpi();
    var pid = int.Parse(args[1]);
    var bridge = Assembly.Load("WeChatBridge");
    var windowsType = bridge.GetType("WeChatWindows", throwOnError: true)!;
    var foreground = windowsType.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
        .Single(method => method.Name == "IsForeground" && method.GetParameters().Length == 1);
    SupperMouseKey.CanUseDesktopInput = () => (bool)foreground.Invoke(null, [pid])!;
    SupperMouseKey.CheckDesktopInput();
    using var automation = new UIA3Automation();
    var picker = automation.FromHandle(new IntPtr(long.Parse(args[2])));
    var list = picker.FindFirstDescendant(cf => cf.ByAutomationId("sp_search_result_list"))
        ?? throw new InvalidOperationException("The search results are missing.");
    var matches = list.FindAllChildren(cf => cf.ByControlType(ControlType.CheckBox))
        .Where(x => x.Name == args[3]).ToArray();
    if (matches.Length != 1) throw new InvalidOperationException("The authorized adviser must match uniquely.");
    var method = typeof(OwnerGroup).GetMethod("SelectPickerContact", BindingFlags.Static | BindingFlags.NonPublic)!;
    var result = (Result)method.Invoke(null, [picker, list, matches[0], args[3]])!;
    Console.WriteLine($"selectionVerified={result.Success}; error={result.Error}");
    if (!result.Success) Environment.ExitCode = 1;
    return;
}

// Exercise the product's real picker-opening step only. No contact is selected
// and no group confirmation or message sending is performed.
if (args.Length == 3 && args[0] == "--open-picker-test")
{
    DpiProbe.EnablePerMonitorDpi();
    var pid = int.Parse(args[1]);
    var bridge = Assembly.Load("WeChatBridge");
    var windowsType = bridge.GetType("WeChatWindows", throwOnError: true)!;
    var foreground = windowsType.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
        .Single(method => method.Name == "IsForeground" && method.GetParameters().Length == 1);
    SupperMouseKey.CanUseDesktopInput = () => (bool)foreground.Invoke(null, [pid])!;
    SupperMouseKey.CheckDesktopInput();
    var sessionType = bridge.GetType("BridgeSession", throwOnError: true)!;
    using var session = (IDisposable)sessionType.GetMethod("Open", BindingFlags.Static | BindingFlags.NonPublic)!
        .Invoke(null, [pid, null])!;
    var client = (WeChatClient)sessionType.GetProperty("Client", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(session)!;
    var title = await client.GetTitle();
    if (title.Title != args[2] || title.HeaderType is not (ChatType.好友 or ChatType.企业微信))
        throw new InvalidOperationException("The selected chat does not match the authorized test contact.");
    var method = typeof(OwnerGroup).GetMethod("__ClickAddGroupButton", BindingFlags.Instance | BindingFlags.NonPublic)!;
    Action<string> progress = stage => Console.WriteLine($"productStage={stage}");
    var result = await WeChatInvoker.Call(automation =>
        (Result)method.Invoke(client.OwnerGroup, [automation, args[2], progress])!);
    Console.WriteLine($"productPickerOpened={result.Success}; error={result.Error}");
    if (!result.Success) Environment.ExitCode = 1;
    return;
}

if (args.Length == 2 && args[0] is "--chat-button-probe" or "--chat-button-probe-aware" or "--member-button-probe-aware")
{
    var member = args[0] == "--member-button-probe-aware";
    if (args[0] != "--chat-button-probe") Console.WriteLine($"dpiAware={DpiProbe.EnablePerMonitorDpi()}");
    using var automation = new UIA3Automation();
    var window = automation.FromHandle(new IntPtr(long.Parse(args[1])));
    var id = member ? "single_chat_member_add" :
        "content_view.top_content_view.title_h_view.right_v_view.right_content_h_view.right_content_v_view.right_ui_.more_button";
    var buttons = window.FindAllDescendants(cf => cf.ByControlType(ControlType.Button).And(cf.ByAutomationId(id)));
    Console.WriteLine($"buttonCount={buttons.Length}");
    if (buttons.Length != 1) return;
    var button = buttons[0];
    if (member)
    {
        var ancestor = button;
        for (var depth = 0; ancestor is not null && depth < 20; depth++, ancestor = ancestor.GetParent())
        {
            Console.WriteLine($"buttonAncestorDepth={depth}; type={ancestor.ControlType}; class={ancestor.ClassName}; id={ancestor.Properties.AutomationId.ValueOrDefault}; bounds={ancestor.BoundingRectangle}");
            if (ancestor.Properties.AutomationId.ValueOrDefault == "chat_message_page")
                foreach (var child in ancestor.FindAllChildren())
                    Console.WriteLine($"pageChildType={child.ControlType}; class={child.ClassName}; id={child.Properties.AutomationId.ValueOrDefault}; bounds={child.BoundingRectangle}");
        }
    }
    Console.WriteLine($"enabled={button.IsEnabled}; offscreen={button.Properties.IsOffscreen.ValueOrDefault}; invoke={button.Patterns.Invoke.IsSupported}; legacy={button.Patterns.LegacyIAccessible.IsSupported}");
    try
    {
        var available = button.TryGetClickablePoint(out var point);
        Console.WriteLine($"clickable={available}; inButton={available && button.BoundingRectangle.Contains(point)}; inWindow={available && window.BoundingRectangle.Contains(point)}");
        if (available)
        {
            var hit = automation.FromPoint(point);
            var matched = false;
            for (var depth = 0; hit is not null && depth < 20; depth++, hit = hit.GetParent())
                if (hit.Equals(button)) { matched = true; break; }
            Console.WriteLine($"hitMatchesButton={matched}");
        }
    }
    catch (Exception error)
    {
        Console.WriteLine($"probeError={error.GetType().Name}; hresult={unchecked((uint)error.HResult):X8}");
    }
    try
    {
        var bounds = button.BoundingRectangle;
        var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        var hit = automation.FromPoint(center);
        var matched = false;
        for (var depth = 0; hit is not null && depth < 20; depth++, hit = hit.GetParent())
            if (hit.Equals(button)) { matched = true; break; }
        Console.WriteLine($"centerHitMatchesButton={matched}");
    }
    catch (Exception error)
    {
        Console.WriteLine($"centerHitError={error.GetType().Name}; hresult={unchecked((uint)error.HResult):X8}");
    }
    var buttonBounds = button.BoundingRectangle;
    Console.WriteLine($"buttonBounds={buttonBounds}; windowBounds={window.BoundingRectangle}");
    MsaaProbe.Inspect(new Point(buttonBounds.Left + buttonBounds.Width / 2,
        buttonBounds.Top + buttonBounds.Height / 2), buttonBounds, member ? "添加" : "聊天信息");
    var verifyPoint = typeof(OwnerGroup).GetMethod("VerifyChatInfoPoint", BindingFlags.Static | BindingFlags.NonPublic)!;
    var verifyReason = typeof(OwnerGroup).GetMethod("VerifyGroupButtonPoint", BindingFlags.Static | BindingFlags.NonPublic)!;
    var buttonCenter = new Point(buttonBounds.Left + buttonBounds.Width / 2, buttonBounds.Top + buttonBounds.Height / 2);
    Console.WriteLine($"verificationReason={verifyReason.Invoke(null, [window, button, buttonCenter, member])}");
    Console.WriteLine($"outsideReason={verifyReason.Invoke(null, [window, button, new Point(buttonBounds.Right + 20, buttonCenter.Y), member])}");
    if (!member)
    {
        Console.WriteLine($"verifiedChatInfoPoint={verifyPoint.Invoke(null, [window, button, buttonCenter])}");
        Console.WriteLine($"verifiedOutsidePoint={verifyPoint.Invoke(null, [window, button, new Point(buttonBounds.Right + 20, buttonCenter.Y)])}");
    }
    else
    {
        var verifyMember = typeof(OwnerGroup).GetMethod("VerifyMemberAddPoint", BindingFlags.Static | BindingFlags.NonPublic)!;
        Console.WriteLine($"verifiedMemberPoint={verifyMember.Invoke(null, [window, button, buttonCenter])}");
        Console.WriteLine($"verifiedOutsidePoint={verifyMember.Invoke(null, [window, button, new Point(buttonBounds.Right + 20, buttonCenter.Y)])}");
    }
    try
    {
        var point = new Point(buttonBounds.Left + buttonBounds.Width / 2, buttonBounds.Top + buttonBounds.Height / 2);
        bool IsAncestor(FlaUI.Core.AutomationElements.AutomationElement candidate, FlaUI.Core.AutomationElements.AutomationElement element)
        {
            for (var depth = 0; element is not null && depth < 40; depth++, element = element.GetParent())
                if (candidate.Equals(element)) return true;
            return false;
        }
        var overlaps = window.FindAllDescendants().Where(element => element.Properties.IsOffscreen.IsSupported &&
            !element.Properties.IsOffscreen.Value && element.BoundingRectangle.Contains(point) &&
            !IsAncestor(element, button) && !IsAncestor(button, element)).ToArray();
        Console.WriteLine($"unrelatedVisibleOverlapCount={overlaps.Length}");
        foreach (var overlap in overlaps.Take(10))
        {
            Console.WriteLine($"overlapType={overlap.ControlType}; overlapClass={overlap.ClassName}; overlapBounds={overlap.BoundingRectangle}");
            var parent = overlap.GetParent();
            for (var depth = 0; parent is not null && depth < 5; depth++, parent = parent.GetParent())
                Console.WriteLine($"overlapParentType={parent.ControlType}; overlapParentClass={parent.ClassName}; overlapParentBounds={parent.BoundingRectangle}");
        }
    }
    catch (Exception error)
    {
        Console.WriteLine($"overlapProbeError={error.GetType().Name}; hresult={unchecked((uint)error.HResult):X8}");
    }
    try
    {
        var bounds = button.BoundingRectangle;
        var hit = System.Windows.Automation.AutomationElement.FromPoint(new System.Windows.Point(
            bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2));
        Console.WriteLine($"legacyCenterHit={(hit is null ? "none" : "available")}");
    }
    catch (Exception error)
    {
        Console.WriteLine($"legacyCenterHitError={error.GetType().Name}; hresult={unchecked((uint)error.HResult):X8}");
    }
    var area = window.BoundingRectangle;
    foreach (var (label, point) in new[] {
        ("desktop", new Point(0, 0)),
        ("window-title", new Point(area.Left + area.Width / 2, area.Top + 20)),
        ("window-body", new Point(area.Left + area.Width / 2, area.Top + area.Height / 2)) })
    {
        try { Console.WriteLine($"{label}Hit={(automation.FromPoint(point) is null ? "none" : "available")}"); }
        catch (Exception error) { Console.WriteLine($"{label}HitError={error.GetType().Name}; hresult={unchecked((uint)error.HResult):X8}"); }
    }
    return;
}

if (args.Length == 5 && args[0] == "--invite-dry-run")
{
    var bridge = Assembly.Load("WeChatBridge");
    var sessionType = bridge.GetType("BridgeSession", throwOnError: true)!;
    using var session = (IDisposable)sessionType.GetMethod("Open", BindingFlags.Static | BindingFlags.NonPublic)!
        .Invoke(null, [int.Parse(args[1]), null])!;
    var client = (WeChatClient)sessionType.GetProperty("Client", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(session)!;
    try
    {
        var members = await client.OwnerGroup.GetVisibleRecordedGroupMembers(args[2]);
        Console.WriteLine($"visibleMembers={members.Count}; customerPresent={members.Contains(args[4])}");
        var result = await client.OwnerGroup.AddVerifiedMemberByAlias(args[2], args[3], args[4],
            () => throw new InvalidOperationException("Dry run must never submit."));
        Console.WriteLine($"dryRunSuccess={result.Success} reason={result.Error}");
    }
    catch (InvalidOperationException error) when (error.Message == "Dry run must never submit.")
    {
        Console.WriteLine("dryRunSelectionVerified=True; invitation not submitted.");
    }
    return;
}

if (args.Length == 2 && args[0] == "--member-layout")
{
    using var automation = new UIA3Automation();
    var window = automation.FromHandle((IntPtr)long.Parse(args[1]));
    var pane = window.FindFirstDescendant(cf => cf.ByClassName("mmui::ChatRoomMemberInfoView"));
    var list = pane?.FindFirstDescendant(cf => cf.ByAutomationId("chat_member_list"));
    var members = list?.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem));
    Console.WriteLine($"pane={pane?.BoundingRectangle} list={list?.BoundingRectangle} class={list?.Properties.ClassName.ValueOrDefault} count={members?.Length}");
    foreach (var member in members ?? Array.Empty<FlaUI.Core.AutomationElements.AutomationElement>())
        Console.WriteLine($"member={member.BoundingRectangle}");
    return;
}

var worker = Assembly.Load("WeChatBridge").GetType("GroupWorker", throwOnError: true)!;
var map = worker.GetMethod("GroupCreationFailure", BindingFlags.Static | BindingFlags.NonPublic)!;
var cases = new (string? Error, string Expected)[]
{
    ("未找到匹配的应加入联系人。", "adviser-match-not-found"),
    ("找到多个同名的应加入联系人。", "adviser-match-ambiguous"),
    ("联系人选择控件不可用。", "adviser-toggle-unavailable"),
    ("未能确认联系人已选中。", "adviser-selection-unconfirmed"),
    ("联系人位置核验失败：overlap", "adviser-point-overlap"),
    ("联系人位置核验失败：foreground", "adviser-point-foreground"),
    ("联系人位置复核失败。", "adviser-point-final-check"),
    ("联系人位置核验失败：客户隐私", "other"),
    ("建群完成按钮位置核验失败：overlap", "confirm-point-overlap"),
    ("建群完成按钮位置复核失败。", "confirm-point-final-check"),
    ("建群完成按钮位置核验失败：客户隐私", "other"),
    ("没有找到当前私聊的添加成员按钮。", "add-member-button-missing"),
    ("未打开联系人选择窗口。", "member-picker-missing"),
    ("选择联系人窗口已经打开。", "member-picker-already-open"),
    ("点击 完成 按钮出错！", "confirm-button-missing"),
    ("建群确认后选择窗口仍未关闭，结果待核实。", "confirm-window-still-open"),
    ("customer name and private message", "other"),
    (null, "other")
};
foreach (var (error, expected) in cases)
{
    var actual = map.Invoke(null, [error]);
    if (!Equals(actual, expected))
        throw new InvalidOperationException($"Failure classification mismatch: expected {expected}, got {actual}");
}
Console.WriteLine($"Group diagnostics: {cases.Length} classifications passed.");

var buttonFailure = worker.GetMethod("GroupButtonFailure", BindingFlags.Static | BindingFlags.NonPublic)!;
var buttonCases = new (string? Error, string? Expected)[]
{
    ("建群打开聊天信息：按钮被遮挡或无法确认点击位置。", "button-chat-info-hit-test-failed"),
    ("建群重试打开联系人选择：按钮不可见或位置不在微信窗口内。", "button-picker-retry-not-visible"),
    ("建群打开聊天信息：客户姓名", null),
    (null, null)
};
foreach (var (error, expected) in buttonCases)
    if (!Equals(buttonFailure.Invoke(null, [error]), expected))
        throw new InvalidOperationException($"Button failure classification mismatch: {expected}");
Console.WriteLine($"Group button diagnostics: {buttonCases.Length} cases passed.");

var groupException = worker.GetMethod("GroupCreationException", BindingFlags.Static | BindingFlags.NonPublic)!;
var exceptionCases = new (Exception Error, string Expected)[]
{
    (new InvalidOperationException("建群打开聊天信息：按钮被遮挡或无法确认点击位置。"), "button-chat-info-hit-test-failed"),
    (new InvalidOperationException("private customer name"), "invalid-operation"),
    (new TimeoutException("private message"), "timeout"),
    (new Exception("private message"), "other")
};
foreach (var (error, expected) in exceptionCases)
    if (!Equals(groupException.Invoke(null, [error]), expected))
        throw new InvalidOperationException($"Creation exception classification mismatch: {expected}");
Console.WriteLine($"Group creation exceptions: {exceptionCases.Length} cases passed.");
var safeExceptionType = worker.GetMethod("SafeExceptionType", BindingFlags.Static | BindingFlags.NonPublic)!;
if (!Equals(safeExceptionType.Invoke(null, [new NullReferenceException("private content")]), "NullReferenceException"))
    throw new InvalidOperationException("Exception type diagnostic mismatch.");
Console.WriteLine("Group exception type diagnostic passed.");
var failureSite = worker.GetMethod("GroupFailureSiteFromMethods", BindingFlags.Static | BindingFlags.NonPublic)!;
var siteCases = new (string[] Methods, string Expected)[]
{
    (["<__ClickAddGroupButton>g__ClickVisibleButton|12_1", "CreateOwnerChatGroupCore"], "visible-button"),
    (["<__ClickAddGroupButton>g__Activate|12_2", "CreateOwnerChatGroupCore"], "activate-button"),
    (["_FindMemberAndClick", "CreateOwnerChatGroupCore"], "select-adviser"),
    (["private message"], "other")
};
foreach (var (methods, expected) in siteCases)
    if (!Equals(failureSite.Invoke(null, [methods]), expected))
        throw new InvalidOperationException($"Group failure site mismatch: {expected}");
Console.WriteLine($"Group failure sites: {siteCases.Length} cases passed.");
var clickFailureStep = worker.GetMethod("GroupClickFailureStep", BindingFlags.Static | BindingFlags.NonPublic)!;
var clickError = new UnauthorizedAccessException();
clickError.Data["group-click-step"] = "hit-test";
if (!Equals(clickFailureStep.Invoke(null, [clickError]), "hit-test"))
    throw new InvalidOperationException("Group click failure step mismatch.");
clickError.Data["group-click-step"] = "tree-verification";
if (!Equals(clickFailureStep.Invoke(null, [clickError]), "tree-verification"))
    throw new InvalidOperationException("Group tree verification failure must be identifiable.");
clickError.Data["group-click-step"] = "private data";
if (!Equals(clickFailureStep.Invoke(null, [clickError]), "other"))
    throw new InvalidOperationException("Group click failure step must not expose unrecognized data.");
Console.WriteLine("Group click failure step diagnostics passed.");
var safeDiagnostic = worker.GetMethod("SafeGroupDiagnostic", BindingFlags.Static | BindingFlags.NonPublic)!;
foreach (var (key, value, expected) in new[]
{
    ("group-click-action", "chat-info-retry", "chat-info-retry"),
    ("group-point-window", "same-window", "same-window"),
    ("group-foreground-window", "other-process", "other-process"),
    ("group-point-window", "private customer name", "other"),
    ("unknown-key", "same-window", "other")
})
{
    clickError.Data[key] = value;
    if (!Equals(safeDiagnostic.Invoke(null, [clickError, key]), expected))
        throw new InvalidOperationException($"Unsafe or incorrect group diagnostic for {key}.");
}
Console.WriteLine("Group click action and window relationship diagnostics passed.");

var fingerprint = typeof(OwnerGroup).GetMethod("ClassFingerprint", BindingFlags.Static | BindingFlags.NonPublic)!;
var privateClass = "customer@example.test";
var fingerprintValue = (string)fingerprint.Invoke(null, [privateClass])!;
if (fingerprintValue.Length != 12 || fingerprintValue.Any(c => !Uri.IsHexDigit(c)) ||
    fingerprintValue.Contains(privateClass) || !Equals(fingerprint.Invoke(null, [privateClass]), fingerprintValue) ||
    Equals(fingerprint.Invoke(null, ["another-class"]), fingerprintValue))
    throw new InvalidOperationException("Class fingerprints must be stable, distinct, and omit source text.");
Console.WriteLine("Group overlap class fingerprints passed.");

var renderer = typeof(OwnerGroup).GetMethod("IsFullWindowRenderer", BindingFlags.Static | BindingFlags.NonPublic)!;
var rendererCases = new (ControlType Type, string Class, bool Direct, bool Full, bool Expected)[]
{
    (ControlType.Pane, "MMUIRenderSubWindowHW", true, true, true),
    (ControlType.Pane, "MMUIRenderSubWindow", true, true, true),
    (ControlType.Pane, "MMUIRenderSubWindow", true, false, false),
    (ControlType.Pane, "MMUIRenderSubWindow", false, true, false),
    (ControlType.Button, "MMUIRenderSubWindow", true, true, false),
    (ControlType.Pane, "unknown", true, true, false)
};
foreach (var (type, className, direct, full, expected) in rendererCases)
    if (!Equals(renderer.Invoke(null, [type, className, direct, full]), expected))
        throw new InvalidOperationException("Renderer verification must reject unknown or incomplete layers.");
Console.WriteLine($"Group renderer verification: {rendererCases.Length} cases passed.");

var inviteFailure = worker.GetMethod("GroupInvitationFailure", BindingFlags.Static | BindingFlags.NonPublic)!;
var invitationCases = new (string? Error, string Expected)[]
{
    ("Could not locate the member grid.", "member-grid-unavailable"),
    ("The member grid layout could not be verified.", "member-grid-layout"),
    ("The add member control is outside the verified row.", "add-control-outside-row"),
    ("Could not open the member picker.", "member-picker-unavailable"),
    ("The member search did not uniquely match.", "member-search-ambiguous"),
    ("The selected member could not be verified.", "member-selection-unconfirmed"),
    ("The add button is unavailable.", "add-confirm-unavailable"),
    ("private customer name", "other"),
    (null, "other")
};
foreach (var (error, expected) in invitationCases)
{
    if (!Equals(inviteFailure.Invoke(null, [error]), expected))
        throw new InvalidOperationException($"Invitation failure classification mismatch: {expected}");
}
Console.WriteLine($"Group invitation diagnostics: {invitationCases.Length} classifications passed.");

var failureState = worker.GetMethod("GroupFailureState", BindingFlags.Static | BindingFlags.NonPublic)!;
var failureCases = new (bool Granted, bool Clicked, bool Created, bool Welcomed, string Expected)[]
{
    (false, false, false, false, "cancelled"),
    (true, false, false, false, "notStarted"),
    (true, true, false, false, "uncertain"),
    (true, true, true, false, "welcomeFailed"),
    (true, true, true, true, "renameFailed")
};
foreach (var (granted, clicked, created, welcomed, expected) in failureCases)
{
    if (!Equals(failureState.Invoke(null, [granted, clicked, created, welcomed]), expected))
        throw new InvalidOperationException($"Group failure state mismatch: {expected}");
}
Console.WriteLine($"Group confirmation stages: {failureCases.Length} cases passed.");

var windows = Assembly.Load("WeChatBridge").GetType("WeChatWindows", throwOnError: true)!;
var expand = windows.GetMethod("ExpandedBounds", BindingFlags.Static | BindingFlags.NonPublic)!;
var layouts = new (Rectangle Window, Rectangle WorkArea, uint Dpi, bool Fill)[]
{
    (new Rectangle(100, 80, 600, 500), new Rectangle(0, 0, 1920, 1040), 96, false),
    (new Rectangle(-1500, 20, 600, 500), new Rectangle(-1920, 0, 1920, 1040), 144, false),
    (new Rectangle(2600, -800, 500, 450), new Rectangle(1920, -1080, 1600, 900), 120, true),
    (new Rectangle(1900, 1000, 500, 400), new Rectangle(0, 0, 1920, 1040), 192, false),
};
foreach (var (window, workArea, dpi, fill) in layouts)
{
    var result = (Rectangle)expand.Invoke(null, [window, workArea, dpi, fill])!;
    if (!workArea.Contains(result) || result.Width <= 0 || result.Height <= 0
        || (fill && result.Width != workArea.Width))
        throw new InvalidOperationException($"Expanded window is outside its display: {result}");
}
Console.WriteLine($"Window layouts: {layouts.Length} display and DPI cases passed.");
