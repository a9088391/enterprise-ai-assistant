using EnterpriseAI.Application.Chat;
using EnterpriseAI.Infrastructure.AI;

namespace EnterpriseAI.Api.Setup;

public sealed record GeminiSetupState(string State, string? Code = null, string? Message = null);

public interface IGeminiReadiness
{
    GeminiSetupState Current { get; }
    Task<GeminiSetupState> RetryAsync(CancellationToken cancellationToken);
}

public sealed class GeminiReadiness(GeminiReadinessProbe probe, TimeProvider clock,
    IHostApplicationLifetime lifetime) : IGeminiReadiness
{
    private readonly object sync = new();
    private GeminiSetupState current = probe.ConfigurationError is { } code ? Blocked(code) : new("checking");
    private Task<GeminiSetupState>? pending;
    private DateTimeOffset retryAfter;

    public GeminiSetupState Current { get { lock (sync) return current; } }

    public Task<GeminiSetupState> RetryAsync(CancellationToken cancellationToken)
    {
        lock (sync)
        {
            if (pending is { IsCompleted: false })
                return pending.WaitAsync(cancellationToken);
            if (current.State == "ready" || probe.ConfigurationError is not null || clock.GetUtcNow() < retryAfter)
                return Task.FromResult(current);
            current = new("checking");
            // 全應用共用一次驗證；瀏覽器中止不取消其他使用者正在等待的結果。
            pending = VerifyAsync();
            return pending.WaitAsync(cancellationToken);
        }
    }

    private async Task<GeminiSetupState> VerifyAsync()
    {
        await Task.Yield();
        GeminiSetupState result;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await probe.VerifyAsync(deadline.Token);
            result = new("ready");
        }
        catch (OperationCanceledException)
        {
            result = Blocked("gemini_timeout");
        }
        catch (LlmProviderException exception)
        {
            result = Blocked(exception.UpstreamStatusCode is System.Net.HttpStatusCode.BadRequest
                or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                or System.Net.HttpStatusCode.NotFound ? "gemini_access_denied" : exception.Code switch
                {
                    "gemini_rate_limited" => "gemini_rate_limited",
                    "gemini_timeout" => "gemini_timeout",
                    "gemini_access_denied" => "gemini_access_denied",
                    "gemini_upstream_error" or "gemini_unavailable" => "gemini_unavailable",
                    _ => "gemini_invalid_response"
                });
        }
        lock (sync)
        {
            current = result;
            retryAfter = clock.GetUtcNow().AddSeconds(30);
            return current;
        }
    }

    private static GeminiSetupState Blocked(string code) => new("blocked", code, code switch
    {
        "gemini_key_missing" => "後端尚未設定 GEMINI_API_KEY。設定後請重新建立容器或重新啟動後端。",
        "gemini_configuration_invalid" => "後端 Gemini 金鑰或模型設定格式無效。修正後請重新建立容器或重新啟動後端。",
        "gemini_access_denied" => "Gemini 金鑰、存取權限或模型無法使用。請檢查後端設定。",
        "gemini_rate_limited" => "Gemini 配額不足或請求過於頻繁，請稍後重試。",
        "gemini_timeout" => "Gemini 驗證逾時，請稍後重試。",
        "gemini_invalid_response" => "Gemini 驗證回應無效，請稍後重試。",
        _ => "Gemini 暫時無法連線或服務忙碌，請稍後重試。"
    });
}

public sealed class GeminiReadinessStartup(IGeminiReadiness readiness) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) =>
        await readiness.RetryAsync(stoppingToken);
}
