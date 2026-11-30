using EnterpriseAI.Api.Contracts;
using EnterpriseAI.Infrastructure.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace EnterpriseAI.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/approvals")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ApprovalsController(IdentityDbContext db) : ControllerBase
{
    [HttpGet("{requestNo}")]
    [ProducesResponseType<ApprovalResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ApiError>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ApiError>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ApprovalResponse>> Get(string requestNo, CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        // 只信任 Identity 主體 ID；擁有人、部門與目前角色均由資料庫核對，避免舊 Cookie 權限繼續生效。
        var approval = userId is null ? null : await db.ApprovalRequests.AsNoTracking()
            .Where(approval => approval.RequestNo == requestNo && approval.OwnerUserId == userId
                && db.Users.Any(user => user.Id == userId && user.Department != ""
                    && user.Department == approval.Department)
                && db.UserRoles.Any(userRole => userRole.UserId == userId
                    && db.Roles.Any(role => role.Id == userRole.RoleId && role.NormalizedName == "EMPLOYEE")))
            .Select(approval => new ApprovalResponse(approval.RequestNo, approval.Status,
                approval.CurrentStep, approval.CurrentStepName))
            .SingleOrDefaultAsync(cancellationToken);

        // 不存在與無權限共用回應，避免由單號探測簽核資料。
        return approval is not null ? Ok(approval) : StatusCode(StatusCodes.Status403Forbidden,
            new ApiError("approval_access_denied", "無權限查詢此簽核單。", HttpContext.TraceIdentifier));
    }
}
