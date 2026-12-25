using System.Reflection;
using Amazon.BedrockAgentRuntime;
using Amazon.BedrockAgentRuntime.Model;
using Amazon.Runtime;
using Microsoft.Extensions.Configuration;
using OMMS.Services;

namespace OMMS.Tests;

public sealed class BedrockRagServiceTests
{
    private static IConfiguration Config(bool configured = true) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BedrockRag:KnowledgeBaseId"] = configured ? "H8NYQHXGSO" : "",
            ["BedrockRag:ModelArn"] = "arn:aws:bedrock:ap-northeast-1:274501002328:inference-profile/global.amazon.nova-2-lite-v1:0",
            ["BedrockRag:NumberOfResults"] = "100",
            ["BedrockRag:MaxOutputTokens"] = "99999"
        }).Build();

    [Theory]
    [InlineData(0)]
    [InlineData(10001)]
    public async Task InvalidQuestion_DoesNotCreateClient(int length)
    {
        var service = new BedrockRagService(() => throw new Exception("Client must not be created"), Config());
        Assert.False((await service.AskAsync(new string('x', length))).IsSuccess);
    }

    [Fact]
    public async Task MissingConfiguration_DoesNotCreateClient()
    {
        var service = new BedrockRagService(() => throw new Exception("Client must not be created"), Config(false));
        Assert.Contains("設定", (await service.AskAsync("test")).ErrorMessage);
    }

    [Fact]
    public async Task Success_IncludesCitationsAndBoundedRequest()
    {
        var client = DispatchProxy.Create<IAmazonBedrockAgentRuntime, RagProxy>();
        var proxy = (RagProxy)client;
        proxy.Response = new RetrieveAndGenerateResponse
        {
            Output = new RetrieveAndGenerateOutput { Text = "回答" },
            Citations = [new Citation
            {
                GeneratedResponsePart = new GeneratedResponsePart
                {
                    TextResponsePart = new TextResponsePart { Text = "回答" }
                },
                RetrievedReferences = [new RetrievedReference
                {
                    Location = new RetrievalResultLocation
                    {
                        S3Location = new RetrievalResultS3Location { Uri = "s3://test/documents/design.pdf" }
                    },
                    Content = new RetrievalResultContent { Text = "原文" }
                }]
            }]
        };
        var result = await new BedrockRagService(() => client, Config()).AskAsync("  質問  ");
        Assert.True(result.IsSuccess);
        Assert.Equal("質問", proxy.Request!.Input.Text);
        var kb = proxy.Request.RetrieveAndGenerateConfiguration.KnowledgeBaseConfiguration;
        Assert.Equal("H8NYQHXGSO", kb.KnowledgeBaseId);
        Assert.Equal(10, kb.RetrievalConfiguration.VectorSearchConfiguration.NumberOfResults);
        Assert.Equal(2000, kb.GenerationConfiguration.InferenceConfig.TextInferenceConfig.MaxTokens);
        var prompt = kb.GenerationConfiguration.PromptTemplate.TextPromptTemplate;
        Assert.Contains("回答本文は必ず日本語", prompt);
        Assert.Contains("登録文書からは確認できません", prompt);
        Assert.Contains("$search_results$", prompt);
        Assert.Contains("$query$", prompt);
        Assert.Contains("$output_format_instructions$", prompt);
        Assert.Null(proxy.Request.SessionId);
        var source = Assert.Single(result.Sources);
        Assert.Equal("design.pdf", source.FileName);
        Assert.Equal("原文", source.Excerpt);
        Assert.Equal("回答", source.AnswerPart);
        Assert.Equal(1, proxy.RequestCount);
    }

    [Fact]
    public async Task FollowUp_ReusesAwsSession_AndReturnsNextSession()
    {
        var client = DispatchProxy.Create<IAmazonBedrockAgentRuntime, RagProxy>();
        var proxy = (RagProxy)client;
        proxy.Response = new RetrieveAndGenerateResponse
        {
            Output = new RetrieveAndGenerateOutput { Text = "最初の回答" }, SessionId = "aws-session-one"
        };
        var service = new BedrockRagService(() => client, Config());
        var first = await service.AskAsync("対象の資料を探して");
        Assert.Null(proxy.Request!.SessionId);
        Assert.Equal("aws-session-one", first.SessionId);
        proxy.Response = new RetrieveAndGenerateResponse
        {
            Output = new RetrieveAndGenerateOutput { Text = "続きの回答" }, SessionId = "aws-session-one"
        };
        var next = await service.AskAsync("その資料を詳しく", first.SessionId);
        Assert.True(next.IsSuccess);
        Assert.Equal(first.SessionId, proxy.Request!.SessionId);
        Assert.Equal("その資料を詳しく", proxy.Request.Input.Text);
        Assert.Equal(2, proxy.RequestCount);
    }

    [Fact]
    public async Task UnusableSession_IsNotSilentlyResetOrRetried()
    {
        var client = DispatchProxy.Create<IAmazonBedrockAgentRuntime, RagProxy>();
        var proxy = (RagProxy)client;
        proxy.Error = new AmazonBedrockAgentRuntimeException("private session information") { ErrorCode = "ValidationException" };
        var result = await new BedrockRagService(() => client, Config()).AskAsync("その続きを教えて", "old-session");
        Assert.False(result.IsSuccess);
        Assert.Contains("新規チャット", result.ErrorMessage);
        Assert.DoesNotContain("private", result.ErrorMessage);
        Assert.Equal("old-session", proxy.Request!.SessionId);
        Assert.Equal(1, proxy.RequestCount);
    }

    [Fact]
    public async Task MissingCredentials_ReturnsGuidanceWithoutLeakingException()
    {
        var result = await new BedrockRagService(
            () => throw new AmazonClientException("sensitive detail"), Config()).AskAsync("test");
        Assert.Contains("APIキーだけ", result.ErrorMessage);
        Assert.DoesNotContain("sensitive detail", result.ErrorMessage);
    }

    [Theory]
    [InlineData("AccessDeniedException", "実行権限")]
    [InlineData("ThrottlingException", "利用上限")]
    [InlineData("ValidationException", "設定")]
    public async Task AwsErrors_AreSafeAndNotRetried(string code, string expected)
    {
        var client = DispatchProxy.Create<IAmazonBedrockAgentRuntime, RagProxy>();
        var proxy = (RagProxy)client;
        proxy.Error = new AmazonBedrockAgentRuntimeException("sensitive detail") { ErrorCode = code };
        var result = await new BedrockRagService(() => client, Config()).AskAsync("test");
        Assert.Contains(expected, result.ErrorMessage);
        Assert.DoesNotContain("sensitive detail", result.ErrorMessage);
        Assert.Equal(1, proxy.RequestCount);
    }

    [Fact]
    public async Task MissingAnswer_ReturnsError()
    {
        var client = DispatchProxy.Create<IAmazonBedrockAgentRuntime, RagProxy>();
        Assert.False((await new BedrockRagService(() => client, Config()).AskAsync("test")).IsSuccess);
    }

    [Fact]
    public async Task CallerCancellation_IsPropagated()
    {
        var client = DispatchProxy.Create<IAmazonBedrockAgentRuntime, RagProxy>();
        var proxy = (RagProxy)client;
        proxy.Error = new OperationCanceledException();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new BedrockRagService(() => client, Config()).AskAsync("test", cancellation.Token));
    }
}

public class RagProxy : DispatchProxy
{
    public RetrieveAndGenerateRequest? Request { get; private set; }
    public int RequestCount { get; private set; }
    public RetrieveAndGenerateResponse Response { get; set; } = new();
    public Exception? Error { get; set; }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == "Dispose") return null;
        if (method?.Name != nameof(IAmazonBedrockAgentRuntime.RetrieveAndGenerateAsync))
            throw new NotSupportedException();
        RequestCount++;
        Request = (RetrieveAndGenerateRequest)args![0]!;
        return Error is null ? Task.FromResult(Response) : Task.FromException<RetrieveAndGenerateResponse>(Error);
    }
}
