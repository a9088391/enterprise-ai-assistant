using EnterpriseAI.Application.Chat;

namespace EnterpriseAI.Infrastructure.AI;

public sealed class MockLlmProvider : ILlmProvider
{
    public Task<ChatAnswer> GenerateAsync(string message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var answer = message.Contains("冪等", StringComparison.Ordinal)
            ? "【Mock 示範】冪等性是指同一操作重複執行多次，結果與執行一次相同。例如，把訂單狀態設定為「已付款」，重複設定仍是「已付款」；每次都扣款則不具冪等性。"
            : $"【Mock 示範】已收到你的問題：「{message}」。目前使用預先撰寫的示範回覆，未呼叫外部模型，無法確認此問題的實際答案。你可以試問「什麼是冪等性？」查看範例說明。";
        return Task.FromResult(new ChatAnswer(answer, "mock", "mock-v1", true));
    }
}
