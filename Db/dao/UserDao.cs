using Npgsql;
using OMMS.Models;

namespace OMMS.Db.dao;

/// <summary>PostgreSQLのユーザデータを登録・取得・更新・削除する。</summary>
public class UserDao
{
    /// <summary>PostgreSQLへ接続するための接続文字列。</summary>
    private readonly string _connectionString;

    /// <summary>設定からユーザ管理用の接続文字列を取得する。</summary>
    /// <param name="configuration">DefaultConnectionを取得するアプリ設定。</param>
    /// <remarks>戻り値はありません。接続文字列がなければローカル用の既定値を使用する。</remarks>
    public UserDao(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? "Host=localhost;Database=omms;Username=hiro;";
    }

    /// <summary>ユーザテーブルが存在しなければ作成する。</summary>
    /// <returns>処理の完了を表すタスク。</returns>
    /// <remarks>引数はありません。既存テーブルの定義変更は行わない。</remarks>
    public async Task EnsureTableAsync()
    {
        // conn：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // cmd：必要なテーブル・インデックスを用意するSQLとパラメーターを保持するコマンド。
        await using var cmd = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS users (
                id SERIAL PRIMARY KEY,
                user_id VARCHAR(50) NOT NULL UNIQUE,
                name VARCHAR(100) NOT NULL,
                email VARCHAR(255) NOT NULL
            )
            """, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>ユーザをID昇順で全件取得する。</summary>
    /// <returns>ユーザの一覧を返すタスク。該当データがなければ空の一覧。</returns>
    /// <remarks>引数はありません。</remarks>
    public async Task<List<UserBean>> GetAllAsync()
    {
        // list：DBから読み取ったユーザを蓄える一覧。
        var list = new List<UserBean>();
        // conn：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // cmd：対象データを読み取るSQLとパラメーターを保持するコマンド。
        await using var cmd = new NpgsqlCommand(
            "SELECT id, user_id, name, email FROM users ORDER BY id", conn);
        // reader：SQLの取得結果を1行ずつ読み取るリーダー。
        await using var reader = await cmd.ExecuteReaderAsync();

        // 取得した行を順にユーザモデルへ変換して一覧へ追加する。
        while (await reader.ReadAsync())
        {
            list.Add(new UserBean
            {
                Id = reader.GetInt32(0),
                UserId = reader.GetString(1),
                Name = reader.GetString(2),
                Email = reader.GetString(3)
            });
        }

        return list;
    }

    /// <summary>ユーザを新規登録する。</summary>
    /// <param name="user">登録するユーザ情報。IDはDB側で採番する。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    public async Task AddAsync(UserBean user)
    {
        // conn：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // cmd：新しいデータを登録するSQLとパラメーターを保持するコマンド。
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO users (user_id, name, email) VALUES (@userId, @name, @email)", conn);
        cmd.Parameters.AddWithValue("userId", user.UserId);
        cmd.Parameters.AddWithValue("name", user.Name);
        cmd.Parameters.AddWithValue("email", user.Email);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>指定IDのユーザ情報を更新する。</summary>
    /// <param name="user">更新対象のIDと更新後のユーザ情報。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    /// <remarks>対象が存在しなくても更新件数の検証は行わない。</remarks>
    public async Task UpdateAsync(UserBean user)
    {
        // conn：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // cmd：指定IDのデータを更新するSQLとパラメーターを保持するコマンド。
        await using var cmd = new NpgsqlCommand(
            "UPDATE users SET user_id = @userId, name = @name, email = @email WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", user.Id);
        cmd.Parameters.AddWithValue("userId", user.UserId);
        cmd.Parameters.AddWithValue("name", user.Name);
        cmd.Parameters.AddWithValue("email", user.Email);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>指定IDのユーザを削除する。</summary>
    /// <param name="id">削除するユーザのDB上のID。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    public async Task DeleteAsync(int id)
    {
        // conn：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // cmd：指定IDのデータを削除するSQLとパラメーターを保持するコマンド。
        await using var cmd = new NpgsqlCommand("DELETE FROM users WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
    }
}
