namespace OMMS.Services;

/// <summary>単一OMMSサーバー内で、同じRAG会話への送信を画面・タブをまたいで制御する。</summary>
public sealed class BedrockRagConversationGate
{
    private readonly object sync = new();
    // 処理中または保存再試行待ちの会話だけを保持し、完了時に削除する。
    private readonly HashSet<Guid> active = [];

    /// <summary>会話の履歴取得から生成・保存完了まで占有する。使用中なら待機せずnullを返す。</summary>
    /// <param name="conversationId">OMMSの会話ID。新規会話も生成前に発行したIDを使う。</param>
    /// <returns>占有を解除するハンドル。保存失敗時は画面が再試行または破棄するまで保持する。</returns>
    public IDisposable? TryAcquire(Guid conversationId)
    {
        lock (sync)
        {
            return active.Add(conversationId) ? new Lease(this, conversationId) : null;
        }
    }

    private void Release(Guid conversationId)
    {
        lock (sync) active.Remove(conversationId);
    }

    // 同じハンドルを複数回破棄しても、後続の送信の占有を解除しない。
    private sealed class Lease(BedrockRagConversationGate owner, Guid conversationId) : IDisposable
    {
        private BedrockRagConversationGate? current = owner;
        public void Dispose() => Interlocked.Exchange(ref current, null)?.Release(conversationId);
    }
}
