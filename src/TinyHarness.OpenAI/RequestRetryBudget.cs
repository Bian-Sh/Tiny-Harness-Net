using System.Net;
using System.Text.Json;
using static TinyHarness.OpenAI.OpenAiAdapter;

namespace TinyHarness.OpenAI;

/// <summary>响应前的重连规则：不重试结果不明的网络请求、永久错误或已接受的输出流。</summary>
internal sealed class RequestRetryBudget
{
    private int attempts;

    internal bool TrySchedule(TimeSpan suggestedWait, out TimeSpan delay)
    {
        delay = default;
        if (suggestedWait > TimeSpan.FromSeconds(30)) return false;
        var attempt = Interlocked.Increment(ref attempts) - 1;
        if (attempt > 4) return false;
        var baseline = TimeSpan.FromMilliseconds(500 * (1 << attempt));
        delay = suggestedWait > baseline ? suggestedWait : baseline;
        return true;
    }

    internal static async Task<TimeSpan?> ReadDelayAsync(HttpResponseMessage response, CancellationToken token)
    {
        var metadata = await ReadRejectionMetadataAsync(response.Content, token).ConfigureAwait(false);
        if (metadata is not { } inspected) return null;
        var (code, type) = inspected;
        static bool Permanent(string? value) => value is "insufficient_quota" or "quota_exceeded" or "billing_hard_limit_reached"
            or "billing_not_active" or "invalid_api_key" or "authentication_error" or "permission_error" or "forbidden"
            or "model_not_found" or "model_not_available" or "model_unavailable" or "unsupported_model"
            or "model_not_supported" or "model_access_denied" or "insufficient_credits" or "invalid_request_error";
        if (Permanent(code) || Permanent(type)) return null;
        var retryAfter = response.Headers.RetryAfter;
        if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge && retryAfter is null) return null;
        if (response.StatusCode == HttpStatusCode.TooManyRequests && retryAfter is null &&
            code is not ("rate_limit_exceeded" or "rate_limit_error") && type is not ("rate_limit_error" or "rate_limit_exceeded")) return null;
        return retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.Zero;
    }

    private static async Task<(string? Code, string? Type)?> ReadRejectionMetadataAsync(HttpContent content, CancellationToken token)
    {
        const int limit = 8192;
        var media = content.Headers.ContentType?.MediaType;
        if (media is null || !media.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            && !media.EndsWith("+json", StringComparison.OrdinalIgnoreCase)) return (null, null);
        if (content.Headers.ContentLength > limit) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var stream = await content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            var buffer = new byte[limit + 1];
            var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, budget.Token).ConfigureAwait(false);
            if (count == 0) return (null, null);
            if (count > limit) return null;
            using var document = JsonDocument.Parse(buffer.AsMemory(0, count), new JsonDocumentOptions { MaxDepth = 12 });
            var error = Property(document.RootElement, "error");
            if (error.ValueKind != JsonValueKind.Object) return null;
            return (Property(error, "code").GetStringOrNull(), Property(error, "type").GetStringOrNull());
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is JsonException or IOException or HttpRequestException) { return null; }
    }
}
