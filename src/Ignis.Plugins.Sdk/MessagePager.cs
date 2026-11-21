using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Ignis.Plugins.Sdk;

/// <summary>
/// Splits a long list into pages that each fit in one message, so a plugin with thousands of items or results
/// never sends a line longer than the host accepts.
/// </summary>
internal static class MessagePager
{
    /// <summary>What the items of one page add up to, at most, once written as JSON.</summary>
    public const int PageBytes = 1024 * 1024;

    /// <summary>
    /// Groups <paramref name="items"/>, in order, into pages of whole items. An item that alone is over
    /// <see cref="PageBytes"/> cannot be sent: it is handed to <paramref name="tooLarge"/> and left out.
    /// </summary>
    public static IEnumerable<IReadOnlyList<T>> Pages<T>(IEnumerable<T> items, JsonTypeInfo<T> type, Action<T> tooLarge)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var page = new List<T>();
        var pageBytes = 0;
        foreach (var item in items)
        {
            buffer.ResetWrittenCount();
            using (var writer = new Utf8JsonWriter(buffer))
                JsonSerializer.Serialize(writer, item, type);
            var size = buffer.WrittenCount;

            if (size > PageBytes)
            {
                tooLarge(item);
                continue;
            }

            if (pageBytes + size > PageBytes)
            {
                yield return page;
                page = [];
                pageBytes = 0;
            }

            page.Add(item);
            pageBytes += size;
        }

        if (page.Count > 0)
            yield return page;
    }
}
