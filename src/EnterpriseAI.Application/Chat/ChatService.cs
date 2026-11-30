namespace EnterpriseAI.Application.Chat;

public sealed class ChatService(ILlmProvider provider)
{
    public Task<ChatAnswer> SendAsync(string message, CancellationToken cancellationToken)
    {
        return provider.GenerateAsync(message, cancellationToken);
    }
}
