using EnterpriseAI.Application.Knowledge;

namespace EnterpriseAI.Infrastructure.Knowledge;

/// <summary>固定六維的本機詞彙示範，不具真正語意理解能力，也不呼叫外部服務。</summary>
public sealed class LocalEmbeddingProvider : IEmbeddingProvider
{
    private static readonly string[][] Terms =
    [
        ["住宿", "旅館"],
        ["高鐵", "交通費", "票據"],
        ["出差申請", "出發前", "簽核"],
        ["分享帳號", "帳號分享", "API Key", "API 金鑰"],
        ["內部資料", "部門權限", "角色權限"],
        ["主管人事例會"]
    ];
    private static readonly string[][] TopicWords =
    [
        ["國內", "出差", "住宿費", "費", "每晚", "補助", "上限", "元", "超額", "需要", "主管", "核准"],
        ["應依", "實際", "核銷"],
        ["原則上", "應在", "送出", "並", "通過"],
        ["員工", "不得", "或", "帳號"],
        ["存取", "公司", "應依", "帳號", "角色", "與", "部門", "權限"],
        ["每月", "舉行", "一次", "多久"]
    ];
    private static readonly string[] QuestionWords =
        ["最高", "可以", "報", "多少", "如何", "何時", "應", "嗎", "是否", "的", "是", "什麼", "請問"];

    public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var vector = new float[6];
        for (var index = 0; index < Terms.Length; index++)
            vector[index] = Terms[index].Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase)) ? 1 : 0;
        var topic = Array.FindIndex(vector, value => value == 1);
        var remainder = text;
        if (topic >= 0)
        {
            // 只消除本章節的條件與中性問句，不把別章的補助或主管核准條件當成已有依據。
            foreach (var word in Terms[topic].Concat(TopicWords[topic]).Concat(QuestionWords).OrderByDescending(word => word.Length))
                remainder = remainder.Replace(word, "", StringComparison.OrdinalIgnoreCase);
        }
        if (topic < 0 || vector.Count(value => value == 1) != 1 || remainder.Any(character => char.IsLetter(character)))
        {
            // 無依據問題使用主管主題的反方向，避免與新主管章節或舊版未知向量混用。
            Array.Clear(vector);
            vector[5] = -1;
        }
        return Task.FromResult(vector);
    }
}
