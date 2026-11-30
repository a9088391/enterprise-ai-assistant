namespace EnterpriseAI.Api.Contracts;

public sealed record ApprovalResponse(string RequestNo, string Status, int CurrentStep, string CurrentStepName);
