using Microsoft.Extensions.Configuration;
using Npgsql;
using OMMS.Db.dao;
using OMMS.Services;

namespace OMMS.Tests;

public sealed class BedrockRagConversationTests
{
    private static IConfiguration Config(string connection) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = connection }).Build();

    [DatabaseFact]
    public async Task DatabaseLifecycle_ExpiryIsolationAndIdempotentRetry()
    {
        // テスト専用の一時スキーマだけを操作する。既存テーブルには触れない。
        var baseConnection = Environment.GetEnvironmentVariable("OMMS_TEST_DB")!;
        var schema = "rag_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(baseConnection);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin)) await create.ExecuteNonQueryAsync();
        try
        {
            var cs = new NpgsqlConnectionStringBuilder(baseConnection) { SearchPath = schema }.ConnectionString;
            var clock = new MutableClock();
            var dao = new BedrockRagConversationDao(Config(cs), clock);
            await dao.EnsureTablesAsync();
            await dao.EnsureTablesAsync();
            Assert.Empty(await dao.GetRecentAsync());
            var id = Guid.NewGuid();
            var exchange = Guid.NewGuid();
            BedrockRagSource[] sources = [new(1, "設計書.docx", "s3://test/設計書.docx", "根拠の抜粋", "回答1")];
            await dao.SaveExchangeAsync(id, exchange, "最初の質問", "回答1", true, "aws-session", sources);
            await dao.SaveExchangeAsync(id, exchange, "最初の質問", "回答1", true, "aws-session", sources);
            var restored = (await dao.GetAsync(id))!;
            Assert.Equal(2, restored.Messages.Count);
            Assert.Equal("aws-session", restored.SessionId);
            Assert.Empty(restored.Messages[0].Sources);
            Assert.Equal(sources[0], Assert.Single(restored.Messages[1].Sources));
            clock.Now = clock.Now.AddDays(2);
            await dao.SaveExchangeAsync(id, Guid.NewGuid(), "続き", "回答2", false, "aws-session", []);
            clock.Now = clock.Now.AddDays(2);
            var item = Assert.Single(await dao.GetRecentAsync());
            Assert.Equal("最初の質問", item.Title);
            Assert.Equal(4, item.MessageCount);
            Assert.Equal(new[] { "user", "assistant", "user", "assistant" }, (await dao.GetAsync(id))!.Messages.Select(x => x.Role));
            clock.Now = clock.Now.AddDays(1).AddSeconds(1);
            await Assert.ThrowsAsync<InvalidOperationException>(() => dao.SaveExchangeAsync(id, Guid.NewGuid(), "期限切れ", "回答", false, "aws-session", []));
            Assert.Null(await dao.GetAsync(id));
            Assert.Empty(await dao.GetRecentAsync());
            await using (var count = new NpgsqlCommand($"SELECT COUNT(*) FROM {schema}.bedrock_rag_messages", admin))
                Assert.Equal(0L, (long)(await count.ExecuteScalarAsync())!);
            await dao.SaveExchangeAsync(id, Guid.NewGuid(), "削除テスト", "回答", true, "aws-session", sources);
            await dao.DeleteAsync(id);
            Assert.Null(await dao.GetAsync(id));
            await using (var count = new NpgsqlCommand($"SELECT COUNT(*) FROM {schema}.bedrock_rag_messages", admin))
                Assert.Equal(0L, (long)(await count.ExecuteScalarAsync())!);
            await using var tables = new NpgsqlCommand("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=@schema AND table_name LIKE 'gemini_%'", admin);
            tables.Parameters.AddWithValue("schema", schema);
            Assert.Equal(0L, (long)(await tables.ExecuteScalarAsync())!);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
    private sealed class MutableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
