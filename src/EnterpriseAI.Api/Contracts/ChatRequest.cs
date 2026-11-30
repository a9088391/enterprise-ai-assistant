using System.ComponentModel.DataAnnotations;

namespace EnterpriseAI.Api.Contracts;

public sealed class ChatRequest
{
    [Required]
    [StringLength(2000)]
    public string Message { get; init; } = string.Empty;

    public string? Provider { get; init; }

    public string? Mode { get; init; }
}
