using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EnterpriseAI.Application.Chat;

namespace EnterpriseAI.Infrastructure.AI;

internal sealed class GeminiEmbeddingProvider(HttpClient client, string apiKey, string model)
{
    internal const int Dimensions = 768;

    internal async Task<float[][]> EmbedAsync(string[] inputs, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(client.Timeout);
        var operationToken = deadline.Token;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:batchEmbedContents");
                request.Headers.Add("x-goog-api-key", apiKey);
                request.Content = JsonContent.Create(new
                {
                    requests = inputs.Select(text => new
                    {
                        model = $"models/{model}",
                        content = new { parts = new[] { new { text } } },
                        outputDimensionality = Dimensions
                    }).ToArray()
                });
                using var response = await client.SendAsync(request, operationToken);
                // 與 生成請求 相同：只對明確的暫時失敗重試一次，未知送出結果不重送。
                if (attempt == 0 && response.StatusCode is HttpStatusCode.TooManyRequests or
                    HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or
                    HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                {
                    response.Dispose();
                    await Task.Delay(TimeSpan.FromMilliseconds(250), operationToken);
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new LlmProviderException("gemini_rate_limited", "Gemini 請求過於頻繁，請稍後再試。", 429);
                if (!response.IsSuccessStatusCode)
                    throw new LlmProviderException("gemini_upstream_error", "Gemini 暫時無法處理請求，請稍後再試。", 502, response.StatusCode);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(operationToken));
                return ReadVectors(body.RootElement, inputs.Length);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmProviderException("gemini_timeout", "Gemini 回應逾時，請稍後再試。", 504);
        }
        catch (HttpRequestException)
        {
            throw new LlmProviderException("gemini_unavailable", "無法連線至 Gemini，請稍後再試。", 502);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new LlmProviderException("gemini_invalid_response", "Gemini 回傳的內容無法辨識，請稍後再試。", 502);
        }
    }

    private static float[][] ReadVectors(JsonElement root, int count)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("embeddings", out var data)
            || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != count)
            throw new JsonException();
        var vectors = new float[count][];
        var index = 0;
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("values", out var values)
                || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() != Dimensions)
                throw new JsonException();
            var vector = new float[Dimensions];
            var offset = 0;
            double squaredLength = 0;
            foreach (var value in values.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetSingle(out var number) || !float.IsFinite(number))
                    throw new JsonException();
                vector[offset++] = number;
                squaredLength += (double)number * number;
            }
            // 以 double 檢查安全尺度，避免 PostgreSQL float 距離因極端有限值產生 NaN。
            if (!double.IsFinite(squaredLength) || squaredLength < 1e-6 || squaredLength > 1e6)
                throw new JsonException();
            // 同步 batchEmbedContents 依輸入順序回傳，整批驗證完成前不寫入。
            vectors[index++] = vector;
        }
        return vectors;
    }
}
