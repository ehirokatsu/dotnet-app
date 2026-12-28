using System.Reflection;
using System.Text;
using Amazon.BedrockAgent;
using Amazon.BedrockAgent.Model;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using OMMS.Db.dao;
using OMMS.Services;

namespace OMMS.Tests;

/// <summary>AWSへ接続せずに、原本管理の保存範囲・競合条件・同期判断を検証する。</summary>
public sealed class BedrockDocumentTests
{
    /// <summary>実環境の保存先を使わない、テスト専用の設定を作成する。</summary>
    private static IConfiguration Config(string prefix = "documents/") => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["BedrockRag:KnowledgeBaseId"] = "KB12345678", ["BedrockDocuments:DataSourceId"] = "DS12345678",
            ["BedrockDocuments:BucketName"] = "omms-test", ["BedrockDocuments:Prefix"] = prefix
        }).Build();

    /// <summary>AWSクライアントと変更記録を代替し、呼び出し内容を確認できるサービスを作成する。</summary>
    private static (BedrockDocumentService Service, DocumentAgentProxy Agent, DocumentS3Proxy S3, FakeDocumentChanges Changes) Setup(string prefix = "documents/")
    {
        var agent = DispatchProxy.Create<IAmazonBedrockAgent, DocumentAgentProxy>();
        var s3 = DispatchProxy.Create<IAmazonS3, DocumentS3Proxy>();
        var state = new FakeDocumentChanges();
        return (new(() => s3, () => agent, Config(prefix), state), (DocumentAgentProxy)agent, (DocumentS3Proxy)s3, state);
    }

    [Theory]
    [InlineData("../a.pdf")]
    [InlineData("a\\b.txt")]
    [InlineData("a\n.txt")]
    [InlineData("script.html")]
    [InlineData("file.txt.metadata.json")]
    public async Task InvalidUpload_DoesNotCallAws(string name)
    {
        var (service, agent, s3, _) = Setup();
        await Assert.ThrowsAsync<ArgumentException>(() => service.UploadAsync(name, 1, new MemoryStream([1])));
        Assert.Equal(0, agent.SourceReads); Assert.Empty(s3.Puts);
    }

    [Fact]
    public async Task Upload_ValidatesContentAndActualLengthBeforeAws()
    {
        var (service, agent, _, _) = Setup();
        await Assert.ThrowsAsync<ArgumentException>(() => service.UploadAsync("a.pdf", 4, new MemoryStream("bad!"u8.ToArray())));
        await Assert.ThrowsAsync<ArgumentException>(() => service.UploadAsync("a.txt", 100, new MemoryStream("a"u8.ToArray())));
        Assert.Equal(0, agent.SourceReads);
    }

    [Fact]
    public async Task Upload_UsesUniqueKeysAndMarksDirtyBeforeWriting()
    {
        var (service, _, s3, state) = Setup();
        s3.BeforeWrite = () => Assert.NotNull(state.ChangedAt);
        var bytes = Encoding.UTF8.GetBytes("参照資料");
        var first = await service.UploadAsync("説明.txt", bytes.Length, new MemoryStream(bytes));
        var second = await service.UploadAsync("説明.txt", bytes.Length, new MemoryStream(bytes));
        Assert.NotEqual(first, second);
        Assert.StartsWith("documents/", first); Assert.EndsWith("/説明.txt", first);
        Assert.All(s3.Puts, r => { Assert.Equal("omms-test", r.BucketName); Assert.Equal("*", r.IfNoneMatch); });
    }

    [Fact]
    public async Task Upload_ShiftJisIsConvertedBeforeWritingToS3()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var (service, _, s3, _) = Setup();
        var text = "日本語の資料です。Linuxコマンドを確認します。";
        var bytes = Encoding.GetEncoding(932).GetBytes(text);
        await service.UploadAsync("linux.txt", bytes.Length, new MemoryStream(bytes));
        Assert.Equal(Encoding.UTF8.GetBytes(text), s3.LastPutBytes);
        Assert.Equal("text/plain; charset=utf-8", Assert.Single(s3.Puts).ContentType);
    }

    [Theory]
    [InlineData("other/a.txt")]
    [InlineData("documents/../a.txt")]
    [InlineData("documents/a.txt.metadata.json")]
    public async Task Delete_RejectsKeysOutsideManagedDocuments(string key)
    {
        var (service, _, s3, _) = Setup();
        await Assert.ThrowsAsync<ArgumentException>(() => service.DeleteAsync(key, "\"etag\""));
        Assert.Empty(s3.Deletes);
    }

    [Fact]
    public async Task Delete_PreservesETagConditionAndDoesNotPermanentlyDeleteVersions()
    {
        var (service, _, s3, changes) = Setup();
        await service.DeleteAsync("documents/design.pdf", "\"original-etag\"");
        var request = Assert.Single(s3.Deletes);
        Assert.Equal("\"original-etag\"", request.IfMatch);
        Assert.Null(request.VersionId);
        Assert.NotNull(changes.ChangedAt);
    }

    [Fact]
    public async Task ActiveIngestion_BlocksMutationAndDuplicateSync()
    {
        var (service, agent, s3, changes) = Setup();
        agent.Status = "IN_PROGRESS";
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteAsync("documents/a.txt", "etag"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartSyncAsync());
        Assert.Empty(s3.Deletes); Assert.Null(changes.ChangedAt); Assert.Equal(0, agent.Starts);
    }

    [Fact]
    public async Task SourceMismatch_FailsClosedBeforeS3()
    {
        var (service, agent, s3, _) = Setup();
        agent.BucketArn = "arn:aws:s3:::different-bucket";
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ListAsync());
        Assert.Equal(0, s3.Lists);
    }

    [Fact]
    public async Task SourcePrefixMismatch_FailsClosed()
    {
        var (service, _, s3, _) = Setup("outside/");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ListAsync());
        Assert.Equal(0, s3.Lists);
    }

    [Fact]
    public async Task List_IsPaginatedAndExcludesSidecarsAndUnsupportedFiles()
    {
        var (service, _, s3, _) = Setup();
        s3.Objects = [new() { Key = "documents/a.pdf", ETag = "etag", Size = 123 },
            new() { Key = "documents/a.pdf.metadata.json" }, new() { Key = "documents/sub/" }, new() { Key = "outside/a.txt" }];
        var page = await service.ListAsync("previous-page-token");
        Assert.Single(page.Files); Assert.Equal("a.pdf", page.Files[0].Name);
        Assert.Equal("next-page-token", page.NextToken);
        Assert.Equal("documents/", s3.ListRequest!.Prefix);
        Assert.Equal("previous-page-token", s3.ListRequest.ContinuationToken);
    }

    [Fact]
    public async Task PendingChange_SurvivesServiceRecreationUntilSuccessfulLaterSync()
    {
        var (service, agent, _, changes) = Setup();
        var started = DateTime.UtcNow.AddMinutes(-5);
        changes.ChangedAt = started.AddMinutes(1);
        agent.StartedAt = started;
        Assert.True((await service.GetSyncAsync()).NeedsSync);
        agent.StartedAt = changes.ChangedAt.Value.AddMinutes(1);
        Assert.False((await service.GetSyncAsync()).NeedsSync);
        agent.Failed = 1;
        Assert.True((await service.GetSyncAsync()).NeedsSync);
    }

    [Fact]
    public async Task Read_UsesETagAndServerSelectedMimeType()
    {
        var (service, _, s3, _) = Setup();
        var file = await service.ReadAsync("documents/a.txt", "\"etag\"");
        Assert.Equal("\"etag\"", s3.ReadRequest!.EtagToMatch);
        Assert.Equal("text/plain; charset=utf-8", file.ContentType);
        Assert.True(file.Inline);
        Assert.Equal("test", Encoding.UTF8.GetString(file.Bytes));
        Assert.False(BedrockDocumentPolicy.Inline("a.docx"));
    }

    [Fact]
    public async Task Sync_UsesConfiguredSourceAndUniqueIdempotencyToken()
    {
        var (service, agent, _, _) = Setup();
        Assert.Equal("NEWJOB0001", await service.StartSyncAsync());
        Assert.Equal("KB12345678", agent.StartRequest!.KnowledgeBaseId);
        Assert.Equal("DS12345678", agent.StartRequest.DataSourceId);
        Assert.True(Guid.TryParse(agent.StartRequest.ClientToken, out _));
    }

    [Theory]
    [InlineData("old.pptx", false)]
    [InlineData("old.PNG", true)]
    [InlineData("old.html", false)]
    public void ExistingOriginals_AreManageableWithSafePreviewPolicy(string name, bool inline)
    {
        Assert.True(BedrockDocumentPolicy.CanManage(name));
        Assert.False(BedrockDocumentPolicy.Supported(name));
        Assert.Equal(inline, BedrockDocumentPolicy.Inline(name));
        if (name.EndsWith(".html")) Assert.Equal("application/octet-stream", BedrockDocumentPolicy.ContentType(name));
    }

    [Fact]
    public void PartialIngestionFailure_IsNotShownAsFullSuccess()
    {
        var status = new BedrockDocumentSync("JOB0000001", "COMPLETE", null, null, true, 2);
        Assert.Contains("一部失敗", status.Label);
    }

    [Fact]
    public async Task BoundedStream_RejectsOversizedActualContent()
    {
        using var source = new MemoryStream(new byte[21]); using var output = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(() => BedrockDocumentPolicy.CopyBoundedAsync(source, output, 20, default));
        Assert.True(output.Length <= 20);
    }
}

