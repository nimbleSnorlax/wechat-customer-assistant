using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using Microsoft.Extensions.DependencyInjection;
using WeAutoCommon.Enums;
using WeAutoCommon.Models;
using WeChatAuto.Components;
using WeChatAuto.Services;
using WeChatAuto.Utils;

internal sealed class BridgeSession : IDisposable
{
    private readonly IServiceProvider services;
    internal WeChatClient Client { get; }

    private BridgeSession(IServiceProvider services, WeChatClient client)
    {
        this.services = services;
        Client = client;
    }

    internal static BridgeSession Open(int? processId = null, string? expectedAlias = null)
    {
        var selected = processId ?? WeChatWindows.LoggedInProcess()
            ?? throw new InvalidOperationException("Open one authenticated WeChat client.");
        // Each bridge session owns the services it disposes. The SDK's internal provider is shared for the process.
        var services = WeAutomation.Initialize(new ServiceCollection(), options =>
        {
            options.ConfigureDesktopEnvironment = false;
            options.IsForceOpenUITree = false;
            options.IsOptimizeMainWindowLayout = true;
            options.EnableRecordVideo = false;
            options.EnableOCR = false;
            options.UseDatabaseRead = false;
        }).BuildServiceProvider();
        try
        {
            var factory = services.GetRequiredService<WeChatClientFactory>();
            if (expectedAlias is not null)
                WeChatWindows.TryExpandCompactWindow(selected, requireCompactChat: true);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return new BridgeSession(services, factory.ConnectMainWindow(selected, expectedAlias));
                }
                catch (WeChatClientFactory.AccountVerificationException error)
                    when (attempt < 2 && error.Reason == "sidebar-avatar-unavailable")
                {
                    if (!WeChatWindows.TryExpandCompactWindow(selected, fillWorkArea: attempt != 0)
                        && (attempt != 0 || !WeChatWindows.TryExpandCompactWindow(selected, fillWorkArea: true)))
                        throw;
                }
            }
        }
        catch
        {
            (services as IDisposable)?.Dispose();
            throw;
        }
    }

    internal static async Task<FriendInfo?> FindContact(WeChatClient client, string name)
    {
        var header = await client.GetTitle();
        if (header.Title != name || header.HeaderType is not (ChatType.好友 or ChatType.企业微信))
        {
            await EnsureConversationList(client);
            if (!await client.SearchFriend(name)) { GroupWorker.TraceWorker("Contact lookup: conversation not found."); return null; }
            header = await client.GetTitle();
        }
        if (header.HeaderType is not (ChatType.好友 or ChatType.企业微信) || header.Title != name)
        {
            GroupWorker.TraceWorker("Contact lookup: conversation header does not match.");
            return null;
        }
        var contact = await client.MessageMonitor.ReadCurrentFriendInfo(header);
        if (contact is null) GroupWorker.TraceWorker("Contact lookup: profile could not be read.");
        return contact;
    }

    internal static async Task EnsureConversationList(WeChatClient client)
    {
        var window = client.MainWindow;
        bool Visible() => window.FindFirstDescendant(condition => condition.ByControlType(ControlType.List)
            .And(condition.ByAutomationId("session_list")))
            ?.Properties.IsOffscreen.ValueOrDefault == false;
        if (Visible()) return;
        var pid = window.Properties.ProcessId.Value;
        if (!WeChatWindows.IsForeground(pid)) throw new OperationCanceledException("WeChat is not in the foreground.");

        if (WeChatWindows.TryExpandCompactWindow(pid) && await WaitForList()) return;

        // In the compact layout the chat tab can already be selected while the list is hidden.
        var back = window.FindFirstDescendant(condition => condition.ByControlType(ControlType.Button)
            .And(condition.ByClassName("mmui::ChatBackwardView")).And(condition.ByAutomationId("button")));
        if (Usable(back))
        {
            SupperMouseKey.CheckDesktopInput();
            Activate(back!);
            if (await WaitForList()) return;
        }

        var navigation = WeChatAction.FindNavigationBar(window);
        var chats = navigation?.FindFirstChild(condition => condition.ByControlType(ControlType.Button).And(
            condition.ByName("微信").Or(condition.ByName("聊天")).Or(condition.ByName("Chats"))
                .Or(condition.ByName("WeChat")).Or(condition.ByName("Weixin"))));
        if (Usable(chats))
        {
            SupperMouseKey.CheckDesktopInput();
            Activate(chats!);
            if (await WaitForList()) return;
        }
        if (WeChatWindows.TryExpandCompactWindow(pid, fillWorkArea: true) && await WaitForList()) return;
        throw new InvalidOperationException("WeChat did not expose its conversation list.");

        static bool Usable(AutomationElement? button) =>
            button?.IsEnabled == true && !button.Properties.IsOffscreen.ValueOrDefault;

        static void Activate(AutomationElement button)
        {
            if (button.Patterns.Invoke.TryGetPattern(out var invoke)) invoke.Invoke();
            else button.Click();
        }

        async Task<bool> WaitForList()
        {
            for (var attempt = 0; attempt < 15; attempt++)
            {
                if (Visible()) return true;
                if (!WeChatWindows.IsForeground(pid))
                    throw new OperationCanceledException("WeChat is not in the foreground.");
                await Task.Delay(150);
            }
            return Visible();
        }
    }

    private static bool ValidAlias(string value) => Regex.IsMatch(value ?? "", @"\A[A-Za-z0-9_-]{1,60}\z");

    internal async Task<object> SearchContacts(string? query)
    {
        var owner = Client.Alias;
        if (!ValidAlias(owner)) throw new InvalidOperationException("The WeChat account could not be identified.");

        string? name = query;
        FriendInfo? match;
        if (query is null)
        {
            var header = await Client.GetTitle();
            name = header.Title?.Trim();
            match = header.HeaderType is ChatType.好友 or ChatType.企业微信 &&
                name is { Length: > 0 and <= 80 }
                    ? await Client.MessageMonitor.ReadCurrentFriendInfo(header)
                    : null;
        }
        else
        {
            match = await FindContact(Client, query);
        }

        var people = match is not null && ValidAlias(match.WxId) &&
            !match.WxId.Equals(owner, StringComparison.OrdinalIgnoreCase) && name is { Length: > 0 and <= 80 }
                ? new object[] { new { id = $"uia:{owner}:{match.WxId}", name } }
                : Array.Empty<object>();
        return new { name = Client.NickName, people };
    }

    internal async Task<object> ReadTagDirectory()
    {
        var owner = Client.Alias;
        if (!ValidAlias(owner)) throw new InvalidOperationException("The WeChat account could not be identified.");
        var labels = await ContactTagCatalog.Read(Client);
        var directory = labels.Length == 0 ? [] : await Client.GetAllFriends(false);
        var people = directory
            .Where(contact => contact.ChatType is ChatType.好友 or ChatType.企业微信)
            .Select(contact => (contact, Name: (string.IsNullOrWhiteSpace(contact.MemoName) ? contact.NickName : contact.MemoName).Trim()))
            .GroupBy(item => item.Name, StringComparer.Ordinal)
            .Where(group => group.Key.Length is > 0 and <= 80 && group.Count() == 1)
            .Select(group => group.Single())
            .Where(item => ValidAlias(item.contact.WxId) && !owner.Equals(item.contact.WxId, StringComparison.OrdinalIgnoreCase))
            .Select(item => new { id = $"uia:{owner}:{item.contact.WxId}", name = item.Name,
                tags = item.contact.Lable.Select(tag => tag.Trim()).Intersect(labels, StringComparer.Ordinal).ToArray() })
            .DistinctBy(item => item.id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new { owner, labels, people, includesUntagged = true };
    }

    public void Dispose() => (services as IDisposable)?.Dispose();
}
