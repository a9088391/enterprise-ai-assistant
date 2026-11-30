using EnterpriseAI.Application.Knowledge;

namespace EnterpriseAI.Api.Contracts;

public sealed record ChatResponse(
    string Answer,
    string Provider,
    string Model,
    string RequestId,
    bool IsMock,
    string Mode = "general",
    string? ConversationId = null)
{
    public KnowledgeSource[] Sources { get; init; } = [];
    public string[] ToolExecutions => [];
    public object? Usage => null;
}
