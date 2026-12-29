using EasyNetQ.Persistent;
using RabbitMQ.Client.Exceptions;

namespace EasyNetQ;

/// <summary>
///     Recognizes the broker's report of a missing exchange
/// </summary>
internal static class MissingExchange
{
    private const string ReplyTextPrefix = "no exchange '";
    private const string TruncatedReplyTextSuffix = "...";

    public static bool IsReportedBy(Exception exception, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? replyText)
    {
        replyText = exception is OperationInterruptedException { ShutdownReason: { ReplyCode: AmqpErrorCodes.NotFound, ReplyText: { } text } }
            && text.IndexOf(ReplyTextPrefix, StringComparison.Ordinal) >= 0
                ? text
                : null;
        return replyText is not null;
    }

    /// <summary>
    ///     Whether declaring the exchange and publishing again cannot duplicate the message
    /// </summary>
    /// <param name="exception">The failure</param>
    /// <param name="exchange">The exchange the message was sent to; null if the failure precedes the publish</param>
    /// <param name="publisherConfirms">Whether the publish waited for a confirmation</param>
    public static bool CanPublishAgain(Exception exception, string? exchange, bool publisherConfirms)
    {
        if (!IsReportedBy(exception, out var replyText)) return false;

        // Without confirms the failure means that an earlier publish had closed the channel: this message was not sent.
        // With confirms a missing exchange closes the channel for every message in flight, and those sent to other
        // exchanges may have been routed
        return exchange is null || !publisherConfirms || Names(replyText, exchange);
    }

    private static bool Names(string replyText, string exchange)
    {
        var name = replyText.Substring(replyText.IndexOf(ReplyTextPrefix, StringComparison.Ordinal) + ReplyTextPrefix.Length);
        if (name.StartsWith(exchange + "'", StringComparison.Ordinal)) return true;

        // the broker cuts a reply text longer than 255 bytes
        return name.EndsWith(TruncatedReplyTextSuffix, StringComparison.Ordinal)
            && exchange.StartsWith(name.Substring(0, name.Length - TruncatedReplyTextSuffix.Length), StringComparison.Ordinal);
    }
}
