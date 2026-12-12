using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace OMMS.Services;

/// <summary>Google File Searchのストア・文書・根拠付き回答を操作する。</summary>
/// <param name="httpClient">Google APIとの通信用クライアント。</param>
/// <param name="configuration">APIキー・回答モデル・ストア表示名の設定。</param>
public sealed class GeminiRagService(HttpClient httpClient, IConfiguration configuration)
{
    /// <summary>ストア管理・文書検索・操作状態取得に使うAPIの基底URL。</summary>
    private const string ApiBase = "https://generativelanguage.googleapis.com/v1beta";
    /// <summary>ファイル登録を開始するアップロードAPIの基底URL。</summary>
    private const string UploadBase = "https://generativelanguage.googleapis.com/upload/v1beta";
    /// <summary>設定から取得したGemini APIの認証キー。</summary>
    private readonly string _apiKey = configuration["Gemini:ApiKey"] ?? string.Empty;
    /// <summary>回答や解析に使用するGeminiモデル名。</summary>
    private readonly string _model = configuration["GeminiRag:Model"] ?? "gemini-3.6-flash";
    /// <summary>取得・作成するRAGストアを照合する表示名。</summary>
    private readonly string _storeDisplayName = configuration["GeminiRag:StoreDisplayName"] ?? "omms-rag-poc";

