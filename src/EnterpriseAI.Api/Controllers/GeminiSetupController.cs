using System.Text.Json;
using EnterpriseAI.Api.Setup;
using Microsoft.AspNetCore.Mvc;

namespace EnterpriseAI.Api.Controllers;

[ApiController]
[Route("api/setup/gemini")]
public sealed class GeminiSetupController(IGeminiReadiness readiness) : ControllerBase
{
    [HttpGet]
    public ActionResult<GeminiSetupState> Get()
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(readiness.Current);
    }

    [HttpPost]
    [Consumes("application/json")]
    public async Task<ActionResult<GeminiSetupState>> Retry([FromBody] JsonElement request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(await readiness.RetryAsync(cancellationToken));
    }
}
