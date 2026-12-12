using Npgsql;
using OMMS.Models;

namespace OMMS.Db.dao;

/// <summary>PostgreSQLの商品データを登録・取得・更新・削除する。</summary>
public class ProductDao
{
    /// <summary>PostgreSQLへ接続するための接続文字列。</summary>
    private readonly string _connectionString;

    /// <summary>設定から商品管理用の接続文字列を取得する。</summary>
    /// <param name="configuration">DefaultConnectionを取得するアプリ設定。</param>
    /// <remarks>戻り値はありません。接続文字列がなければローカル用の既定値を使用する。</remarks>
    public ProductDao(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection") 
            ?? "Host=localhost;Database=omms;Username=hiro;";
    }

    /// <summary>商品をID昇順で全件取得する。</summary>
    /// <returns>商品の一覧を返すタスク。該当データがなければ空の一覧。</returns>
    /// <remarks>引数はありません。</remarks>
    public async Task<List<ProductBean>> GetAllAsync()
    {
        // list：DBから読み取った商品を蓄える一覧。
        var list = new List<ProductBean>();
        // conn：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // cmd：対象データを読み取るSQLとパラメーターを保持するコマンド。
        await using var cmd = new NpgsqlCommand("SELECT id, code, name, price FROM products ORDER BY id", conn);
        // reader：SQLの取得結果を1行ずつ読み取るリーダー。
        await using var reader = await cmd.ExecuteReaderAsync();
        
        // 取得した行を順に商品モデルへ変換して一覧へ追加する。
        while (await reader.ReadAsync())
        {
            list.Add(new ProductBean
            {
                Id = reader.GetInt32(0),
                Code = reader.GetString(1),
                Name = reader.GetString(2),
                Price = reader.GetDecimal(3)
            });
        }
        return list;
    }

    /// <summary>商品を新規登録する。</summary>
    /// <param name="product">登録する商品情報。IDはDB側で採番する。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    public async Task AddAsync(ProductBean product)
    {
        // conn：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // cmd：新しいデータを登録するSQLとパラメーターを保持するコマンド。
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO products (code, name, price) VALUES (@code, @name, @price)", conn);
        cmd.Parameters.AddWithValue("code", product.Code);
        cmd.Parameters.AddWithValue("name", product.Name);
        cmd.Parameters.AddWithValue("price", product.Price);

        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>指定IDの商品情報を更新する。</summary>
    /// <param name="product">更新対象のIDと更新後の商品情報。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    /// <remarks>対象が存在しなくても更新件数の検証は行わない。</remarks>
    public async Task UpdateAsync(ProductBean product)
    {
        // conn：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // cmd：指定IDのデータを更新するSQLとパラメーターを保持するコマンド。
        await using var cmd = new NpgsqlCommand(
            "UPDATE products SET code = @code, name = @name, price = @price WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", product.Id);
        cmd.Parameters.AddWithValue("code", product.Code);
        cmd.Parameters.AddWithValue("name", product.Name);
        cmd.Parameters.AddWithValue("price", product.Price);

        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>指定IDの商品を削除する。</summary>
    /// <param name="id">削除する商品のDB上のID。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    public async Task DeleteAsync(int id)
    {
        // conn：この処理で使用し、終了時に破棄するPostgreSQL接続。
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // cmd：指定IDのデータを削除するSQLとパラメーターを保持するコマンド。
        await using var cmd = new NpgsqlCommand("DELETE FROM products WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);

        await cmd.ExecuteNonQueryAsync();
    }
}