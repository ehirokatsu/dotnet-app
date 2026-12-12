using Npgsql;
using OMMS.Models;

namespace OMMS.Db.dao;

/// <summary>会話・発言・添付をPostgreSQLへ保存し、保持期限を管理する。</summary>
/// <param name="configuration">DB接続と履歴保持日数の設定。</param>
/// <param name="timeProvider">保存日時と期限判定に用いるUTC時刻の取得元。</param>
public sealed class GeminiConversationDao(IConfiguration configuration, TimeProvider timeProvider)
{
    /// <summary>PostgreSQLへ接続するための接続文字列。</summary>
    private readonly string _connectionString = configuration.GetConnectionString("DefaultConnection")
        ?? "Host=localhost;Database=omms;Username=hiro;";
    /// <summary>会話を最終更新から保持する日数。最低1日。</summary>
    private readonly int _retentionDays = Math.Max(1,
        configuration.GetValue("Gemini:HistoryRetentionDays", 3));

    /// <summary>会話・発言・添付のテーブルと検索用インデックスを作成する。</summary>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    /// <remarks>既存テーブルの定義変更は行わない。親の削除は外部キーで子へ連鎖する。</remarks>
    public async Task EnsureTablesAsync(CancellationToken cancellationToken = default)
    {
        // connection：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        // command：必要なテーブル・インデックスを用意するSQLとパラメーターを保持するコマンド。
        await using var command = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS gemini_conversations (
                id UUID PRIMARY KEY,
                title VARCHAR(120) NOT NULL,
                created_at TIMESTAMPTZ NOT NULL,
                updated_at TIMESTAMPTZ NOT NULL
            );

            CREATE TABLE IF NOT EXISTS gemini_messages (
                id BIGSERIAL PRIMARY KEY,
                conversation_id UUID NOT NULL REFERENCES gemini_conversations(id) ON DELETE CASCADE,
                role VARCHAR(10) NOT NULL CHECK (role IN ('user', 'model')),
                content TEXT NOT NULL,
                created_at TIMESTAMPTZ NOT NULL
            );

            CREATE TABLE IF NOT EXISTS gemini_attachments (
                id BIGSERIAL PRIMARY KEY,
                message_id BIGINT NOT NULL UNIQUE REFERENCES gemini_messages(id) ON DELETE CASCADE,
                file_name VARCHAR(255) NOT NULL,
                content_type VARCHAR(100) NOT NULL,
                data BYTEA NOT NULL,
                created_at TIMESTAMPTZ NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_gemini_conversations_updated_at
                ON gemini_conversations(updated_at DESC);
            CREATE INDEX IF NOT EXISTS ix_gemini_messages_conversation_id_id
                ON gemini_messages(conversation_id, id);
            """, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>最終更新時刻が保持期限より前の会話を削除する。</summary>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    /// <remarks>外部キーの連鎖削除により、発言と添付も削除される。</remarks>
    public async Task DeleteExpiredAsync(CancellationToken cancellationToken = default)
    {
        // UTCの現在時刻と保持日数から期限を求める。
        // cutoff：この時刻より最終更新が古い会話を削除する、保持期限の境界時刻。
        var cutoff = timeProvider.GetUtcNow().AddDays(-_retentionDays);
        // connection：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        // command：保持期限より古い会話を削除するSQLとパラメーターを保持するコマンド。
        await using var command = new NpgsqlCommand(
            "DELETE FROM gemini_conversations WHERE updated_at < @cutoff", connection);
        command.Parameters.AddWithValue("cutoff", cutoff);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>期限切れ会話を削除し、会話一覧と発言数を更新時刻の降順で取得する。</summary>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>会話一覧を返すタスク。会話がなければ空の一覧。</returns>
    public async Task<List<GeminiConversation>> GetRecentAsync(
        CancellationToken cancellationToken = default)
    {
        await DeleteExpiredAsync(cancellationToken);
        // conversations：一覧表示または返却の対象となる会話ヘッダーの一覧。
        var conversations = new List<GeminiConversation>();
        // connection：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        // command：対象データを読み取るSQLとパラメーターを保持するコマンド。
        await using var command = new NpgsqlCommand("""
            SELECT c.id, c.title, c.created_at, c.updated_at, COUNT(m.id)::int
            FROM gemini_conversations c
            LEFT JOIN gemini_messages m ON m.conversation_id = c.id
            GROUP BY c.id, c.title, c.created_at, c.updated_at
            ORDER BY c.updated_at DESC
            """, connection);
        // reader：SQLの取得結果を1行ずつ読み取るリーダー。
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            conversations.Add(new GeminiConversation
            {
                Id = reader.GetGuid(0),
                Title = reader.GetString(1),
                CreatedAt = new DateTimeOffset(reader.GetDateTime(2).ToUniversalTime()),
                UpdatedAt = new DateTimeOffset(reader.GetDateTime(3).ToUniversalTime()),
                MessageCount = reader.GetInt32(4)
            });
        }
        return conversations;
    }

    /// <summary>期限切れ会話を削除したうえで、指定した会話を取得する。</summary>
    /// <param name="id">取得する会話ID。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>会話情報を返すタスク。存在しない場合はnull。</returns>
    public async Task<GeminiConversation?> GetConversationAsync(
        Guid id, CancellationToken cancellationToken = default)
    {
        await DeleteExpiredAsync(cancellationToken);
        // connection：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        // command：対象データを読み取るSQLとパラメーターを保持するコマンド。
        await using var command = new NpgsqlCommand("""
            SELECT id, title, created_at, updated_at
            FROM gemini_conversations WHERE id = @id
            """, connection);
        command.Parameters.AddWithValue("id", id);
        // reader：SQLの取得結果を1行ずつ読み取るリーダー。
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        // 会話が存在しない場合はnullを返す。
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new GeminiConversation
        {
            Id = reader.GetGuid(0),
            Title = reader.GetString(1),
            CreatedAt = new DateTimeOffset(reader.GetDateTime(2).ToUniversalTime()),
            UpdatedAt = new DateTimeOffset(reader.GetDateTime(3).ToUniversalTime())
        };
    }

    /// <summary>指定会話の発言と任意の添付を発言IDの昇順で取得する。</summary>
    /// <param name="conversationId">発言を取得する会話ID。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>添付データを含む発言一覧を返すタスク。</returns>
    /// <remarks>このメソッド単独では期限切れ会話を削除しない。</remarks>
    public async Task<List<GeminiMessage>> GetMessagesAsync(
        Guid conversationId, CancellationToken cancellationToken = default)
    {
        // messages：会話に属する発言を順に保持する一覧。
        var messages = new List<GeminiMessage>();
        // connection：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        // command：対象データを読み取るSQLとパラメーターを保持するコマンド。
        await using var command = new NpgsqlCommand("""
            SELECT m.id, m.conversation_id, m.role, m.content, m.created_at,
                   a.id, a.file_name, a.content_type, a.data, a.created_at
            FROM gemini_messages m
            LEFT JOIN gemini_attachments a ON a.message_id = m.id
            WHERE m.conversation_id = @conversationId
            ORDER BY m.id
            """, connection);
        command.Parameters.AddWithValue("conversationId", conversationId);
        // reader：SQLの取得結果を1行ずつ読み取るリーダー。
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(new GeminiMessage
            {
                Id = reader.GetInt64(0),
                ConversationId = reader.GetGuid(1),
                Role = reader.GetString(2),
                Content = reader.GetString(3),
                CreatedAt = new DateTimeOffset(reader.GetDateTime(4).ToUniversalTime()),
                // 添付の結合行がある場合だけ添付モデルを生成する。
                Attachment = reader.IsDBNull(5) ? null : new GeminiAttachment
                {
                    Id = reader.GetInt64(5),
                    MessageId = reader.GetInt64(0),
                    FileName = reader.GetString(6),
                    ContentType = reader.GetString(7),
                    Data = reader.GetFieldValue<byte[]>(8),
                    CreatedAt = new DateTimeOffset(reader.GetDateTime(9).ToUniversalTime())
                }
            });
        }
        return messages;
    }

    /// <summary>会話と最初の質問・回答・任意の添付を1トランザクションで保存する。</summary>
    /// <param name="title">会話一覧に表示するタイトル。</param>
    /// <param name="userText">利用者の質問本文。</param>
    /// <param name="modelText">モデルの回答本文。</param>
    /// <param name="attachment">質問に付ける添付。添付なしならnull。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>新しい会話IDを返すタスク。</returns>
    /// <remarks>いずれかの保存が失敗した場合はコミットしない。</remarks>
    public async Task<Guid> CreateWithMessagesAsync(
        string title, string userText, string modelText, GeminiAttachment? attachment = null,
        CancellationToken cancellationToken = default)
    {
        // id：新規保存する会話に割り当てた一意のID。
        var id = Guid.NewGuid();
        // now：保存データの作成・更新日時に使用する現在のUTC時刻。
        var now = timeProvider.GetUtcNow();
        // connection：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        // transaction：会話・質問・回答・添付の保存をまとめて確定するDBトランザクション。
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await InsertConversationAsync(connection, transaction, id, title, now, cancellationToken);
        // userMessageId：登録した利用者発言のDB上のID。添付の紐付けに使う。
        var userMessageId = await InsertMessageAsync(
            connection, transaction, id, "user", userText, now, cancellationToken);
        // 添付が指定された場合だけ、質問の発言IDに紐付けて保存する。
        if (attachment is not null)
            await InsertAttachmentAsync(connection, transaction, userMessageId, attachment, now, cancellationToken);
        await InsertMessageAsync(connection, transaction, id, "model", modelText, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return id;
    }

    /// <summary>既存会話へ質問・回答・添付を追記し、更新日時を更新する。</summary>
    /// <param name="conversationId">追記対象の会話ID。</param>
    /// <param name="userText">利用者の質問本文。</param>
    /// <param name="modelText">モデルの回答本文。</param>
    /// <param name="attachment">質問に付ける添付。添付なしならnull。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    /// <remarks>一連の保存は1トランザクションで行い、会話がなければ例外にする。</remarks>
    public async Task AppendExchangeAsync(
        Guid conversationId, string userText, string modelText, GeminiAttachment? attachment = null,
        CancellationToken cancellationToken = default)
    {
        // now：保存データの作成・更新日時に使用する現在のUTC時刻。
        var now = timeProvider.GetUtcNow();
        // connection：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        // transaction：会話・質問・回答・添付の保存をまとめて確定するDBトランザクション。
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // userMessageId：登録した利用者発言のDB上のID。添付の紐付けに使う。
        var userMessageId = await InsertMessageAsync(
            connection, transaction, conversationId, "user", userText, now, cancellationToken);
        // 添付があれば、追記した質問へ紐付けて保存する。
        if (attachment is not null)
            await InsertAttachmentAsync(connection, transaction, userMessageId, attachment, now, cancellationToken);
        await InsertMessageAsync(connection, transaction, conversationId, "model", modelText, now, cancellationToken);
        // update：会話ヘッダーの最終更新日時を変更するSQLコマンド。
        await using var update = new NpgsqlCommand(
            "UPDATE gemini_conversations SET updated_at = @now WHERE id = @id",
            connection, transaction);
        update.Parameters.AddWithValue("now", now);
        update.Parameters.AddWithValue("id", conversationId);
        // 会話ヘッダーを1件更新できなければ、保存を確定せず例外にする。
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("保存対象の会話が見つかりません。");
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>指定会話を削除し、発言と添付も連鎖削除する。</summary>
    /// <param name="id">削除する会話ID。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        // connection：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        // command：指定IDのデータを削除するSQLとパラメーターを保持するコマンド。
        await using var command = new NpgsqlCommand(
            "DELETE FROM gemini_conversations WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>指定トランザクション内で会話のヘッダーを登録する。</summary>
    /// <param name="connection">既に開いているDB接続。</param>
    /// <param name="transaction">呼び出し元でコミットするトランザクション。</param>
    /// <param name="id">新規会話ID。</param>
    /// <param name="title">会話タイトル。</param>
    /// <param name="now">作成日時と更新日時に使う時刻。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    private static async Task InsertConversationAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id,
        string title, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // command：新しいデータを登録するSQLとパラメーターを保持するコマンド。
        await using var command = new NpgsqlCommand("""
            INSERT INTO gemini_conversations (id, title, created_at, updated_at)
            VALUES (@id, @title, @now, @now)
            """, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("title", title);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>指定トランザクション内で発言を登録し、採番されたIDを取得する。</summary>
    /// <param name="connection">既に開いているDB接続。</param>
    /// <param name="transaction">呼び出し元でコミットするトランザクション。</param>
    /// <param name="conversationId">発言の所属先会話ID。</param>
    /// <param name="role">userまたはmodelの発言種別。</param>
    /// <param name="content">発言本文。</param>
    /// <param name="createdAt">発言の作成日時。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>DBで採番された発言IDを返すタスク。取得できなければ例外を送出する。</returns>
    private static async Task<long> InsertMessageAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversationId,
        string role, string content, DateTimeOffset createdAt, CancellationToken cancellationToken)
    {
        // command：新しいデータを登録するSQLとパラメーターを保持するコマンド。
        await using var command = new NpgsqlCommand("""
            INSERT INTO gemini_messages (conversation_id, role, content, created_at)
            VALUES (@conversationId, @role, @content, @createdAt)
            RETURNING id
            """, connection, transaction);
        command.Parameters.AddWithValue("conversationId", conversationId);
        command.Parameters.AddWithValue("role", role);
        command.Parameters.AddWithValue("content", content);
        command.Parameters.AddWithValue("createdAt", createdAt);
        return (long)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("メッセージを保存できませんでした。"));
    }

    /// <summary>指定トランザクション内で発言に添付データを登録する。</summary>
    /// <param name="connection">既に開いているDB接続。</param>
    /// <param name="transaction">呼び出し元でコミットするトランザクション。</param>
    /// <param name="messageId">添付を紐付ける発言ID。</param>
    /// <param name="attachment">ファイル名・MIMEタイプ・バイト列を含む添付。</param>
    /// <param name="createdAt">添付の作成日時。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    private static async Task InsertAttachmentAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long messageId,
        GeminiAttachment attachment, DateTimeOffset createdAt, CancellationToken cancellationToken)
    {
        // command：新しいデータを登録するSQLとパラメーターを保持するコマンド。
        await using var command = new NpgsqlCommand("""
            INSERT INTO gemini_attachments
                (message_id, file_name, content_type, data, created_at)
            VALUES (@messageId, @fileName, @contentType, @data, @createdAt)
            """, connection, transaction);
        command.Parameters.AddWithValue("messageId", messageId);
        command.Parameters.AddWithValue("fileName", attachment.FileName);
        command.Parameters.AddWithValue("contentType", attachment.ContentType);
        command.Parameters.AddWithValue("data", attachment.Data);
        command.Parameters.AddWithValue("createdAt", createdAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
