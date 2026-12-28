using System.Reflection;
using System.Text.Json;
using Amazon.BedrockAgentRuntime;
using Amazon.BedrockAgentRuntime.Model;
using Amazon.BedrockRuntime;
using Amazon.Runtime;
using Microsoft.Extensions.Configuration;
using OMMS.Models;
using OMMS.Services;
using Runtime = Amazon.BedrockRuntime.Model;
using ConversationRole = Amazon.BedrockRuntime.ConversationRole;

namespace OMMS.Tests;

/// <summary>検索と生成を代替し、履歴継続・送信量・呼び出し回数・引用の対応を検証する。</summary>
public sealed class BedrockRagServiceTests
{
    private static IConfiguration Config(params (string Key, string Value)[] overrides)
    {
        var values = new Dictionary<string, string?>
        {
            ["BedrockRag:KnowledgeBaseId"] = "H8NYQHXGSO",
            ["BedrockRag:ModelArn"] = "global.amazon.nova-2-lite-v1:0"
        };
        foreach (var (key, value) in overrides) values["BedrockRag:" + key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static (BedrockRagService Service, RagSearchProxy Search, RagRuntimeProxy Runtime) Setup(IConfiguration? config = null)
    {
        var search = DispatchProxy.Create<IAmazonBedrockAgentRuntime, RagSearchProxy>();
        var runtime = DispatchProxy.Create<IAmazonBedrockRuntime, RagRuntimeProxy>();
        return (new(() => search, () => runtime, config ?? Config()), (RagSearchProxy)search, (RagRuntimeProxy)runtime);
    }
    private static BedrockRagTurn[] History(int exchanges) => Enumerable.Range(1, exchanges).SelectMany(i => new[]
    {
        new BedrockRagTurn("user", $"質問{i}", []), new BedrockRagTurn("assistant", $"回答{i}", [])
    }).ToArray();

    [Theory]
    [InlineData(0)]
    [InlineData(10001)]
    public async Task InvalidQuestion_DoesNotCreateClients(int length)
    {
        var service = new BedrockRagService(() => throw new Exception("No search"), () => throw new Exception("No model"), Config());
        Assert.False((await service.AskAsync(new string('x', length))).IsSuccess);
    }

    [Fact]
    public async Task MissingConfiguration_DoesNotCreateClients()
    {
        var service = new BedrockRagService(() => throw new Exception("No search"), () => throw new Exception("No model"), Config(("KnowledgeBaseId", "")));
        Assert.Contains("設定", (await service.AskAsync("質問")).ErrorMessage);
    }

    [Fact]
    public async Task NewQuestion_RetrievesThenGeneratesOnce_WithSourcesAndUsage()
    {
        var (service, search, model) = Setup();
        var result = await service.AskAsync("  質問  ");
        Assert.True(result.IsSuccess);
        var query = Assert.Single(search.Requests);
        Assert.Equal("質問", query.RetrievalQuery.Text);
        Assert.Equal(3, query.RetrievalConfiguration.VectorSearchConfiguration.NumberOfResults);
        var request = Assert.Single(model.Requests);
        Assert.Equal("global.amazon.nova-2-lite-v1:0", request.ModelId);
        Assert.Equal(800, request.InferenceConfig.MaxTokens);
        Assert.Equal("disabled", request.AdditionalModelRequestFields.AsDictionary()["reasoningConfig"].AsDictionary()["type"].AsString());
        Assert.Contains("日本語", request.System[0].Text);
        Assert.Equal("質問", Assert.Single(request.Messages).Content[0].Text);
        using var payload = JsonDocument.Parse(request.System[1].Text);
        Assert.Contains("根拠の本文", request.System[1].Text);
        Assert.Equal("根拠の本文", payload.RootElement.GetProperty("sources")[0].GetProperty("text").GetString());
        var source = Assert.Single(result.Sources);
        Assert.Equal("design.pdf", source.FileName);
        Assert.Equal("資料に基づく回答。[1]", source.AnswerPart);
        Assert.Equal(10, result.Usage!.InputTokens); Assert.Equal(4, result.Usage.OutputTokens);
        Assert.Equal(1, result.Usage.ModelCalls); Assert.Equal(0, result.Usage.HistoryExchanges);
    }

    [Fact]
    public async Task FollowUp_RewritesWithLocalHistory_ThenUsesSameHistoryForAnswer()
    {
        var (service, search, model) = Setup();
        model.Responses.Enqueue(RagRuntimeProxy.Query("育児休業の申請期限はいつか"));
        model.Responses.Enqueue(RagRuntimeProxy.Success("申請期限の回答。[1]"));
        BedrockRagTurn[] history = [new("user", "育児休業の制度を教えて", []),
            new("assistant", "制度の説明", [new(1, "old.pdf", "s3://old", "再送しない古い抜粋", "説明")])];
        var result = await service.AskAsync("申請はいつまで？", history);
        Assert.True(result.IsSuccess);
        Assert.Equal("育児休業の申請期限はいつか", Assert.Single(search.Requests).RetrievalQuery.Text);
        Assert.Equal(2, model.Requests.Count);
        var rewrite = model.Requests[0];
        Assert.Equal(256, rewrite.InferenceConfig.MaxTokens);
        Assert.Equal("user", Assert.Single(rewrite.Messages).Role.Value);
        using var task = JsonDocument.Parse(rewrite.Messages[0].Content[0].Text);
        Assert.Equal("育児休業の制度を教えて", task.RootElement.GetProperty("history")[0].GetProperty("text").GetString());
        Assert.Equal("申請はいつまで？", task.RootElement.GetProperty("question").GetString());
        Assert.Contains("育児休業", rewrite.Messages[0].Content[0].Text);
        Assert.Equal("制度の説明", model.Requests[1].Messages[1].Content[0].Text);
        Assert.DoesNotContain("再送しない古い抜粋", JsonSerializer.Serialize(model.Requests));
        Assert.Equal(20, result.Usage!.InputTokens); Assert.Equal(8, result.Usage.OutputTokens);
        Assert.Equal(2, result.Usage.ModelCalls);
    }

    [Fact]
    public async Task LongConversation_ContinuesBeyond21Exchanges_WithBoundedRecentHistory()
    {
        var (service, _, model) = Setup();
        model.Responses.Enqueue(RagRuntimeProxy.Query("検索質問"));
        var result = await service.AskAsync("続き", History(100));
        Assert.True(result.IsSuccess);
        Assert.Equal(6, result.Usage!.HistoryExchanges); Assert.True(result.Usage.HistoryLimited);
        var request = model.Requests[1];
        Assert.Equal(13, request.Messages.Count);
        Assert.Equal("質問95", request.Messages[0].Content[0].Text);
        Assert.Equal("回答100", request.Messages[^2].Content[0].Text);
        Assert.True(request.Messages.Take(12).Sum(m => m.Content[0].Text.Length) <= 6000);
        using var task = JsonDocument.Parse(Assert.Single(model.Requests[0].Messages).Content[0].Text);
        Assert.Equal(12, task.RootElement.GetProperty("history").GetArrayLength());
    }

    [Fact]
    public async Task SourceBudgets_RemoveDuplicatesAndNonText_AndOnlyStoreSentExcerpts()
    {
        var (service, search, model) = Setup(Config(("MaxSourceCharacters", "300"), ("MaxContextCharacters", "500")));
        search.Results = [new() { Content = new() { ByteContent = "data:image/png;base64,AQ==" } },
            RagSearchProxy.Source(new string('a', 1000)), RagSearchProxy.Source(new string('a', 1000)),
            RagSearchProxy.Source(new string('b', 1000), "other.pdf"), RagSearchProxy.Source("not included", "third.pdf")];
        var result = await service.AskAsync("質問");
        Assert.True(result.IsSuccess); Assert.Equal(2, result.Sources.Count);
        Assert.Equal(500, result.Sources.Sum(s => s.Excerpt.Length));
        Assert.All(result.Sources, source => Assert.True(source.Excerpt.Length <= 300));
        using var payload = JsonDocument.Parse(Assert.Single(model.Requests).System[1].Text);
        Assert.Equal(500, payload.RootElement.GetProperty("sources").EnumerateArray().Sum(s => s.GetProperty("text").GetString()!.Length));
    }

    [Theory]
    [InlineData("ケーブルの種類を教えて")]
    [InlineData("他はある？")]
    [InlineData("彼とは言っていない")]
    public async Task JapaneseQuestion_RemainsPlainText_SeparateFromReadableReferenceData(string question)
    {
        var (service, search, model) = Setup();
        search.Results = [RagSearchProxy.Source("ケーブルの種類はHDMI、USBです。", "棚卸.xlsx")];
        model.Responses.Enqueue(RagRuntimeProxy.Query("Linuxに関する追加情報"));
        model.Responses.Enqueue(RagRuntimeProxy.Success("追加情報の回答。[1]"));
        BedrockRagTurn[] history = [new("user", "Linuxについて教えて", []),
            new("assistant", "彼はあるかの情報はありません", [])];
        var result = await service.AskAsync(question, history);
        Assert.True(result.IsSuccess);
        var request = model.Requests[^1];
        Assert.Equal(question, request.Messages[^1].Content[0].Text);
        Assert.Equal("user", request.Messages[^1].Role.Value);
        Assert.Contains("ケーブルの種類", request.System[1].Text);
        Assert.Contains("棚卸.xlsx", request.System[1].Text);
        using var source = JsonDocument.Parse(request.System[1].Text);
        Assert.Equal("ケーブルの種類はHDMI、USBです。", source.RootElement.GetProperty("sources")[0].GetProperty("text").GetString());
        Assert.False(source.RootElement.TryGetProperty("question", out _));
    }

    [Fact]
    public async Task NoRetrievalResults_SkipsAnswerGeneration()
    {
        var search = DispatchProxy.Create<IAmazonBedrockAgentRuntime, RagSearchProxy>();
        ((RagSearchProxy)search).Results = [];
        var service = new BedrockRagService(() => search, () => throw new Exception("Must not create model"), Config());
        var result = await service.AskAsync("質問");
        Assert.True(result.IsSuccess); Assert.Empty(result.Sources);
        Assert.Equal(0, result.Usage!.ModelCalls); Assert.Equal(0, result.Usage.InputTokens);
        Assert.Contains("回答生成は行っていません", result.Notice);
    }

    [Fact]
    public async Task FollowUpWithNoSources_ReportsRewriteUsageWithoutAnswerCall()
    {
        var (service, search, model) = Setup();
        search.Results = [];
        model.Responses.Enqueue(RagRuntimeProxy.Query("書き直した質問"));
        var result = await service.AskAsync("続き", History(1));
        Assert.True(result.IsSuccess); Assert.Single(model.Requests);
        Assert.Equal(1, result.Usage!.ModelCalls); Assert.Equal(10, result.Usage.InputTokens);
    }

    [Theory]
    [InlineData("")]
    [InlineData("too long")]
    public async Task UnusableRewrite_DoesNotSearchOrRetry(string value)
    {
        var (service, search, model) = Setup();
        model.Responses.Enqueue(RagRuntimeProxy.Success(value, value.Length > 0 ? "max_tokens" : "end_turn"));
        var result = await service.AskAsync("続き", History(1));
        Assert.False(result.IsSuccess); Assert.Empty(search.Requests); Assert.Single(model.Requests);
    }

    [Theory]
    [InlineData("Linuxではcatが使えます。[1]")]
    [InlineData("""{"answer":"回答です"}""")]
    [InlineData("""{"query":"回答。[1]"}""")]
    [InlineData("""{"query":123}""")]
    public async Task InvalidRewriteFormat_IsNotUsedAsSearchQuery(string response)
    {
        var (service, search, model) = Setup();
        model.Responses.Enqueue(RagRuntimeProxy.Success(response));
        Assert.False((await service.AskAsync("ほかは？", History(1))).IsSuccess);
        Assert.Empty(search.Requests);
        Assert.Single(model.Requests);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("")]
    public async Task JsonCodeFence_IsNormalizedWithoutRetry(string language)
    {
        var (service, search, model) = Setup();
        var json = JsonSerializer.Serialize(new { query = "Linuxの端末操作には何があるか" });
        model.Responses.Enqueue(RagRuntimeProxy.Success("```" + language + Environment.NewLine + json + Environment.NewLine + "```"));
        var result = await service.AskAsync("ほかは？", History(1));
        Assert.True(result.IsSuccess);
        Assert.Equal("Linuxの端末操作には何があるか", Assert.Single(search.Requests).RetrievalQuery.Text);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task InvalidHistory_DoesNotCallAws()
    {
        var (service, search, model) = Setup();
        var result = await service.AskAsync("質問", [new("assistant", "wrong role", []), new("user", "wrong role", [])]);
        Assert.False(result.IsSuccess); Assert.Empty(search.Requests); Assert.Empty(model.Requests);
    }

    [Theory]
    [InlineData("AccessDeniedException", "実行権限")]
    [InlineData("ThrottlingException", "利用上限")]
    [InlineData("ValidationException", "設定")]
    public async Task SearchErrors_AreSafeAndNotRetried(string code, string expected)
    {
        var (service, search, model) = Setup();
        search.Error = new AmazonBedrockAgentRuntimeException("sensitive detail") { ErrorCode = code };
        var result = await service.AskAsync("質問");
        Assert.Contains(expected, result.ErrorMessage); Assert.DoesNotContain("sensitive", result.ErrorMessage);
        Assert.Single(search.Requests); Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task ModelFailure_DoesNotRetryOrFallBackToSessionApi()
    {
        var (service, search, model) = Setup();
        model.Error = new AmazonClientException("sensitive detail");
        var result = await service.AskAsync("質問");
        Assert.False(result.IsSuccess); Assert.DoesNotContain("sensitive", result.ErrorMessage);
        Assert.Single(search.Requests); Assert.Single(model.Requests);
    }

    [Fact]
    public async Task EmptyAnswer_ReturnsFailure()
    {
        var (service, _, model) = Setup();
        model.Responses.Enqueue(RagRuntimeProxy.Success(""));
        Assert.False((await service.AskAsync("質問")).IsSuccess);
    }

    [Fact]
    public async Task TruncationAndUnknownCitation_AreVisibleWithoutInventingSources()
    {
        var (service, _, model) = Setup();
        model.Responses.Enqueue(RagRuntimeProxy.Success("本文。[999]", "max_tokens"));
        var result = await service.AskAsync("質問");
        Assert.True(result.IsSuccess); Assert.Single(result.Sources);
        Assert.Empty(result.Sources[0].AnswerPart);
        Assert.Contains("出力上限", result.Notice); Assert.Contains("対応しない参照番号", result.Notice);
    }

    [Fact]
    public async Task MissingUsageAndCitation_AreNotDisplayedAsZeroOrVerified()
    {
        var (service, _, model) = Setup();
        var response = RagRuntimeProxy.Success("根拠番号なしの本文"); response.Usage = null;
        model.Responses.Enqueue(response);
        var result = await service.AskAsync("質問");
        Assert.Null(result.Usage!.InputTokens); Assert.Null(result.Usage.OutputTokens);
        Assert.Empty(result.Sources[0].AnswerPart); Assert.Contains("参照番号の指定がありません", result.Notice);
    }

    [Fact]
    public async Task SearchFailureAfterRewrite_PreservesCompletedUsage()
    {
        var (service, search, model) = Setup();
        model.Responses.Enqueue(RagRuntimeProxy.Query("検索質問"));
        search.Error = new AmazonBedrockAgentRuntimeException("synthetic") { ErrorCode = "ThrottlingException" };
        var result = await service.AskAsync("続き", History(1));
        Assert.False(result.IsSuccess);
        Assert.Equal(10, result.Usage!.InputTokens); Assert.Equal(4, result.Usage.OutputTokens);
        Assert.Equal(1, result.Usage.ModelCalls); Assert.False(result.Usage.IsPartial);
        Assert.Single(search.Requests); Assert.Single(model.Requests);
    }

    [Theory]
    [InlineData("JSONではない応答", "end_turn")]
    [InlineData("{\"query\":\"検索質問\"}", "max_tokens")]
    public async Task RejectedRewrite_PreservesUsage(string text, string stopReason)
    {
        var (service, search, model) = Setup();
        model.Responses.Enqueue(RagRuntimeProxy.Success(text, stopReason));
        var result = await service.AskAsync("続き", History(1));
        Assert.False(result.IsSuccess); Assert.Empty(search.Requests);
        Assert.Equal(10, result.Usage!.InputTokens); Assert.Equal(1, result.Usage.ModelCalls);
        Assert.False(result.Usage.IsPartial);
    }

    [Fact]
    public async Task GenerationFailure_ReportsKnownUsageAndUnknownRemainder()
    {
        var (service, _, model) = Setup();
        model.Responses.Enqueue(RagRuntimeProxy.Query("検索質問"));
        model.Error = new AmazonClientException("synthetic"); model.FailOnCall = 2;
        var result = await service.AskAsync("続き", History(1));
        Assert.False(result.IsSuccess);
        Assert.Equal(10, result.Usage!.InputTokens); Assert.Equal(4, result.Usage.OutputTokens);
        Assert.Equal(2, result.Usage.ModelCalls); Assert.True(result.Usage.IsPartial);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task FirstModelFailure_ReportsUnknownTokensRatherThanZero()
    {
        var (service, _, model) = Setup();
        model.Error = new AmazonClientException("synthetic");
        var result = await service.AskAsync("質問");
        Assert.False(result.IsSuccess);
        Assert.Null(result.Usage!.InputTokens); Assert.Null(result.Usage.OutputTokens);
        Assert.Equal(1, result.Usage.ModelCalls); Assert.True(result.Usage.IsPartial);
    }

    [Fact]
    public async Task EmptyAnswer_PreservesGenerationUsage()
    {
        var (service, _, model) = Setup();
        model.Responses.Enqueue(RagRuntimeProxy.Success(""));
        var result = await service.AskAsync("質問");
        Assert.False(result.IsSuccess); Assert.Equal(10, result.Usage!.InputTokens);
        Assert.Equal(1, result.Usage.ModelCalls); Assert.False(result.Usage.IsPartial);
    }

    [Fact]
    public void StoredUsageBeforePartialFlag_RemainsReadable()
    {
        var json = """{"InputTokens":10,"OutputTokens":4,"ModelCalls":1,"HistoryExchanges":0,"HistoryLimited":false}""";
        var usage = JsonSerializer.Deserialize<BedrockRagUsage>(json)!;
        Assert.False(usage.IsPartial); Assert.Equal(10, usage.InputTokens);
    }

    [Fact]
    public async Task CallerCancellation_IsPropagatedBeforeCalls()
    {
        var (service, search, model) = Setup();
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.AskAsync("質問", cancellation.Token));
        Assert.Empty(search.Requests); Assert.Empty(model.Requests);
    }
}

/// <summary>Retrieve以外の旧セッションAPIを呼ぶと失敗し、意図せぬ後戻りを検出する。</summary>
public class RagSearchProxy : DispatchProxy
{
    public List<RetrieveRequest> Requests = [];
    public List<KnowledgeBaseRetrievalResult> Results = [Source("根拠の本文")];
    public Exception? Error;
    public static KnowledgeBaseRetrievalResult Source(string text, string name = "design.pdf") => new()
    {
        Content = new RetrievalResultContent { Text = text },
        Location = new RetrievalResultLocation { S3Location = new RetrievalResultS3Location { Uri = "s3://test/documents/" + name } }
    };
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == "Dispose") return null;
        if (method?.Name != "RetrieveAsync") throw new NotSupportedException(method?.Name);
        Requests.Add((RetrieveRequest)args![0]!);
        return Error is null ? Task.FromResult(new RetrieveResponse { RetrievalResults = Results }) : Task.FromException<RetrieveResponse>(Error);
    }
}

/// <summary>書き直しと回答生成を順に代替し、それぞれの入力と利用量を確認する。</summary>
public class RagRuntimeProxy : DispatchProxy
{
    public List<Runtime.ConverseRequest> Requests = [];
    public Queue<Runtime.ConverseResponse> Responses = [];
    public Exception? Error;
    // 指定した呼び出しだけを失敗させ、書き直し成功後の生成失敗も検証する。
    public int? FailOnCall;
    public static Runtime.ConverseResponse Query(string query) => Success(JsonSerializer.Serialize(new { query }));
    public static Runtime.ConverseResponse Success(string answer = "資料に基づく回答。[1]", string stop = "end_turn") => new()
    {
        Output = new Runtime.ConverseOutput { Message = new Runtime.Message { Role = ConversationRole.Assistant, Content = [new Runtime.ContentBlock { Text = answer }] } },
        StopReason = stop, Usage = new Runtime.TokenUsage { InputTokens = 10, OutputTokens = 4, TotalTokens = 14 }
    };
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == "Dispose") return null;
        if (method?.Name != "ConverseAsync") throw new NotSupportedException(method?.Name);
        Requests.Add((Runtime.ConverseRequest)args![0]!);
        return Error is not null && (FailOnCall is null || FailOnCall == Requests.Count)
            ? Task.FromException<Runtime.ConverseResponse>(Error)
            : Task.FromResult(Responses.TryDequeue(out var response) ? response : Success());
    }
}
