using Npgsql;
using System.Text.Json;
using OMMS.Services;
using OMMS.Models;

namespace OMMS.Db.dao;

/// <summary>RAG専用の会話・参照元・AWSセッションを保存する。</summary>
public sealed class BedrockRagConversationDao(IConfiguration configuration, TimeProvider timeProvider)
{
    public const int RetentionDays = 3;
    private readonly string _connectionString = configuration.GetConnectionString("DefaultConnection")
        ?? "Host=localhost;Database=omms;Username=hiro;";

    public async Task EnsureTablesAsync(CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS bedrock_rag_conversations (
                id UUID PRIMARY KEY, title VARCHAR(120) NOT NULL,
                created_at TIMESTAMPTZ NOT NULL, updated_at TIMESTAMPTZ NOT NULL, session_id VARCHAR(100)
            );
            CREATE TABLE IF NOT EXISTS bedrock_rag_messages (
                id BIGSERIAL PRIMARY KEY,
                conversation_id UUID NOT NULL REFERENCES bedrock_rag_conversations(id) ON DELETE CASCADE,
                exchange_id UUID NOT NULL,
                role VARCHAR(10) NOT NULL CHECK (role IN ('user', 'assistant')),
                content TEXT NOT NULL, sources JSONB NOT NULL DEFAULT '[]'::jsonb, created_at TIMESTAMPTZ NOT NULL,
                UNIQUE (conversation_id, exchange_id, role)
            );
            CREATE INDEX IF NOT EXISTS ix_bedrock_rag_updated ON bedrock_rag_conversations(updated_at DESC);
            CREATE INDEX IF NOT EXISTS ix_bedrock_rag_messages ON bedrock_rag_messages(conversation_id, id);
            """, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task DeleteExpiredAsync(CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand(
            "DELETE FROM bedrock_rag_conversations WHERE updated_at < @cutoff", connection);
        command.Parameters.AddWithValue("cutoff", Cutoff());
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task<List<BedrockConversation>> GetRecentAsync(CancellationToken token = default)
    {
        await DeleteExpiredAsync(token);
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT c.id, c.title, c.created_at, c.updated_at, COUNT(m.id)::int
            FROM bedrock_rag_conversations c LEFT JOIN bedrock_rag_messages m ON m.conversation_id=c.id
            WHERE c.updated_at >= @cutoff
            GROUP BY c.id ORDER BY c.updated_at DESC
            """, connection);
        command.Parameters.AddWithValue("cutoff", Cutoff());
        await using var reader = await command.ExecuteReaderAsync(token);
        var result = new List<BedrockConversation>();
        while (await reader.ReadAsync(token)) result.Add(ReadConversation(reader));
        return result;
    }

    public async Task<BedrockRagConversationDetail?> GetAsync(Guid id, CancellationToken token = default)
    {
        await DeleteExpiredAsync(token);
        await using var connection = await OpenAsync(token);
        // 一覧情報と発言を同じスナップショットで取得する。
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        BedrockConversation conversation;
        string? sessionId;
        await using (var command = new NpgsqlCommand("""
            SELECT id, title, created_at, updated_at,
                (SELECT COUNT(*)::int FROM bedrock_rag_messages WHERE conversation_id=@id), session_id
            FROM bedrock_rag_conversations WHERE id=@id AND updated_at >= @cutoff
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("cutoff", Cutoff());
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            conversation = ReadConversation(reader);
            sessionId = reader.IsDBNull(5) ? null : reader.GetString(5);
        }
        var messages = new List<BedrockRagTurn>();
        await using (var command = new NpgsqlCommand(
            "SELECT role, content, sources::text FROM bedrock_rag_messages WHERE conversation_id=@id ORDER BY id", connection, transaction))
        {
            command.Parameters.AddWithValue("id", id);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) messages.Add(new(reader.GetString(0), reader.GetString(1),
                JsonSerializer.Deserialize<List<BedrockRagSource>>(reader.GetString(2)) ?? []));
        }
        await transaction.CommitAsync(token);
        return new(conversation, messages, sessionId);
    }

    /// <summary>質問と回答を原子的に保存。保存再試行でも同じ発言を重複登録しない。</summary>
    public async Task SaveExchangeAsync(Guid id, Guid exchangeId, string question, string answer,
        bool create, string sessionId, IReadOnlyList<BedrockRagSource> sources, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 100)
            throw new ArgumentException("AWSセッションIDが必要です。", nameof(sessionId));
        var now = timeProvider.GetUtcNow();
        await using var connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (create)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO bedrock_rag_conversations(id,title,created_at,updated_at)
                VALUES(@id,@title,@now,@now) ON CONFLICT(id) DO NOTHING
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("title", question.Length <= 60 ? question : question[..60] + "…");
            insert.Parameters.AddWithValue("now", now);
            await insert.ExecuteNonQueryAsync(token);
        }
        await using (var check = new NpgsqlCommand(
            "SELECT id FROM bedrock_rag_conversations WHERE id=@id AND updated_at >= @cutoff FOR UPDATE", connection, transaction))
        {
            check.Parameters.AddWithValue("id", id);
            check.Parameters.AddWithValue("cutoff", now.AddDays(-RetentionDays));
            if (await check.ExecuteScalarAsync(token) is null)
                throw new InvalidOperationException("会話が削除済み、または保存期間を過ぎています。");
        }
        foreach (var turn in new[] { new BedrockChatTurn("user", question), new BedrockChatTurn("assistant", answer) })
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO bedrock_rag_messages(conversation_id,exchange_id,role,content,sources,created_at)
                VALUES(@id,@exchange,@role,@content,@sources::jsonb,@now)
                ON CONFLICT(conversation_id,exchange_id,role) DO NOTHING
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("exchange", exchangeId);
            insert.Parameters.AddWithValue("role", turn.Role);
            insert.Parameters.AddWithValue("content", turn.Text);
            insert.Parameters.AddWithValue("sources", JsonSerializer.Serialize(
                turn.Role == "assistant" ? sources : Array.Empty<BedrockRagSource>()));
            insert.Parameters.AddWithValue("now", now);
            await insert.ExecuteNonQueryAsync(token);
        }
        await using var update = new NpgsqlCommand(
            "UPDATE bedrock_rag_conversations SET updated_at=@now, session_id=@session WHERE id=@id", connection, transaction);
        update.Parameters.AddWithValue("id", id);
        update.Parameters.AddWithValue("session", sessionId);
        update.Parameters.AddWithValue("now", now);
        await update.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    public async Task DeleteAsync(Guid id, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand("DELETE FROM bedrock_rag_conversations WHERE id=@id", connection);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(token);
    }

    private DateTimeOffset Cutoff() => timeProvider.GetUtcNow().AddDays(-RetentionDays);
    private static BedrockConversation ReadConversation(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2),
        reader.GetFieldValue<DateTimeOffset>(3), reader.GetInt32(4));
    private async Task<NpgsqlConnection> OpenAsync(CancellationToken token)
    {
        var connection = new NpgsqlConnection(_connectionString);
        try { await connection.OpenAsync(token); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }
}