    /// <summary>RAG登録に対応する拡張子とMIMEタイプの対応表。大文字・小文字を区別しない。</summary>
    private static readonly IReadOnlyDictionary<string, string> SupportedContentTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "application/pdf",
            [".txt"] = "text/plain",
            [".md"] = "text/markdown",
            [".csv"] = "text/csv",
            [".doc"] = "application/msword",
            [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            [".xls"] = "application/vnd.ms-excel",
            [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            [".ppt"] = "application/vnd.ms-powerpoint",
            [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation"
        };

    /// <summary>添付または登録ファイルの最大サイズ。10MBをバイト数で保持する。</summary>
    public const long MaxFileSize = 10 * 1024 * 1024;

    /// <summary>一覧応答から設定済みの表示名と一致するストアを探す。</summary>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>最初に一致したストア。キー未設定・HTTP失敗・対象不在ではnull。</returns>
    /// <remarks>一覧の次ページは取得しない。通信・JSON例外は呼び出し元に伝播する。</remarks>
    public async Task<GeminiRagStore?> GetStoreAsync(CancellationToken cancellationToken = default)
    {
        // APIキー未設定なら外部へ問い合わせずnullを返す。
        if (!HasApiKey(out _)) return null;
        // request：APIへ送信する要求と、その設定を保持するリクエスト。
        using var request = CreateRequest(HttpMethod.Get, $"{ApiBase}/fileSearchStores");
        // response：API呼び出しの結果として受け取った応答。
        using var response = await httpClient.SendAsync(request, cancellationToken);
        // ストア一覧を取得できない場合は対象不明として扱う。
        if (!response.IsSuccessStatusCode) return null;
        // json：API応答を解析したJSONドキュメント。使用後に破棄する。
        using var json = await ParseAsync(response, cancellationToken);
        // 一覧プロパティがなければ、ストアを取得できない。
        // stores：ストア一覧応答のストア配列。
        if (!json.RootElement.TryGetProperty("fileSearchStores", out var stores)) return null;
        // store：ストア一覧から取り出して表示名を照合する1件のJSON要素。
        foreach (var store in stores.EnumerateArray())
        {
            // 設定した表示名に一致する最初のストアを採用する。
            if (ReadString(store, "displayName") == _storeDisplayName)
                return ParseStore(store);
        }
        return null;
    }

    /// <summary>既存ストアを取得し、見つからなければストアを新規作成する。</summary>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>取得・作成したストア、または失敗理由を含む結果のタスク。</returns>
    public async Task<GeminiRagStoreResult> EnsureStoreAsync(CancellationToken cancellationToken = default)
    {
        // APIキーがなければ、ストア作成を試みず案内を返す。
        // error：入力や設定の検証で得た失敗理由の案内文。
        if (!HasApiKey(out var error)) return GeminiRagStoreResult.Failure(error);
        try
        {
            // 対象の既存ストアを探し、取得できなければ新しいRAGストアを作成する。
            // 既存ストアが取得できた場合は再利用する。
            // existing：設定した表示名に一致して取得できた既存ストア。
            if (await GetStoreAsync(cancellationToken) is { } existing)
                return GeminiRagStoreResult.Success(existing);

            // request：APIへ送信する要求と、その設定を保持するリクエスト。
            using var request = CreateRequest(HttpMethod.Post, $"{ApiBase}/fileSearchStores");
            request.Content = JsonContent.Create(new
            {
                displayName = _storeDisplayName,
                embeddingModel = "models/gemini-embedding-2"
            });
            // response：API呼び出しの結果として受け取った応答。
            using var response = await httpClient.SendAsync(request, cancellationToken);
            // 作成が受理されなければ、HTTPステータスに応じた案内を返す。
            if (!response.IsSuccessStatusCode)
                return GeminiRagStoreResult.Failure(ApiError("RAGストアを作成", response.StatusCode));
            // json：API応答を解析したJSONドキュメント。使用後に破棄する。
            using var json = await ParseAsync(response, cancellationToken);
            return GeminiRagStoreResult.Success(ParseStore(json.RootElement));
        }
        // exception：API呼び出しや応答解析で発生した例外。種類やエラーコードで案内内容を判断する。
        // ストア取得・作成中の通信やJSON解析に失敗した場合は、接続失敗の結果を返す。
        catch (Exception exception) when (exception is HttpRequestException or JsonException)
        {
            return GeminiRagStoreResult.Failure("Google File Searchへ接続できませんでした。");
        }
    }

    /// <summary>形式とサイズを検証し、ストアへファイルを登録して索引作成を待つ。</summary>
    /// <param name="fileName">拡張子を含む元のファイル名。</param>
    /// <param name="contentType">拡張子に対応するMIMEタイプ。</param>
    /// <param name="data">登録するファイルのバイト列。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>登録の成否と案内文を含む結果のタスク。</returns>
    public async Task<GeminiRagActionResult> UploadAsync(
        string fileName, string contentType, byte[] data, CancellationToken cancellationToken = default)
    {
        // APIキーがなければ、ファイルを送信しない。
        // error：入力や設定の検証で得た失敗理由の案内文。
        if (!HasApiKey(out var error)) return GeminiRagActionResult.Failure(error);
        // 拡張子が未対応、またはMIMEタイプが一致しない場合は拒否する。
        // expectedContentType：拡張子の対応表から取得した、期待するMIMEタイプ。
        if (!TryResolveContentType(fileName, out var expectedContentType) ||
            !string.Equals(contentType, expectedContentType, StringComparison.OrdinalIgnoreCase))
            return GeminiRagActionResult.Failure("対応していないファイル形式です。");
        // 空ファイルや10MB超過のデータは送信しない。
        if (data.Length == 0 || data.LongLength > MaxFileSize)
            return GeminiRagActionResult.Failure("ファイルは1バイト以上10MB以内にしてください。");

        // storeResult：RAGストアの取得または新規作成の成否とストア情報。
        var storeResult = await EnsureStoreAsync(cancellationToken);
        // ストアを確保できなければアップロードを中止する。
        if (!storeResult.IsSuccess) return GeminiRagActionResult.Failure(storeResult.ErrorMessage!);

        try
        {
            // アップロード先を取得してファイル本体を送り、索引作成の完了を確認する。
            // safeName：元のパス部分を取り除いた登録用ファイル名。
            var safeName = Path.GetFileName(fileName);
            // startUrl：対象ストアへの再開可能アップロードを開始するURL。
            var startUrl = $"{UploadBase}/{storeResult.Store!.Name}:uploadToFileSearchStore";
            // start：再開可能アップロードを開始し、送信先URLを取得するリクエスト。
            using var start = CreateRequest(HttpMethod.Post, startUrl);
            start.Headers.Add("X-Goog-Upload-Protocol", "resumable");
            start.Headers.Add("X-Goog-Upload-Command", "start");
            start.Headers.Add("X-Goog-Upload-Header-Content-Length", data.Length.ToString());
            start.Headers.Add("X-Goog-Upload-Header-Content-Type", contentType);
            start.Content = JsonContent.Create(new { displayName = safeName });
            // startResponse：アップロード開始要求へのHTTP応答。送信先URLをヘッダーに含む。
            using var startResponse = await httpClient.SendAsync(start, cancellationToken);
            // 開始処理の成功とアップロード先URLの両方が必要。
            // values：開始応答のヘッダーから取得したアップロード先URLの候補。
            if (!startResponse.IsSuccessStatusCode ||
                !startResponse.Headers.TryGetValues("X-Goog-Upload-URL", out var values))
                return GeminiRagActionResult.Failure(ApiError("アップロードを開始", startResponse.StatusCode));

            // upload：取得した送信先へバイト列を送り、登録を確定するリクエスト。
            // 開始応答で指定されたURLへ、ファイルのバイト列を送って登録を確定する。
            using var upload = new HttpRequestMessage(HttpMethod.Post, values.Single());
            upload.Headers.Add("X-Goog-Upload-Offset", "0");
            upload.Headers.Add("X-Goog-Upload-Command", "upload, finalize");
            upload.Content = new ByteArrayContent(data);
            upload.Content.Headers.ContentType = new(contentType);
            // uploadResponse：ファイル本体の送信・確定要求へのHTTP応答。
            using var uploadResponse = await httpClient.SendAsync(upload, cancellationToken);
            // 本体の送信に失敗した場合は、完了待ちへ進まない。
            if (!uploadResponse.IsSuccessStatusCode)
                return GeminiRagActionResult.Failure(ApiError("ファイルを登録", uploadResponse.StatusCode));

            // json：API応答を解析したJSONドキュメント。使用後に破棄する。
            using var json = await ParseAsync(uploadResponse, cancellationToken);
            // 索引作成の非同期操作が完了してから登録成功を返す。
            await WaitForOperationAsync(json.RootElement, cancellationToken);
            return GeminiRagActionResult.Success("ファイルをRAGストアへ登録しました。");
        }
        // exception：API呼び出しや応答解析で発生した例外。種類やエラーコードで案内内容を判断する。
        // 登録中の通信・JSON解析・索引作成などに失敗した場合は、登録失敗の結果を返す。
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException)
        {
            return GeminiRagActionResult.Failure("ファイルの登録処理に失敗しました。");
        }
    }

    /// <summary>対象ストアの文書一覧応答を画面用の一覧に変換する。</summary>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>文書一覧。キー未設定・ストア不在・取得失敗の場合は空の一覧。</returns>
    /// <remarks>一覧の次ページは取得しない。</remarks>
    public async Task<IReadOnlyList<GeminiRagDocument>> ListDocumentsAsync(
        CancellationToken cancellationToken = default)
    {
        // APIキー未設定なら空の文書一覧を返す。
        if (!HasApiKey(out _)) return [];
        try
        {
            // 対象ストアの文書一覧を取得し、画面で使う文書情報へ変換する。
            // store：対象のRAGストア情報、またはストア一覧から調べている1件。
            var store = await GetStoreAsync(cancellationToken);
            // 対象ストアがなければ空の文書一覧を返す。
            if (store is null) return [];
            // request：APIへ送信する要求と、その設定を保持するリクエスト。
            using var request = CreateRequest(HttpMethod.Get, $"{ApiBase}/{store.Name}/documents");
            // response：API呼び出しの結果として受け取った応答。
            using var response = await httpClient.SendAsync(request, cancellationToken);
            // 文書一覧取得に失敗した場合は空の一覧にする。
            if (!response.IsSuccessStatusCode) return [];
            // json：API応答を解析したJSONドキュメント。使用後に破棄する。
            using var json = await ParseAsync(response, cancellationToken);
            // 文書配列がなければ空の一覧として扱う。
            // documents：ストアの文書一覧応答に含まれるJSON配列。
            if (!json.RootElement.TryGetProperty("documents", out var documents)) return [];
            return documents.EnumerateArray().Select(document => new GeminiRagDocument(
                ReadString(document, "name") ?? "",
                ReadString(document, "displayName") ?? ReadString(document, "name") ?? "",
                ReadString(document, "state") ?? "")).ToArray();
        }
        // exception：API呼び出しや応答解析で発生した例外。種類やエラーコードで案内内容を判断する。
        // 文書一覧の通信やJSON解析に失敗した場合は、画面用に空の一覧を返す。
        catch (Exception exception) when (exception is HttpRequestException or JsonException)
        {
            return [];
        }
    }

    /// <summary>対象ストアを検索するツール付きで質問を送り、回答と引用を取得する。</summary>
    /// <param name="question">登録文書に対する質問。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>回答と引用、または失敗理由を含む結果のタスク。</returns>
    public async Task<GeminiRagQueryResult> AskAsync(
        string question, CancellationToken cancellationToken = default)
    {
        // APIキーがなければ、文書検索を行わない。
        // error：入力や設定の検証で得た失敗理由の案内文。
        if (!HasApiKey(out var error)) return GeminiRagQueryResult.Failure(error);
        // 空入力と文字数超過は検索APIを呼ぶ前に拒否する。
        // validationError：共通の質問検証で見つかった入力不備の案内文。
        if (ChatInputPolicy.Validate(question) is { } validationError)
            return GeminiRagQueryResult.Failure(validationError);
        try
        {
            // 対象ストアを検索する要求を送り、回答本文と参照文書を解析する。
            // store：対象のRAGストア情報、またはストア一覧から調べている1件。
            var store = await GetStoreAsync(cancellationToken);
            // 検索先ストアがなければ文書登録を促す。
            if (store is null) return GeminiRagQueryResult.Failure("先にファイルを登録してください。");
            // request：APIへ送信する要求と、その設定を保持するリクエスト。
            using var request = CreateRequest(HttpMethod.Post, $"{ApiBase}/interactions");
            request.Content = JsonContent.Create(new
            {
                model = _model,
                input = question.Trim(),
                tools = new[] { new { type = "file_search", file_search_store_names = new[] { store.Name } } }
            });
            // response：API呼び出しの結果として受け取った応答。
            using var response = await httpClient.SendAsync(request, cancellationToken);
            // 検索要求が失敗した場合は、回答の解析へ進まない。
            if (!response.IsSuccessStatusCode)
                return GeminiRagQueryResult.Failure(ApiError("RAG検索", response.StatusCode));
            // json：API応答を解析したJSONドキュメント。使用後に破棄する。
            using var json = await ParseAsync(response, cancellationToken);
            // 応答から回答と引用を抽出し、検索結果として返す。
            return ParseQueryResult(json.RootElement);
        }
        // exception：API呼び出しや応答解析で発生した例外。種類やエラーコードで案内内容を判断する。
        // 検索中の通信やJSON解析に失敗した場合は、応答の読取失敗を案内する。
        catch (Exception exception) when (exception is HttpRequestException or JsonException)
        {
            return GeminiRagQueryResult.Failure("RAG検索の応答を読み取れませんでした。");
        }
    }

    /// <summary>対象ストアと配下の文書・索引をGoogle側から削除する。</summary>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>削除結果。不在の場合も削除対象なしの成功として返す。</returns>
    public async Task<GeminiRagActionResult> DeleteStoreAsync(CancellationToken cancellationToken = default)
    {
        // APIキーがなければ、削除要求を送らない。
        // error：入力や設定の検証で得た失敗理由の案内文。
        if (!HasApiKey(out var error)) return GeminiRagActionResult.Failure(error);
        try
        {
            // 対象ストアを取得し、登録文書と索引を含めて削除する要求を送る。
            // store：対象のRAGストア情報、またはストア一覧から調べている1件。
            var store = await GetStoreAsync(cancellationToken);
            // 対象が既にない場合は、削除対象なしとして正常終了する。
            if (store is null) return GeminiRagActionResult.Success("削除対象のRAGストアはありません。");
            // request：APIへ送信する要求と、その設定を保持するリクエスト。
            using var request = CreateRequest(HttpMethod.Delete, $"{ApiBase}/{store.Name}?force=true");
            // response：API呼び出しの結果として受け取った応答。
            using var response = await httpClient.SendAsync(request, cancellationToken);
            // 削除要求のHTTP成否によって案内文を切り替える。
            return response.IsSuccessStatusCode
                ? GeminiRagActionResult.Success("Google側のRAGストアを削除しました。")
                : GeminiRagActionResult.Failure(ApiError("RAGストアを削除", response.StatusCode));
        }
        // exception：API呼び出しや応答解析で発生した例外。種類やエラーコードで案内内容を判断する。
        // ストア取得・削除中の通信やJSON解析に失敗した場合は、削除失敗の結果を返す。
        catch (Exception exception) when (exception is HttpRequestException or JsonException)
        {
            return GeminiRagActionResult.Failure("Google側のRAGストアを削除できませんでした。");
        }
    }

    /// <summary>Google API用の認証ヘッダー付きHTTPリクエストを作成する。</summary>
    /// <param name="method">GET・POST・DELETEなどのHTTPメソッド。</param>
    /// <param name="url">リクエスト先URL。</param>
    /// <returns>呼び出し元で破棄するHTTPリクエスト。</returns>
    private HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        // request：APIへ送信する要求と、その設定を保持するリクエスト。
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("x-goog-api-key", _apiKey);
        return request;
    }

