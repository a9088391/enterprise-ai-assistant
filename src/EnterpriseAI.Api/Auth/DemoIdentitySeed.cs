using EnterpriseAI.Infrastructure.Approvals;
using EnterpriseAI.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseAI.Api.Auth;

internal static class DemoIdentitySeed
{
    private static readonly (string UserName, string Department, string Role, string PasswordKey)[] Accounts =
    [
        ("employee-a", "Engineering", "Employee", "DEMO_EMPLOYEE_A_PASSWORD"),
        ("employee-b", "Finance", "Employee", "DEMO_EMPLOYEE_B_PASSWORD"),
        ("manager-a", "Engineering", "Manager", "DEMO_MANAGER_A_PASSWORD"),
        ("manager-b", "Finance", "Manager", "DEMO_MANAGER_B_PASSWORD"),
        ("admin", "Administration", "Admin", "DEMO_ADMIN_PASSWORD")
    ];

    internal static bool IsEnabled(IHostEnvironment environment, IConfiguration configuration) =>
        environment.IsDevelopment() && configuration.GetValue<bool>("DemoAuth:Enabled");

    internal static async Task InitializeAsync(IServiceProvider services, IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("EnterpriseAi")))
            throw new InvalidOperationException("Demo auth requires ConnectionStrings:EnterpriseAi.");

        using var scope = services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var passwords = new Dictionary<string, string>();
        // 先驗證全部本機憑證，避免缺漏或弱密碼導致半套示範資料。
        foreach (var account in Accounts)
        {
            var password = configuration[account.PasswordKey];
            if (string.IsNullOrWhiteSpace(password))
                throw new InvalidOperationException($"Demo auth requires {account.PasswordKey}.");
            passwords.Add(account.PasswordKey, password);
            foreach (var validator in users.PasswordValidators)
                EnsureSuccess(await validator.ValidateAsync(users, new ApplicationUser { UserName = account.UserName }, password));
        }

        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        await db.Database.MigrateAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        foreach (var role in Accounts.Select(x => x.Role).Distinct())
        {
            if (!await roles.RoleExistsAsync(role))
                EnsureSuccess(await roles.CreateAsync(new IdentityRole(role)));
        }
        foreach (var account in Accounts)
        {
            // 重啟只補缺少的帳號，不覆寫既有資料、密碼或角色。
            if (await users.FindByNameAsync(account.UserName) is not null)
                continue;
            var user = new ApplicationUser
            {
                UserName = account.UserName,
                DisplayName = account.UserName,
                Department = account.Department
            };
            EnsureSuccess(await users.CreateAsync(user, passwords[account.PasswordKey]));
            EnsureSuccess(await users.AddToRoleAsync(user, account.Role));
        }
        // 簽核資料在帳號建立後補入同一交易，重啟不覆寫既有狀態或擁有人。
        if (!await db.ApprovalRequests.AnyAsync(approval => approval.RequestNo == "PR20260038", cancellationToken))
        {
            var owner = await users.FindByNameAsync("employee-a")
                ?? throw new InvalidOperationException("Demo approval owner is missing.");
            db.ApprovalRequests.Add(new ApprovalRequest
            {
                RequestNo = "PR20260038",
                OwnerUserId = owner.Id,
                Department = "Engineering",
                Status = "Pending",
                CurrentStep = 2,
                CurrentStepName = "部門主管"
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static void EnsureSuccess(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException("Demo identity initialization failed: " +
                string.Join(", ", result.Errors.Select(error => error.Code)));
    }
}
