using EnterpriseAI.Infrastructure.Approvals;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseAI.Infrastructure.Identity;

public sealed class IdentityDbContext(DbContextOptions<IdentityDbContext> options)
    : IdentityDbContext<ApplicationUser>(options)
{
    public DbSet<ApprovalRequest> ApprovalRequests => Set<ApprovalRequest>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<ApplicationUser>(user =>
        {
            user.Property(x => x.DisplayName).HasMaxLength(100);
            user.Property(x => x.Department).HasMaxLength(100);
        });
        builder.Entity<ApprovalRequest>(approval =>
        {
            approval.HasKey(x => x.RequestNo);
            approval.Property(x => x.RequestNo).HasMaxLength(30);
            approval.Property(x => x.Department).HasMaxLength(100);
            approval.Property(x => x.Status).HasMaxLength(30);
            approval.Property(x => x.CurrentStepName).HasMaxLength(100);
            approval.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.OwnerUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