    /// <summary>Gemini APIキーの設定有無を確認する。</summary>
    /// <param name="error">未設定時に利用する案内文。設定済みでも同じ文言を代入する。</param>
    /// <returns>空白でないAPIキーが設定されていればtrue。</returns>
    private bool HasApiKey(out string error)
    {
        error = "Gemini APIキーが設定されていません。";
        return !string.IsNullOrWhiteSpace(_apiKey);
    }

    /// <summary>拡張子からRAGで対応するMIMEタイプを検索する。</summary>
    /// <param name="fileName">拡張子を含むファイル名。</param>
    /// <param name="contentType">見つかったMIMEタイプ。未対応時は取得できない。</param>
    /// <returns>対応する拡張子が見つかればtrue。</returns>
    public static bool TryResolveContentType(string fileName, out string contentType) =>
        SupportedContentTypes.TryGetValue(Path.GetExtension(fileName), out contentType!);

    /// <summary>アップロード応答が示す索引作成操作を最大30回確認する。</summary>
    /// <param name="root">アップロードAPI応答のルートJSON。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    /// <remarks>操作名がない場合や完了済みの場合は即時終了し、索引作成失敗・上限超過は例外にする。</remarks>
    private async Task WaitForOperationAsync(JsonElement root, CancellationToken cancellationToken)
    {
        // 操作名がない応答ではポーリングしない。
        // nameElement：索引作成の非同期操作名を格納したJSON値。
        if (!root.TryGetProperty("name", out var nameElement)) return;
        // name：APIが返した索引作成の操作名。状態確認のURLに使用する。
        var name = nameElement.GetString();
        // 有効なoperations/の名前だけを状態確認の対象にする。
        if (string.IsNullOrWhiteSpace(name) || !name.StartsWith("operations/", StringComparison.Ordinal)) return;
        // 開始応答の時点で完了していれば待機しない。
        // done：索引作成操作が完了したかを示すJSON値。
        if (root.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True) return;
        // attempt：索引作成の状態確認回数を数える値。0から始まり最大30回確認する。
        for (var attempt = 0; attempt < 30; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            // request：APIへ送信する要求と、その設定を保持するリクエスト。
            using var request = CreateRequest(HttpMethod.Get, $"{ApiBase}/{name}");
            // response：API呼び出しの結果として受け取った応答。
            using var response = await httpClient.SendAsync(request, cancellationToken);
            // 操作状態の取得に失敗した回は、次の確認へ進む。
            if (!response.IsSuccessStatusCode) continue;
            // json：API応答を解析したJSONドキュメント。使用後に破棄する。
            using var json = await ParseAsync(response, cancellationToken);
            // 索引作成が失敗した場合は、呼び出し元へ例外で通知する。
            if (json.RootElement.TryGetProperty("error", out _))
                throw new InvalidOperationException("索引作成に失敗しました。");
            // 索引作成が完了した時点で待機を終了する。
            if (json.RootElement.TryGetProperty("done", out done) && done.ValueKind == JsonValueKind.True) return;
        }
        throw new InvalidOperationException("索引作成がタイムアウトしました。");
    }

