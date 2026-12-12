namespace OMMS.Services;

/// <summary>Geminiチャットの添付形式とサイズ上限を管理する。</summary>
public static class GeminiAttachmentPolicy
{
    /// <summary>添付または登録ファイルの最大サイズ。10MBをバイト数で保持する。</summary>
    public const long MaxFileSize = 10 * 1024 * 1024;

    /// <summary>チャット添付で許可する拡張子とMIMEタイプの対応表。大文字・小文字を区別しない。</summary>
    private static readonly Dictionary<string, string> AllowedExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "application/pdf",
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".txt"] = "text/plain",
            [".csv"] = "text/csv",
            [".md"] = "text/markdown"
        };

    /// <summary>添付のファイル名・拡張子・サイズを検証する。</summary>
    /// <param name="fileName">拡張子を含むファイル名。</param>
    /// <param name="size">ファイルサイズ。単位はバイト。</param>
    /// <returns>不備があれば案内文。問題がなければnull。</returns>
    public static string? Validate(string fileName, long size)
    {
        // 名前が不明なファイルは扱わない。
        if (string.IsNullOrWhiteSpace(fileName)) return "ファイル名を確認できません。";
        // 許可リストにない拡張子を拒否する。
        if (!AllowedExtensions.ContainsKey(Path.GetExtension(fileName)))
            return "PDF、PNG、JPEG、TXT、CSV、Markdownのみ添付できます。";
        // 中身のないファイルを拒否する。
        if (size <= 0) return "空のファイルは添付できません。";
        // 10MBを超えるファイルを拒否する。
        if (size > MaxFileSize) return "添付ファイルは10MB以内にしてください。";
        return null;
    }

    /// <summary>許可済みの拡張子からMIMEタイプを求める。</summary>
    /// <param name="fileName">拡張子を含むファイル名。</param>
    /// <returns>対応するMIMEタイプ。未対応形式ではArgumentExceptionを送出する。</returns>
    public static string GetContentType(string fileName) =>
        // 許可済み形式だけMIMEタイプを返し、未対応形式では例外にする。
        // contentType：選択ファイルの拡張子に対応するMIMEタイプ。
        AllowedExtensions.TryGetValue(Path.GetExtension(fileName), out var contentType)
            ? contentType
            : throw new ArgumentException("未対応のファイル形式です。", nameof(fileName));
}
