using EnterpriseAI.Api.Contracts;
using EnterpriseAI.Application.Chat;
using EnterpriseAI.Infrastructure.AI;
using EnterpriseAI.Api.Auth;
using EnterpriseAI.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using EnterpriseAI.Application.Knowledge;
using EnterpriseAI.Infrastructure.Knowledge;
using EnterpriseAI.Api.Setup;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers().ConfigureApiBehaviorOptions(options =>
{
    options.InvalidModelStateResponseFactory = context =>
    {
        var isLogin = context.HttpContext.Request.Path.StartsWithSegments("/api/auth");
        return new BadRequestObjectResult(new ApiError(
            isLogin ? "invalid_credentials" : "invalid_message",
            isLogin ? "請提供有效的帳號與密碼。" : "訊息不可空白，且長度不得超過 2000 個 UTF-16 字元。",
            context.HttpContext.TraceIdentifier));
    };
});
builder.Services.AddDbContext<IdentityDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("EnterpriseAi")));
builder.Services.AddIdentity<ApplicationUser, IdentityRole>()
    .AddEntityFrameworkStores<IdentityDbContext>();
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = "EnterpriseAI.Session";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromHours(1);
    options.SlidingExpiration = false;
    options.Events.OnRedirectToLogin = context =>
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        // 匿名請求在 Controller 執行前即被攔截，須由 Cookie challenge 回傳安全錯誤。
        if (context.Request.Path.StartsWithSegments("/api/approvals"))
        {
            context.Response.Headers.CacheControl = "no-store";
            return context.Response.WriteAsJsonAsync(new ApiError("authentication_required",
                "請先登入後再查詢簽核單。", context.HttpContext.TraceIdentifier),
                cancellationToken: context.HttpContext.RequestAborted);
        }
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };
});
builder.Services.AddAuthorization();
builder.Services.AddScoped<ChatService>();
builder.Services.AddSingleton<IEmbeddingProvider, LocalEmbeddingProvider>();
builder.Services.AddScoped<KnowledgeIndex>();
// 全主機共用啟動時設定；動態重載不得讓聊天使用尚未驗證的金鑰或模型。
builder.Services.AddSingleton(services =>
{
    var config = services.GetRequiredService<IConfiguration>();
    return new GeminiSettings(config["GEMINI_API_KEY"], config["GEMINI_MODEL"], config["GEMINI_EMBEDDING_MODEL"]);
});
builder.Services.AddScoped(services =>
{
    var settings = services.GetRequiredService<GeminiSettings>();
    return new GeminiKnowledgeService(services.GetRequiredService<IdentityDbContext>(),
        services.GetRequiredService<IHttpClientFactory>().CreateClient("Gemini"),
        settings.ApiKey, settings.Model, settings.EmbeddingModel);
});
builder.Services.AddSingleton<ILlmProvider, MockLlmProvider>();
builder.Services.AddHttpClient("Gemini", client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
    client.MaxResponseContentBufferSize = 1024 * 1024;
})
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .RedactLoggedHeaders(_ => true)
    .RemoveAllLoggers();
builder.Services.AddKeyedScoped<ChatService>("gemini", (services, _) =>
{
    var settings = services.GetRequiredService<GeminiSettings>();
    return new ChatService(new GeminiLlmProvider(
        services.GetRequiredService<IHttpClientFactory>().CreateClient("Gemini"),
        settings.ApiKey, settings.Model));
});
builder.Services.AddOpenApi();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(services =>
{
    var settings = services.GetRequiredService<GeminiSettings>();
    return new GeminiReadinessProbe(services.GetRequiredService<IHttpClientFactory>().CreateClient("Gemini"),
        settings.ApiKey, settings.Model, settings.EmbeddingModel);
});
builder.Services.AddSingleton<IGeminiReadiness, GeminiReadiness>();
builder.Services.AddHostedService<GeminiReadinessStartup>();
var app = builder.Build();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/setup/gemini"))
        context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
if (DemoIdentitySeed.IsEnabled(app.Environment, app.Configuration))
{
    await DemoIdentitySeed.InitializeAsync(app.Services, app.Configuration, app.Lifetime.ApplicationStopping);
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<KnowledgeIndex>().RebuildAsync(app.Lifetime.ApplicationStopping);
}
app.UseAuthentication();
app.UseAuthorization();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
app.MapGet("/health/live", () => Results.Ok(new { status = "healthy" }));
app.MapControllers();
app.Run();

public partial class Program;
