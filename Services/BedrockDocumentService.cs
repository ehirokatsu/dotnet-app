using Amazon.BedrockAgent;
using Amazon.BedrockAgent.Model;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using OMMS.Db.dao;
using System.Net;

namespace OMMS.Services;

/// <summary>S3に保存されている原本1件の一覧情報を保持する。</summary>
/// <param name="Key">バケット内の保存先。新規保存時はUUIDを含め、同名の資料を区別する。</param>
/// <param name="Name">画面に表示するファイル名。</param>
/// <param name="Size">原本のバイト数。</param>
/// <param name="Modified">S3での最終更新日時。取得できなければnull。</param>
/// <param name="ETag">一覧取得後の変更を検出し、閲覧・削除の対象を照合する値。</param>
public sealed record BedrockDocument(string Key, string Name, long Size, DateTime? Modified, string ETag);
/// <summary>S3原本一覧の1ページと、次ページの取得情報を保持する。</summary>
/// <param name="Files">管理対象として表示できる原本の一覧。</param>
/// <param name="NextToken">S3が返した継続トークン。最終ページではnull。</param>
public sealed record BedrockDocumentPage(IReadOnlyList<BedrockDocument> Files, string? NextToken);
/// <summary>閲覧・ダウンロード用に取得した原本と応答形式を保持する。</summary>
/// <param name="Bytes">S3から読み取った原本の内容。</param>
/// <param name="Name">応答に設定するファイル名。</param>
/// <param name="ContentType">サーバー側の対応表で選択したMIMEタイプ。</param>
/// <param name="Inline">ブラウザー内での表示を許可する形式か。</param>
public sealed record BedrockDocumentContent(byte[] Bytes, string Name, string ContentType, bool Inline);
/// <summary>最新の取り込みジョブとOMMSの変更記録から判断した同期状態を保持する。</summary>
/// <param name="JobId">AWSの取り込みジョブID。未実行ならnull。</param>
/// <param name="Status">AWSが返した取り込み状態。</param>
/// <param name="StartedAt">最新ジョブの開始日時。</param>
/// <param name="UpdatedAt">最新ジョブの更新日時。</param>
/// <param name="NeedsSync">未反映の変更、停止・失敗、または取り込み失敗資料があるか。</param>
/// <param name="FailedDocuments">最新ジョブで取り込みに失敗した資料数。未取得ならnull。</param>
public sealed record BedrockDocumentSync(string? JobId, string? Status, DateTime? StartedAt,
    DateTime? UpdatedAt, bool NeedsSync, long? FailedDocuments)
{
    /// <summary>追加・削除・同期の再開始を止める必要がある状態かを返す。</summary>
    public bool Running => Status is "STARTING" or "IN_PROGRESS" or "STOPPING";
    /// <summary>AWSの状態を画面用の日本語へ変換し、部分的な取り込み失敗も区別する。</summary>
    public string Label => Status switch
    {
        "STARTING" => "開始中", "IN_PROGRESS" => "同期中", "STOPPING" => "停止処理中",
        "COMPLETE" when FailedDocuments > 0 => "完了（一部失敗）",
        "COMPLETE" => "完了", "FAILED" => "失敗", "STOPPED" => "停止済み", _ => "未実行"
    };
}

