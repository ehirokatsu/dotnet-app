using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OMMS.Models;

namespace OMMS.Services;

/// <summary>Geminiへ会話履歴・添付を送り、一時的な障害を再試行する。</summary>
/// <param name="httpClient">Gemini APIとの通信用クライアント。</param>
/// <param name="configuration">APIキー・モデル名・再試行回数と待機時間の設定。</param>
public sealed class GeminiChatService(HttpClient httpClient, IConfiguration configuration)
{
    /// <summary>モデルへの生成リクエストを送るAPIの基底URL。</summary>
    private const string ApiBaseUrl = "https://generativelanguage.googleapis.com/v1beta/models";
    /// <summary>Geminiへ日本語で正確・簡潔に回答するよう伝えるシステム指示。</summary>
    private const string SystemPrompt =
        "あなたは企業内業務を支援するアシスタントです。日本語で正確かつ簡潔に回答してください。";

    /// <summary>設定から取得したGemini APIの認証キー。</summary>
    private readonly string _apiKey = configuration["Gemini:ApiKey"] ?? string.Empty;
    /// <summary>回答や解析に使用するGeminiモデル名。</summary>
    private readonly string _model = configuration["Gemini:Model"] ?? "gemini-3.6-flash";
    /// <summary>初回を含めたGemini APIの最大試行回数。</summary>
    private readonly int _maxAttempts = ReadIntSetting(
        configuration["Gemini:RetryMaxAttempts"], defaultValue: 3, minimum: 1, maximum: 5);
    /// <summary>Gemini APIの再試行待ち時間を計算する基準値。単位はミリ秒。</summary>
    private readonly int _baseRetryDelayMilliseconds = ReadIntSetting(
        configuration["Gemini:RetryBaseDelayMilliseconds"], defaultValue: 500, minimum: 0, maximum: 5_000);

    /// <summary>単発の質問を1件の会話履歴として送信する。</summary>
    /// <param name="userMessage">送信する質問。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>回答・利用量または失敗理由を持つ結果のタスク。</returns>
    public async Task<GeminiChatResult> SendAsync(
        string userMessage,
        CancellationToken cancellationToken = default)
        => await SendAsync([new GeminiChatTurn("user", userMessage)], cancellationToken);

    /// <summary>会話履歴と添付を検証して送信し、回答本文と利用量を取得する。</summary>
    /// <param name="turns">user/modelの発言を時系列に並べた履歴。末尾はuser。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>回答・モデル・利用量または失敗理由を持つ結果のタスク。</returns>
    /// <remarks>呼び出し元のキャンセルは再試行せず例外として伝播する。</remarks>
    public async Task<GeminiChatResult> SendAsync(
        IReadOnlyList<GeminiChatTurn> turns,
        CancellationToken cancellationToken = default)
    {
        // 履歴が空、または最後の発言が利用者でなければ送信しない。
        if (turns.Count == 0 || turns[^1].Role != "user")
            return GeminiChatResult.Failure("質問を入力してください。");

        // 最新の質問に共通の入力制限を適用する。
        // validationError：共通の質問検証で見つかった入力不備の案内文。
        if (ChatInputPolicy.Validate(turns[^1].Text) is { } validationError)
            return GeminiChatResult.Failure(validationError);

        // 不正な発言ロールや空の発言を含む履歴は拒否する。
        if (turns.Any(turn => turn.Role is not ("user" or "model") ||
                              string.IsNullOrWhiteSpace(turn.Text)))
            return GeminiChatResult.Failure("会話履歴の形式が正しくありません。");

        // attachment：発言に付属するファイル情報とバイト列。
        foreach (var attachment in turns.Select(turn => turn.Attachment).OfType<GeminiAttachment>())
        {
            // 履歴内の添付も含め、形式とサイズを送信前に検証する。
            // error：入力や設定の検証で得た失敗理由の案内文。
            if (GeminiAttachmentPolicy.Validate(attachment.FileName, attachment.Data.LongLength) is { } error)
                return GeminiChatResult.Failure(error);
        }

        // APIキーが未設定の場合はHTTP通信を行わない。
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            return GeminiChatResult.Failure(
                "Gemini APIキーが設定されていません。開発環境のシークレットに Gemini:ApiKey を設定してください。");
        }

