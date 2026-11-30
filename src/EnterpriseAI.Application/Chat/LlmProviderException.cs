namespace EnterpriseAI.Application.Chat;

// 僅攜帶可公開的錯誤，不保留上游本文、憑證或原始例外。
public sealed class LlmProviderException(string code, string message, int statusCode,
    System.Net.HttpStatusCode? upstreamStatusCode = null) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
    public System.Net.HttpStatusCode? UpstreamStatusCode { get; } = upstreamStatusCode;
}
