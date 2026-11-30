using EnterpriseAI.Api.Contracts;
using EnterpriseAI.Application.Chat;
using Microsoft.AspNetCore.Mvc;
using EnterpriseAI.Infrastructure.Identity;
using EnterpriseAI.Infrastructure.Knowledge;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using Npgsql;
using EnterpriseAI.Api.Setup;

namespace EnterpriseAI.Api.Controllers;

[ApiController]
[Route("api/chat")]
public sealed class ChatController(ChatService chatService,
    [FromKeyedServices("gemini")] ChatService geminiChatService,
    IdentityDbContext db, KnowledgeIndex knowledge, ILogger<ChatController> logger, GeminiKnowledgeService geminiKnowledge,
    IGeminiReadiness readiness) : ControllerBase
{
    [HttpPost]
    [ProducesResponseType<ChatResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ApiError>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ApiError>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ApiError>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ApiError>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ApiError>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ApiError>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ApiError>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<ChatResponse>> Send(ChatRequest request, CancellationToken cancellationToken)
    {
        if (request.Mode is not (null or "general" or "knowledge"))
            return BadRequest(new ApiError("invalid_mode", "模式僅支援 general 或 knowledge。", HttpContext.TraceIdentifier));
        if (readiness.Current.State != "ready")
        {
            Response.Headers.CacheControl = "no-store";
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ApiError("gemini_not_ready",
                "Gemini 尚未通過後端驗證，請先完成設定並重試。", HttpContext.TraceIdentifier));
        }
        if (request.Mode == "knowledge")
            return await SendKnowledge(request, cancellationToken);
        if (request.Provider is not (null or "mock" or "gemini"))
        {
            return BadRequest(new ApiError("invalid_provider", "供應商僅支援 mock 或 gemini。",
                HttpContext.TraceIdentifier));
        }
        var service = request.Provider == "mock" ? chatService : geminiChatService;
        try
        {
            var answer = await service.SendAsync(request.Message, cancellationToken);
            return Ok(new ChatResponse(answer.Answer, answer.Provider, answer.Model,
                HttpContext.TraceIdentifier, answer.IsMock));
        }
        catch (LlmProviderException exception)
        {
            return StatusCode(exception.StatusCode, new ApiError(exception.Code, exception.Message,
                HttpContext.TraceIdentifier));
        }
    }

    private async Task<ActionResult<ChatResponse>> SendKnowledge(ChatRequest request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (User.Identity?.IsAuthenticated != true)
            return Unauthorized(new ApiError("authentication_required", "請先登入後再查詢知識庫。", HttpContext.TraceIdentifier));

        var operation = "authorization";
        try
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            // 只信任 Identity 主體 ID，角色即時由資料庫核對，不能由請求或舊 Cookie 提升權限。
            var roles = userId is null ? [] : await (
                from membership in db.UserRoles
                join role in db.Roles on membership.RoleId equals role.Id
                where membership.UserId == userId && db.Users.Any(user => user.Id == userId)
                select role.NormalizedName).ToArrayAsync(cancellationToken);
            if (!roles.Any(role => role is "EMPLOYEE" or "MANAGER" or "ADMIN"))
                return StatusCode(StatusCodes.Status403Forbidden, new ApiError("knowledge_access_denied",
                    "無權限查詢知識庫。", HttpContext.TraceIdentifier));
            if (request.Provider is not (null or "mock" or "gemini"))
                return BadRequest(new ApiError("invalid_provider", "供應商僅支援 mock 或 gemini。", HttpContext.TraceIdentifier));

            operation = "retrieval";
            var canReadManagerDocument = roles.Any(role => role is "MANAGER" or "ADMIN");
            if (request.Provider != "mock")
            {
                var result = await geminiKnowledge.SendAsync(request.Message, canReadManagerDocument, cancellationToken);
                return Ok(new ChatResponse(result.Answer.Answer, result.Answer.Provider, result.Answer.Model,
                    HttpContext.TraceIdentifier, result.Answer.IsMock, "knowledge")
                { Sources = result.Sources });
            }
            var sources = await knowledge.SearchAsync(request.Message, canReadManagerDocument, cancellationToken);
            var answer = sources.Length == 0 ? "依目前可用資料無法確認。" : $"Mock 示範：{sources[0].Excerpt}";
            return Ok(new ChatResponse(answer, "mock", "mock-knowledge-v1", HttpContext.TraceIdentifier,
                true, "knowledge")
            { Sources = sources });
        }
        catch (LlmProviderException exception)
        {
            return StatusCode(exception.StatusCode, new ApiError(exception.Code, exception.Message, HttpContext.TraceIdentifier));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && IsDatabaseFailure(exception))
        {
            // 僅記錄操作與關聯碼；資料庫錯誤文字可能包含 SQL 或內部資料，不傳回也不複製到此日誌。
            logger.LogWarning("Knowledge database unavailable during {Operation}. TraceId: {TraceId}",
                operation, HttpContext.TraceIdentifier);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ApiError("knowledge_unavailable",
                "知識庫暫時無法使用，請稍後再試。", HttpContext.TraceIdentifier));
        }
    }

    private static bool IsDatabaseFailure(Exception exception) => exception is NpgsqlException or TimeoutException
        or InvalidOperationException { InnerException: NpgsqlException or TimeoutException };
}
