using System;
using System.Reflection;
using System.Drawing;
using System.Linq;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using WeChatAuto.Components;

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
