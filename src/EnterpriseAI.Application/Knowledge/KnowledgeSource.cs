namespace EnterpriseAI.Application.Knowledge;

public sealed record KnowledgeSource(string DocumentId, string Title, string Version,
    string Section, string ChunkId, string Excerpt);
