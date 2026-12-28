using OMMS.Services;

namespace OMMS.Models;

/// <summary>RAGの発言と、その回答に対応する参照元。</summary>
public sealed record BedrockRagTurn(string Role, string Text, IReadOnlyList<BedrockRagSource> Sources,
    BedrockRagUsage? Usage = null, string? Notice = null);

/// <summary>OMMSで保存されたRAG会話。再開時はこの発言履歴から文脈を組み立てる。</summary>
public sealed record BedrockRagConversationDetail(BedrockConversation Conversation,
    IReadOnlyList<BedrockRagTurn> Messages);