/// <summary>DBの代わりに変更時刻を保持し、S3操作より先に記録されたことを検証する。</summary>
public sealed class FakeDocumentChanges : IBedrockDocumentChangeStore
{
    public DateTime? ChangedAt;
    public Task MarkChangedAsync(string source, CancellationToken token) { ChangedAt = DateTime.UtcNow; return Task.CompletedTask; }
    public Task<DateTime?> GetChangedAtAsync(string source, CancellationToken token) => Task.FromResult(ChangedAt);
}

/// <summary>データソースと取り込みジョブの応答を代替し、同期要求を記録する。</summary>
public class DocumentAgentProxy : DispatchProxy
{
    public string BucketArn = "arn:aws:s3:::omms-test";
    public string Status = "COMPLETE";
    public DateTime StartedAt = DateTime.UtcNow.AddHours(-1);
    public long Failed;
    public int SourceReads, Starts;
    public StartIngestionJobRequest? StartRequest;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method?.Name)
        {
            case "Dispose": return null;
            case "GetDataSourceAsync": SourceReads++; return Task.FromResult(new GetDataSourceResponse
            { DataSource = new DataSource { DataSourceConfiguration = new DataSourceConfiguration { S3Configuration = new S3DataSourceConfiguration { BucketArn = BucketArn, InclusionPrefixes = ["documents/"] } } } });
            case "ListIngestionJobsAsync": return Task.FromResult(new ListIngestionJobsResponse
            { IngestionJobSummaries = [new IngestionJobSummary { IngestionJobId = "OLDJOB0001", Status = Status, StartedAt = StartedAt }] });
            case "GetIngestionJobAsync": return Task.FromResult(new GetIngestionJobResponse
            { IngestionJob = new IngestionJob { Statistics = new IngestionJobStatistics { NumberOfDocumentsFailed = Failed } } });
            case "StartIngestionJobAsync": Starts++; StartRequest = (StartIngestionJobRequest)args![0]!;
                return Task.FromResult(new StartIngestionJobResponse { IngestionJob = new IngestionJob { IngestionJobId = "NEWJOB0001" } });
            default: throw new NotSupportedException(method?.Name);
        }
    }
}

