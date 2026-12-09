using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Exceptions;
using FlaUI.Core.Input;
using TextBox = FlaUI.Core.AutomationElements.TextBox;
using WeAutoCommon.Enums;
using WeAutoCommon.Models;
using WeChatAuto.Components;
using WeChatAuto.Extentions;
using WeChatAuto.Exceptions;
using WeChatAuto.Models;
using WeChatAuto.Options;
using WeChatAuto.Services;
using WeChatAuto.Utils;

internal static class GroupWorker
{
    private sealed record Contact(string Id, string Name, string Alias);
    private sealed record Assignment(string Id, string Name, string Alias, Contact Adviser)
    {
        public Contact Customer => new(Id, Name, Alias);
    }

    private sealed record Config(bool Enabled, bool Ready, bool GroupReady, bool ReplyReady,
        string Revision, string OwnerAlias, Assignment[] Customers, Contact[] ReplyTargets,
        string[]? ReplyTags, string? ReplyTagRule, bool BackgroundReceive, int? WeChatProcessId, bool ConnectionChecking,
        long? WeChatWindowHandle, bool GroupMayFinish, bool ReplyMayFinish);
    private sealed record Candidate(string CustomerId, string EventId, string Message, string LastTextHash,
        string? GroupCustomerId = null, string? ReplyCustomerId = null,
        string? HoldText = null, bool ResumeReply = false, int TrailingImages = 0);
    private sealed record FocusDecision(bool Allowed);
    private sealed record AnchorDecision(bool Matches, string? Reason);
    private sealed record DeliveryDecision(bool Allowed, string? ImagePath);
    private sealed record ReplyRecovery(string ContactId, string TextSha256, long ExpiresAt);
    private sealed record ReplyPlan(string Id, string Text);
    private sealed record ReplyDecision(ReplyPlan? Plan, bool Retry = false);
    private sealed record HoldDecision(string? Text);
    private sealed record Plan(string Id, string GroupName, string Welcome, string AdviserId,
        string? Mode = null, string? GroupId = null);
    private sealed record Decision(Plan? Plan);
    private sealed record RenameRecoveryPlan(string Id, string GroupId, string CurrentName, string RequestedName,
        Contact Customer, Contact Adviser, string Revision);
    private sealed record RenameRecoveryDecision(RenameRecoveryPlan? Plan);
    private sealed record ResultStatus(bool Ok);
    private sealed record InviteResult(bool Confirmed);
    internal sealed record GroupProgress(string State, string[]? Members = null, string? GroupName = null);
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private const int ContextMessages = 4;
    private static readonly TimeSpan BackgroundPollInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan LookupNoticeDelay = TimeSpan.FromSeconds(6);

