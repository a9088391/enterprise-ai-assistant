namespace EnterpriseAI.Infrastructure.Approvals;

public sealed class ApprovalRequest
{
    public string RequestNo { get; set; } = string.Empty;
    public string OwnerUserId { get; set; } = string.Empty;
    public string Department { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int CurrentStep { get; set; }
    public string CurrentStepName { get; set; } = string.Empty;
}
