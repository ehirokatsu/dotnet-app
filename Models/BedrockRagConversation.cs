using OMMS.Services;

namespace OMMS.Models;

/// <summary>RAGの発言と、その回答に対応する参照元。</summary>
public sealed record BedrockRagTurn(string Role, string Text, IReadOnlyList<BedrockRagSource> Sources);

/// <summary>保存されたRAG会話。AWSセッションIDは画面へ表示しない。</summary>
public sealed record BedrockRagConversationDetail(BedrockConversation Conversation,
    IReadOnlyList<BedrockRagTurn> Messages, string? SessionId);
