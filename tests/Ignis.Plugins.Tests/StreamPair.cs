using System.IO;
using System.IO.Pipelines;

namespace Ignis.Plugins.Tests;

/// <summary>
/// Two connected stream ends: whatever one end writes to its <c>Output</c> the other end reads from its
/// <c>Input</c>, the way a host and a plugin process are wired through stdin and stdout.
/// </summary>
internal static class StreamPair
{
    public static ((Stream Input, Stream Output) A, (Stream Input, Stream Output) B) Create()
    {
        var aToB = new Pipe();
        var bToA = new Pipe();
        return (
            (bToA.Reader.AsStream(), aToB.Writer.AsStream()),
            (aToB.Reader.AsStream(), bToA.Writer.AsStream()));
    }
}
