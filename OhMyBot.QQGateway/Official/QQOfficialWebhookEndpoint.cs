using System.Text;
using OhMyBot.QQBot;

namespace OhMyBot.QQOfficialGateway;

public static class QQOfficialWebhookEndpoint
{
    public static async Task<IResult> HandleAsync(HttpRequest request, QQBotWebhookProcessor processor,
        QQOfficialInboundQueue queue, QQOfficialGatewayOptions options, CancellationToken cancellationToken = default,
        QQOfficialInteractionAcknowledger? acknowledger = null)
    {
        if (request.ContentLength > options.MaxWebhookBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        using var buffer = new MemoryStream();
        var block = new byte[8192];
        while (true)
        {
            var count = await request.Body.ReadAsync(block, cancellationToken);
            if (count == 0) break;
            if (buffer.Length + count > options.MaxWebhookBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            await buffer.WriteAsync(block.AsMemory(0, count), cancellationToken);
        }

        var result = processor.Process(buffer.ToArray(), request.Headers["X-Bot-Appid"].ToString(),
            request.Headers["X-Signature-Timestamp"].ToString(), request.Headers["X-Signature-Ed25519"].ToString());
        if (result.StatusCode == StatusCodes.Status200OK && result.Event is { } evt)
        {
            if (queue.TryEnqueue(evt) == QQOfficialEnqueueResult.Unavailable)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (acknowledger is not null) _ = acknowledger.BeginAsync(evt);
        }
        return Results.Text(result.ResponseBody, "application/json", Encoding.UTF8, result.StatusCode);
    }
}
