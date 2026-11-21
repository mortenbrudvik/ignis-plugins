using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Ignis.Plugins.Protocol;
using Ignis.Plugins.Sdk;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using SdkHost = Ignis.Plugins.Sdk.PluginHost;

namespace Ignis.Plugins.Tests;

/// <summary>
/// The SDK's host services, settings and secrets: a plugin run with <c>PluginHost.RunAsync</c> on one end of a
/// <see cref="StreamPair"/>, a <see cref="JsonRpcConnection"/> playing Ignis (with its host-service handlers) on the other.
/// </summary>
public sealed class SdkHostServicesTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<LogParams> _logs = new();
    private readonly ConcurrentQueue<(string Method, object Params)> _requests = new();
    private readonly List<Stream> _streams = [];
    private readonly List<JsonRpcConnection> _connections = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        foreach (var connection in _connections)
            await connection.DisposeAsync();
        foreach (var stream in _streams)
            await stream.DisposeAsync();
        _cts.Dispose();
    }

    // ---- harness ---------------------------------------------------------------------------------

    /// <summary>Starts <paramref name="plugin"/> and an Ignis end, which <paramref name="host"/> gives its handlers before it runs.</summary>
    private JsonRpcConnection Start(object plugin, Action<JsonRpcConnection>? host = null, TimeProvider? time = null)
    {
        var (a, b) = StreamPair.Create();
        _streams.AddRange([a.Input, a.Output, b.Input, b.Output]);

        var ignis = new JsonRpcConnection(a.Input, a.Output);
        _connections.Add(ignis);
        ignis.OnNotification(ProtocolInfo.Log, ProtocolJsonContext.Default.LogParams, p =>
        {
            _logs.Enqueue(p);
            return Task.CompletedTask;
        });
        host?.Invoke(ignis);
        _ = Task.Run(() => ignis.RunAsync(_cts.Token));
        _ = Task.Run(() => SdkHost.RunAsync(plugin, b.Input, b.Output, time ?? TimeProvider.System, _cts.Token));
        return ignis;
    }

    private static Task<InitializeResult> InitializeAsync(JsonRpcConnection ignis) =>
        ignis.RequestAsync(
            ProtocolInfo.Initialize,
            new InitializeParams([1], "1.2.3", "test.plugin", @"C:\data", "dark", "en-US"),
            ProtocolJsonContext.Default.InitializeParams,
            ProtocolJsonContext.Default.InitializeResult,
            TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken);

    private async Task<StartupPlugin> StartInitialized(Action<JsonRpcConnection>? host = null)
    {
        var plugin = new StartupPlugin();
        await InitializeAsync(Start(plugin, host));
        return plugin;
    }

    /// <summary>Answers <paramref name="method"/> with <paramref name="answer"/>, recording what it was sent.</summary>
    private Action<JsonRpcConnection> Answer<TParams, TResult>(
        string method,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TParams> pType,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> rType,
        Func<TParams, TResult> answer) where TParams : notnull =>
        ignis => ignis.OnRequest(method, pType, rType, (p, _) =>
        {
            _requests.Enqueue((method, p));
            return Task.FromResult(answer(p));
        });

    private Action<JsonRpcConnection> AnswerEmpty<TParams>(
        string method, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TParams> pType) where TParams : notnull =>
        Answer(method, pType, ProtocolJsonContext.Default.EmptyResult, _ => new EmptyResult());

    private static Action<JsonRpcConnection> Settings(Func<PluginSettingsValues> values) =>
        ignis => ignis.OnRequest(
            ProtocolInfo.HostSettingsGet,
            ProtocolJsonContext.Default.EmptyParams,
            ProtocolJsonContext.Default.PluginSettingsValues,
            (_, _) => Task.FromResult(values()));

    private static Dictionary<string, JsonElement> Values(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
    }

    private static Task SendSettingsChangedAsync(JsonRpcConnection ignis, string valuesJson) =>
        ignis.NotifyAsync(
            ProtocolInfo.SettingsChanged,
            new SettingsChangedParams(Values(valuesJson)),
            ProtocolJsonContext.Default.SettingsChangedParams,
            TestContext.Current.CancellationToken);

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            deadline.Elapsed.ShouldBeLessThan(Wait, "the condition was not met in time");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private static async Task Within(Task task) => await task.WaitAsync(Wait, TestContext.Current.CancellationToken);

    private static async Task<T> Within<T>(Task<T> task) => await task.WaitAsync(Wait, TestContext.Current.CancellationToken);

    private sealed class StartupPlugin : IPluginStartup
    {
        public PluginContext? Context;
        public Dictionary<string, JsonElement>? ValuesAtStart;
        public string? ApiKeyAtStart;
        public Action<PluginContext>? OnStart;

        public PluginContext Ctx => Context ?? throw new InvalidOperationException("not started");

        public Task StartAsync(PluginContext context, CancellationToken ct)
        {
            Context = context;
            ValuesAtStart = context.Settings.Values.ToDictionary();
            ApiKeyAtStart = context.Secrets.Get("apiKey");
            OnStart?.Invoke(context);
            return Task.CompletedTask;
        }
    }

    // ---- host services ---------------------------------------------------------------------------

    [Fact]
    public async Task HostServices_SendTheirRequests_AndReturnTheAnswer()
    {
        var ctx = ProtocolJsonContext.Default;
        var plugin = await StartInitialized(ignis =>
        {
            AnswerEmpty(ProtocolInfo.HostClipboardSet, ctx.TextParams)(ignis);
            Answer(ProtocolInfo.HostClipboardGet, ctx.EmptyParams, ctx.ClipboardTextResult, _ => new ClipboardTextResult("from ignis"))(ignis);
            AnswerEmpty(ProtocolInfo.HostOpen, ctx.OpenParams)(ignis);
            AnswerEmpty(ProtocolInfo.HostLaunch, ctx.LaunchParams)(ignis);
            AnswerEmpty(ProtocolInfo.HostNotify, ctx.NotifyParams)(ignis);
            AnswerEmpty(ProtocolInfo.HostPaste, ctx.TextParams)(ignis);
            AnswerEmpty(ProtocolInfo.HostSetQuery, ctx.TextParams)(ignis);
            AnswerEmpty(ProtocolInfo.HostAllowForeground, ctx.EmptyParams)(ignis);
        });
        var host = plugin.Ctx.Host;
        var ct = TestContext.Current.CancellationToken;

        await Within(host.SetClipboardTextAsync("copy me", ct));
        var clipboard = await Within(host.GetClipboardTextAsync(ct));
        await Within(host.OpenAsync("https://example.com", ct));
        await Within(host.LaunchAsync("app.exe", ["-x"], @"C:\work", ct));
        await Within(host.NotifyAsync("Title", "Message", ct));
        await Within(host.PasteAsync("pasted", ct));
        await Within(host.SetQueryAsync("q", ct));
        await Within(host.AllowForegroundAsync(ct));

        clipboard.ShouldBe("from ignis");
        var requests = _requests.ToArray();
        requests.Select(r => r.Method).ShouldBe(
        [
            ProtocolInfo.HostClipboardSet, ProtocolInfo.HostClipboardGet, ProtocolInfo.HostOpen, ProtocolInfo.HostLaunch,
            ProtocolInfo.HostNotify, ProtocolInfo.HostPaste, ProtocolInfo.HostSetQuery, ProtocolInfo.HostAllowForeground,
        ]);
        requests[0].Params.ShouldBe(new TextParams("copy me"));
        requests[2].Params.ShouldBe(new OpenParams("https://example.com"));
        var launch = (LaunchParams)requests[3].Params;
        launch.Command.ShouldBe("app.exe");
        launch.Args.ShouldBe(["-x"]);
        launch.WorkingDirectory.ShouldBe(@"C:\work");
        requests[4].Params.ShouldBe(new NotifyParams("Title", "Message"));
        requests[5].Params.ShouldBe(new TextParams("pasted"));
        requests[6].Params.ShouldBe(new TextParams("q"));
    }

    [Fact]
    public async Task ARefusedHostRequest_ThrowsPluginHostException_WithTheCode()
    {
        var plugin = await StartInitialized(ignis => ignis.OnRequest<NotifyParams, EmptyResult>(
            ProtocolInfo.HostNotify,
            ProtocolJsonContext.Default.NotifyParams,
            ProtocolJsonContext.Default.EmptyResult,
            (_, _) => throw new JsonRpcException(ProtocolInfo.PermissionDenied, "notifications not allowed")));
        var host = plugin.Ctx.Host;

        var refused = await Should.ThrowAsync<PluginHostException>(Within(host.NotifyAsync("t", "m", TestContext.Current.CancellationToken)));
        var unknown = await Should.ThrowAsync<PluginHostException>(Within(host.PasteAsync("x", TestContext.Current.CancellationToken)));

        refused.Code.ShouldBe(ProtocolInfo.PermissionDenied);
        refused.Message.ShouldBe("notifications not allowed");
        unknown.Code.ShouldBe(ProtocolInfo.MethodNotFound);
    }

    [Fact]
    public async Task AHostRequestOverTheLimit_ThrowsPluginHostExceptionWithInvalidParams()
    {
        var ctx = ProtocolJsonContext.Default;
        var plugin = await StartInitialized(AnswerEmpty(ProtocolInfo.HostClipboardSet, ctx.TextParams));

        var ex = await Should.ThrowAsync<PluginHostException>(
            Within(plugin.Ctx.Host.SetClipboardTextAsync(new string('x', 5_000_000), TestContext.Current.CancellationToken)));

        ex.Code.ShouldBe(ProtocolInfo.InvalidParams);
        ex.Message.ShouldBe("The request is too large to send to Ignis.");
        await Task.Delay(100, TestContext.Current.CancellationToken); // a request, if one had been written, would arrive by now
        _requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task AHostRequest_ThatIsNotAnswered_TimesOutAfter10Seconds()
    {
        var time = new FakeTimeProvider();
        var plugin = new StartupPlugin();
        var ignis = Start(plugin, ignis => ignis.OnRequest<OpenParams, EmptyResult>(
            ProtocolInfo.HostOpen,
            ProtocolJsonContext.Default.OpenParams,
            ProtocolJsonContext.Default.EmptyResult,
            (_, ct) => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => new EmptyResult(), TaskScheduler.Default)), time);
        await InitializeAsync(ignis);

        var open = plugin.Ctx.Host.OpenAsync("https://example.com", TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromSeconds(9));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        open.IsCompleted.ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(1));

        await Should.ThrowAsync<TimeoutException>(Within(open));
    }

    // ---- settings --------------------------------------------------------------------------------

    [Fact]
    public async Task Settings_AreReadFromTheHost_BeforeStartAsync()
    {
        var plugin = await StartInitialized(Settings(() => new PluginSettingsValues(
            Values("{\"name\":\"x\",\"on\":true,\"n\":2.5}"),
            new Dictionary<string, string> { ["apiKey"] = "k" })));
        var settings = plugin.Ctx.Settings;

        plugin.ValuesAtStart.ShouldNotBeNull().Keys.Order().ShouldBe(["n", "name", "on"]);
        plugin.ApiKeyAtStart.ShouldBe("k");
        settings.GetString("name").ShouldBe("x");
        settings.GetBool("on").ShouldBe(true);
        settings.GetNumber("n").ShouldBe(2.5);
        // Missing, or of another type: null.
        settings.GetString("missing").ShouldBeNull();
        settings.GetBool("name").ShouldBeNull();
        settings.GetNumber("on").ShouldBeNull();
        settings.GetString("n").ShouldBeNull();
        plugin.Ctx.Secrets.Get("other").ShouldBeNull();
    }

    [Fact]
    public async Task AHostWithoutSettings_GivesEmptySettings()
    {
        var plugin = await StartInitialized();

        plugin.ValuesAtStart.ShouldNotBeNull().ShouldBeEmpty();
        plugin.ApiKeyAtStart.ShouldBeNull();
        plugin.Ctx.Settings.Values.ShouldBeEmpty();
        await Eventually(() => _logs.Any(l => l.Level == "warn"));
        _logs.ShouldContain(l => l.Level == "warn" && l.Message.Contains("settings", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SettingsChanged_RefreshesTheValues_AndRaisesChanged()
    {
        var current = new PluginSettingsValues(Values("{\"name\":\"old\"}"), new Dictionary<string, string>());
        var plugin = new StartupPlugin();
        var changed = 0;
        plugin.OnStart = c => c.Settings.Changed += () => Interlocked.Increment(ref changed);
        var ignis = Start(plugin, Settings(() => current));
        await InitializeAsync(ignis);
        plugin.Ctx.Settings.GetString("name").ShouldBe("old");

        current = new PluginSettingsValues(Values("{\"name\":\"new\"}"), new Dictionary<string, string> { ["apiKey"] = "k2" });
        // The notification's values are not what the host now answers: the SDK asks again, and the answer wins.
        await SendSettingsChangedAsync(ignis, "{\"name\":\"from notification\"}");

        await Eventually(() => Volatile.Read(ref changed) == 1);
        plugin.Ctx.Settings.GetString("name").ShouldBe("new");
        plugin.Ctx.Secrets.Get("apiKey").ShouldBe("k2");
    }

    [Fact]
    public async Task SettingsChanged_DuringInitialize_IsNotOverwrittenByTheOlderFirstAnswer()
    {
        // The first settings/get (during initialize) is answered late, with what was stored before the change; the
        // change arrives meanwhile, and asking again then gives the new values.
        var firstAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var plugin = new StartupPlugin();
        var ignis = Start(plugin, ignis => ignis.OnRequest(
            ProtocolInfo.HostSettingsGet,
            ProtocolJsonContext.Default.EmptyParams,
            ProtocolJsonContext.Default.PluginSettingsValues,
            async (_, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstAsked.SetResult();
                    await releaseFirst.Task;
                    return new PluginSettingsValues(Values("{\"name\":\"old\"}"), new Dictionary<string, string>());
                }

                return new PluginSettingsValues(Values("{\"name\":\"new\"}"), new Dictionary<string, string>());
            }));

        var initializing = InitializeAsync(ignis);
        await Within(firstAsked.Task);
        await SendSettingsChangedAsync(ignis, "{\"name\":\"new\"}");
        await Task.Delay(200, TestContext.Current.CancellationToken); // the refresh, if it could, would ask and be answered now
        releaseFirst.SetResult();
        await initializing;

        await Eventually(() => Volatile.Read(ref calls) == 2);
        await Eventually(() => plugin.Ctx.Settings.GetString("name") == "new");
        await Task.Delay(100, TestContext.Current.CancellationToken);
        plugin.Ctx.Settings.GetString("name").ShouldBe("new");
    }

    [Fact]
    public async Task SettingsChanged_WhenAskingAgainFails_UsesTheNotificationsValues()
    {
        var calls = 0;
        var plugin = new StartupPlugin();
        var changed = 0;
        plugin.OnStart = c => c.Settings.Changed += () => Interlocked.Increment(ref changed);
        var ignis = Start(plugin, ignis => ignis.OnRequest<EmptyParams, PluginSettingsValues>(
            ProtocolInfo.HostSettingsGet,
            ProtocolJsonContext.Default.EmptyParams,
            ProtocolJsonContext.Default.PluginSettingsValues,
            (_, _) => Interlocked.Increment(ref calls) == 1
                ? Task.FromResult(new PluginSettingsValues(Values("{\"name\":\"old\"}"), new Dictionary<string, string> { ["apiKey"] = "k" }))
                : throw new JsonRpcException(ProtocolInfo.InternalError, "broken")));
        await InitializeAsync(ignis);

        await SendSettingsChangedAsync(ignis, "{\"name\":\"from notification\"}");

        await Eventually(() => Volatile.Read(ref changed) == 1);
        plugin.Ctx.Settings.GetString("name").ShouldBe("from notification");
        plugin.Ctx.Secrets.Get("apiKey").ShouldBe("k");
    }

    [Fact]
    public async Task ASettingsChangedHandler_ThatThrows_IsLoggedNotRethrown()
    {
        var plugin = new StartupPlugin();
        var later = 0;
        plugin.OnStart = c =>
        {
            c.Settings.Changed += () => throw new InvalidOperationException("bad handler");
            c.Settings.Changed += () => Interlocked.Increment(ref later);
        };
        var ignis = Start(plugin, Settings(() => new PluginSettingsValues(Values("{}"), new Dictionary<string, string>())));
        await InitializeAsync(ignis);

        await SendSettingsChangedAsync(ignis, "{}");
        await Eventually(() => _logs.Any(l => l.Level == "error" && l.Exception != null && l.Exception.Contains("bad handler")));
        await SendSettingsChangedAsync(ignis, "{}");

        // The other handler still ran, both times, and the plugin goes on taking notifications.
        await Eventually(() => Volatile.Read(ref later) == 2);
    }

    // ---- secrets ---------------------------------------------------------------------------------

    [Fact]
    public async Task Secrets_SetAsync_StoresThroughTheHost_AndUpdatesGet()
    {
        var refuse = false;
        var plugin = await StartInitialized(ignis =>
        {
            Settings(() => new PluginSettingsValues(Values("{}"), new Dictionary<string, string> { ["old"] = "o" }))(ignis);
            ignis.OnRequest(
                ProtocolInfo.HostSecretsSet,
                ProtocolJsonContext.Default.SecretSetParams,
                ProtocolJsonContext.Default.EmptyResult,
                (p, _) =>
                {
                    if (refuse)
                        throw new JsonRpcException(ProtocolInfo.InvalidParams, "too many secrets");
                    _requests.Enqueue((ProtocolInfo.HostSecretsSet, p));
                    return Task.FromResult(new EmptyResult());
                });
        });
        var secrets = plugin.Ctx.Secrets;
        var ct = TestContext.Current.CancellationToken;

        await Within(secrets.SetAsync("token", "abc", ct));
        secrets.Get("token").ShouldBe("abc");
        await Within(secrets.SetAsync("old", null, ct));
        secrets.Get("old").ShouldBeNull();

        refuse = true;
        var ex = await Should.ThrowAsync<PluginHostException>(Within(secrets.SetAsync("token", "changed", ct)));

        ex.Code.ShouldBe(ProtocolInfo.InvalidParams);
        secrets.Get("token").ShouldBe("abc");
        _requests.Select(r => r.Params).ShouldBe([new SecretSetParams("token", "abc"), new SecretSetParams("old", null)]);
    }

    /// <summary>
    /// Ignis's side with <c>secrets/set</c> accepted and <c>settings/get</c> answered at once with no secrets the first
    /// time (during initialize); the second read is held at <paramref name="secondAsked"/> until
    /// <paramref name="releaseSecond"/>, then answered with <c>token</c> = <paramref name="secondAnswer"/>.
    /// </summary>
    private static Action<JsonRpcConnection> IgnisHoldingTheSecondRead(
        TaskCompletionSource secondAsked, TaskCompletionSource releaseSecond, string secondAnswer)
    {
        var calls = 0;
        return ignis =>
        {
            ignis.OnRequest(
                ProtocolInfo.HostSecretsSet,
                ProtocolJsonContext.Default.SecretSetParams,
                ProtocolJsonContext.Default.EmptyResult,
                (_, _) => Task.FromResult(new EmptyResult()));
            ignis.OnRequest(
                ProtocolInfo.HostSettingsGet,
                ProtocolJsonContext.Default.EmptyParams,
                ProtocolJsonContext.Default.PluginSettingsValues,
                async (_, _) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                        return new PluginSettingsValues(Values("{}"), new Dictionary<string, string>());

                    secondAsked.SetResult();
                    await releaseSecond.Task;
                    return new PluginSettingsValues(Values("{}"), new Dictionary<string, string> { ["token"] = secondAnswer });
                });
        };
    }

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task ASecretSetDuringASettingsRead_IsNotUndoneByThatRead()
    {
        var asked = NewGate();
        var release = NewGate();
        var plugin = new StartupPlugin();
        var changed = 0;
        plugin.OnStart = c => c.Settings.Changed += () => Interlocked.Increment(ref changed);
        var ignis = Start(plugin, IgnisHoldingTheSecondRead(asked, release, "old"));
        await InitializeAsync(ignis);

        await SendSettingsChangedAsync(ignis, "{}");
        await Within(asked.Task); // the read is under way, and will answer with the value from before the set
        await Within(plugin.Ctx.Secrets.SetAsync("token", "new", TestContext.Current.CancellationToken));
        release.SetResult();

        await Eventually(() => Volatile.Read(ref changed) == 1);
        plugin.Ctx.Secrets.Get("token").ShouldBe("new");
    }

    [Fact]
    public async Task ASecretSetStartedBeforeASettingsRead_AndAcceptedAfterIt_IsNotUndone()
    {
        // Ignis serves requests on tasks of their own, so the answer to a read asked after a set began can be the old
        // value, and still arrive after the set was accepted.
        var setReceived = NewGate();
        var releaseSet = NewGate();
        var getAsked = NewGate();
        var releaseGet = NewGate();
        var calls = 0;
        var plugin = new StartupPlugin();
        var changed = 0;
        plugin.OnStart = c => c.Settings.Changed += () => Interlocked.Increment(ref changed);
        var ignis = Start(plugin, ignis =>
        {
            ignis.OnRequest(
                ProtocolInfo.HostSecretsSet,
                ProtocolJsonContext.Default.SecretSetParams,
                ProtocolJsonContext.Default.EmptyResult,
                async (_, _) =>
                {
                    setReceived.SetResult();
                    await releaseSet.Task;
                    return new EmptyResult();
                });
            ignis.OnRequest(
                ProtocolInfo.HostSettingsGet,
                ProtocolJsonContext.Default.EmptyParams,
                ProtocolJsonContext.Default.PluginSettingsValues,
                async (_, _) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                        return new PluginSettingsValues(Values("{}"), new Dictionary<string, string>());

                    getAsked.SetResult();
                    await releaseGet.Task;
                    return new PluginSettingsValues(Values("{}"), new Dictionary<string, string> { ["token"] = "old" });
                });
        });
        await InitializeAsync(ignis);

        var setting = plugin.Ctx.Secrets.SetAsync("token", "new", TestContext.Current.CancellationToken);
        await Within(setReceived.Task);
        await SendSettingsChangedAsync(ignis, "{}");
        await Within(getAsked.Task);
        releaseSet.SetResult();
        await Within(setting); // accepted, with the read still under way
        releaseGet.SetResult();

        await Eventually(() => Volatile.Read(ref changed) == 1);
        plugin.Ctx.Secrets.Get("token").ShouldBe("new");
    }

    [Fact]
    public async Task AWriteRecordedDuringARead_IsDroppedOnceThatReadIsApplied()
    {
        var plugin = await StartInitialized(AnswerEmpty(ProtocolInfo.HostSecretsSet, ProtocolJsonContext.Default.SecretSetParams));
        var secrets = plugin.Ctx.Secrets;
        var none = new Dictionary<string, string>();
        var readSince = secrets.Version;
        await Within(secrets.SetAsync("token", "new", TestContext.Current.CancellationToken));

        secrets.Replace(none, readSince); // a read asked before the set: its answer is put right
        secrets.Get("token").ShouldBe("new");
        secrets.Replace(none, secrets.Version); // a read asked after: taken as it is, and the write is forgotten
        secrets.Get("token").ShouldBeNull();
        secrets.Replace(none, readSince); // not brought back by an older read
        secrets.Get("token").ShouldBeNull();
    }

    [Fact]
    public async Task ASecretDeletedDuringASettingsRead_StaysDeleted()
    {
        var asked = NewGate();
        var release = NewGate();
        var plugin = new StartupPlugin();
        var changed = 0;
        plugin.OnStart = c => c.Settings.Changed += () => Interlocked.Increment(ref changed);
        var ignis = Start(plugin, IgnisHoldingTheSecondRead(asked, release, "old"));
        await InitializeAsync(ignis);

        await SendSettingsChangedAsync(ignis, "{}");
        await Within(asked.Task);
        await Within(plugin.Ctx.Secrets.SetAsync("token", null, TestContext.Current.CancellationToken));
        release.SetResult();

        await Eventually(() => Volatile.Read(ref changed) == 1);
        plugin.Ctx.Secrets.Get("token").ShouldBeNull();
    }

    [Fact]
    public async Task ASettingsReadStartedAfterTheSet_IsTakenAsItIs()
    {
        var asked = NewGate();
        var release = NewGate();
        var plugin = new StartupPlugin();
        var changed = 0;
        plugin.OnStart = c => c.Settings.Changed += () => Interlocked.Increment(ref changed);
        var ignis = Start(plugin, IgnisHoldingTheSecondRead(asked, release, "newer"));
        await InitializeAsync(ignis);

        await Within(plugin.Ctx.Secrets.SetAsync("token", "new", TestContext.Current.CancellationToken));
        await SendSettingsChangedAsync(ignis, "{}");
        await Within(asked.Task);
        release.SetResult();

        await Eventually(() => Volatile.Read(ref changed) == 1);
        plugin.Ctx.Secrets.Get("token").ShouldBe("newer");
    }
}
