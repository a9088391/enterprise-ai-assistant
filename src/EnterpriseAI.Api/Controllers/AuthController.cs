using EnterpriseAI.Api.Auth;
using EnterpriseAI.Api.Contracts;
using EnterpriseAI.Infrastructure.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using System.Net;

namespace EnterpriseAI.Api.Controllers;

[ApiController]
[Route("api/auth")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AuthController(UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signIn,
    IHostEnvironment environment, IConfiguration configuration) : ControllerBase
{
    [HttpPost("login")]
    public async Task<ActionResult<CurrentUserResponse>> Login(LoginRequest request)
    {
        if (!DemoIdentitySeed.IsEnabled(environment, configuration))
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new ApiError("demo_auth_disabled", "本機示範登入未啟用。", HttpContext.TraceIdentifier));
        if (!IsSameOrigin() || !IsSecureOrLoopback())
            return StatusCode(StatusCodes.Status403Forbidden);

        var user = await users.FindByNameAsync(request.UserName);
        if (user is null || !(await signIn.CheckPasswordSignInAsync(user, request.Password, lockoutOnFailure: true)).Succeeded)
            return Unauthorized(new ApiError("invalid_credentials", "帳號或密碼不正確。", HttpContext.TraceIdentifier));

        // Cookie 的主體和角色僅由 Identity 儲存資料建立；切換身分會替換原 Cookie。
        await signIn.SignInAsync(user, isPersistent: false);
        return Ok(await ResponseFor(user));
    }

    [Authorize]
    [HttpGet("me")]
    public async Task<ActionResult<CurrentUserResponse>> Me()
    {
        var user = await users.GetUserAsync(User);
        return user is null ? Unauthorized() : Ok(await ResponseFor(user));
    }

    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        if (!IsSameOrigin())
            return StatusCode(StatusCodes.Status403Forbidden);
        await signIn.SignOutAsync();
        return NoContent();
    }

    private async Task<CurrentUserResponse> ResponseFor(ApplicationUser user) =>
        new(user.Id, user.UserName ?? string.Empty, user.DisplayName, user.Department,
            (await users.GetRolesAsync(user)).ToArray());

    private bool IsSameOrigin()
    {
        // Strict Cookie 之外也拒絕同站不同來源的寫入；無 Origin 的 CLI 請求仍可使用。
        if (Request.Headers["Sec-Fetch-Site"] == "cross-site")
            return false;
        if (!Request.Headers.TryGetValue("Origin", out var origin))
            return true;
        return Uri.TryCreate(origin.ToString(), UriKind.Absolute, out var uri)
            && Uri.TryCreate($"{Request.Scheme}://{Request.Host}", UriKind.Absolute, out var expected)
            && Uri.Compare(uri, expected, UriComponents.SchemeAndServer,
                UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private bool IsSecureOrLoopback() => Request.IsHttps
        || string.Equals(Request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(Request.Host.Host, out var address) && IPAddress.IsLoopback(address));
}
