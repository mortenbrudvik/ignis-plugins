using System.Reflection;
using System.Runtime.Versioning;
using Shouldly;

namespace Ignis.Plugins.Tests;

public class PackagingTests
{
    [Theory]
    [InlineData(typeof(Ignis.Plugins.Sdk.PluginHost))]
    [InlineData(typeof(Ignis.Plugins.Protocol.ResultDto))]
    public void TheSdkAndTheProtocol_DoNotTargetAWindowsSdkVersion(Type type)
    {
        // A Windows 10/11 SDK target framework (net10.0-windows10.0.x) puts Microsoft.Windows.SDK.NET.dll
        // (26 MB) and WinRT.Runtime.dll in a plugin's deps.json and package, and loads a second copy of
        // them inside every plugin's load context. Plugins and the SDK don't use WinRT APIs.
        var platform = type.Assembly.GetCustomAttribute<TargetPlatformAttribute>()?.PlatformName;

        (platform is null or "Windows7.0").ShouldBeTrue($"{type.Assembly.GetName().Name} targets {platform}");
    }
}