        // requestBody：システム指示と送信内容をまとめたAPIリクエスト本文。
        var requestBody = new
        {
            systemInstruction = new { parts = new[] { new { text = SystemPrompt } } },
            contents = turns.Select(turn => new
            {
                role = turn.Role,
                parts = BuildParts(turn)
            }).ToArray()
        };

        // attempt：現在の試行番号。再試行回数の上限判定に使う。
        for (var attempt = 1; attempt <= _maxAttempts; attempt++)
        {
            // request：APIへ送信する要求と、その設定を保持するリクエスト。
            using var request = CreateRequest(requestBody);

            try
            {
                // 今回の要求を送信し、再試行の要否を判断してから回答本文と利用量を解析する。
                // response：API呼び出しの結果として受け取った応答。
                using var response = await httpClient.SendAsync(request, cancellationToken);
                // 一時的な障害で試行回数が残っている場合だけ待機して再送する。
                if (IsTransient(response.StatusCode) && attempt < _maxAttempts)
                {
                    await DelayBeforeRetryAsync(attempt, cancellationToken);
                    continue;
                }

                // 再試行できないHTTPエラーを案内文として返す。
                if (!response.IsSuccessStatusCode)
                    return GeminiChatResult.Failure(GetHttpErrorMessage(response.StatusCode));

                // document：API応答を解析したJSONドキュメント。使用後に破棄する。
                // 成功応答をJSONへ変換し、回答候補と利用量の取得に進む。
                using var document = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(cancellationToken),
                    cancellationToken: cancellationToken);
                // root：API応答JSONのルート要素。
                var root = document.RootElement;
                // answer：画面表示または結果返却に使う回答本文。未取得時は空またはnull。
                var answer = "";

                // 回答候補とpartsの型・存在を確認してから本文を読む。
                // candidates：Gemini応答に含まれる回答候補のJSON配列。 content：最初の回答候補に含まれるcontentオブジェクト。 parts：Geminiの回答候補に含まれるパートのJSON配列。
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("candidates", out var candidates) &&
                    candidates.ValueKind == JsonValueKind.Array &&
                    candidates.GetArrayLength() > 0 &&
                    candidates[0].ValueKind == JsonValueKind.Object &&
                    candidates[0].TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.Object &&
                    content.TryGetProperty("parts", out var parts) &&
                    parts.ValueKind == JsonValueKind.Array)
                {
                    // 内部思考パートを除外し、表示用のテキストだけを結合する。
                    // thought：応答パートが内部思考に属するかを示すJSON値。 text：回答パートの本文を格納したJSON値。
                    answer = string.Join(Environment.NewLine,
                        parts.EnumerateArray()
                            .Where(part => part.ValueKind == JsonValueKind.Object &&
                                           (!part.TryGetProperty("thought", out var thought) ||
                                            thought.ValueKind != JsonValueKind.True) &&
                                           part.TryGetProperty("text", out var text) &&
                                           text.ValueKind == JsonValueKind.String)
                            .Select(part => part.GetProperty("text").GetString())
                            .Where(text => !string.IsNullOrWhiteSpace(text)));
                }

                // 表示可能な回答がなければ失敗として扱う。
                if (string.IsNullOrWhiteSpace(answer))
                    return GeminiChatResult.Failure("Geminiから回答本文を取得できませんでした。");

