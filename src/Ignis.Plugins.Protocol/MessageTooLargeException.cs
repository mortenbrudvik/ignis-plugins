namespace Ignis.Plugins.Protocol;

/// <summary>
/// A message is longer than <see cref="ProtocolInfo.MaxMessageBytes"/> and was not sent: the other end would drop the
/// connection on reading it. Nothing of the message was written, so the connection is still good.
/// </summary>
/// <remarks>
/// It is deliberately not an <see cref="InvalidOperationException"/>, which code around a connection often reads
/// as "the connection is gone": a message that was too large is a bug to log, and the connection goes on working.
/// </remarks>
public sealed class MessageTooLargeException : Exception
{
    /// <summary>Creates the exception for a message of <paramref name="bytes"/> bytes.</summary>
    /// <param name="bytes">The message's size in bytes, without the newline that ends it.</param>
    public MessageTooLargeException(int bytes)
        : base($"A message of {bytes} bytes is over the {ProtocolInfo.MaxMessageBytes} bytes allowed.")
    {
        Bytes = bytes;
    }

    /// <summary>The message's size in bytes, without the newline that ends it.</summary>
    public int Bytes { get; }
}