/// <summary>S3操作の引数と保存内容を記録し、外部通信なしで条件指定を検証する。</summary>
public class DocumentS3Proxy : DispatchProxy
{
    public List<PutObjectRequest> Puts = [];
    public List<DeleteObjectRequest> Deletes = [];
    public List<S3Object> Objects = [];
    public ListObjectsV2Request? ListRequest;
    public GetObjectRequest? ReadRequest;
    public int Lists;
    public Action? BeforeWrite;
    public byte[]? LastPutBytes;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method?.Name)
        {
            case "Dispose": return null;
            case "PutObjectAsync":
                // 保存直前の状態を調べ、変更マーカーが先に記録される順序を検証する。
                BeforeWrite?.Invoke();
                var put = (PutObjectRequest)args![0]!;
                // PutObjectへ渡された実データを読み戻し、UTF-8変換後の内容を照合できるようにする。
                using (var captured = new MemoryStream())
                {
                    put.InputStream.CopyTo(captured); LastPutBytes = captured.ToArray(); put.InputStream.Position = 0;
                }
                Puts.Add(put); return Task.FromResult(new PutObjectResponse());
            case "DeleteObjectAsync": Deletes.Add((DeleteObjectRequest)args![0]!); return Task.FromResult(new DeleteObjectResponse());
            case "ListObjectsV2Async": Lists++; ListRequest = (ListObjectsV2Request)args![0]!;
                return Task.FromResult(new ListObjectsV2Response { S3Objects = Objects, IsTruncated = true, NextContinuationToken = "next-page-token" });
            case "GetObjectAsync": ReadRequest = (GetObjectRequest)args![0]!;
                return Task.FromResult(new GetObjectResponse { ResponseStream = new MemoryStream("test"u8.ToArray()) });
            default: throw new NotSupportedException(method?.Name);
        }
    }
}