                // inputTokens：取得できた場合の入力トークン数。未取得時はnull。
                int? inputTokens = null;
                // outputTokens：取得できた場合の出力トークン数。未取得時はnull。
                int? outputTokens = null;
                // 利用量メタデータがある場合だけトークン数を読む。
                // usage：入出力トークン数を含む利用量メタデータ。
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("usageMetadata", out var usage) &&
                    usage.ValueKind == JsonValueKind.Object)
                {
                    // 入力トークン数が整数で取得できた場合だけ結果に含める。
                    // input：入力トークン数を格納したJSON値。 count：JSONのトークン数を整数として読み取った値。
                    if (usage.TryGetProperty("promptTokenCount", out var input) &&
                        input.ValueKind == JsonValueKind.Number && input.TryGetInt32(out var count))
                        inputTokens = count;
                    // 出力トークン数が整数で取得できた場合だけ結果に含める。
                    // output：出力トークン数を格納したJSON値。
                    if (usage.TryGetProperty("candidatesTokenCount", out var output) &&
                        output.ValueKind == JsonValueKind.Number && output.TryGetInt32(out count))
                        outputTokens = count;
                }

                // 表示用の回答と利用量を、成功結果へまとめる。
                return new GeminiChatResult(true, answer, null, _model, inputTokens, outputTokens);
            }
            // 通信に失敗しても試行回数が残っている場合は、待機して次の試行へ進む。
            catch (HttpRequestException) when (attempt < _maxAttempts)
            {
                await DelayBeforeRetryAsync(attempt, cancellationToken);
            }
            // 呼び出し元のキャンセルではない中断で試行回数が残っている場合は、待機して再試行する。
            catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested && attempt < _maxAttempts)
            {
                await DelayBeforeRetryAsync(attempt, cancellationToken);
            }
            // 再試行を使い切って通信に失敗した場合は、ネットワーク確認の案内を返す。
            catch (HttpRequestException)
            {
                return GeminiChatResult.Failure(
                    "Gemini APIへ接続できませんでした。自動再試行でも復旧しないため、ネットワーク接続を確認してください。");
            }
            // 呼び出し元のキャンセル以外で再試行もできない中断は、タイムアウトとして案内する。
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return GeminiChatResult.Failure(
                    "Gemini APIの応答がタイムアウトしました。自動再試行でも復旧しないため、少し待ってから再実行してください。");
            }
            // 応答のJSON解析に失敗した場合は、再試行せず読取失敗の結果を返す。
            catch (JsonException)
            {
                return GeminiChatResult.Failure("Gemini APIの応答を読み取れませんでした。");
            }
        }

        return GeminiChatResult.Failure("Gemini APIの呼び出しに失敗しました。");
    }

    /// <summary>認証ヘッダーとJSON本文を持つ生成リクエストを作成する。</summary>
    /// <param name="requestBody">会話履歴とシステム指示を含む送信データ。</param>
    /// <returns>呼び出し元で破棄するHTTPリクエスト。</returns>
    private HttpRequestMessage CreateRequest(object requestBody)
    {
        // request：APIへ送信する要求と、その設定を保持するリクエスト。
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{ApiBaseUrl}/{Uri.EscapeDataString(_model)}:generateContent");
        request.Headers.Add("x-goog-api-key", _apiKey);
        request.Content = JsonContent.Create(requestBody);
        return request;
    }

    /// <summary>指数的に増える待機時間にランダムなゆらぎを加えて再試行を待つ。</summary>
    /// <param name="failedAttempt">失敗した試行の番号。1から始まる。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    private async Task DelayBeforeRetryAsync(int failedAttempt, CancellationToken cancellationToken)
    {
        // 待機時間ゼロの設定では遅延させず再試行する。
        if (_baseRetryDelayMilliseconds == 0) return;

        // exponentialDelay：失敗した試行番号に応じて指数的に増やした待機時間。単位はミリ秒。
        var exponentialDelay = _baseRetryDelayMilliseconds * (1 << (failedAttempt - 1));
        // jitter：再試行の集中を避けるため待機時間へ足すランダムなゆらぎ。単位はミリ秒。
        var jitter = Random.Shared.Next(0, Math.Max(1, _baseRetryDelayMilliseconds / 2));
        await Task.Delay(TimeSpan.FromMilliseconds(exponentialDelay + jitter), cancellationToken);
    }

    /// <summary>タイムアウト・混雑・一時的なサーバー障害を再試行対象か判定する。</summary>
    /// <param name="statusCode">APIが返したHTTPステータス。</param>
    /// <returns>再試行対象のステータスならtrue。</returns>
    // 再試行対象はこの一覧のステータスに限定する。
    private static bool IsTransient(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.RequestTimeout or
        HttpStatusCode.TooManyRequests or
        HttpStatusCode.InternalServerError or
        HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or
        HttpStatusCode.GatewayTimeout;

    /// <summary>HTTPステータスを利用者向けの案内文に変換する。</summary>
    /// <param name="statusCode">APIが返したHTTPステータス。</param>
    /// <returns>認証・モデル・混雑などに応じた失敗理由。</returns>
    // HTTPステータスごとに案内内容を切り替える。
    private static string GetHttpErrorMessage(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.BadRequest => "Geminiへのリクエストが受理されませんでした。モデル設定を確認してください。",
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            "Gemini APIキーまたは利用権限を確認してください。",
        HttpStatusCode.NotFound => "指定したGeminiモデルが見つかりません。モデル設定を確認してください。",
        HttpStatusCode.TooManyRequests =>
            "Geminiの利用上限または一時的な混雑が解消しませんでした。少し待ってから再実行してください。",
        HttpStatusCode.ServiceUnavailable =>
            "Google側が一時的に混雑しています（HTTP 503）。自動再試行でも復旧しないため、少し待ってから再実行してください。",
        _ => $"Gemini APIの呼び出しに失敗しました（HTTP {(int)statusCode}）。"
    };

    /// <summary>整数設定を読み、許容範囲内に制限する。</summary>
    /// <param name="rawValue">設定の文字列。</param>
    /// <param name="defaultValue">整数として読めない場合の既定値。</param>
    /// <param name="minimum">許容する最小値。</param>
    /// <param name="maximum">許容する最大値。</param>
    /// <returns>範囲内に補正した整数、または既定値。</returns>
    private static int ReadIntSetting(string? rawValue, int defaultValue, int minimum, int maximum) =>
        // 整数として読めれば範囲を補正し、読めなければ既定値を使う。
        // value：設定文字列を整数として読み取った値。許容範囲に補正して使う。
        int.TryParse(rawValue, out var value) ? Math.Clamp(value, minimum, maximum) : defaultValue;

    /// <summary>発言本文と任意の添付をGeminiのparts形式に変換する。</summary>
    /// <param name="turn">本文と添付を含む1件の発言。</param>
    /// <returns>本文と、添付があればテキストまたはBase64のデータを含む配列。</returns>
    private static object[] BuildParts(GeminiChatTurn turn)
    {
        // parts：Geminiへ送る本文と任意の添付をまとめるパート一覧。
        var parts = new List<object> { new { text = turn.Text.Trim() } };
        // 添付がなければ本文だけを送信する。
        // attachment：発言に付属するファイル情報とバイト列。
        if (turn.Attachment is not { } attachment) return [.. parts];

        // テキスト添付はUTF-8で読み、本文の追加パートとして送る。
        if (attachment.ContentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
        {
            // text：テキスト添付のバイト列をUTF-8で復号した本文。
            var text = System.Text.Encoding.UTF8.GetString(attachment.Data);
            parts.Add(new { text = $"添付ファイル「{attachment.FileName}」の内容:\n{text}" });
        }
        // PDFや画像などはBase64に変換してinlineDataとして送る。
        else
        {
            parts.Add(new
            {
                inlineData = new
                {
                    mimeType = attachment.ContentType,
                    data = Convert.ToBase64String(attachment.Data)
                }
            });
        }
        return [.. parts];
    }
}

/// <summary>Geminiチャットの成否、回答、モデルとトークン数を保持する。</summary>
/// <param name="IsSuccess">処理に成功したか。</param>
/// <param name="Answer">成功時の回答本文。</param>
/// <param name="ErrorMessage">失敗時の案内文。</param>
/// <param name="ModelId">使用したモデル名。</param>
/// <param name="InputTokens">取得できた場合の入力トークン数。</param>
/// <param name="OutputTokens">取得できた場合の出力トークン数。</param>
public sealed record GeminiChatResult(
    bool IsSuccess,
    string? Answer,
    string? ErrorMessage,
    string? ModelId,
    int? InputTokens,
    int? OutputTokens)
{
    /// <summary>回答や利用量を持たない失敗結果を作成する。</summary>
    /// <param name="message">画面に表示する失敗理由。</param>
    /// <returns>失敗を表すチャット結果。</returns>
    public static GeminiChatResult Failure(string message) =>
        new(false, null, message, null, null, null);
}