    public static async Task<int> Run(int port, bool background = false)
    {
        var token = Environment.GetEnvironmentVariable("WECHAT_GROUP_WORKER_TOKEN");
        if (string.IsNullOrWhiteSpace(token) || port is < 1 or > 65535) return 1;
        using var api = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(4)
        })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/api/group-worker/"),
            Timeout = TimeSpan.FromSeconds(85)
        };
        api.DefaultRequestHeaders.Add("X-WeChat-Worker", token);
        using var stopping = new CancellationTokenSource();
        Config? config = null;
        var stage = "read-config";
        try
        {
            if (background)
                return await RunBackground(api, stopping.Token, step => stage = step);
            stage = "resolve-config";
            config = await api.GetFromJsonAsync<Config>("config?resolve=1");
            if (config is null || !config.Ready || config.BackgroundReceive) return 0;
            stage = "connect-wechat";
            if (WeChatWindows.CountLoggedIn() != 1)
            {
                await SetStates(api, config, "disconnected");
                return 1;
            }
            if (!WeChatWindows.IsForeground())
            {
                await SetStates(api, config, "paused");
                return 0;
            }
            SupperMouseKey.CanUseDesktopInput = WeChatWindows.IsForeground;
            using var session = BridgeSession.Open();
            var client = session.Client;
            if (!string.Equals(client.Alias, config.OwnerAlias, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The local history account and current WeChat account do not match.");
            stage = "verify-contacts";

            var replyTargets = config.ReplyTargets.ToDictionary(item => item.Id, StringComparer.Ordinal);
            var repliesByName = config.ReplyTargets.ToDictionary(item => item.Name, StringComparer.Ordinal);
            var groupsByName = config.Customers.ToDictionary(item => item.Name, StringComparer.Ordinal);
            var clients = config.Customers.Select(item => item.Customer).Concat(replyTargets.Values)
                .GroupBy(item => item.Name, StringComparer.Ordinal)
                .Where(items => items.Select(item => item.Alias).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                .ToDictionary(items => items.Key, items => items.First(), StringComparer.Ordinal);
            if (clients.Count == 0) throw new InvalidOperationException("No configured contact can be uniquely verified.");
            var namesById = clients.Values.ToDictionary(item => item.Id, item => item.Name, StringComparer.Ordinal);
            var seen = new HashSet<string>();
            var baselineDates = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            var recovery = ReadRecovery();
            Candidate? missed = null;
            foreach (var contact in clients.Values)
            {
                await VerifyContact(client, contact);
                stage = "baseline-messages";
                var recent = await ReadLatest(client, contact.Name);
                baselineDates[contact.Id] = recent.Select(message => message.SendDate).DefaultIfEmpty().Max();
                foreach (var previous in recent)
                {
                    if (Incoming(previous))
                        seen.Add(MessageFingerprint(config.OwnerAlias, contact.Id, previous));
                }
                if (recovery?.ContactId == contact.Id && replyTargets.ContainsKey(contact.Id)
                    && recent.LastOrDefault() is { MessageType: MessageType.文字 } last && last.Who == contact.Name
                    && TextHash(last.Message) == recovery.TextSha256)
                    missed = new Candidate(contact.Id, MessageFingerprint(config.OwnerAlias, contact.Id, last),
                        last.Message, recovery.TextSha256);
            }
            var pending = Channel.CreateBounded<Candidate>(new BoundedChannelOptions(24)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            var options = new MessageMonitorOptions
            {
                FetchImage = false, FetchVideo = false, FetchAttachment = false, FetchFriendInfo = false,
                ClickRedEnvelope = false, ContextFetchNumber = ContextMessages, IsRiskPrevention = false,
                MonitorSelectedConversation = true
            };
            stage = "register-listener";
            await client.AddMessageListener(clients.Keys.ToArray(), context =>
            {
                // The SDK invokes this callback on its UI worker. Only queue work here.
                if (clients.TryGetValue(context.Who, out var contact))
                {
                    // WeChat timestamps can be inherited from an earlier bubble in the same chat.
                    var fresh = context.NewMessages.Where(message => Incoming(message)
                            && (message.SendDate == default || message.SendDate >= baselineDates[contact.Id]))
                        .Select(message => (Id: MessageFingerprint(config.OwnerAlias, contact.Id, message), Text: message.Message.Trim()))
                        .Where(message => seen.Add(message.Id)).TakeLast(ContextMessages).ToArray();
                    if (fresh.Length > 0)
                    {
                        var content = string.Join("\n", fresh.Select(message => message.Text));
                        pending.Writer.TryWrite(new Candidate(contact.Id, fresh[^1].Id,
                            content.Length > 2800 ? content[^2800..] : content, TextHash(fresh[^1].Text)));
                        TraceWorker("New incoming text queued.");
                    }
                }
                return Task.CompletedTask;
            }, IsOpenMonitor: false, userToken: stopping.Token, options: options);
            TraceWorker("Listener registered.");
            if (recovery is not null) TraceWorker(missed is null ? "Recovered incoming message could not be verified." : "Verified incoming message queued for recovery.");
            if (missed is not null) pending.Writer.TryWrite(missed);

            var handling = Task.Run(async () =>
            {
                await foreach (var item in pending.Reader.ReadAllAsync(stopping.Token))
                {
                    var name = namesById[item.CustomerId];
                    var grouped = config.GroupReady && groupsByName.TryGetValue(name, out var assignment)
                        && await HandleCandidate(api, client, config, item with { CustomerId = assignment.Id }, stopping.Token);
                    if (!grouped && repliesByName.TryGetValue(name, out var contact))
                    {
                        stage = "reply";
                        await HandleReply(api, client, config, contact, item with { CustomerId = contact.Id }, stopping.Token);
                    }
                }
            });
            try
            {
                int missingWindowChecks = 0;
                while (!handling.IsCompleted)
                {
                    missingWindowChecks = WeChatWindows.CountLoggedIn() == 1 ? 0 : missingWindowChecks + 1;
                    if (missingWindowChecks >= 3)
                    {
                        await SetStates(api, config, "disconnected");
                        return 1;
                    }
                    if (!await StillCurrent(api, config.Revision))
                    {
                        await SetStates(api, config, "stopped");
                        return 0;
                    }
                    if (!WeChatWindows.IsForeground())
                    {
                        await SetStates(api, config, "paused");
                        return 0;
                    }
                    await SetStates(api, config, "running");
                    await Task.WhenAny(handling, Task.Delay(8000));
                }
                await handling;
                return 0;
            }
            finally
            {
                await stopping.CancelAsync();
                try { await handling; }
                catch (OperationCanceledException) { }
            }
        }
        catch (Exception error)
        {
            TraceWorkerError(stage, error);
            try
            {
                if (config is not null)
                    await SetStates(api, config, error is OperationCanceledException ? "paused" : "error");
            }
            catch (Exception) { }
            return 1;
        }
    }

    private static async Task<int> RunBackground(HttpClient api, CancellationToken stopping,
        Action<string> setStage)
    {
        Config? config = null;
        var stage = "read-config";
        var nextRenameCheck = DateTime.MinValue;
        void ReportStage(string value)
        {
            stage = value;
            setStage(value);
        }
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                ReportStage("read-config");
                var current = await ReadWorkerState<Config>(api, "config", stopping);
                if (current is not { Ready: true, BackgroundReceive: true }
                    || config is not null && current.Revision != config.Revision)
                    break;
                config = current;
                if (current.ConnectionChecking)
                    await SetStates(api, config, "wechat_checking");
                else
                {
                    if (await ProcessBackgroundMessage(api, current, stopping, ReportStage)) continue;
                    if (current.GroupReady && DateTime.UtcNow >= nextRenameCheck && WeChatWindows.IsDesktopIdle()
                        && current.WeChatProcessId is int pid)
                    {
                        nextRenameCheck = DateTime.UtcNow.AddMinutes(1);
                        await ProcessRenameRecovery(api, current, pid, stopping);
                    }
                }
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Forbidden)
            {
                // Rebinding the signed-in account invalidates this worker's loopback token.
                TraceWorkerError(stage, error);
                return 0;
            }
            catch (Exception error) when (WorkbenchInterrupted(error, stopping))
            {
                TraceWorkerError(stage, error);
                try { if (config is not null) await SetStates(api, config, "receive_retrying"); }
                catch (Exception statusError) when (WorkbenchInterrupted(statusError, stopping)) { }
            }
            await Task.Delay(BackgroundPollInterval, stopping);
        }
        if (config is not null) await SetStates(api, config, "stopped");
        return 0;
    }

    private static async Task ProcessRenameRecovery(HttpClient api, Config config, int pid, CancellationToken stopping)
    {
        RenameRecoveryPlan? plan = null;
        var completed = false;
        try
        {
            if (WeChatWindows.LoggedInProcess() != pid || !WeChatWindows.IsDesktopIdle()) return;
            using (var response = await SendJson(api, "rename-claim", new { config.Revision }, stopping))
            {
                response.EnsureSuccessStatusCode();
                plan = (await response.Content.ReadFromJsonAsync<RenameRecoveryDecision>(cancellationToken: stopping))?.Plan;
            }
            if (plan is null) return;
            TraceWorker("Group rename recovery: claimed recorded group.");
            if (!WeChatWindows.IsDesktopIdle()) return;
            if (!WeChatWindows.IsMainForeground(pid, config.WeChatWindowHandle)
                && !WeChatWindows.TryFocusLoggedIn(pid, config.WeChatWindowHandle, waitForIdle: true)) return;
            if (!WeChatWindows.IsMainForeground(pid, config.WeChatWindowHandle)) return;
            var resolved = await ReadWorkerState<Config>(api, "config?resolve=1", stopping);
            if (resolved is not { GroupReady: true, ConnectionChecking: false } || resolved.Revision != config.Revision
                || resolved.WeChatProcessId != pid || string.IsNullOrWhiteSpace(resolved.OwnerAlias)) return;
            SupperMouseKey.CanUseDesktopInput = () => WeChatWindows.IsForeground(pid);
            using var session = BridgeSession.Open(pid, resolved.OwnerAlias);
            var client = session.Client;
            if (!string.Equals(client.Alias, resolved.OwnerAlias, StringComparison.OrdinalIgnoreCase)) return;
            async Task<bool> Authorized()
            {
                if (!await StillCurrent(api, config.Revision, stopping, finishing: "group")
                    || !WeChatWindows.IsMainForeground(pid, config.WeChatWindowHandle)) return false;
                using var verify = await SendJson(api, "rename-verify", plan, stopping);
                verify.EnsureSuccessStatusCode();
                return (await verify.Content.ReadFromJsonAsync<FocusDecision>(cancellationToken: stopping))?.Allowed == true;
            }
            if (!await Authorized()) return;
            if (await client.GetOnlyTitle() != plan.CurrentName && !await client.Conversations.Search(plan.CurrentName))
                throw new InvalidOperationException("The recorded group could not be opened for rename recovery.");
            TraceWorker("Group rename recovery: checking group members.");
            if (!await Authorized() || !await RenameVerifiedGroup(client, plan.CurrentName, plan.RequestedName,
                    plan.Customer.Name, plan.Adviser.Name, Authorized))
                throw new InvalidOperationException("The recorded group rename could not be verified.");
            using var result = await SendJson(api, "rename-complete", plan, stopping);
            result.EnsureSuccessStatusCode();
            if ((await result.Content.ReadFromJsonAsync<ResultStatus>(cancellationToken: stopping))?.Ok != true)
                throw new InvalidOperationException("The completed group rename could not be recorded.");
            completed = true;
            TraceWorker("Group rename recovery: verified and completed.");
        }
        catch (Exception error)
        {
            TraceWorkerError("group-rename-recovery", error);
        }
        finally
        {
            if (plan is not null && !completed)
            {
                try { using var response = await SendJson(api, "rename-release", new { plan.Id }, CancellationToken.None); }
                catch (Exception error) { TraceWorkerError("group-rename-release", error); }
            }
        }
    }

    private static async Task<bool> ProcessBackgroundMessage(HttpClient api, Config config, CancellationToken stopping,
        Action<string> setStage)
    {
        setStage("read-background-message");
        var incoming = await ReadWorkerState<Candidate>(api, "background-message?revision=" + config.Revision, stopping);
        if (incoming is null)
        {
            await SetStates(api, config, "background");
            return false;
        }
        TraceWorker($"Worker stage: received group={incoming.GroupCustomerId is not null}, reply={incoming.ReplyCustomerId is not null}, resume={incoming.ResumeReply}, images={incoming.TrailingImages}.");

        setStage("detect-wechat");
        if (config.WeChatProcessId is not int wechatProcess)
        {
            await SetStates(api, config, "wechat_checking");
            return false;
        }
        if (!WeChatWindows.IsMainForeground(wechatProcess, config.WeChatWindowHandle))
        {
            using var response = await SendJson(api, "background-focus",
                new { incoming.CustomerId, incoming.EventId, incoming.ResumeReply, config.Revision }, stopping);
            response.EnsureSuccessStatusCode();
            var decision = await response.Content.ReadFromJsonAsync<FocusDecision>(cancellationToken: stopping);
            if (decision?.Allowed == true && !WeChatWindows.IsMainForeground(wechatProcess, config.WeChatWindowHandle)
                && !WeChatWindows.TryFocusLoggedIn(wechatProcess, config.WeChatWindowHandle, waitForIdle: true))
                TraceWorker("Could not bring WeChat to the foreground; keeping the message pending.");
        }
        if (!WeChatWindows.IsMainForeground(wechatProcess, config.WeChatWindowHandle))
        {
            if (config.ReplyReady)
                await Post(api, "state", new { kind = "reply", state = incoming.ReplyCustomerId is null
                    && incoming.GroupCustomerId is not null ? "background" : "reply_pending" });
            if (config.GroupReady)
                await Post(api, "state", new { kind = "group", state = incoming.GroupCustomerId is null
                    ? "background" : "reply_pending" });
            return false;
        }
        setStage("resolve-contacts");
        Config? resolved;
        var lookup = "config?resolve=1&event=" + Uri.EscapeDataString(incoming.EventId);
        if (incoming.ResumeReply) lookup += "&resume=1";
        try { resolved = await ReadWorkerState<Config>(api, lookup, stopping); }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            TraceWorkerError("resolve-contacts", error);
            await DeferBackgroundMessage(api, config, incoming, "reply", "contact_retrying");
            return false;
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Conflict)
        {
            TraceWorkerError("resolve-contacts", error);
            await SetStates(api, config, "wechat_checking");
            return false;
        }
        if (resolved is not { Ready: true, BackgroundReceive: true, ConnectionChecking: false }
            || resolved.Revision != config.Revision || resolved.WeChatProcessId != wechatProcess
            || !WeChatWindows.IsMainForeground(wechatProcess, resolved.WeChatWindowHandle))
            return false;
        var groupId = incoming.GroupCustomerId;
        var replyId = incoming.ReplyCustomerId ?? (groupId is null ? incoming.CustomerId : null);
        var assignment = resolved.Customers.SingleOrDefault(target => target.Id == groupId);
        var contact = resolved.ReplyTargets.SingleOrDefault(target => target.Id == replyId);
        TraceWorker($"Worker stage: resolved group={assignment is not null}, reply={contact is not null}.");
        if (assignment is null && contact is null)
        {
            await Post(api, "background-ack", new { incoming.CustomerId, incoming.EventId });
            return true;
        }

        SupperMouseKey.CanUseDesktopInput = () => WeChatWindows.IsForeground(wechatProcess);
        var kind = assignment is null ? "reply" : "group";
        var accountVerified = false;
        setStage("connect-wechat");
        try
        {
            if (WeChatWindows.LoggedInProcess() != wechatProcess)
            {
                await DeferBackgroundMessage(api, config, incoming, null, "wechat_checking");
                return false;
            }
            using var session = BridgeSession.Open(wechatProcess, resolved.OwnerAlias);
            if (!string.Equals(session.Client.Alias, resolved.OwnerAlias, StringComparison.OrdinalIgnoreCase))
            {
                TraceWorker("The local history account and current WeChat account do not match.");
                await DeferBackgroundMessage(api, config, incoming, null, "wechat_checking");
                return false;
            }
            accountVerified = true;
            TraceWorker("Worker stage: account-verified.");
            var grouped = false;
            if (assignment is not null)
            {
                setStage("verify-and-group");
                await Post(api, "state", new { kind = "group", state = "grouping" });
                grouped = await HandleCandidate(api, session.Client, resolved,
                    incoming with { CustomerId = assignment.Id }, stopping);
                TraceWorker($"Worker stage: group-finished handled={grouped}.");
            }
            if (!grouped && contact is not null)
            {
                kind = "reply";
                setStage("verify-and-reply");
                await Post(api, "state", new { kind, state = "replying" });
                if (!await HandleReply(api, session.Client, resolved, contact,
                    incoming with { CustomerId = contact.Id }, stopping, wechatProcess))
                    return false;
            }
            await Post(api, "background-ack", new { incoming.CustomerId, incoming.EventId });
            TraceWorker("Worker stage: queue-acknowledged.");
            return true;
        }
        catch (Exception error) when (DesktopInterrupted(error, stopping))
        {
            TraceWorkerError(accountVerified ? $"verify-and-{kind}" : "connect-wechat", error);
            if (!accountVerified)
            {
                await DeferBackgroundMessage(api, config, incoming, null, "wechat_checking");
                return false;
            }
            await DeferBackgroundMessage(api, config, incoming, kind,
                WeChatWindows.IsForeground(wechatProcess) ? "contact_retrying" : "reply_pending");
            return false;
        }
    }

    private static async Task DeferBackgroundMessage(HttpClient api, Config config, Candidate incoming, string? kind, string state)
    {
        await Post(api, "background-defer", new { incoming.CustomerId, incoming.EventId, incoming.ResumeReply, config.Revision, kind });
        if (kind is null)
            await SetStates(api, config, state);
        else
            await Post(api, "state", new { kind, state });
    }

    private static bool WorkbenchInterrupted(Exception error, CancellationToken stopping) =>
        !stopping.IsCancellationRequested && (TransportInterrupted(error) || error is HttpRequestException http
            && (http.StatusCode == HttpStatusCode.Conflict || (int)http.StatusCode.GetValueOrDefault() >= 500));

    private static bool TransportInterrupted(Exception error) => error is IOException
        or HttpRequestException { StatusCode: null } or OperationCanceledException { InnerException: TimeoutException };

    private static bool DesktopInterrupted(Exception error, CancellationToken stopping) =>
        error is FlaUIException or COMException or InvalidOperationException or WechatNotSupportUITreeException
            or WechatClientNotExistException or WechatNotOpenedException
        || !stopping.IsCancellationRequested && error is OperationCanceledException and not { InnerException: TimeoutException };

    private static async Task<FriendInfo> VerifyContact(WeChatClient client, Contact expected)
    {
        SupperMouseKey.CheckDesktopInput();
        var selected = await BridgeSession.FindContact(client, expected.Name);
        if (selected is null || !string.Equals(selected.WxId, expected.Alias, StringComparison.OrdinalIgnoreCase))
        {
            if (selected is not null) TraceWorker("Contact lookup: account ID did not match.");
            throw new InvalidOperationException("The configured contact is not uniquely verifiable.");
        }
        TraceWorker("Worker stage: contact-verified.");
        return selected;
    }

    private static bool Incoming(SimpleMessageBubble message) =>
        message.MessageType == MessageType.文字
        && !string.IsNullOrWhiteSpace(message.Who) && message.Who is not ("我" or "系统")
        && !string.IsNullOrWhiteSpace(message.Message);

    private static async Task<T?> ReadWorkerState<T>(HttpClient api, string path, CancellationToken stopping)
    {
        try
        {
            return await api.GetFromJsonAsync<T>(path, stopping);
        }
        catch (Exception error) when (!stopping.IsCancellationRequested && TransportInterrupted(error))
        {
            TraceWorker("Local workbench read interrupted; retrying.");
            await Task.Delay(TimeSpan.FromSeconds(1), stopping);
            return await api.GetFromJsonAsync<T>(path, stopping);
        }
    }

    private static async Task<bool> StillCurrent(HttpClient api, string revision, CancellationToken stopping = default,
        string? finishing = null)
    {
        var state = await ReadWorkerState<Config>(api, "config", stopping);
        var current = state is { ConnectionChecking: false } && state.Revision == revision
            && (state.Ready || finishing == "group" && state.GroupMayFinish || finishing == "reply" && state.ReplyMayFinish);
        if (!current)
            TraceWorker($"Worker stage: current-check-failed missing={state is null}, checking={state?.ConnectionChecking}, revision-match={state?.Revision == revision}, ready={state?.Ready}, reply-may-finish={state?.ReplyMayFinish}.");
        return current;
    }

    private static async Task Post(HttpClient api, string path, object data)
    {
        try
        {
            using var response = await SendJson(api, path, data);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception error) when (path is "state" or "background-ack" && TransportInterrupted(error))
        {
            TraceWorkerError(path, error);
            await Task.Delay(TimeSpan.FromSeconds(1));
            using var response = await SendJson(api, path, data);
            response.EnsureSuccessStatusCode();
        }
    }

    private static async Task<HttpResponseMessage> SendJson(HttpClient api, string path, object data,
        CancellationToken stopping = default)
    {
        using var content = new StringContent(JsonSerializer.Serialize(data, WebJson), Encoding.UTF8, "application/json");
        return await api.PostAsync(path, content, stopping);
    }

    private static async Task SetStates(HttpClient api, Config config, string state)
    {
        if (config.ReplyReady && config.GroupReady)
            await Post(api, "state", new { kinds = new[] { "reply", "group" }, state });
        else if (config.ReplyReady || config.GroupReady)
            await Post(api, "state", new { kind = config.ReplyReady ? "reply" : "group", state });
    }

    private static async Task<List<SimpleMessageBubble>> ReadLatest(WeChatClient client, string who, int count = ContextMessages)
    {
        if (await client.GetOnlyTitle() != who)
            await BridgeSession.EnsureConversationList(client);
        var messages = await client.PullMessages(who, count, IsIncludeSystemMessage: false, options: new PullMessagesOptions
        {
            FetchImage = false, FetchAttachment = false, FetchVideo = false, ReadWhilePaused = true,
            BottomRetryNumber = 2, usingMessageCacheFill = false,
        });
        if (messages.Count == 0)
            throw new InvalidOperationException("WeChat did not expose the latest chat message.");
        return messages;
    }

    private static string MessageFingerprint(string account, string contact, SimpleMessageBubble message)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{account}\n{contact}\n{message.SendDate:O}\n{message.Message}"));
        return Convert.ToHexStringLower(bytes);
    }

    private static string TextHash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.Trim())));

    private static ReplyRecovery? ReadRecovery()
    {
        var value = Environment.GetEnvironmentVariable("WECHAT_ASSISTANT_RETRY_REPLY");
        if (string.IsNullOrEmpty(value)) return null;
        try
        {
            var recovery = JsonSerializer.Deserialize<ReplyRecovery>(value, WebJson);
            return recovery?.ExpiresAt >= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? recovery : null;
        }
        catch (JsonException) { return null; }
    }

    internal static void TraceWorker(string message)
    {
        Console.Error.WriteLine($"WeChat worker: {message}");
        if (Environment.GetEnvironmentVariable("WECHAT_ASSISTANT_WORKER_TRACE") is not { Length: > 0 } path)
            return;
        try
        {
            var log = new FileInfo(path);
            if (log.Exists && log.Length >= 128 * 1024)
                File.Move(path, path + ".previous", overwrite: true);
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TraceWorkerError(string stage, Exception error)
    {
        var frame = new System.Diagnostics.StackTrace(error).GetFrame(0)?.GetMethod();
        var method = frame?.Name == "MoveNext" ? frame.DeclaringType?.Name : frame?.Name;
        var status = error is HttpRequestException http
            ? http.StatusCode is { } code ? $" HTTP {(int)code}" : $" {http.HttpRequestError}" : "";
        var socket = error.GetBaseException() is SocketException inner ? $" {inner.SocketErrorCode}" : "";
        var reason = error is WeChatClientFactory.AccountVerificationException account ? $" {account.Reason}" : "";
        // Log only the fixed SDK button diagnostics; arbitrary exception messages may
        // contain customer data and must not be uploaded to cloud diagnostics.
        var buttonReason = GroupButtonFailure(error.Message);
        if (buttonReason is not null) reason += $" {buttonReason}";
        var caller = new System.Diagnostics.StackTrace(error).GetFrames()
            .Select(entry => entry.GetMethod())
            .FirstOrDefault(entry => entry?.DeclaringType?.Namespace?.StartsWith("WeChatAuto.") == true);
        var source = caller is null ? "" : $" from {caller.DeclaringType?.Name}.{caller.Name}";
        TraceWorker($"{stage}: {error.GetType().Name}{status}{socket}{reason} ({method}){source}");
    }

    internal static string? GroupButtonFailure(string? message)
    {
        var stages = new (string Label, string Code)[] {
            ("打开联系人选择", "picker"), ("重试打开联系人选择", "picker-retry"),
            ("打开聊天信息", "chat-info"), ("重试打开聊天信息", "chat-info-retry") };
        var reasons = new (string Label, string Code)[] {
            ("按钮不可见或位置不在微信窗口内。", "not-visible"),
            ("按钮被遮挡或无法确认点击位置。", "hit-test-failed") };
        foreach (var stage in stages)
            foreach (var reason in reasons)
                if (message == $"建群{stage.Label}：{reason.Label}")
                    return $"button-{stage.Code}-{reason.Code}";
        return null;
    }
    private static Task Result(HttpClient api, Plan plan, string state, string[]? members = null, string? actualGroupName = null) =>
        Post(api, "result", new { plan.Id, state, members, actualGroupName, completedAt = DateTimeOffset.Now.ToString("O") });

    internal static string[]? VerifyThreeMembers(IReadOnlyCollection<string> actual, string customer, string adviser, string owner)
    {
        if (actual.Count != 3 || customer == adviser || string.IsNullOrWhiteSpace(owner) ||
            actual.Count(name => name == customer) != 1 ||
            actual.Count(name => name == adviser) != 1 || owner == customer || owner == adviser)
            return null;
        var remaining = actual.Single(name => name != customer && name != adviser);
        return remaining == owner || remaining == "我" ? [owner, customer, adviser] : null;
    }

    private static async Task<bool> HandleReply(HttpClient api, WeChatClient client, Config config, Contact target,
        Candidate incoming, CancellationToken stopping, int? wechatProcess = null)
    {
        if (config.BackgroundReceive)
        {
            var contact = await VerifyContact(client, target);
            await Post(api, "state", new { kind = "reply", state = "replying" });
            if (!AllowsReplyTags(config, contact))
            {
                if (incoming.ResumeReply && WeChatWindows.IsForeground())
                    await AcknowledgeHold(api, incoming.EventId, "cancelled");
                return true;
            }
            if (!await IsReplyAnchor(api, client, target, incoming, stopping))
            {
                if (incoming.ResumeReply && WeChatWindows.IsForeground())
                    await AcknowledgeHold(api, incoming.EventId, "cancelled");
                else if (!incoming.ResumeReply)
                    await DeferBackgroundMessage(api, config, incoming, "reply", "contact_retrying");
                return incoming.ResumeReply;
            }
            await Post(api, "state", new { kind = "reply", state = "replying" });
        }
        TraceWorker("Worker stage: reply-plan-started.");
        var planTask = RequestReplyPlan(api, config, incoming, stopping);
        if (config.BackgroundReceive && !incoming.ResumeReply
            && await Task.WhenAny(planTask, Task.Delay(LookupNoticeDelay, stopping)) != planTask)
        {
            try
            {
                var waiting = await TrySendLookupHold(api, client, config, target, incoming, planTask, stopping);
                if (waiting is not null) incoming = incoming with { HoldText = waiting };
            }
            catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
            {
                TraceWorker("Lookup notice deferred because the WeChat window lost focus.");
            }
        }
        var responsePlan = await planTask;
        TraceWorker($"Verified incoming message reply-plan={(responsePlan.Retry ? "retry" : responsePlan.Plan is null ? "empty" : "ready")}.");
        if (config.BackgroundReceive)
            await Post(api, "state", new { kind = "reply", state = "replying" });
        if (responsePlan.Retry) return false;
        var plan = responsePlan.Plan;
        if (plan is null) return true;
        if (config.BackgroundReceive && !await StillCurrent(api, config.Revision, stopping, finishing: "reply"))
            return false;
        if (wechatProcess is int processId && !WeChatWindows.IsMainForeground(processId, config.WeChatWindowHandle)
            && (!WeChatWindows.TryFocusLoggedIn(processId, config.WeChatWindowHandle, waitForIdle: true)
                || !WeChatWindows.IsMainForeground(processId, config.WeChatWindowHandle)))
        {
            await Post(api, "state", new { kind = "reply", state = "reply_pending" });
            return false;
        }

        Task Acknowledge(string state, string? imageStatus = null) => Post(api, "reply-result",
            new { plan.Id, state, imageStatus, completedAt = DateTimeOffset.Now.ToString("O") });

        var started = false;
        var listenerPaused = false;
        try
        {
            if (!config.BackgroundReceive)
            {
                await client.PauseMessageListener();
                listenerPaused = true;
            }
            if (stopping.IsCancellationRequested || !await StillCurrent(api, config.Revision, finishing: config.BackgroundReceive ? "reply" : null))
            {
                if (config.BackgroundReceive) return false;
                await Acknowledge("cancelled");
                return true;
            }
            var selected = await VerifyContact(client, target);
            if (config.BackgroundReceive)
                await Post(api, "state", new { kind = "reply", state = "replying" });
            if (!AllowsReplyTags(config, selected))
            {
                await Acknowledge("cancelled");
                return true;
            }
            var matchesIncoming = await IsReplyAnchor(api, client, target, incoming, stopping);
            if (config.BackgroundReceive)
                await Post(api, "state", new { kind = "reply", state = "replying" });
            if (!matchesIncoming)
            {
                TraceWorker($"Reply skipped (same incoming={matchesIncoming}, stopping={stopping.IsCancellationRequested}).");
                if (config.BackgroundReceive)
                {
                    await DeferBackgroundMessage(api, config, incoming, "reply", "contact_retrying");
                    return false;
                }
                await Acknowledge("cancelled");
                return true;
            }
            if (stopping.IsCancellationRequested || !await StillCurrent(api, config.Revision, finishing: config.BackgroundReceive ? "reply" : null))
            {
                if (config.BackgroundReceive) return false;
                await Acknowledge("cancelled");
                return true;
            }
            SupperMouseKey.CheckDesktopInput();
            using var delivery = await SendJson(api, "reply-start", new { plan.Id, config.Revision }, stopping);
            delivery.EnsureSuccessStatusCode();
            var decision = await delivery.Content.ReadFromJsonAsync<DeliveryDecision>(cancellationToken: stopping);
            if (decision?.Allowed != true)
            {
                TraceWorker("Worker stage: reply-start-denied.");
                return false;
            }
            started = true;
            TraceWorker("Verified current incoming text; submitting reply.");
            await client.SendMessage(target.Name, plan.Text);
            var sent = (await ReadLatest(client, target.Name, 1)).LastOrDefault();
            if (sent is not { MessageType: MessageType.文字, Who: "我" } || sent.Message.Trim() != plan.Text)
            {
                var recent = await ReadLatest(client, target.Name);
                var triggerIndex = recent.FindLastIndex(message => message.MessageType == MessageType.文字
                    && message.Who == target.Name && TextHash(message.Message) == incoming.LastTextHash);
                if (triggerIndex < 0 || !recent.Skip(triggerIndex + 1).Any(message =>
                    message.MessageType == MessageType.文字 && message.Who == "我" && message.Message.Trim() == plan.Text))
                    throw new InvalidOperationException("The automatic reply could not be confirmed in the conversation.");
            }
            string? imageStatus = null;
            if (decision.ImagePath is { Length: > 0 } imagePath)
            {
                imageStatus = "skipped";
                if (File.Exists(imagePath) && Path.GetFileName(Path.GetDirectoryName(imagePath)) == "knowledge-images"
                    && Path.GetExtension(imagePath) is (".jpg" or ".jpeg" or ".png")
                    && sent is { MessageType: MessageType.文字, Who: "我" } && sent.Message.Trim() == plan.Text
                    && !stopping.IsCancellationRequested && await StillCurrent(api, config.Revision, stopping, finishing: "reply")
                    && await client.GetOnlyTitle() == target.Name)
                {
                    try
                    {
                        SupperMouseKey.CheckDesktopInput();
                        await client.SendFile(target.Name, [imagePath]);
                        var latest = (await ReadLatest(client, target.Name, 1)).LastOrDefault();
                        imageStatus = latest is { Who: "我" } && (latest.MessageType == MessageType.图片
                            || latest.MessageType == MessageType.文件 &&
                            latest.Message.Contains(Path.GetFileName(imagePath), StringComparison.OrdinalIgnoreCase))
                            ? "sent" : "unconfirmed";
                    }
                    catch (Exception error)
                    {
                        imageStatus = "unconfirmed";
                        TraceWorker("Image delivery could not be confirmed: " + error.GetType().Name);
                    }
                }
            }
            await Acknowledge("sent", imageStatus);
            TraceWorker("Reply delivery confirmed.");
            return true;
        }
        catch (Exception error)
        {
            if (started)
            {
                await Acknowledge("uncertain");
                if (config.BackgroundReceive && DesktopInterrupted(error, stopping))
                {
                    TraceWorkerError("reply-delivery-unconfirmed", error);
                    return true;
                }
            }
            throw;
        }
        finally
        {
            if (listenerPaused) await client.ResumeMessageListener();
        }
    }

    private static async Task<ReplyDecision> RequestReplyPlan(HttpClient api, Config config, Candidate incoming,
        CancellationToken stopping)
    {
        using var response = await SendJson(api, "reply-plan",
            new { incoming.CustomerId, incoming.EventId, incoming.Message, incoming.ResumeReply, config.Revision }, stopping);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ReplyDecision>(cancellationToken: stopping) ?? new(null);
    }

    private static Task AcknowledgeHold(HttpClient api, string id, string state) =>
        Post(api, "reply-hold-result", new { id, state, completedAt = DateTimeOffset.Now.ToString("O") });

    private static async Task<string?> TrySendLookupHold(HttpClient api, WeChatClient client, Config config,
        Contact target, Candidate incoming, Task<ReplyDecision> planTask, CancellationToken stopping)
    {
        if (stopping.IsCancellationRequested || !WeChatWindows.IsForeground()) return null;
        using var response = await SendJson(api, "reply-hold",
            new { incoming.CustomerId, incoming.EventId, config.Revision }, stopping);
        response.EnsureSuccessStatusCode();
        var decision = await response.Content.ReadFromJsonAsync<HoldDecision>(cancellationToken: stopping);
        if (decision?.Text is not { Length: > 0 } text) return null;

        var started = false;
        var paused = false;
        try
        {
            if (planTask.IsCompleted || stopping.IsCancellationRequested || !WeChatWindows.IsForeground())
                return null;
            await client.PauseMessageListener();
            paused = true;
            var selected = await VerifyContact(client, target);
            if (!AllowsReplyTags(config, selected) || !await IsLatestIncoming(api, client, target, incoming, stopping)
                || planTask.IsCompleted || !await StillCurrent(api, config.Revision))
                return null;
            SupperMouseKey.CheckDesktopInput();
            started = true;
            await client.SendMessage(target.Name, text);
            if (!await IsReplyAnchor(api, client, target, incoming with { HoldText = text }, stopping))
                throw new InvalidOperationException("The lookup notice could not be confirmed.");
            await AcknowledgeHold(api, incoming.EventId, "sent");
            return text;
        }
        finally
        {
            if (!started) await AcknowledgeHold(api, incoming.EventId, "cancelled");
            if (paused) await client.ResumeMessageListener();
        }
    }

    private static bool AllowsReplyTags(Config config, FriendInfo contact)
    {
        if (config.ReplyTags is not { Length: > 0 } tags) return true;
        if (!contact.LabelsRead)
            throw new InvalidOperationException("The WeChat contact tags could not be verified.");
        var matches = contact.Lable.Select(tag => tag.Trim()).Intersect(tags, StringComparer.Ordinal).Any();
        return config.ReplyTagRule == "exclude" ? !matches : matches;
    }

    private static async Task<bool> IsLatestIncoming(HttpClient api, WeChatClient client, Contact target,
        Candidate incoming, CancellationToken stopping)
    {
        if (incoming.TrailingImages is < 0 or > 8) return false;
        var count = incoming.TrailingImages + 1;
        var recent = await ReadLatest(client, target.Name, count);
        var anchor = recent.Count >= count ? recent[^count] : null;
        var sameContent = anchor?.MessageType == MessageType.文字
            && TextHash(anchor.Message) == incoming.LastTextHash
            && recent.TakeLast(incoming.TrailingImages).All(message => message.MessageType == MessageType.图片);
        var matches = sameContent && MatchesIncoming(anchor!, target, incoming)
            && recent.TakeLast(incoming.TrailingImages).All(message => message.Who == target.Name);
        if (!matches)
        {
            var senderKind = anchor is null ? "missing" : string.IsNullOrWhiteSpace(anchor.Who) ? "unknown"
                : anchor.Who == "我" ? "self" : anchor.Who == target.Name ? "target" : "other";
            TraceWorker($"Incoming check failed: count={recent.Count}/{count}, text={anchor?.MessageType == MessageType.文字}, "
                + $"sender={anchor?.Who == target.Name}, sender-kind={senderKind}, content={anchor is not null && TextHash(anchor.Message) == incoming.LastTextHash}.");
            if (sameContent && !incoming.ResumeReply && incoming.HoldText is null)
            {
                TraceWorker("Worker stage: local-source-check-started.");
                using var response = await SendJson(api, "background-verify-anchor",
                    new { incoming.EventId, incoming.CustomerId }, stopping);
                response.EnsureSuccessStatusCode();
                var decision = await response.Content.ReadFromJsonAsync<AnchorDecision>(cancellationToken: stopping);
                matches = decision?.Matches == true;
                var reason = decision?.Reason is "verified" or "no-pending" or "source-unavailable" or "source-changed" or "queue-changed"
                    ? decision.Reason : "unknown";
                TraceWorker(matches ? "Verified incoming message local-source=verified."
                    : $"Incoming check failed: local-source={reason}.");
            }
        }
        return matches;
    }

    private static bool MatchesIncoming(SimpleMessageBubble message, Contact target, Candidate incoming) =>
        message.MessageType == MessageType.文字 && message.Who == target.Name
        && TextHash(message.Message) == incoming.LastTextHash;

    private static async Task<bool> IsReplyAnchor(HttpClient api, WeChatClient client, Contact target,
        Candidate incoming, CancellationToken stopping)
    {
        if (incoming.HoldText is not { Length: > 0 } waiting)
            return await IsLatestIncoming(api, client, target, incoming, stopping);
        if (incoming.TrailingImages is < 0 or > 8) return false;
        var count = incoming.TrailingImages + 2;
        var recent = await ReadLatest(client, target.Name, count);
        return recent.Count >= count
            && recent[^1] is { MessageType: MessageType.文字, Who: "我" }
            && recent[^1].Message.Trim() == waiting
            && MatchesIncoming(recent[^count], target, incoming)
            && recent.TakeLast(count - 1).SkipLast(1).All(message =>
                message.MessageType == MessageType.图片 && message.Who == target.Name);
    }

    private static async Task<bool> HandleCandidate(HttpClient api, WeChatClient client, Config config, Candidate incoming, CancellationToken stopping)
    {
        var assignment = config.Customers.Single(person => person.Id == incoming.CustomerId);
        var target = assignment.Customer;
        var adviser = assignment.Adviser;
        var traceId = TextHash(incoming.EventId)[..12];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void TraceGroup(string stage) => TraceWorker($"Worker stage: group-{stage} event={traceId} elapsed_ms={clock.ElapsedMilliseconds}.");
        if (config.BackgroundReceive)
        {
            TraceGroup("customer-check-started");
            try { await VerifyContact(client, target); }
            catch { TraceGroup("customer-check-failed"); throw; }
            TraceGroup("customer-check-completed");
            TraceGroup("message-check-started");
            if (!await IsLatestIncoming(api, client, target, incoming, stopping))
            {
                TraceGroup("message-check-changed");
                throw new InvalidOperationException("The incoming message changed before group creation.");
            }
            TraceGroup("message-check-completed");
        }
        TraceGroup("plan-started");
        using var response = await SendJson(api, "plan", new
        {
            incoming.CustomerId, incoming.EventId, incoming.Message, config.Revision
        }, stopping);
        response.EnsureSuccessStatusCode();
        var plan = (await response.Content.ReadFromJsonAsync<Decision>(cancellationToken: stopping))?.Plan;
        if (plan is null) { TraceGroup("plan-unavailable"); return false; }
        TraceGroup("plan-ready");
        if (stopping.IsCancellationRequested || !await StillCurrent(api, config.Revision))
        {
            TraceGroup("plan-cancelled");
            await Result(api, plan, "cancelled");
            if (config.BackgroundReceive)
                throw new OperationCanceledException("WeChat window use is temporarily suspended.");
            return true;
        }

        if (plan.AdviserId != adviser.Id)
        {
            TraceGroup("plan-config-mismatch");
            await Result(api, plan, "cancelled");
            return true;
        }
        if (plan.Mode == "reinvite" && !string.IsNullOrWhiteSpace(plan.GroupId))
        {
            await ReinviteRecordedGroup(api, client, config, incoming, target, adviser, plan, stopping, TraceGroup);
            return false; // The customer's message still needs its normal reply.
        }
        var creationAttempted = false;
        var creationGranted = false;
        var interrupted = false;
        try
        {
            await CreateGroupAndWelcome(client, target.Name, adviser.Name, plan.GroupName, plan.Welcome,
                async () =>
                {
                    TraceGroup("customer-recheck-started");
                    await VerifyContact(client, target);
                    TraceGroup("customer-recheck-completed");
                    return !config.BackgroundReceive || await IsLatestIncoming(api, client, target, incoming, stopping);
                },
                async () =>
                {
                    var mayContinue = !stopping.IsCancellationRequested && await StillCurrent(api, config.Revision,
                        stopping, finishing: creationGranted ? "group" : null);
                    interrupted |= !mayContinue;
                    return mayContinue;
                },
                step =>
                {
                    creationAttempted |= step.State is not ("cancelled" or "notStarted");
                    return Result(api, plan, step.State, step.Members, step.GroupName);
                },
                async () =>
                {
                    using var startResponse = await SendJson(api, "group-start",
                        new { plan.Id, incoming.CustomerId, incoming.EventId, config.Revision }, stopping);
                    startResponse.EnsureSuccessStatusCode();
                    var grant = await startResponse.Content.ReadFromJsonAsync<FocusDecision>(cancellationToken: stopping);
                    if (grant?.Allowed != true)
                        throw new OperationCanceledException("The group creation window is no longer available.");
                    creationGranted = true;
                }, TraceGroup);
            if (config.BackgroundReceive && interrupted && !creationAttempted)
                throw new OperationCanceledException("WeChat window use is temporarily suspended.");
        }
        catch (Exception error) when (config.BackgroundReceive && creationAttempted && DesktopInterrupted(error, stopping))
        {
            TraceWorkerError("group-delivery-unconfirmed", error);
            // The uncertain group attempt is recorded and must not be repeated blindly.
            // It did not complete the customer's reply, so allow the separate reply path
            // to re-verify the configured contact and incoming message.
            return false;
        }
        return true;
    }

    private static async Task ReinviteRecordedGroup(HttpClient api, WeChatClient client, Config config,
        Candidate incoming, Contact customer, Contact adviser, Plan plan, CancellationToken stopping, Action<string> trace)
    {
        var reserved = false;
        var actionStarted = false;
        var listenerPaused = false;
        var phase = "prepare";
        object Payload(string state) => new { plan.Id, plan.GroupId, incoming.CustomerId, incoming.EventId,
                                               config.Revision, state };
        async Task<bool> ConfirmInvitation(CancellationToken token)
        {
            for (var i = 0; i < 8; i++)
            {
                using var response = await SendJson(api, "invite-result", Payload("check"), token);
                response.EnsureSuccessStatusCode();
                if ((await response.Content.ReadFromJsonAsync<InviteResult>(cancellationToken: token))?.Confirmed == true)
                {
                    trace("reinvite-confirmed");
                    return true;
                }
                if (i < 7) await Task.Delay(2000, token);
            }
            return false;
        }
        async Task SendReinviteWelcome(CancellationToken token)
        {
            var claimed = false;
            try
            {
                if (string.IsNullOrWhiteSpace(plan.Welcome) || !await StillCurrent(api, config.Revision, token, finishing: "group"))
                    throw new InvalidOperationException("The group welcome is unavailable or the configuration changed.");
                trace("reinvite-welcome-open-started");
                if (await client.GetOnlyTitle() != plan.GroupName && !await client.Conversations.Search(plan.GroupName))
                    throw new InvalidOperationException("The recorded group could not be opened for the welcome.");
                var title = await client.GetTitle();
                if (title.HeaderType != ChatType.群聊 || title.Title != plan.GroupName)
                    throw new InvalidOperationException("The welcome group could not be verified.");
                var before = CountVisibleGroupText(client, plan.Welcome);
                using (var response = await SendJson(api, "invite-welcome-start", Payload("start"), token))
                {
                    response.EnsureSuccessStatusCode();
                    claimed = (await response.Content.ReadFromJsonAsync<FocusDecision>(cancellationToken: token))?.Allowed == true;
                }
                if (!claimed) throw new InvalidOperationException("The welcome was not authorized.");
                trace("reinvite-welcome-started");
                if (!await StillCurrent(api, config.Revision, token, finishing: "group") ||
                    !await client.SendToActiveGroup(plan.GroupName, plan.Welcome))
                    throw new InvalidOperationException("The group welcome was not sent.");
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < deadline && await client.GetOnlyTitle() == plan.GroupName)
                {
                    if (CountVisibleGroupText(client, plan.Welcome) > before)
                    {
                        using var sent = await SendJson(api, "invite-welcome-result", Payload("sent"), token);
                        sent.EnsureSuccessStatusCode();
                        trace("reinvite-welcome-confirmed");
                        return;
                    }
                    await Task.Delay(200, token);
                }
                throw new InvalidOperationException("The group welcome could not be confirmed.");
            }
            catch (Exception error)
            {
                trace("reinvite-welcome-failed");
                TraceWorkerError("group-welcome-unconfirmed", error);
                if (claimed)
                {
                    try { using var result = await SendJson(api, "invite-welcome-result", Payload("uncertain"), CancellationToken.None); }
                    catch { }
                }
            }
        }
        try
        {
            await client.PauseMessageListener();
            listenerPaused = true;
            phase = "message-check";
            if (!await StillCurrent(api, config.Revision, stopping) ||
                !await IsLatestIncoming(api, client, customer, incoming, stopping))
                throw new OperationCanceledException("The customer message changed before the invitation.");
            trace("reinvite-open-started");
            phase = "open-group";
            if (!await client.Conversations.Search(plan.GroupName))
                throw new InvalidOperationException("The recorded group could not be opened.");
            var title = await client.GetTitle();
            if (title.HeaderType != ChatType.群聊 || title.Title != plan.GroupName)
                throw new InvalidOperationException("The recorded group name could not be verified.");
            trace("reinvite-members-check-started");
            phase = "members-check";
            var members = await client.OwnerGroup.GetVisibleRecordedGroupMembers(plan.GroupName);
            if (members.Count(name => name == client.NickName) != 1 ||
                members.Count(name => name == adviser.Name) != 1 ||
                members.Any(name => name == customer.Name) ||
                await client.GetOnlyTitle() != plan.GroupName)
                throw new InvalidOperationException("The recorded group's current members could not be verified.");
            trace("reinvite-members-verified");
            phase = "reserve";
            using (var response = await SendJson(api, "invite-start", Payload("start"), stopping))
            {
                response.EnsureSuccessStatusCode();
                reserved = (await response.Content.ReadFromJsonAsync<FocusDecision>(cancellationToken: stopping))?.Allowed == true;
            }
            if (!reserved) throw new OperationCanceledException("The invitation was no longer authorized.");
            if (!await StillCurrent(api, config.Revision, stopping, finishing: "group") ||
                await client.GetOnlyTitle() != plan.GroupName)
                throw new OperationCanceledException("The recorded group changed before the invitation.");
            SupperMouseKey.CheckDesktopInput();
            trace("reinvite-action-started");
            phase = "select-member";
            var added = await client.OwnerGroup.AddVerifiedMemberByAlias(plan.GroupName, customer.Alias, customer.Name,
                () => { actionStarted = true; phase = "submit-invitation"; trace("reinvite-confirmation-started"); });
            if (!added.Success)
            {
                trace("reinvite-sdk-" + GroupInvitationFailure(added.Error));
                throw new InvalidOperationException("The invitation could not be confirmed.");
            }
            trace("reinvite-action-finished");
            phase = "confirm-members";
            if (await ConfirmInvitation(stopping)) { await SendReinviteWelcome(stopping); return; }
            trace("reinvite-unconfirmed");
        }
        catch (Exception error)
        {
            trace("reinvite-failed");
            trace("reinvite-failed-" + phase);
            TraceWorkerError("group-delivery-unconfirmed", error);
            // The invitation may have succeeded even when a later UI cleanup failed.
            // Reconcile against the stored group ID before recording an uncertain result.
            if (actionStarted && !stopping.IsCancellationRequested)
            {
                try
                {
                    trace("reinvite-reconcile-started");
                    if (await ConfirmInvitation(stopping)) { await SendReinviteWelcome(stopping); return; }
                    trace("reinvite-reconcile-unconfirmed");
                }
                catch (Exception reconcileError)
                {
                    trace("reinvite-reconcile-failed");
                    TraceWorkerError("group-reconcile-unconfirmed", reconcileError);
                }
            }
            try { using var result = await SendJson(api, "invite-result", Payload(actionStarted ? "uncertain" : "notStarted"), CancellationToken.None); }
            catch { /* An unresolved reservation prevents a repeat after interruption. */ }
        }
        finally
        {
            if (listenerPaused) await client.ResumeMessageListener();
        }
    }

    internal static string GroupInvitationFailure(string? error) => error switch
    {
        "Missing group or member identity." => "missing-identity",
        "The active group does not match." => "group-mismatch",
        "Could not open group details." => "group-details-unavailable",
        "Could not locate the member grid." => "member-grid-unavailable",
        "The member grid layout could not be verified." => "member-grid-layout",
        "The add member control is outside the verified row." => "add-control-outside-row",
        "Could not open the member picker." => "member-picker-unavailable",
        "Could not find the member search." => "member-search-unavailable",
        "The member search did not uniquely match." => "member-search-ambiguous",
        "The member selection has no visible bounds." => "member-selection-invisible",
        "The selected member could not be verified." => "member-selection-unconfirmed",
        "The add button is unavailable." => "add-confirm-unavailable",
        "The add confirmation has no visible bounds." => "add-confirm-invisible",
        _ => "other"
    };

    internal static async Task CreateGroupAndWelcome(WeChatClient client, string customer, string adviser,
        string requestedName, string welcome, Func<Task<bool>> prepareContacts, Func<Task<bool>> mayContinue,
        Func<GroupProgress, Task> report, Func<Task>? beginCreation = null, Action<string>? trace = null)
    {
        var listenerPaused = false;
        var actionGranted = false;
        var actionStarted = false;
        var created = false;
        var welcomeSent = false;
        var phase = "prepare";
        try
        {
            trace?.Invoke("prepare-started");
            await client.PauseMessageListener();
            listenerPaused = true;
            if (!await prepareContacts() || !await mayContinue())
            {
                trace?.Invoke("prepare-cancelled");
                await report(new("cancelled"));
                return;
            }
            trace?.Invoke("prepare-completed");
            phase = "active-chat-check";
            var active = await client.GetTitle();
            if (active.Title != customer || active.HeaderType is not (ChatType.好友 or ChatType.企业微信))
                throw new InvalidOperationException("The active conversation could not be verified.");

            SupperMouseKey.CheckDesktopInput();
            if (beginCreation is not null)
            {
                phase = "creation-permission";
                trace?.Invoke("permission-started");
                await beginCreation();
                trace?.Invoke("permission-granted");
                actionGranted = true;
                if (await client.GetOnlyTitle() != customer)
                    throw new OperationCanceledException("The active conversation changed before group creation.");
                SupperMouseKey.CheckDesktopInput();
            }
            phase = "creation";
            trace?.Invoke("creation-started");
            var create = await client.OwnerGroup.CreateOwnerChatGroup("", "", [adviser], () =>
            {
                actionStarted = true;
                trace?.Invoke("creation-confirm-started");
            }, trace);
            if (!create.Success)
            {
                trace?.Invoke("creation-failed-" + GroupCreationFailure(create.Error));
                throw new InvalidOperationException("Group creation not confirmed.");
            }
            trace?.Invoke("creation-action-completed");
            phase = "members-check";
            trace?.Invoke("members-check-started");
            var group = await client.GetTitle();
            if (group.HeaderType != ChatType.群聊 || string.IsNullOrWhiteSpace(group.Title))
                throw new InvalidOperationException("The newly created group could not be identified.");

            // The SDK selects one exact adviser from the verified customer's chat.
            // WeChat's default title identifies both other members of a newly created three-person group.
            var owner = client.NickName;
            var expectedTitle = new[] { $"{customer}、{adviser}", $"{adviser}、{customer}" };
            var verified = group.ChatNumber == 3 && expectedTitle.Contains(group.Title, StringComparer.Ordinal)
                ? VerifyThreeMembers([owner, customer, adviser], customer, adviser, owner)
                : VerifyThreeMembers(await client.GetChatGroupMemberList(""), customer, adviser, owner);
            if (verified is null || await client.GetOnlyTitle() != group.Title)
                throw new InvalidOperationException("The exact three-person membership could not be verified.");

            trace?.Invoke("members-check-completed");
            await report(new("created", verified, group.Title));
            created = true;

            phase = "welcome";
            trace?.Invoke("welcome-started");
            if (!await mayContinue() || HasVisibleGroupText(client, welcome)
                || !await client.SendToActiveGroup(group.Title, welcome))
                throw new InvalidOperationException("The group's welcome could not be safely delivered.");

            var deadline = DateTime.UtcNow.AddSeconds(5);
            do
            {
                if (await client.GetOnlyTitle() != group.Title) break;
                if (HasVisibleGroupText(client, welcome))
                {
                    welcomeSent = true;
                    break;
                }
                await Task.Delay(200);
            }
            while (DateTime.UtcNow < deadline);

            if (!welcomeSent)
                throw new InvalidOperationException("Welcome message delivery could not be confirmed.");
            await report(new("welcomed"));
            trace?.Invoke("welcome-confirmed");

            phase = "rename";
            trace?.Invoke("rename-started");
            if (!await mayContinue())
                throw new InvalidOperationException("Group settings changed before renaming.");
            if (!await RenameVerifiedGroup(client, group.Title, requestedName, customer, adviser))
                throw new InvalidOperationException("The requested group name could not be verified.");
            await report(new("completed", GroupName: requestedName));
            trace?.Invoke("rename-completed");
        }
        catch (Exception error)
        {
            trace?.Invoke("failed-" + phase);
            // Emit a separate allowlisted diagnostic before reporting the failure.
            // Stack-frame names can contain characters rejected by cloud filtering,
            // and reporting itself can fail before the outer handler logs the error.
            trace?.Invoke("failure-reason-" + GroupCreationException(error));
            trace?.Invoke("failure-type-" + SafeExceptionType(error));
            if (error.GetBaseException() != error)
                trace?.Invoke("failure-base-type-" + SafeExceptionType(error.GetBaseException()));
            trace?.Invoke("failure-hr-" + unchecked((uint)error.HResult).ToString("X8"));
            trace?.Invoke("failure-site-" + GroupFailureSite(error));
            trace?.Invoke("failure-click-step-" + GroupClickFailureStep(error));
            trace?.Invoke("failure-click-action-" + SafeGroupDiagnostic(error, "group-click-action"));
            trace?.Invoke("failure-point-window-" + SafeGroupDiagnostic(error, "group-point-window"));
            trace?.Invoke("failure-foreground-window-" + SafeGroupDiagnostic(error, "group-foreground-window"));
            await report(new(GroupFailureState(actionGranted, actionStarted, created, welcomeSent)));
            throw;
        }
        finally
        {
            if (listenerPaused) await client.ResumeMessageListener();
        }
    }

    internal static string GroupFailureState(bool actionGranted, bool confirmationAttempted, bool created, bool welcomeSent) =>
        welcomeSent ? "renameFailed" : created ? "welcomeFailed" : confirmationAttempted ? "uncertain"
        : actionGranted ? "notStarted" : "cancelled";

    internal static string GroupCreationException(Exception error) => GroupButtonFailure(error.Message)
        ?? error.GetType().Name switch
        {
            "NoClickablePointException" => "no-clickable-point",
            "ElementNotAvailableException" => "element-unavailable",
            "COMException" => "automation-com-error",
            "InvalidOperationException" => "invalid-operation",
            "OperationCanceledException" or "TaskCanceledException" => "operation-cancelled",
            "TimeoutException" => "timeout",
            "HttpRequestException" => "local-request-failed",
            _ => "other"
        };

    internal static string SafeExceptionType(Exception error)
    {
        var name = error.GetType().Name;
        return name.Length is > 0 and <= 80 && name.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_')
            ? name : "unknown";
    }

    internal static string GroupFailureSite(Exception error)
    {
        var methods = new System.Diagnostics.StackTrace(error).GetFrames()
            .Select(frame => frame.GetMethod())
            .Where(method => method?.DeclaringType?.Namespace?.StartsWith("WeChatAuto.") == true)
            .Select(method => method!.Name).ToArray();
        return GroupFailureSiteFromMethods(methods);
    }

    internal static string GroupClickFailureStep(Exception error)
    {
        var step = error.Data["group-click-step"] as string;
        return step is "input-check" or "button-bounds" or "window-bounds" or "button-state"
            or "hit-test" or "hit-parent" or "tree-verification" or "mouse-click" ? step : "other";
    }

    internal static string SafeGroupDiagnostic(Exception error, string key)
    {
        var value = error.Data[key] as string;
        return key switch
        {
            "group-click-action" when value is "chat-info" or "chat-info-retry" or "member-picker" or "member-picker-retry" => value,
            "group-point-window" or "group-foreground-window" when value is "none" or "unknown" or "same-window" or "same-process" or "other-process" => value,
            _ => "other"
        };
    }

    internal static string GroupFailureSiteFromMethods(IEnumerable<string> methods)
    {
        var names = methods.ToArray();
        var sites = new (string Method, string Code)[] {
            ("ClickVisibleButton", "visible-button"), ("Activate", "activate-button"),
            ("__ClickAddGroupButton", "open-group-controls"), ("_FindMemberAndClick", "select-adviser"),
            ("_ClickFinishButton", "confirm-group"), ("_ValidTitle", "validate-chat"),
            ("CreateOwnerChatGroupCore", "create-group-core") };
        return sites.FirstOrDefault(site => names.Any(name => name.Contains(site.Method, StringComparison.Ordinal))).Code ?? "other";
    }

    internal static string GroupCreationFailure(string? error) => error switch
    {
        "无法唯一匹配应加入的联系人。" => "adviser-match-not-unique",
        "未找到匹配的应加入联系人。" => "adviser-match-not-found",
        "找到多个同名的应加入联系人。" => "adviser-match-ambiguous",
        "联系人选择控件不可用。" => "adviser-toggle-unavailable",
        "未能确认联系人已选中。" => "adviser-selection-unconfirmed",
        "联系人位置核验失败：missing" => "adviser-point-missing",
        "联系人位置核验失败：picker-handle" => "adviser-point-picker-handle",
        "联系人位置核验失败：picker" => "adviser-point-picker",
        "联系人位置核验失败：foreground" => "adviser-point-foreground",
        "联系人位置核验失败：list" => "adviser-point-list",
        "联系人位置核验失败：match" => "adviser-point-match",
        "联系人位置核验失败：target" => "adviser-point-target",
        "联系人位置核验失败：ancestry" => "adviser-point-ancestry",
        "联系人位置核验失败：clipped" => "adviser-point-clipped",
        "联系人位置核验失败：unrooted" => "adviser-point-unrooted",
        "联系人位置核验失败：overlap" => "adviser-point-overlap",
        "联系人位置核验失败：recheck" => "adviser-point-recheck",
        "联系人位置核验失败：exception" => "adviser-point-exception",
        "联系人位置复核失败。" => "adviser-point-final-check",
        "未找到联系人搜索结果。" => "adviser-search-results-missing",
        "加好友入群时发生错误！" => "adviser-picker-missing",
        "没有找到当前私聊的添加成员按钮。" => "add-member-button-missing",
        "未打开联系人选择窗口。" => "member-picker-missing",
        "选择联系人窗口已经打开。" => "member-picker-already-open",
        "错误：没有发现 聊天信息 按钮，请检查原因！" => "chat-info-button-missing",
        "错误：按钮名 完成 不能点击！" => "confirm-button-disabled",
        "点击 完成 按钮出错！" => "confirm-button-missing",
        "建群完成按钮位置核验失败：missing" => "confirm-point-missing",
        "建群完成按钮位置核验失败：picker-handle" => "confirm-point-picker-handle",
        "建群完成按钮位置核验失败：picker" => "confirm-point-picker",
        "建群完成按钮位置核验失败：foreground" => "confirm-point-foreground",
        "建群完成按钮位置核验失败：match" => "confirm-point-match",
        "建群完成按钮位置核验失败：button" => "confirm-point-button",
        "建群完成按钮位置核验失败：clipped" => "confirm-point-clipped",
        "建群完成按钮位置核验失败：unrooted" => "confirm-point-unrooted",
        "建群完成按钮位置核验失败：overlap" => "confirm-point-overlap",
        "建群完成按钮位置核验失败：recheck" => "confirm-point-recheck",
        "建群完成按钮位置核验失败：exception" => "confirm-point-exception",
        "建群完成按钮位置复核失败。" => "confirm-point-final-check",
        "建群确认后选择窗口仍未关闭，结果待核实。" => "confirm-window-still-open",
        "无法定位到发起群聊的好友。" => "customer-chat-not-found",
        "当前私聊和发起群聊的好友不一致。" => "customer-chat-mismatch",
        _ => "other"
    };

    internal static async Task<bool> RenameVerifiedGroup(WeChatClient client, string currentName, string requestedName,
        string customer, string adviser, Func<Task<bool>>? authorize = null)
    {
        var active = await client.GetTitle();
        if (active.HeaderType != ChatType.群聊 || active.Title != currentName || active.ChatNumber != 3)
            return false;

        // Some WeChat 4.x builds paint the group settings inside the member grid. The name field
        // is exposed to UI Automation only while it has focus.
        var window = client.MainWindow;
        var drawer = window.FindFirstDescendant(condition => condition.ByClassName("mmui::ChatRoomMemberInfoView"));
        if (drawer?.Properties.IsOffscreen.ValueOrDefault != false)
        {
            var info = window.FindFirstDescendant(condition => condition.ByControlType(ControlType.Button).And(
                condition.ByAutomationId("content_view.top_content_view.title_h_view.right_v_view.right_content_h_view.right_content_v_view.right_ui_.more_button")));
            if (info?.IsEnabled != true) return false;
            if (!ClickGroupInfoForRename(window, info)) return false;
            for (var attempt = 0; attempt < 12; attempt++)
            {
                await Task.Delay(150);
                drawer = window.FindFirstDescendant(condition => condition.ByClassName("mmui::ChatRoomMemberInfoView"));
                if (drawer?.Properties.IsOffscreen.ValueOrDefault == false) break;
            }
        }

        var grid = drawer?.FindFirstDescendant(condition => condition.ByControlType(ControlType.List).And(
            condition.ByAutomationId("chat_member_list")).And(condition.ByClassName("QFReuseGridWidget")));
        if (grid is null)
        {
            // Recovery must verify the exact recorded members in the live UI;
            // the generic fallback cannot establish that identity.
            if (authorize is not null) return false;
            if (await client.GetOnlyTitle() != currentName) return false;
            var fallback = await client.RenameActiveGroup(currentName, requestedName);
            return fallback.Success && fallback.Value == requestedName && await client.GetOnlyTitle() == requestedName;
        }
        var members = grid.FindAllChildren(condition => condition.ByControlType(ControlType.ListItem))
            .Select(member => member.Name).Where(name => !string.IsNullOrEmpty(name)).ToArray();
        if (VerifyThreeMembers(members, customer, adviser, client.NickName) is null
            || await client.GetOnlyTitle() != currentName)
        {
            TraceWorker("Group rename: member verification did not match the created group.");
            return false;
        }
        if (authorize is not null && !await authorize()) return false;
        if (currentName == requestedName) return true;

        // In the three-person layout, the name row follows two rows of avatars and controls.
        // Scale its position by the drawer width, and require the line editor at that position before typing.
        var bounds = grid.BoundingRectangle;
        var point = new System.Drawing.Point(bounds.Left + (int)(bounds.Width * 0.32),
            bounds.Top + (int)(bounds.Width * 0.798));
        if (!bounds.Contains(point)) return false;
        var field = FocusedGroupNameField(window, bounds, point);
        if (field is null)
        {
            SupperMouseKey.CheckDesktopInput();
            Mouse.Position = point;
            await Task.Delay(200);
            SupperMouseKey.CheckDesktopInput();
            SupperMouseKey.LeftClick();
            await Task.Delay(200);
            field = FocusedGroupNameField(window, bounds, point);
        }
        if (field is null || await client.GetOnlyTitle() != currentName)
        {
            TraceWorker("Group rename: the expected name field did not receive focus.");
            return false;
        }

        if (authorize is not null && !await authorize()) return false;
        if (FocusedGroupNameField(window, bounds, point) is not { } focused || !focused.Equals(field)
            || await client.GetOnlyTitle() != currentName) return false;
        SupperMouseKey.CheckDesktopInput();
        field.Text = requestedName;
        if (field.Text != requestedName)
        {
            TraceWorker("Group rename: WeChat did not accept the name in the editor.");
            return false;
        }
        if (authorize is not null && !await authorize()) return false;
        if (FocusedGroupNameField(window, bounds, point) is not { } ready || !ready.Equals(field)
            || await client.GetOnlyTitle() != currentName) return false;
        SupperMouseKey.CheckDesktopInput();
        SupperMouseKey.Enter();

        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (await client.GetOnlyTitle() == requestedName) return true;
            var prompt = window.FindFirstDescendant(condition => condition.ByControlType(ControlType.Window)
                .And(condition.ByClassName("mmui::XDialog")))?.FindFirstDescendant(condition =>
                condition.ByControlType(ControlType.Text).And(condition.ByName("修改群聊名称？")
                    .Or(condition.ByName("修改群聊名稱？")).Or(condition.ByName("Change Group Name?"))));
            if (prompt is not null)
            {
                var dialog = window.Automation.TreeWalkerFactory.GetControlViewWalker().GetParent(prompt);
                var confirm = dialog?.FindFirstDescendant(condition => condition.ByControlType(ControlType.Button)
                    .And(condition.ByName("修改").Or(condition.ByName("Change")).Or(condition.ByName("Confirm"))));
                if (confirm?.IsEnabled != true) return false;
                if (!await ConfirmGroupRename(client, window, currentName, authorize)) return false;
                break;
            }
            await Task.Delay(150);
        }
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (await client.GetOnlyTitle() == requestedName) return true;
            await Task.Delay(150);
        }
        return false;
    }

    internal static async Task<bool> ConfirmGroupRename(WeChatClient client, Window window,
        string currentName, Func<Task<bool>>? authorize)
    {
        if (await client.GetOnlyTitle() != currentName || (authorize is not null && !await authorize())) return false;
        var dialogs = window.FindAllDescendants(condition => condition.ByControlType(ControlType.Window)
            .And(condition.ByClassName("mmui::XDialog")))
            .Where(dialog => !dialog.Properties.IsOffscreen.ValueOrDefault).ToArray();
        if (dialogs.Length != 1) return false;
        var dialog = dialogs[0];
        var prompts = dialog.FindAllDescendants(condition => condition.ByControlType(ControlType.Text)
            .And(condition.ByName("修改群聊名称？").Or(condition.ByName("修改群聊名稱？"))
                .Or(condition.ByName("Change Group Name?"))));
        var buttons = dialog.FindAllDescendants(condition => condition.ByControlType(ControlType.Button)
            .And(condition.ByName("修改").Or(condition.ByName("Change")).Or(condition.ByName("Confirm"))));
        if (prompts.Length != 1 || buttons.Length != 1 || !buttons[0].IsEnabled
            || buttons[0].Properties.IsOffscreen.ValueOrDefault)
        {
            TraceWorker("Group rename: confirmation dialog or invoke action could not be verified.");
            return false;
        }
        var bounds = buttons[0].BoundingRectangle;
        var point = new System.Drawing.Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        var reason = VerifyRenameConfirmPoint(dialog, buttons[0], point);
        if (reason != "ok")
        {
            TraceWorker("Group rename: confirmation button verification failed: " + reason);
            return false;
        }
        if (authorize is not null && !await authorize()) return false;
        SupperMouseKey.CheckDesktopInput();
        reason = VerifyRenameConfirmPoint(dialog, buttons[0], point);
        if (reason != "ok") { TraceWorker("Group rename: confirmation recheck failed: " + reason); return false; }
        TraceWorker("Group rename: clicking verified confirmation button.");
        SupperMouseKey.LeftClick(point);
        return true;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    internal static string VerifyRenameConfirmPoint(AutomationElement dialog, AutomationElement button,
        System.Drawing.Point point)
    {
        try
        {
            var handle = dialog.Properties.NativeWindowHandle.ValueOrDefault;
            if (handle == IntPtr.Zero || dialog.ClassName != "mmui::XDialog" ||
                dialog.Properties.IsOffscreen.ValueOrDefault) return "dialog";
            var root = GetAncestor(handle, 2);
            if (root == IntPtr.Zero || GetAncestor(GetForegroundWindow(), 2) != root ||
                GetAncestor(WindowFromPoint(point), 2) != root) return "foreground-or-occluded";
            var matches = dialog.FindAllDescendants(cf => cf.ByControlType(ControlType.Button)
                .And(cf.ByName("修改").Or(cf.ByName("Change")).Or(cf.ByName("Confirm"))));
            if (matches.Length != 1 || !matches[0].Equals(button)) return "button-match";
            if (button.ClassName != "mmui::XOutlineButton" || !button.IsEnabled ||
                button.Properties.IsOffscreen.ValueOrDefault || !button.BoundingRectangle.Contains(point)) return "button";
            bool IsAncestor(AutomationElement ancestor, AutomationElement node)
            {
                for (var depth = 0; node != null && depth < 40; depth++, node = node.GetParent())
                    if (ancestor.Equals(node)) return true;
                return false;
            }
            var current = button;
            var rooted = false;
            for (var depth = 0; current != null && depth < 40; depth++, current = current.GetParent())
            {
                if (current.Properties.IsOffscreen.ValueOrDefault || !current.BoundingRectangle.Contains(point)) return "clipped";
                if (current.Equals(dialog)) { rooted = true; break; }
            }
            if (!rooted) return "unrooted";
            foreach (var element in dialog.FindAllDescendants())
            {
                if (element.Properties.IsOffscreen.ValueOrDefault || !element.BoundingRectangle.Contains(point) ||
                    IsAncestor(element, button) || IsAncestor(button, element)) continue;
                var clipped = element.BoundingRectangle;
                var ancestor = element.GetParent();
                var overlapRooted = false;
                for (var depth = 0; ancestor != null && depth < 40; depth++, ancestor = ancestor.GetParent())
                {
                    clipped = System.Drawing.Rectangle.Intersect(clipped, ancestor.BoundingRectangle);
                    if (ancestor.Equals(dialog)) { overlapRooted = true; break; }
                }
                if (!overlapRooted || clipped.Contains(point)) return "overlap";
            }
            return "ok";
        }
        catch { return "exception"; }
    }

    internal static bool ClickGroupInfoForRename(Window window, AutomationElement info)
    {
        SupperMouseKey.CheckDesktopInput();
        TraceWorker("Group rename: opening group information.");
        try
        {
            info.Click();
        }
        catch (NoClickablePointException)
        {
            // Some WeChat builds expose this control without a UIA clickable point.
            // Only use its centre after the same window and overlap checks used for creation.
            var infoBounds = info.BoundingRectangle;
            var infoPoint = new System.Drawing.Point(infoBounds.Left + infoBounds.Width / 2, infoBounds.Top + infoBounds.Height / 2);
            var reason = OwnerGroup.VerifyChatInfoClick(window, info, infoPoint);
            if (infoBounds.Width < 2 || infoBounds.Height < 2 || reason != "ok")
            {
                TraceWorker("Group rename: information button verification failed: " + reason);
                return false;
            }
            SupperMouseKey.CheckDesktopInput();
            reason = OwnerGroup.VerifyChatInfoClick(window, info, infoPoint);
            if (reason != "ok")
            {
                TraceWorker("Group rename: information button recheck failed: " + reason);
                return false;
            }
            SupperMouseKey.CheckDesktopInput();
            SupperMouseKey.LeftClick(infoPoint);
            TraceWorker("Group rename: information button verified fallback clicked.");
        }
        return true;
    }

    private static TextBox? FocusedGroupNameField(Window window, System.Drawing.Rectangle bounds, System.Drawing.Point point)
    {
        var element = window.Automation.FocusedElement();
        if (element?.ControlType != ControlType.Edit || element.ClassName != "mmui::XLineEdit"
            || element.Properties.ProcessId.ValueOrDefault != window.Properties.ProcessId.Value
            || !element.IsEnabled || !bounds.Contains(element.BoundingRectangle) || !element.BoundingRectangle.Contains(point))
            return null;
        return element.AsTextBox();
    }

    internal static bool HasVisibleGroupText(WeChatClient client, string text)
        => CountVisibleGroupText(client, text) > 0;

    internal static int CountVisibleGroupText(WeChatClient client, string text)
    {
        var messages = client.MainWindow.FindFirstDescendant(condition =>
            condition.ByControlType(ControlType.List).And(condition.ByAutomationId("chat_message_list")));
        var items = messages?.FindAllChildren(condition => condition.ByControlType(ControlType.ListItem));
        return items?.Count(item => item.Name == text || item.FindFirstDescendant(condition =>
            condition.ByControlType(ControlType.Text).And(condition.ByName(text))) is not null) ?? 0;
    }
}

