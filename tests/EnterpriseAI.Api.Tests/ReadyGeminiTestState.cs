using EnterpriseAI.Api.Setup;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseAI.Api.Tests;

// 僅供既有供應商與 ACL 測試隔離 readiness；不在產品註冊或環境設定提供旁路。
internal sealed class ReadyGeminiTestState : IGeminiReadiness
{
    public GeminiSetupState Current => new("ready");
    public Task<GeminiSetupState> RetryAsync(CancellationToken cancellationToken) => Task.FromResult(Current);
    public static void Register(IServiceCollection services) => services.AddSingleton<IGeminiReadiness, ReadyGeminiTestState>();
}
