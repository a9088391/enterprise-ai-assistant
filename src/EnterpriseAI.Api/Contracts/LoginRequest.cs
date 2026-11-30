using System.ComponentModel.DataAnnotations;

namespace EnterpriseAI.Api.Contracts;

public sealed record LoginRequest(
    [Required, StringLength(256)] string UserName,
    [Required, StringLength(1024)] string Password);

public sealed record CurrentUserResponse(string UserId, string UserName, string DisplayName,
    string Department, IReadOnlyList<string> Roles);
