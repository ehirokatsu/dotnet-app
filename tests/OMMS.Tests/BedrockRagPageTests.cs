using System.Reflection;
using Amazon.BedrockAgentRuntime;
using Amazon.BedrockRuntime;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.JSInterop;
using OMMS.Components.Pages;
using OMMS.Db.dao;
using OMMS.Models;
using OMMS.Services;

namespace OMMS.Tests;

/// <summary>架空のAWS応答と保存失敗を使い、破棄確認・保存再試行・別タブ送信の画面動作を検証する。</summary>
public sealed class BedrockRagPageTests
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    [Fact]
    public async Task NewChatCancelled_RetainsAnswerAndSaveRetryWithoutCallingAwsAgain()
    {
        using var fixture = new Fixture();
        await fixture.Send();
        var pending = Get<object>(fixture.Page, "pendingSave");
        Assert.NotNull(pending);
        var id = PendingId(pending);
        Assert.Null(fixture.Gate.TryAcquire(id));
        await Invoke(fixture.Page, "NewChat");
        Assert.Same(pending, Get<object>(fixture.Page, "pendingSave"));
        Assert.Equal(2, Get<List<BedrockRagTurn>>(fixture.Page, "messages").Count);
        await Invoke(fixture.Page, "RetrySaveAsync");
        Assert.Same(pending, Get<object>(fixture.Page, "pendingSave"));
        Assert.Single(fixture.Model.Requests);
        Assert.Null(fixture.Gate.TryAcquire(id));
        Assert.Equal(1, fixture.JavaScript.Calls);
    }

    [Fact]
    public async Task NewChatConfirmed_DiscardsPendingAnswerAndReleasesConversation()
    {
        using var fixture = new Fixture();
        await fixture.Send();
        var id = PendingId(Get<object>(fixture.Page, "pendingSave"));
        fixture.JavaScript.Confirm = true;
        await Invoke(fixture.Page, "NewChat");
        Assert.Null(Get<object?>(fixture.Page, "pendingSave"));
        Assert.Empty(Get<List<BedrockRagTurn>>(fixture.Page, "messages"));
        using var next = fixture.Gate.TryAcquire(id);
        Assert.NotNull(next);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InternalLinkOrBackNavigation_RespectsDiscardConfirmation(bool confirm)
    {
        using var fixture = new Fixture();
        await fixture.Send();
        fixture.JavaScript.Confirm = confirm;
        using var registration = fixture.Navigation.RegisterLocationChangingHandler(context =>
            new ValueTask(Invoke(fixture.Page, "ConfirmInternalNavigationAsync", context)));
        Assert.Equal(confirm, await fixture.Navigation.CanNavigate());
        // 確認への応答だけでは破棄せず、実際の画面切り替え・破棄まで保持する。
        Assert.NotNull(Get<object>(fixture.Page, "pendingSave"));
    }

    [Fact]
    public async Task ConfirmationUnavailable_DoesNotDiscardAnswer()
    {
        using var fixture = new Fixture();
        await fixture.Send();
        fixture.JavaScript.Error = new JSDisconnectedException("synthetic disconnect");
        await Invoke(fixture.Page, "NewChat");
        Assert.NotNull(Get<object>(fixture.Page, "pendingSave"));
        Assert.Equal(2, Get<List<BedrockRagTurn>>(fixture.Page, "messages").Count);
    }

    [Fact]
    public async Task AnotherTabIsSending_RejectsBeforeDatabaseOrAwsAccess()
    {
        using var fixture = new Fixture();
        var id = Guid.NewGuid();
        SetProperty(fixture.Page, "ConversationId", id);
        using var otherTab = fixture.Gate.TryAcquire(id);
        await fixture.Send();
        Assert.Contains("AWSへは送信していません", Get<string>(fixture.Page, "pageError"));
        Assert.Empty(fixture.Model.Requests);
        Assert.Empty(fixture.Search.Requests);
        Assert.Null(fixture.Gate.TryAcquire(id));
    }

    [Fact]
    public async Task FailedAttempts_KeepUsageVisibleAcrossRetriesWithoutAddingConversationTurns()
    {
        using var fixture = new Fixture();
        fixture.Model.Responses.Enqueue(RagRuntimeProxy.Success(""));
        fixture.Model.Responses.Enqueue(RagRuntimeProxy.Success(""));
        await fixture.Send();
        await fixture.Send();
        var failed = Get<List<BedrockRagUsage>>(fixture.Page, "failedUsages");
        Assert.Equal(2, failed.Count);
        Assert.All(failed, usage => Assert.Equal(10, usage.InputTokens));
        Assert.Empty(Get<List<BedrockRagTurn>>(fixture.Page, "messages"));
        Assert.Null(Get<object?>(fixture.Page, "pendingSave"));
    }

    [Fact]
    public async Task LeavingPage_ReleasesConversationHeldForSaveRetry()
    {
        using var fixture = new Fixture();
        await fixture.Send();
        var id = PendingId(Get<object>(fixture.Page, "pendingSave"));
        fixture.Page.Dispose();
        fixture.Disposed = true;
        using var next = fixture.Gate.TryAcquire(id);
        Assert.NotNull(next);
    }

    private static Guid PendingId(object pending) => (Guid)pending.GetType().GetProperty("ConversationId")!.GetValue(pending)!;
    private static T Get<T>(BedrockRag page, string name) => (T)typeof(BedrockRag).GetField(name, Members)!.GetValue(page)!;
    private static void SetProperty(BedrockRag page, string name, object value) => typeof(BedrockRag).GetProperty(name, Members)!.SetValue(page, value);
    private static Task Invoke(BedrockRag page, string method, params object[] args) => (Task)typeof(BedrockRag).GetMethod(method, Members)!.Invoke(page, args)!;

    private sealed class Fixture : IDisposable
    {
        public BedrockRag Page { get; } = new();
        public BedrockRagConversationGate Gate { get; } = new();
        public ConfirmRuntime JavaScript { get; } = new();
        public TestNavigation Navigation { get; } = new();
        public RagSearchProxy Search { get; }
        public RagRuntimeProxy Model { get; }
        public bool Disposed;
        public Fixture()
        {
            var search = DispatchProxy.Create<IAmazonBedrockAgentRuntime, RagSearchProxy>();
            var model = DispatchProxy.Create<IAmazonBedrockRuntime, RagRuntimeProxy>();
            Search = (RagSearchProxy)search; Model = (RagRuntimeProxy)model;
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BedrockRag:KnowledgeBaseId"] = "synthetic",
                ["BedrockRag:ModelArn"] = "global.amazon.nova-2-lite-v1:0",
                // 接続文字列の解析で失敗させるため、実DBには一切接続しない。
                ["ConnectionStrings:DefaultConnection"] = "invalid"
            }).Build();
            SetProperty(Page, "ChatService", new BedrockRagService(() => search, () => model, config));
            SetProperty(Page, "ConversationDao", new BedrockRagConversationDao(config, TimeProvider.System));
            SetProperty(Page, "Navigation", Navigation);
            SetProperty(Page, "JavaScript", JavaScript);
            SetProperty(Page, "ConversationGate", Gate);
            typeof(BedrockRag).GetField("userMessage", Members)!.SetValue(Page, "架空の質問");
        }
        public Task Send() => Invoke(Page, "SendAsync");
        public void Dispose() { if (!Disposed) Page.Dispose(); }
    }

    private sealed class ConfirmRuntime : IJSRuntime
    {
        public bool Confirm;
        public int Calls;
        public Exception? Error;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Assert.Equal("confirm", identifier); Calls++;
            return Error is null ? ValueTask.FromResult((TValue)(object)Confirm) : ValueTask.FromException<TValue>(Error);
        }
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("http://localhost/", "http://localhost/bedrock-rag");
        protected override void NavigateToCore(string uri, bool forceLoad) => throw new InvalidOperationException("Unexpected navigation");
        protected override void SetNavigationLockState(bool value) { }
        public ValueTask<bool> CanNavigate() => NotifyLocationChangingAsync("http://localhost/bedrock-rag-history", null, false);
    }
}