    /// <summary>回答テキストを重複除去して結合し、文書引用を抽出する。</summary>
    /// <param name="root">Interactions APIの応答JSON。</param>
    /// <returns>本文と引用を持つ成功結果。本文が空なら失敗結果。</returns>
    private static GeminiRagQueryResult ParseQueryResult(JsonElement root)
    {
        // texts：応答の各出力位置から集めた回答テキスト。
        var texts = new List<string>();
        // citations：回答の参照文書一覧。サービス側では重複を除去して収集する。
        var citations = new HashSet<GeminiRagCitation>();
        // トップレベルの回答が文字列の場合だけ取り込む。
        // outputText：トップレベルの回答本文を格納したJSON値。
        if (root.TryGetProperty("output_text", out var outputText) && outputText.ValueKind == JsonValueKind.String)
            texts.Add(outputText.GetString()!);
        // ステップ別の出力があれば本文と引用を追加で収集する。
        // steps：応答に含まれる実行ステップのJSON配列。
        if (root.TryGetProperty("steps", out var steps))
        {
            // step：応答の実行ステップ配列から取り出した1件。
            foreach (var step in steps.EnumerateArray())
            {
                // 内容を持たないステップは読み飛ばす。
                // content：回答候補やステップ内の本文・パートを含むJSON要素。
                if (!step.TryGetProperty("content", out var content)) continue;
                // block：ステップ内の本文・注釈を持つコンテンツブロック。
                foreach (var block in content.EnumerateArray())
                {
                    // テキストブロックの文字列だけを回答候補に加える。
                    // text：回答パートの本文を格納したJSON値。
                    if (block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                        texts.Add(text.GetString()!);
                    // 注釈がないブロックでは引用抽出を省略する。
                    // annotations：コンテンツブロックに付いた注釈のJSON配列。
                    if (!block.TryGetProperty("annotations", out var annotations)) continue;
                    // annotation：コンテンツブロックに付いた注釈1件。文書引用かを調べる。
                    foreach (var annotation in annotations.EnumerateArray())
                    {
                        // 文書引用以外の注釈は参照元に含めない。
                        if (ReadString(annotation, "type") != "file_citation") continue;
                        // page：引用のページ番号を格納したJSON値。 number：引用ページ番号を整数として読み取った値。
                        citations.Add(new GeminiRagCitation(
                            ReadString(annotation, "file_name") ?? "参照文書",
                            // ページ番号が整数で取れた場合だけ採用する。
                            annotation.TryGetProperty("page_number", out var page) && page.TryGetInt32(out var number)
                                ? number : null));
                    }
                }
            }
        }
        // answer：画面表示または結果返却に使う回答本文。未取得時は空またはnull。
        var answer = string.Join(Environment.NewLine, texts.Where(text => !string.IsNullOrWhiteSpace(text)).Distinct());
        // 結合後の本文が空なら、回答取得失敗として返す。
        return string.IsNullOrWhiteSpace(answer)
            ? GeminiRagQueryResult.Failure("Geminiから回答を取得できませんでした。")
            : GeminiRagQueryResult.Success(answer, [.. citations]);
    }

    /// <summary>JSONからストア名と表示名を読み取る。</summary>
    /// <param name="root">ストアを表すJSONオブジェクト。</param>
    /// <returns>ストア情報。必須のnameがなければJsonExceptionを送出する。</returns>
    private static GeminiRagStore ParseStore(JsonElement root) => new(
        ReadString(root, "name") ?? throw new JsonException("Store name is missing."),
        ReadString(root, "displayName") ?? "");
    /// <summary>指定プロパティが文字列の場合だけ値を取り出す。</summary>
    /// <param name="element">プロパティを調べるJSON要素。</param>
    /// <param name="name">取得するプロパティ名。</param>
    /// <returns>文字列の値。プロパティ不在や文字列以外の場合はnull。</returns>
    private static string? ReadString(JsonElement element, string name) =>
        // プロパティが存在し文字列の場合だけ値を返す。
        // value：指定プロパティから取得したJSON値。文字列かどうかを確認して使う。
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    /// <summary>HTTP応答のストリームをJSONとして読み取る。</summary>
    /// <param name="response">JSON本文を持つHTTP応答。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>呼び出し元で破棄するJSONドキュメントのタスク。</returns>
    private static async Task<JsonDocument> ParseAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
    /// <summary>操作名とHTTPステータスから失敗案内を作成する。</summary>
    /// <param name="action">失敗した操作の説明。</param>
    /// <param name="status">HTTPステータス。</param>
    /// <returns>利用上限・混雑、または一般的な失敗の案内文。</returns>
    // 利用上限・混雑を区別し、それ以外は一般的な案内にする。
    private static string ApiError(string action, HttpStatusCode status) => status switch
    {
        HttpStatusCode.TooManyRequests =>
            $"{action}できませんでした。無料枠の利用上限に達した可能性があります（HTTP 429）。",
        HttpStatusCode.ServiceUnavailable =>
            $"{action}できませんでした。Google側が一時的に混雑しています（HTTP 503）。少し待って再実行してください。",
        _ => $"{action}できませんでした（HTTP {(int)status}）。APIキーと利用条件を確認してください。"
    };
}

/// <summary>RAGストアのAPI上の名前と表示名を保持する。</summary>
/// <param name="Name">APIで使用するストア名。</param>
/// <param name="DisplayName">画面向け表示名。</param>
public sealed record GeminiRagStore(string Name, string DisplayName);
/// <summary>ストア内の文書名と処理状態を保持する。</summary>
/// <param name="Name">APIで使用する文書名。</param>
/// <param name="DisplayName">画面向けの文書名。</param>
/// <param name="State">APIが返した文書の処理状態。</param>
public sealed record GeminiRagDocument(string Name, string DisplayName, string State);
/// <summary>引用文書名と任意のページ番号を保持する。</summary>
/// <param name="FileName">引用文書名。</param>
/// <param name="PageNumber">引用ページ。取得できなければnull。</param>
public sealed record GeminiRagCitation(string FileName, int? PageNumber);
/// <summary>ストア取得・作成の成否を保持する。</summary>
/// <param name="IsSuccess">処理に成功したか。</param>
/// <param name="Store">成功時のストア情報。</param>
/// <param name="ErrorMessage">失敗時の案内文。</param>
public sealed record GeminiRagStoreResult(bool IsSuccess, GeminiRagStore? Store, string? ErrorMessage)
{
    /// <summary>成功時のデータを持つ結果を作成する。</summary>
    /// <param name="store">取得・作成したストア。</param>
    /// <returns>成功を表す結果。</returns>
    public static GeminiRagStoreResult Success(GeminiRagStore store) => new(true, store, null);
    /// <summary>成功時のデータを持たない失敗結果を作成する。</summary>
    /// <param name="error">失敗理由の案内文。</param>
    /// <returns>失敗を表す結果。</returns>
    public static GeminiRagStoreResult Failure(string error) => new(false, null, error);
}
/// <summary>登録・削除操作の成否と案内文を保持する。</summary>
/// <param name="IsSuccess">処理に成功したか。</param>
/// <param name="Message">成功時の案内文。</param>
/// <param name="ErrorMessage">失敗時の案内文。</param>
public sealed record GeminiRagActionResult(bool IsSuccess, string? Message, string? ErrorMessage)
{
    /// <summary>成功時のデータを持つ結果を作成する。</summary>
    /// <param name="message">操作完了の案内文。</param>
    /// <returns>成功を表す結果。</returns>
    public static GeminiRagActionResult Success(string message) => new(true, message, null);
    /// <summary>成功時のデータを持たない失敗結果を作成する。</summary>
    /// <param name="error">失敗理由の案内文。</param>
    /// <returns>失敗を表す結果。</returns>
    public static GeminiRagActionResult Failure(string error) => new(false, null, error);
}
/// <summary>検索回答と文書引用、または失敗理由を保持する。</summary>
/// <param name="IsSuccess">処理に成功したか。</param>
/// <param name="Answer">成功時の回答。</param>
/// <param name="Citations">参照文書の一覧。</param>
/// <param name="ErrorMessage">失敗時の案内文。</param>
public sealed record GeminiRagQueryResult(bool IsSuccess, string? Answer, IReadOnlyList<GeminiRagCitation> Citations, string? ErrorMessage)
{
    /// <summary>成功時のデータを持つ結果を作成する。</summary>
    /// <param name="answer">生成された回答。</param>
    /// <param name="citations">回答の参照元一覧。</param>
    /// <returns>成功を表す結果。</returns>
    public static GeminiRagQueryResult Success(string answer, IReadOnlyList<GeminiRagCitation> citations) => new(true, answer, citations, null);
    /// <summary>成功時のデータを持たない失敗結果を作成する。</summary>
    /// <param name="error">失敗理由の案内文。</param>
    /// <returns>失敗を表す結果。</returns>
    public static GeminiRagQueryResult Failure(string error) => new(false, null, [], error);
}
