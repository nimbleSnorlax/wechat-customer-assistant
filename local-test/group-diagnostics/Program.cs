using System;
using System.Reflection;

var worker = Assembly.Load("WeChatBridge").GetType("GroupWorker", throwOnError: true)!;
var map = worker.GetMethod("GroupCreationFailure", BindingFlags.Static | BindingFlags.NonPublic)!;
var cases = new (string? Error, string Expected)[]
{
    ("未找到匹配的应加入联系人。", "adviser-match-not-found"),
    ("找到多个同名的应加入联系人。", "adviser-match-ambiguous"),
    ("联系人选择控件不可用。", "adviser-toggle-unavailable"),
    ("未能确认联系人已选中。", "adviser-selection-unconfirmed"),
    ("没有找到当前私聊的添加成员按钮。", "add-member-button-missing"),
    ("点击 完成 按钮出错！", "confirm-button-missing"),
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
