namespace EnterpriseAI.Application.Chat;

public interface ILlmProvider
{
    Task<ChatAnswer> GenerateAsync(string message, CancellationToken cancellationToken);
}

public sealed record ChatAnswer(string Answer, string Provider, string Model, bool IsMock);
