namespace OMMS.Models;

/// <summary>Bedrock会話の一覧用情報。</summary>
public sealed record BedrockConversation(Guid Id, string Title, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, int MessageCount);

/// <summary>Bedrockへ送信・保存する発言。Roleはuserまたはassistant。</summary>
public sealed record BedrockChatTurn(string Role, string Text);

/// <summary>保存された会話と発言のスナップショット。</summary>
public sealed record BedrockConversationDetail(BedrockConversation Conversation,
    IReadOnlyList<BedrockChatTurn> Messages);
