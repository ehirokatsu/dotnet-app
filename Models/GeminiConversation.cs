namespace OMMS.Models;

/// <summary>会話一覧と履歴画面で使う会話のヘッダー情報。</summary>
public sealed class GeminiConversation
{
    /// <summary>会話を一意に識別するID。</summary>
    public Guid Id { get; init; }
    /// <summary>会話一覧で表示するタイトル。</summary>
    public string Title { get; init; } = "";
    /// <summary>データを作成した日時。</summary>
    public DateTimeOffset CreatedAt { get; init; }
    /// <summary>会話を最後に更新した日時。保持期限の判定にも使う。</summary>
    public DateTimeOffset UpdatedAt { get; init; }
    /// <summary>会話に含まれる発言の件数。</summary>
    public int MessageCount { get; init; }
}

/// <summary>会話に所属する発言本文と任意の添付。</summary>
public sealed class GeminiMessage
{
    /// <summary>DBで採番された発言のID。</summary>
    public long Id { get; init; }
    /// <summary>発言が所属する会話のID。</summary>
    public Guid ConversationId { get; init; }
    /// <summary>発言者の種別。利用者はuser、Geminiはmodel。</summary>
    public string Role { get; init; } = "";
    /// <summary>発言の本文。</summary>
    public string Content { get; init; } = "";
    /// <summary>データを作成した日時。</summary>
    public DateTimeOffset CreatedAt { get; init; }
    /// <summary>発言に紐付く添付。添付がなければnull。</summary>
    public GeminiAttachment? Attachment { get; init; }
}

/// <summary>チャットへ添付し、DBにも保存するファイル情報。</summary>
public sealed class GeminiAttachment
{
    /// <summary>DBで採番された添付のID。</summary>
    public long Id { get; init; }
    /// <summary>添付が所属する発言のDB上のID。</summary>
    public long MessageId { get; init; }
    /// <summary>添付ファイルの名前。</summary>
    public string FileName { get; init; } = "";
    /// <summary>添付ファイルのMIMEタイプ。</summary>
    public string ContentType { get; init; } = "";
    /// <summary>添付ファイルの内容を保持するバイト列。</summary>
    public byte[] Data { get; init; } = [];
    /// <summary>データを作成した日時。</summary>
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>Gemini APIへ送る1件の発言。</summary>
/// <param name="Role">userまたはmodel。</param>
/// <param name="Text">送信する本文。</param>
/// <param name="Attachment">任意の添付ファイル。</param>
public sealed record GeminiChatTurn(string Role, string Text, GeminiAttachment? Attachment = null);
