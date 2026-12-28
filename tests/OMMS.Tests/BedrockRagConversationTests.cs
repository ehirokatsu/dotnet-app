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
            await dao.SaveExchangeAsync(id, exchange, "最初の質問", "回答1", true, sources);
            await dao.SaveExchangeAsync(id, exchange, "最初の質問", "回答1", true, sources);
            // 旧方式のIDが残っている会話も、保存済み本文から再開できる。
            await using (var legacyConnection = new NpgsqlConnection(cs))
            {
                await legacyConnection.OpenAsync();
                await using var legacy = new NpgsqlCommand("UPDATE bedrock_rag_conversations SET session_id='expired-aws-session' WHERE id=@id", legacyConnection);
                legacy.Parameters.AddWithValue("id", id);
                await legacy.ExecuteNonQueryAsync();
            }
            var restored = (await dao.GetAsync(id))!;
            Assert.Equal(2, restored.Messages.Count);
            Assert.Empty(restored.Messages[0].Sources);
            Assert.Equal(sources[0], Assert.Single(restored.Messages[1].Sources));
            clock.Now = clock.Now.AddDays(2);
            // 初回から2日後に、別のDAOとサービスで履歴を読み直して続行する。
            var reloaded = (await new BedrockRagConversationDao(Config(cs), clock).GetAsync(id))!;
            var search = System.Reflection.DispatchProxy.Create<Amazon.BedrockAgentRuntime.IAmazonBedrockAgentRuntime, RagSearchProxy>();
            var runtime = System.Reflection.DispatchProxy.Create<Amazon.BedrockRuntime.IAmazonBedrockRuntime, RagRuntimeProxy>();
            ((RagRuntimeProxy)runtime).Responses.Enqueue(RagRuntimeProxy.Query("最初の質問の続き"));
            var ragConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BedrockRag:KnowledgeBaseId"] = "H8NYQHXGSO", ["BedrockRag:ModelArn"] = "global.amazon.nova-2-lite-v1:0"
            }).Build();
            var result = await new BedrockRagService(() => search, () => runtime, ragConfig).AskAsync("続き", reloaded.Messages);
            Assert.True(result.IsSuccess);
            using (var rewrite = System.Text.Json.JsonDocument.Parse(((RagRuntimeProxy)runtime).Requests[0].Messages[0].Content[0].Text))
                Assert.Equal("最初の質問", rewrite.RootElement.GetProperty("history")[0].GetProperty("text").GetString());
            await dao.SaveExchangeAsync(id, Guid.NewGuid(), "続き", result.Answer!, false, result.Sources,
                usage: result.Usage, notice: "保存確認用の案内");
            var withUsage = (await dao.GetAsync(id))!;
            Assert.Equal(result.Usage, withUsage.Messages[^1].Usage);
            Assert.Equal("保存確認用の案内", withUsage.Messages[^1].Notice);
            Assert.Null(withUsage.Messages[^2].Usage);
            Assert.Null(withUsage.Messages[^2].Notice);
            await using (var checkSession = new NpgsqlCommand($"SELECT session_id FROM {schema}.bedrock_rag_conversations WHERE id=@id", admin))
            {
                checkSession.Parameters.AddWithValue("id", id);
                Assert.IsType<DBNull>(await checkSession.ExecuteScalarAsync());
            }
            clock.Now = clock.Now.AddDays(2);
            var item = Assert.Single(await dao.GetRecentAsync());
            Assert.Equal("最初の質問", item.Title);
            Assert.Equal(4, item.MessageCount);
            Assert.Equal(new[] { "user", "assistant", "user", "assistant" }, (await dao.GetAsync(id))!.Messages.Select(x => x.Role));
            clock.Now = clock.Now.AddDays(1).AddSeconds(1);
            await Assert.ThrowsAsync<InvalidOperationException>(() => dao.SaveExchangeAsync(id, Guid.NewGuid(), "期限切れ", "回答", false, []));
            Assert.Null(await dao.GetAsync(id));
            Assert.Empty(await dao.GetRecentAsync());
            await using (var count = new NpgsqlCommand($"SELECT COUNT(*) FROM {schema}.bedrock_rag_messages", admin))
                Assert.Equal(0L, (long)(await count.ExecuteScalarAsync())!);
            await dao.SaveExchangeAsync(id, Guid.NewGuid(), "削除テスト", "回答", true, sources);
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
