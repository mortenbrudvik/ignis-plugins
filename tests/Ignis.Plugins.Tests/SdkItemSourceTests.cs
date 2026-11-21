using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Ignis.Plugins.Protocol;
using Ignis.Plugins.Sdk;
using Shouldly;
using SdkHost = Ignis.Plugins.Sdk.PluginHost;

namespace Ignis.Plugins.Tests;

/// <summary>
/// The SDK's item sources end to end: a plugin run with <c>PluginHost.RunAsync</c> on one end of a
/// <see cref="StreamPair"/>, a <see cref="JsonRpcConnection"/> playing Ignis on the other.
/// </summary>
public sealed class SdkItemSourceTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<ItemsChangedParams> _changes = new();
    private readonly ConcurrentQueue<LogParams> _logs = new();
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

    private JsonRpcConnection Start(object plugin)
    {
        var (a, b) = StreamPair.Create();
        _streams.AddRange([a.Input, a.Output, b.Input, b.Output]);

        var ignis = new JsonRpcConnection(a.Input, a.Output);
        _connections.Add(ignis);
        ignis.OnNotification(ProtocolInfo.ItemsChanged, ProtocolJsonContext.Default.ItemsChangedParams, p =>
        {
            _changes.Enqueue(p);
            return Task.CompletedTask;
        });
        ignis.OnNotification(ProtocolInfo.Log, ProtocolJsonContext.Default.LogParams, p =>
        {
            _logs.Enqueue(p);
            return Task.CompletedTask;
        });
        _ = Task.Run(() => ignis.RunAsync(_cts.Token));
        _ = Task.Run(() => SdkHost.RunOverStreamsAsync(plugin, b.Input, b.Output, _cts.Token));
        return ignis;
    }

    private static Task<InitializeResult> InitializeAsync(JsonRpcConnection ignis) =>
        ignis.RequestAsync(
            ProtocolInfo.Initialize,
            new InitializeParams([1], "1.2.3", "test.plugin", @"C:\data", "dark", "en-US"),
            ProtocolJsonContext.Default.InitializeParams,
            ProtocolJsonContext.Default.InitializeResult,
            TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken);

    private async Task<JsonRpcConnection> StartInitialized(object plugin)
    {
        var ignis = Start(plugin);
        await InitializeAsync(ignis);
        return ignis;
    }

    private static Task<ItemsLoadResult> LoadAsync(JsonRpcConnection ignis, string? syncToken = null) =>
        ignis.RequestAsync(
            ProtocolInfo.ItemsLoad,
            new ItemsLoadParams(syncToken),
            ProtocolJsonContext.Default.ItemsLoadParams,
            ProtocolJsonContext.Default.ItemsLoadResult,
            TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken);

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            deadline.Elapsed.ShouldBeLessThan(Wait, "the condition was not met in time");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private static int JsonBytes(ItemDto item) =>
        JsonSerializer.SerializeToUtf8Bytes(item, ProtocolJsonContext.Default.ItemDto).Length;

    // ---- test plugins ----------------------------------------------------------------------------

    private sealed class ItemPlugin(Func<ItemLoadRequest, ItemLoad> load) : IItemSource
    {
        public Task<ItemLoad> LoadAsync(ItemLoadRequest request, CancellationToken ct) => Task.FromResult(load(request));
    }

    private static ItemLoad Reset(IReadOnlyList<PluginItem> items, string? token = "t1") =>
        new(ItemLoadMode.Reset, items, token);

    private static PluginItem Item(int n, string? subtitle = null) => new($"i{n}", $"item {n}")
    {
        Subtitle = subtitle,
        Score = 10 * n,
        Keywords = [$"kw {n}"],
    };

    private static IReadOnlyList<PluginItem> Items(int count, string? subtitle = null) =>
        Enumerable.Range(1, count).Select(n => Item(n, subtitle)).ToList();

    // ---- tests -----------------------------------------------------------------------------------

    [Fact]
    public async Task Initialize_ReportsTheItemsCapability_ForAnItemSource()
    {
        var ignis = Start(new ItemPlugin(_ => Reset([])));

        var result = await InitializeAsync(ignis);

        result.Capabilities.Items.ShouldBeTrue();
        result.Capabilities.Query.ShouldBeFalse();
    }

    [Fact]
    public async Task APluginWithoutAnItemSource_AnswersMethodNotFound_ToALoad()
    {
        var ignis = await StartInitialized(new object());

        var ex = await Should.ThrowAsync<JsonRpcException>(LoadAsync(ignis));

        ex.Code.ShouldBe(ProtocolInfo.MethodNotFound);
    }

    [Fact]
    public async Task ALoad_InOnePage_IsCompleteWithTheSyncToken()
    {
        ItemLoadRequest? seen = null;
        var ignis = await StartInitialized(new ItemPlugin(r =>
        {
            seen = r;
            return Reset(Items(3));
        }));

        var result = await LoadAsync(ignis, "previous");
        await Task.Delay(300, TestContext.Current.CancellationToken);

        seen.ShouldBe(new ItemLoadRequest("previous"));
        result.Mode.ShouldBe("reset");
        result.Complete.ShouldBeTrue();
        result.SyncToken.ShouldBe("t1");
        result.Items.Select(i => i.Id).ShouldBe(["i1", "i2", "i3"]);
        var second = result.Items[1];
        second.Title.ShouldBe("item 2");
        second.Score.ShouldBe(20);
        second.Keywords.ShouldBe(["kw 2"]);
        _changes.ShouldBeEmpty();
    }

    [Fact]
    public async Task ADeltaLoad_IsAnsweredAsDelta_WithItsActionsConverted()
    {
        var ignis = await StartInitialized(new ItemPlugin(_ => new ItemLoad(
            ItemLoadMode.Delta,
            [new PluginItem("a", "A") { Actions = [PluginAction.Custom("act", "Act"), PluginAction.Copy("text")] }],
            "t2")));

        var result = await LoadAsync(ignis);

        result.Mode.ShouldBe("delta");
        result.SyncToken.ShouldBe("t2");
        var actions = result.Items.Single().Actions!;
        actions.Select(a => a.Id).ShouldBe(["act", "$copy"]);
        actions[0].Default.ShouldBeTrue();
    }

    [Fact]
    public async Task ALoadWithNoItems_IsCompleteWithTheSyncToken()
    {
        var ignis = await StartInitialized(new ItemPlugin(_ => new ItemLoad(ItemLoadMode.Delta, [], "t9")));

        var result = await LoadAsync(ignis);

        result.Items.ShouldBeEmpty();
        result.Complete.ShouldBeTrue();
        result.SyncToken.ShouldBe("t9");
    }

    [Fact]
    public async Task ALargeLoad_IsPaged_EachUnderTheBudget_TheLastCompleteWithTheToken()
    {
        var ignis = await StartInitialized(new ItemPlugin(_ => Reset(Items(1500, new string('s', 2000)))));

        var first = await LoadAsync(ignis);
        await Eventually(() => _changes.Any(c => c.Complete == true));

        first.Complete.ShouldBeFalse();
        first.SyncToken.ShouldBeNull();
        var changes = _changes.ToArray();
        changes.Length.ShouldBeGreaterThanOrEqualTo(2); // three pages: the answer and two more
        changes.ShouldAllBe(c => c.Upsert != null && c.Remove == null);
        changes.Take(changes.Length - 1).ShouldAllBe(c => c.Complete != true && c.SyncToken == null);
        changes[^1].Complete.ShouldBe(true);
        changes[^1].SyncToken.ShouldBe("t1");

        var pages = new[] { first.Items }.Concat(changes.Select(c => c.Upsert!)).ToList();
        foreach (var page in pages)
            page.Sum(JsonBytes).ShouldBeLessThanOrEqualTo(1024 * 1024);
        pages.SelectMany(p => p).Select(i => i.Id).ShouldBe(Enumerable.Range(1, 1500).Select(n => $"i{n}"));
    }

    [Fact]
    public async Task AnItemTooLargeToSend_IsLeftOut_AndLogged()
    {
        var ignis = await StartInitialized(new ItemPlugin(_ => Reset(
        [
            Item(1),
            Item(2, new string('x', 2 * 1024 * 1024)),
            Item(3),
        ])));

        var result = await LoadAsync(ignis);
        await Eventually(() => !_logs.IsEmpty);

        result.Items.Select(i => i.Id).ShouldBe(["i1", "i3"]);
        result.Complete.ShouldBeTrue();
        var log = _logs.First();
        log.Level.ShouldBe("error");
        log.Message.ShouldContain("i2");
    }

    private sealed class StartupPlugin : IPluginStartup
    {
        public PluginContext? Context;

        public Task StartAsync(PluginContext context, CancellationToken ct)
        {
            Context = context;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ContextItems_Upsert_SendsItemsChanged()
    {
        var plugin = new StartupPlugin();
        await StartInitialized(plugin);

        await plugin.Context!.Items.UpsertAsync([Item(7)], TestContext.Current.CancellationToken);
        await Eventually(() => !_changes.IsEmpty);

        var change = _changes.Single();
        change.Upsert!.Select(i => i.Id).ShouldBe(["i7"]);
        change.Remove.ShouldBeNull();
        change.Complete.ShouldBeNull();
    }

    [Fact]
    public async Task ContextItems_Remove_SendsTheIds()
    {
        var plugin = new StartupPlugin();
        await StartInitialized(plugin);

        await plugin.Context!.Items.RemoveAsync(["i1", "i2"], TestContext.Current.CancellationToken);
        await Eventually(() => !_changes.IsEmpty);

        var change = _changes.Single();
        change.Remove.ShouldBe(["i1", "i2"]);
        change.Upsert.ShouldBeNull();
    }

    [Fact]
    public async Task ContextItems_NotifyDataChanged_SendsAnItemsChangedWithNothingInIt()
    {
        var plugin = new StartupPlugin();
        await StartInitialized(plugin);

        await plugin.Context!.Items.NotifyDataChangedAsync(TestContext.Current.CancellationToken);
        await Eventually(() => !_changes.IsEmpty);

        _changes.Single().ShouldBe(new ItemsChangedParams(null, null, null, null));
    }

    private sealed class ItemActionPlugin : IItemSource, IActionHandler
    {
        public PluginActionRequest? Request;

        public Task<ItemLoad> LoadAsync(ItemLoadRequest request, CancellationToken ct) =>
            Task.FromResult(Reset([Item(1)]));

        public Task<ActionOutcome> InvokeAsync(PluginActionRequest request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new ActionOutcome(true, "acted:" + request.ResultId));
        }
    }

    [Fact]
    public async Task AnItemsCustomAction_ReachesTheActionHandlerWithTheItemsId()
    {
        var plugin = new ItemActionPlugin();
        var ignis = await StartInitialized(plugin);

        var result = await ignis.RequestAsync(
            ProtocolInfo.InvokeAction,
            new InvokeActionParams("i1", "act", null),
            ProtocolJsonContext.Default.InvokeActionParams,
            ProtocolJsonContext.Default.InvokeActionResult,
            TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken);

        plugin.Request.ShouldBe(new PluginActionRequest("i1", "act"));
        result.Outcome.ShouldBe("keepOpen");
        result.SetQuery.ShouldBe("acted:i1");
    }
}
