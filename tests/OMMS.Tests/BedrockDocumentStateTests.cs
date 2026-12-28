using Microsoft.Extensions.Configuration;
using Npgsql;
using OMMS.Db.dao;

namespace OMMS.Tests;

/// <summary>実DBで変更記録の永続性とデータソース間の分離を検証する。</summary>
public sealed class BedrockDocumentStateTests
{
    [DatabaseFact]
    public async Task ChangeMarker_IsPersistentAndSourceSpecific()
    {
        var cs = Environment.GetEnvironmentVariable("OMMS_TEST_DB")!;
        // schema：テスト専用の一時スキーマ。既存のOMMSテーブルから隔離して作成・削除する。
        var schema = "documents_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(cs);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin)) await create.ExecuteNonQueryAsync();
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = new NpgsqlConnectionStringBuilder(cs) { SearchPath = schema }.ConnectionString
            }).Build();
            var dao = new BedrockDocumentStateDao(config);
            // 初期化を重ねても失敗せず、DAOを作り直しても同じ変更時刻を読み取れることを確認する。
            await dao.EnsureTableAsync(); await dao.EnsureTableAsync();
            Assert.Null(await dao.GetChangedAtAsync("kb/source", default));
            await dao.MarkChangedAsync("kb/source", default);
            var first = await new BedrockDocumentStateDao(config).GetChangedAtAsync("kb/source", default);
            Assert.NotNull(first);
            Assert.Null(await dao.GetChangedAtAsync("kb/other", default));
            await dao.MarkChangedAsync("kb/source", default);
            Assert.True(await dao.GetChangedAtAsync("kb/source", default) >= first);
        }
        finally
        {
            // テスト用接続を解放して、このテストが作成した一時スキーマだけを後片付けする。
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