/// <summary>設定したS3データソース内の原本だけを管理する。</summary>
/// <param name="s3Factory">操作ごとにS3クライアントを作成する関数。</param>
/// <param name="agentFactory">データソース確認と取り込みジョブ操作用クライアントを作成する関数。</param>
/// <param name="config">ナレッジベース・データソース・S3保存先の設定。</param>
/// <param name="changes">再起動後も同期待ちを判断するための変更時刻の保存先。</param>
public sealed class BedrockDocumentService(Func<IAmazonS3> s3Factory, Func<IAmazonBedrockAgent> agentFactory,
    IConfiguration config, IBedrockDocumentChangeStore changes) : IDisposable
{
    // gate：このサービスを共有する単一サーバー内で、追加・削除・同期開始を直列化する。
    private readonly SemaphoreSlim gate = new(1, 1);
    /// <summary>AWS側との照合が済んだ管理対象のデータソースとS3保存先。</summary>
    private sealed record Source(string KnowledgeBaseId, string DataSourceId, string Bucket, string Prefix)
    {
        // Id：ナレッジベースとデータソースの組み合わせを変更記録のキーにする。
        public string Id => KnowledgeBaseId + "/" + DataSourceId;
    }

    /// <summary>アプリ設定とAWSの実データソースを照合し、操作可能な保存先を取得する。</summary>
    /// <param name="agent">この操作で使用するBedrock管理用クライアント。</param>
    /// <param name="token">画面破棄や通信中断のキャンセル通知。</param>
    /// <returns>照合済みのデータソースとS3保存先。</returns>
    private async Task<Source> GetSourceAsync(IAmazonBedrockAgent agent, CancellationToken token)
    {
        // kb・ds：検索先のナレッジベースIDと、原本を取り込むデータソースID。
        var kb = config["BedrockRag:KnowledgeBaseId"];
        var ds = config["BedrockDocuments:DataSourceId"];
        // bucket・prefix：OMMSから原本管理を許可するバケット名とキーの先頭部分。
        var bucket = config["BedrockDocuments:BucketName"];
        var prefix = config["BedrockDocuments:Prefix"];
        if (string.IsNullOrWhiteSpace(kb) || string.IsNullOrWhiteSpace(ds) || string.IsNullOrWhiteSpace(bucket) || prefix is null)
            throw new InvalidOperationException("資料管理のデータソース・S3保存先が未設定です。管理者が初期設定してください。");
        // プレフィックスはディレクトリ境界で指定し、相対パスを表す要素を認めない。
        if (prefix.StartsWith('/') || (prefix.Length > 0 && !prefix.EndsWith('/')) || prefix.Split('/').Any(x => x is "." or ".."))
            throw new InvalidOperationException("資料管理の保存先プレフィックスを確認してください。");
        // response：AWSに登録された実際のデータソース。設定の取り違えをS3操作前に検出する。
        var response = await agent.GetDataSourceAsync(new GetDataSourceRequest { KnowledgeBaseId = kb, DataSourceId = ds }, token);
        // s3：データソースのS3設定。OMMSの保存範囲が取り込み対象内に収まることを確認する。
        var s3 = response.DataSource?.DataSourceConfiguration?.S3Configuration;
        if (s3 is null || s3.BucketArn != "arn:aws:s3:::" + bucket ||
            (s3.InclusionPrefixes is { Count: > 0 } includes && !includes.Any(x => prefix.StartsWith(x, StringComparison.Ordinal))))
            throw new InvalidOperationException("資料管理の保存先がRAGデータソースの対象範囲と一致しません。");
        return new(kb, ds, bucket, prefix);
    }

    /// <summary>保存先の範囲・キーの形式・管理可能な拡張子を検証する。</summary>
    /// <param name="source">照合済みのデータソース。</param>
    /// <param name="key">閲覧・削除または一覧表示の対象となるS3キー。</param>
    private static void ValidateKey(Source source, string key)
    {
        if (string.IsNullOrEmpty(key) || !key.StartsWith(source.Prefix, StringComparison.Ordinal) || key.EndsWith('/') ||
            key.Any(char.IsControl) || key.Contains('\\') || key.Split('/').Any(x => x is "." or "..") ||
            !BedrockDocumentPolicy.CanManage(key))
            throw new ArgumentException("この資料は管理対象の保存先に含まれていません。");
    }

    /// <summary>S3の原本を1ページ取得し、管理対象外のファイルやフォルダーを除外する。</summary>
    /// <param name="continuation">次ページ取得用のS3継続トークン。先頭ページはnull。</param>
    /// <param name="token">取得のキャンセル通知。</param>
    /// <returns>原本一覧と次ページの継続トークン。</returns>
    public async Task<BedrockDocumentPage> ListAsync(string? continuation = null, CancellationToken token = default)
    {
        using var agent = agentFactory();
        var source = await GetSourceAsync(agent, token);
        using var s3 = s3Factory();
        // response：最大50キー分のS3一覧。ナレッジベースの検索結果や取り込み済み一覧ではない。
        var response = await s3.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = source.Bucket, Prefix = source.Prefix, MaxKeys = 50, ContinuationToken = continuation
        }, token);
        // files：メタデータ用の付随ファイルなどを除いた、画面に表示する原本。
        var files = new List<BedrockDocument>();
        // obj：S3一覧の1件。フォルダーや管理対象外のキーは表示せず読み飛ばす。
        foreach (var obj in response.S3Objects ?? [])
        {
            try { ValidateKey(source, obj.Key); }
            catch (ArgumentException) { continue; }
            files.Add(new(obj.Key, obj.Key.Split('/').Last(), obj.Size ?? 0, obj.LastModified, obj.ETag));
        }
        return new(files, response.IsTruncated == true ? response.NextContinuationToken : null);
    }

    /// <summary>最新ジョブの開始時刻と原本の変更時刻を比較し、未反映や取り込み失敗を判断する。</summary>
    /// <param name="agent">取り込みジョブを参照するクライアント。</param>
    /// <param name="source">同期状態を調べるデータソース。</param>
    /// <param name="token">AWS・DB操作のキャンセル通知。</param>
    /// <returns>最新ジョブと同期待ちの判定をまとめた状態。</returns>
    private async Task<BedrockDocumentSync> StatusAsync(IAmazonBedrockAgent agent, Source source, CancellationToken token)
    {
        // response：開始日時の降順で取得した最新1件の取り込みジョブ概要。
        var response = await agent.ListIngestionJobsAsync(new ListIngestionJobsRequest
        {
            KnowledgeBaseId = source.KnowledgeBaseId, DataSourceId = source.DataSourceId,
            MaxResults = 1, SortBy = new IngestionJobSortBy { Attribute = "STARTED_AT", Order = "DESCENDING" }
        }, token);
        // job：最後に開始されたジョブ。まだ一度も同期していなければnull。
        var job = response.IngestionJobSummaries?.FirstOrDefault();
        // changedAt：OMMSが最後に記録した原本変更時刻。サーバー再起動後もDBから取得する。
        var changedAt = await changes.GetChangedAtAsync(source.Id, token);
        // dirty：最新ジョブの開始以降に変更がある場合、取り込み対象になったと断定せず同期待ちにする。
        var dirty = changedAt.HasValue && (job?.StartedAt is null || changedAt.Value >= job.StartedAt.Value);
        // failed：概要だけでは分からない失敗資料数。COMPLETEでも一部資料が失敗する場合がある。
        long? failed = null;
        if (job is not null)
        {
            // detail：最新ジョブの詳細統計。ジョブ全体の状態と合わせて部分失敗を検出する。
            var detail = await agent.GetIngestionJobAsync(new GetIngestionJobRequest
            {
                KnowledgeBaseId = source.KnowledgeBaseId, DataSourceId = source.DataSourceId, IngestionJobId = job.IngestionJobId
            }, token);
            failed = detail.IngestionJob?.Statistics?.NumberOfDocumentsFailed;
        }
        return new(job?.IngestionJobId, job?.Status?.Value, job?.StartedAt, job?.UpdatedAt,
            dirty || job?.Status?.Value is "FAILED" or "STOPPED" || failed > 0, failed);
    }

    /// <summary>管理対象の保存先を確認して、画面に表示する最新同期状態を取得する。</summary>
    /// <param name="token">AWS・DB操作のキャンセル通知。</param>
    /// <returns>最新ジョブと原本の変更を反映した同期状態。</returns>
    public async Task<BedrockDocumentSync> GetSyncAsync(CancellationToken token = default)
    {
        using var agent = agentFactory();
        return await StatusAsync(agent, await GetSourceAsync(agent, token), token);
    }

    /// <summary>取り込み中の原本変更や重複した同期開始を拒否する。</summary>
    private async Task EnsureIdleAsync(IAmazonBedrockAgent agent, Source source, CancellationToken token)
    {
        if ((await StatusAsync(agent, source, token)).Running)
            throw new InvalidOperationException("検索への反映中です。完了後に資料を変更してください。");
    }

    /// <summary>文字コードを自動判別し、テキストをUTF-8に変換して原本を保存する。</summary>
    /// <param name="name">元のファイル名。</param>
    /// <param name="declaredLength">読み込み前に通知されたバイト数。</param>
    /// <param name="input">原本を読み取るストリーム。</param>
    /// <param name="token">読み取り・AWS・DB操作のキャンセル通知。</param>
    /// <returns>新しく保存した原本のS3キー。</returns>
    public Task<string> UploadAsync(string name, long declaredLength, Stream input, CancellationToken token = default) =>
        UploadAsync(name, declaredLength, input, "auto", token);

    /// <summary>選択した文字コードで内容を検証・変換し、重複しないキーでS3へ保存する。</summary>
    /// <param name="name">元のファイル名。</param>
    /// <param name="declaredLength">変換前のファイルのバイト数。</param>
    /// <param name="input">原本を読み取るストリーム。</param>
    /// <param name="textEncoding">自動判別または明示する文字コードの選択値。</param>
    /// <param name="token">読み取り・AWS・DB操作のキャンセル通知。</param>
    /// <returns>新しく保存した原本のS3キー。</returns>
    /// <remarks>この処理はS3への保存だけを行う。検索に反映するには別途同期を開始する。</remarks>
    public async Task<string> UploadAsync(string name, long declaredLength, Stream input, string textEncoding, CancellationToken token = default)
    {
        // prepared：AWSへ接続する前にサイズ・形式・文字コードを検証した保存用データ。
        var prepared = await BedrockTextEncoding.PrepareAsync(name, declaredLength, input, textEncoding, token);
        // data：検証済みのバイト列。テキストの場合はUTF-8への変換が完了している。
        using var data = new MemoryStream(prepared.Bytes);
        await gate.WaitAsync(token);
        try
        {
            using var agent = agentFactory();
            var source = await GetSourceAsync(agent, token);
            await EnsureIdleAsync(agent, source, token);
            // key：UUIDごとのフォルダーに分け、同名ファイルでも既存原本へ上書きしない。
            var key = source.Prefix + Guid.NewGuid().ToString("N") + "/" + name;
            // S3操作より前に保守的に記録し、通信切断後も同期待ちを失わない。
            await changes.MarkChangedAsync(source.Id, token);
            using var s3 = s3Factory();
            // IfNoneMatch：万一キーが既存原本と重なった場合も、上書きせず失敗させる。
            await s3.PutObjectAsync(new PutObjectRequest
            {
                BucketName = source.Bucket, Key = key, InputStream = data, AutoCloseStream = false,
                ContentType = BedrockDocumentPolicy.ContentType(name), IfNoneMatch = "*"
            }, token);
            return key;
        }
        finally { gate.Release(); }
    }

    /// <summary>一覧で確認した原本とETagが一致する場合だけS3から削除する。</summary>
    /// <param name="key">削除する原本のS3キー。</param>
    /// <param name="etag">一覧取得時のETag。</param>
    /// <param name="token">AWS・DB操作のキャンセル通知。</param>
    /// <remarks>検索索引への削除反映には別途同期が必要。保存済み会話の回答・抜粋は変更しない。</remarks>
    public async Task DeleteAsync(string key, string etag, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(etag)) throw new ArgumentException("資料の更新情報を確認できません。一覧を更新してください。");
        await gate.WaitAsync(token);
        try
        {
            using var agent = agentFactory();
            var source = await GetSourceAsync(agent, token);
            ValidateKey(source, key);
            await EnsureIdleAsync(agent, source, token);
            await changes.MarkChangedAsync(source.Id, token);
            using var s3 = s3Factory();
            // 表示後に変更された原本を削除しない。バージョンの永久削除は要求しない。
            await s3.DeleteObjectAsync(new DeleteObjectRequest
            {
                BucketName = source.Bucket, Key = key, IfMatch = etag
            }, token);
        }
        finally { gate.Release(); }
    }

    /// <summary>S3原本の変更を検索に反映する取り込みジョブを開始する。</summary>
    /// <param name="token">AWS・DB操作のキャンセル通知。</param>
    /// <returns>開始したAWS取り込みジョブのID。</returns>
    /// <remarks>ジョブ開始の受付までを待つ。完了は同期状態を再取得して確認する。</remarks>
    public async Task<string> StartSyncAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            using var agent = agentFactory();
            var source = await GetSourceAsync(agent, token);
            await EnsureIdleAsync(agent, source, token);
            // response：同期開始の受付結果。ClientTokenはこの開始要求を識別する一意な値。
            var response = await agent.StartIngestionJobAsync(new StartIngestionJobRequest
            {
                KnowledgeBaseId = source.KnowledgeBaseId, DataSourceId = source.DataSourceId,
                ClientToken = Guid.NewGuid().ToString(), Description = "OMMS reference documents sync"
            }, token);
            return response.IngestionJob.IngestionJobId;
        }
        finally { gate.Release(); }
    }

    /// <summary>指定ETagと一致する原本をS3から読み取り、閲覧・ダウンロード用に返す。</summary>
    /// <param name="key">読み取る原本のS3キー。</param>
    /// <param name="etag">一覧取得時のETag。</param>
    /// <param name="token">AWS・ストリーム読み取りのキャンセル通知。</param>
    /// <returns>原本のバイト列・ファイル名・サーバー側で選択した応答形式。</returns>
    public async Task<BedrockDocumentContent> ReadAsync(string key, string etag, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(etag)) throw new ArgumentException("資料の更新情報が必要です。一覧を更新してください。");
        using var agent = agentFactory();
        var source = await GetSourceAsync(agent, token);
        ValidateKey(source, key);
        using var s3 = s3Factory();
        // response：一覧表示時と同じETagの原本だけを取得し、別の内容へのすり替わりを検出する。
        using var response = await s3.GetObjectAsync(new GetObjectRequest
        {
            BucketName = source.Bucket, Key = key, EtagToMatch = etag
        }, token);
        // data：読み取り上限内で受信した原本。サイズ申告だけを信用せず実際の受信量を制限する。
        using var data = new MemoryStream();
        await BedrockDocumentPolicy.CopyBoundedAsync(response.ResponseStream, data, BedrockDocumentPolicy.MaxReadBytes, token);
        // name：保存先キー末尾のファイル名。MIMEタイプと表示可否はこの拡張子から決める。
        var name = key.Split('/').Last();
        return new(data.ToArray(), name, BedrockDocumentPolicy.ContentType(name), BedrockDocumentPolicy.Inline(name));
    }

    /// <summary>AWSの内部例外をそのまま表示せず、画面向けの対処案内へ変換する。</summary>
    /// <param name="ex">資料管理中に発生した例外。</param>
    /// <returns>入力不備・更新競合・権限不足などに応じた案内文。</returns>
    public static string SafeError(Exception ex) => ex switch
    {
        ArgumentException => ex.Message,
        InvalidOperationException => ex.Message,
        AmazonS3Exception { StatusCode: HttpStatusCode.PreconditionFailed } => "資料が変更されています。一覧を更新してから操作してください。",
        AmazonS3Exception { StatusCode: HttpStatusCode.NotFound } => "資料は見つかりません。一覧を更新してください。",
        AmazonServiceException { StatusCode: HttpStatusCode.Forbidden } => "資料管理のAWS権限が不足しています。管理者に設定の確認を依頼してください。",
        AmazonServiceException { ErrorCode: "ConflictException" } => "同期がすでに進行中です。状態を更新してください。",
        _ => "資料の処理を完了できませんでした。一覧と同期状態を更新し、接続状況を確認してください。"
    };

    /// <summary>サービス終了時に、操作の直列化に使ったセマフォを破棄する。</summary>
    public void Dispose() => gate.Dispose();
}
