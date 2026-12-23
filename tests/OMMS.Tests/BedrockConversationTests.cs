using System.Reflection;
using Amazon.BedrockRuntime;
using Microsoft.Extensions.Configuration;
using Npgsql;
using OMMS.Db.dao;
using OMMS.Models;
using OMMS.Services;

namespace OMMS.Tests;

public sealed class BedrockConversationTests
{
    private static IConfiguration Config(string? connection = null) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = connection }).Build();

    [Fact]
    public async Task SendsHistoryInOrderWithSystemPrompt()
    {
        var client = DispatchProxy.Create<IAmazonBedrockRuntime, FakeBedrockProxy>();
        var result = await new BedrockChatService(client, Config()).SendAsync([
            new("user", "名前はひろです"), new("assistant", "こんにちは、ひろさん"), new("user", "私の名前は？")]);
        Assert.True(result.IsSuccess);
        var request = ((FakeBedrockProxy)client).LastRequest!;
        Assert.Equal(new[] { "user", "assistant", "user" }, request.Messages.Select(m => m.Role.Value));
        Assert.Equal("名前はひろです", request.Messages[0].Content[0].Text);
        Assert.Equal("こんにちは、ひろさん", request.Messages[1].Content[0].Text);
        Assert.Equal("私の名前は？", request.Messages[2].Content[0].Text);
        Assert.Contains("日本語", request.System.Single().Text);
    }

    [Theory]
    [InlineData("system")]
    [InlineData("assistant")]
    [InlineData("model")]
    public async Task InvalidRoleDoesNotCallAws(string role)
    {
        var client = DispatchProxy.Create<IAmazonBedrockRuntime, FakeBedrockProxy>();
        var result = await new BedrockChatService(client, Config()).SendAsync([new BedrockChatTurn(role, "質問")]);
        Assert.False(result.IsSuccess);
        Assert.Equal(0, ((FakeBedrockProxy)client).RequestCount);
    }

    [Fact]
    public async Task InvalidSequenceAndOversizedHistoryDoNotCallAws()
    {
        var client = DispatchProxy.Create<IAmazonBedrockRuntime, FakeBedrockProxy>();
        var service = new BedrockChatService(client, Config());
        Assert.False((await service.SendAsync(new List<BedrockChatTurn>())).IsSuccess);
        Assert.False((await service.SendAsync([new("user", "a"), new BedrockChatTurn("assistant", "b")])).IsSuccess);
        Assert.False((await service.SendAsync([new("user", "a"), new("user", "b"), new BedrockChatTurn("user", "c")])).IsSuccess);
        var turns = Enumerable.Range(0, 43).Select(i => new BedrockChatTurn(i % 2 == 0 ? "user" : "assistant", "a")).ToList();
        Assert.False((await service.SendAsync(turns)).IsSuccess);
        Assert.False((await service.SendAsync([new("user", "a"), new("assistant", new string('b', 40_001)), new BedrockChatTurn("user", "c")])).IsSuccess);
        Assert.Equal(0, ((FakeBedrockProxy)client).RequestCount);
    }

    [DatabaseFact]
    public async Task DatabaseLifecycle_ExpiryIsolationAndIdempotentRetry()
    {
        // テスト専用の一時スキーマだけを操作する。既存テーブルには触れない。
        var baseConnection = Environment.GetEnvironmentVariable("OMMS_TEST_DB")!;
        var schema = "bedrock_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(baseConnection);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin)) await create.ExecuteNonQueryAsync();
        try
        {
            var cs = new NpgsqlConnectionStringBuilder(baseConnection) { SearchPath = schema }.ConnectionString;
            var clock = new MutableClock();
            var dao = new BedrockConversationDao(Config(cs), clock);
            await dao.EnsureTablesAsync();
            await dao.EnsureTablesAsync();
            Assert.Empty(await dao.GetRecentAsync());
            var id = Guid.NewGuid();
            var exchange = Guid.NewGuid();
            await dao.SaveExchangeAsync(id, exchange, "最初の質問", "回答1", true);
            await dao.SaveExchangeAsync(id, exchange, "最初の質問", "回答1", true);
            Assert.Equal(2, (await dao.GetAsync(id))!.Messages.Count);
            clock.Now = clock.Now.AddDays(2);
            await dao.SaveExchangeAsync(id, Guid.NewGuid(), "続き", "回答2", false);
            clock.Now = clock.Now.AddDays(2);
            var item = Assert.Single(await dao.GetRecentAsync());
            Assert.Equal("最初の質問", item.Title);
            Assert.Equal(4, item.MessageCount);
            Assert.Equal(new[] { "user", "assistant", "user", "assistant" }, (await dao.GetAsync(id))!.Messages.Select(x => x.Role));
            clock.Now = clock.Now.AddDays(1).AddSeconds(1);
            await Assert.ThrowsAsync<InvalidOperationException>(() => dao.SaveExchangeAsync(id, Guid.NewGuid(), "期限切れ", "回答", false));
            Assert.Null(await dao.GetAsync(id));
            Assert.Empty(await dao.GetRecentAsync());
            await using (var count = new NpgsqlCommand($"SELECT COUNT(*) FROM {schema}.bedrock_messages", admin))
                Assert.Equal(0L, (long)(await count.ExecuteScalarAsync())!);
            await dao.SaveExchangeAsync(id, Guid.NewGuid(), "削除テスト", "回答", true);
            await dao.DeleteAsync(id);
            Assert.Null(await dao.GetAsync(id));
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

public sealed class DatabaseFactAttribute : FactAttribute
{
    public DatabaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMMS_TEST_DB")))
            Skip = "OMMS_TEST_DBを設定すると、一時スキーマでDB統合テストを実行します。";
    }
}
