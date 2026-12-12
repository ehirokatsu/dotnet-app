namespace OMMS.Services;

/// <summary>チャットとRAGで共通の質問入力ルールを管理する。</summary>
public static class ChatInputPolicy
{
    /// <summary>質問に許可する最大文字数。</summary>
    public const int MaxLength = 10_000;

    /// <summary>質問が空でないことと、文字数上限内であることを検証する。</summary>
    /// <param name="message">検証対象の質問。nullも受け付ける。</param>
    /// <returns>不備があれば案内文。問題がなければnull。</returns>
    public static string? Validate(string? message)
    {
        // 未入力・空白だけの質問は送信させない。
        if (string.IsNullOrWhiteSpace(message))
            return "質問を入力してください。";

        // 長すぎる質問は上限文字数を案内して拒否する。
        if (message.Length > MaxLength)
            return $"質問は{MaxLength:N0}文字以内で入力してください。";

        return null;
    }
}
