using Npgsql;

namespace OMMS.Db.dao;

/// <summary>原本変更時刻の保存・参照を抽象化し、資料管理と保存方式を分離する。</summary>
public interface IBedrockDocumentChangeStore
{
    /// <summary>指定データソースに原本変更があることを記録する。</summary>
    /// <param name="source">ナレッジベースIDとデータソースIDを組み合わせたキー。</param>
    /// <param name="token">DB操作のキャンセル通知。</param>
    Task MarkChangedAsync(string source, CancellationToken token);
    /// <summary>指定データソースで最後に記録した変更時刻を取得する。</summary>
    /// <param name="source">変更記録を取得するデータソースのキー。</param>
    /// <param name="token">DB操作のキャンセル通知。</param>
    /// <returns>記録済みの変更時刻。変更が未記録ならnull。</returns>
    Task<DateTime?> GetChangedAtAsync(string source, CancellationToken token);
}

/// <summary>削除後・再起動後も同期待ちを案内できるように変更時刻を保存する。原本本文は保存しない。</summary>
/// <param name="config">既存のOMMSデータベース接続設定。</param>
public sealed class BedrockDocumentStateDao(IConfiguration config) : IBedrockDocumentChangeStore
{
    // connectionString：原本の変更記録を保持するPostgreSQLへの接続文字列。
    private readonly string connectionString = config.GetConnectionString("DefaultConnection")
        ?? "Host=localhost;Database=omms;Username=hiro;";

    /// <summary>アプリ起動時に、データソース単位の変更時刻テーブルを作成する。</summary>
    /// <param name="token">DB操作のキャンセル通知。</param>
    public async Task EnsureTableAsync(CancellationToken token = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        // cmd：原本本文や一覧は保存せず、同期判断に必要なキーと時刻だけを定義する。
        await using var cmd = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS bedrock_document_changes (
                source_id TEXT PRIMARY KEY, changed_at TIMESTAMPTZ NOT NULL
            );
            """, connection);
        await cmd.ExecuteNonQueryAsync(token);
    }

    /// <summary>DBサーバーの現在時刻で変更記録を追加・更新する。</summary>
    /// <param name="source">ナレッジベースIDとデータソースIDを組み合わせたキー。</param>
    /// <param name="token">DB操作のキャンセル通知。</param>
    public async Task MarkChangedAsync(string source, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        // cmd：同じデータソースの記録は1行に集約し、直近の変更時刻へ更新する。
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO bedrock_document_changes(source_id,changed_at) VALUES(@source,clock_timestamp())
            ON CONFLICT(source_id) DO UPDATE SET changed_at=EXCLUDED.changed_at
            """, connection);
        cmd.Parameters.AddWithValue("source", source);
        await cmd.ExecuteNonQueryAsync(token);
    }

    /// <summary>保存済みの最終変更時刻を取得し、同期開始時刻との比較に利用する。</summary>
    /// <param name="source">変更記録を取得するデータソースのキー。</param>
    /// <param name="token">DB操作のキャンセル通知。</param>
    /// <returns>最後の変更時刻。未記録ならnull。</returns>
    public async Task<DateTime?> GetChangedAtAsync(string source, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var cmd = new NpgsqlCommand("SELECT changed_at FROM bedrock_document_changes WHERE source_id=@source", connection);
        cmd.Parameters.AddWithValue("source", source);
        // 対象行がない場合はnullとし、未変更と記録済みの変更を区別する。
        return await cmd.ExecuteScalarAsync(token) is DateTime value ? value : null;
    }
}
