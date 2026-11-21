using System.Text.Json;
using Ignis.Plugins.Protocol;
using Shouldly;

namespace Ignis.Plugins.Tests;

public sealed class ProtocolMessagesTests
{
    [Fact]
    public void Nulls_AreOmitted_AndNamesAreCamelCase()
    {
        var json = JsonSerializer.Serialize(
            new ResultDto("a", "b", null, null, null, null, null, null), ProtocolJsonContext.Default.ResultDto);

        json.ShouldBe("{\"id\":\"a\",\"title\":\"b\"}");
    }

    [Fact]
    public void AnAction_RoundTripsWithItsDefaultFlag()
    {
        var action = new ActionDto("open", "Open", true, null, "hide", new ConfirmDto("Sure?", "Really?", null),
            "openTarget", null, "https://example.com", null, ["--x"], null);

        var json = JsonSerializer.Serialize(action, ProtocolJsonContext.Default.ActionDto);
        var back = JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.ActionDto);

        json.ShouldContain("\"default\":true");
        back.ShouldNotBeNull();
        back.Default.ShouldBeTrue();
        back.Confirm!.Title.ShouldBe("Sure?");
        back.Args.ShouldBe(["--x"]);
    }

    [Fact]
    public void AQueryCancel_RoundTrips()
    {
        var json = JsonSerializer.Serialize(new QueryCancelParams("q7"), ProtocolJsonContext.Default.QueryCancelParams);
        var back = JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.QueryCancelParams);

        json.ShouldBe("{\"queryId\":\"q7\"}");
        back.ShouldBe(new QueryCancelParams("q7"));
        ProtocolInfo.QueryCancel.ShouldBe("query/cancel");
    }

    [Fact]
    public void AMissingList_ReadsAsNull_NotAsAnError()
    {
        var update = JsonSerializer.Deserialize(
            "{\"queryId\":\"q\",\"results\":[],\"done\":true}", ProtocolJsonContext.Default.ResultsUpdateParams);

        update.ShouldNotBeNull();
        update.Remove.ShouldBeNull();
        update.Done.ShouldBeTrue();
    }
    // ---- host services (plan 3) ----------------------------------------------------------------

    private static string RoundTrip<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, out T back)
    {
        var json = JsonSerializer.Serialize(value, type);
        back = JsonSerializer.Deserialize(json, type)!;
        return json;
    }

    [Fact]
    public void TheHostServiceRecords_RoundTripInCamelCase()
    {
        var ctx = ProtocolJsonContext.Default;

        RoundTrip(new TextParams("hi"), ctx.TextParams, out var text).ShouldBe("{\"text\":\"hi\"}");
        text.ShouldBe(new TextParams("hi"));

        RoundTrip(new ClipboardTextResult("clip"), ctx.ClipboardTextResult, out var clip).ShouldBe("{\"text\":\"clip\"}");
        clip.ShouldBe(new ClipboardTextResult("clip"));
        RoundTrip(new ClipboardTextResult(null), ctx.ClipboardTextResult, out _).ShouldBe("{}");

        RoundTrip(new OpenParams("https://example.com"), ctx.OpenParams, out var open).ShouldBe("{\"target\":\"https://example.com\"}");
        open.ShouldBe(new OpenParams("https://example.com"));

        RoundTrip(new LaunchParams("app.exe", ["-a"], "work"), ctx.LaunchParams, out var launch)
            .ShouldBe("{\"command\":\"app.exe\",\"args\":[\"-a\"],\"workingDirectory\":\"work\"}");
        launch.Command.ShouldBe("app.exe");
        launch.Args.ShouldBe(["-a"]);
        launch.WorkingDirectory.ShouldBe("work");

        RoundTrip(new NotifyParams("t", "m"), ctx.NotifyParams, out var notify).ShouldBe("{\"title\":\"t\",\"message\":\"m\"}");
        notify.ShouldBe(new NotifyParams("t", "m"));

        RoundTrip(new SecretSetParams("token", null), ctx.SecretSetParams, out var secret).ShouldBe("{\"key\":\"token\"}");
        secret.ShouldBe(new SecretSetParams("token", null));
    }

    [Fact]
    public void SettingsValues_RoundTripInCamelCase()
    {
        using var doc = JsonDocument.Parse("{\"name\":\"x\",\"on\":true,\"n\":2.5}");
        var values = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

        var json = RoundTrip(
            new PluginSettingsValues(values, new Dictionary<string, string> { ["apiKey"] = "k" }),
            ProtocolJsonContext.Default.PluginSettingsValues,
            out var back);

        json.ShouldBe("{\"values\":{\"name\":\"x\",\"on\":true,\"n\":2.5},\"secrets\":{\"apiKey\":\"k\"}}");
        back.Values["name"].GetString().ShouldBe("x");
        back.Values["on"].GetBoolean().ShouldBeTrue();
        back.Values["n"].GetDouble().ShouldBe(2.5);
        back.Secrets["apiKey"].ShouldBe("k");

        var changed = RoundTrip(new SettingsChangedParams(values), ProtocolJsonContext.Default.SettingsChangedParams, out var changedBack);
        changed.ShouldBe("{\"values\":{\"name\":\"x\",\"on\":true,\"n\":2.5}}");
        changedBack.Values.Keys.ShouldBe(["name", "on", "n"]);
    }

    [Fact]
    public void TheHostServiceNamesAndCodes_AreTheProtocols()
    {
        ProtocolInfo.HostClipboardSet.ShouldBe("host/clipboard/set");
        ProtocolInfo.HostClipboardGet.ShouldBe("host/clipboard/get");
        ProtocolInfo.HostOpen.ShouldBe("host/open");
        ProtocolInfo.HostLaunch.ShouldBe("host/launch");
        ProtocolInfo.HostNotify.ShouldBe("host/notify");
        ProtocolInfo.HostPaste.ShouldBe("host/paste");
        ProtocolInfo.HostSetQuery.ShouldBe("host/setQuery");
        ProtocolInfo.HostSettingsGet.ShouldBe("host/settings/get");
        ProtocolInfo.HostSecretsSet.ShouldBe("host/secrets/set");
        ProtocolInfo.HostAllowForeground.ShouldBe("host/allowForeground");
        ProtocolInfo.SettingsChanged.ShouldBe("settings/changed");
        ProtocolInfo.PermissionDenied.ShouldBe(-32002);
        ProtocolInfo.RateLimited.ShouldBe(-32003);
        ProtocolInfo.NotAvailable.ShouldBe(-32004);
    }
}
