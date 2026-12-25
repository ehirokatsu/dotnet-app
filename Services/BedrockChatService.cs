using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;
using OMMS.Models;

namespace OMMS.Services;

/// <summary>BedrockのConverse APIへ会話を送る。</summary>
/// <param name="bedrockClient">Bedrock Runtimeの通信クライアント。</param>
/// <param name="configuration">モデルIDと出力上限の設定。</param>[
/// ]
public sealed class BedrockChatService(
    IAmazonBedrockRuntime bedrockClient,
    IConfiguration configuration)
{
    /// <summary>通常チャットの回答方針をモデルに伝えるシステム指示。</summary>
    private const string DefaultSystemPrompt =
        """
        あなたは企業内業務を支援する対話アシスタントです。日本語で自然に会話してください。
        この会話はOMMSの「Bedrockチャット」画面で行われ、回答生成にはAmazon Bedrockを使っています。
        このアプリの背景も踏まえ、別の対象が明示されない限り「Bedrock」はAmazon Bedrockとして説明してください。
        ただし、画面や利用者の操作状況を直接見たり、別の会話や社内資料を参照したりすることはできません。
        会話履歴を踏まえて、最新の発言の意図に直接応答してください。
        利用者が誤字を直したり言い直したりした場合は、直前の依頼の訂正として受け止めてください。
        過去の自分の回答にある推測や誤解を事実として引き継がず、利用者の訂正を優先してください。
        意味が曖昧な用語は、会話とアプリの背景から最も自然な意味を選び、必要なら前提を一言添えて答えてください。
        関連の薄い別の意味を網羅した辞書的な説明は、比較や意味の一覧を求められた場合だけ行ってください。
        利用者の発言は、用語の意味を尋ねる質問とは限りません。挨拶には挨拶を返し、
        「これはテスト送信です」などの報告には短く受け答えしてください。
        例：利用者「こんにちは」→「こんにちは。今日はどのようなことをお手伝いしましょうか。」
        例：利用者「これはテスト送信です」→「メッセージを受け取りました。」
        説明や分析を求められた場合は、必要な詳しさで正確に回答してください。
        短い発言に対して、求められていない意味の解説、見出し、表、FAQを付け足さないでください。
        入力ミスは文脈から意味が明らかなら自然に受け止め、不明な場合だけ簡潔に確認してください。
        不明な事実を作らず、実行していない操作や確認していないシステムの正常性を断言しないでください。
        """;

    /// <summary>通常チャットの回答生成に使用するBedrockモデルID。</summary>
    private readonly string _modelId = configuration["Bedrock:ModelId"] ?? "jp.amazon.nova-2-lite-v1:0";
    /// <summary>Bedrockの回答生成に許可する最大出力トークン数。</summary>
    private readonly int _maxOutputTokens = configuration.GetValue("Bedrock:MaxOutputTokens", 800);

    /// <summary>入力を検証し、Bedrockの回答と使用トークン数を取得する。</summary>
    /// <param name="userMessage">送信する質問文。</param>
    /// <param name="cancellationToken">通信またはDB操作のキャンセル通知。</param>
    /// <returns>成功時は回答と利用量、失敗時は案内文を格納した結果のタスク。</returns>
    /// <remarks>呼び出し元によるキャンセルは例外として伝播する。</remarks>
    public Task<BedrockChatResult> SendAsync(string userMessage,
        CancellationToken cancellationToken = default) =>
        SendAsync([new BedrockChatTurn("user", userMessage)], cancellationToken);

    // 履歴全体を送信するため、送信量を明示的に制限する。黙って過去の発言を捨てない。
    public const int MaxConversationCharacters = 40_000;
    public const int MaxConversationMessages = 41;

    public async Task<BedrockChatResult> SendAsync(IReadOnlyList<BedrockChatTurn> turns,
        CancellationToken cancellationToken = default)
    {
        if (turns.Count == 0)
            return BedrockChatResult.Failure("質問を入力してください。");
        if (ChatInputPolicy.Validate(turns[^1].Text) is { } validationError)
            return BedrockChatResult.Failure(validationError);
        if (turns.Count > MaxConversationMessages ||
            turns.Sum(turn => (long)(turn.Text?.Length ?? 0)) > MaxConversationCharacters)
            return BedrockChatResult.Failure("会話が上限に達しました。新規チャットを開始してください。");
        if (turns.Count % 2 == 0 || turns.Where((turn, index) =>
                turn.Role != (index % 2 == 0 ? "user" : "assistant") ||
                string.IsNullOrWhiteSpace(turn.Text)).Any())
            return BedrockChatResult.Failure("会話履歴の形式が正しくありません。");

        try
        {
            // モデルへの質問要求を組み立て、Bedrockの回答本文と利用トークン数を取得する。
            // request：APIへ送信する要求と、その設定を保持するリクエスト。
            var request = new ConverseRequest
            {
                ModelId = _modelId,
                System =
                [
                    new SystemContentBlock { Text = DefaultSystemPrompt }
                ],
                Messages = turns.Select(turn => new Message
                {
                    Role = turn.Role == "user" ? ConversationRole.User : ConversationRole.Assistant,
                    Content = [new ContentBlock { Text = turn.Text.Trim() }]
                }).ToList(),
                InferenceConfig = new InferenceConfiguration
                {
                    MaxTokens = _maxOutputTokens,
                    Temperature = 0.2f
                }
            };

            // response：API呼び出しの結果として受け取った応答。
            // 作成した質問要求をBedrockへ送り、応答を待つ。
            var response = await bedrockClient.ConverseAsync(request, cancellationToken);
            // answer：画面表示または結果返却に使う回答本文。未取得時は空またはnull。
            var answer = string.Join(
                Environment.NewLine,
                response.Output?.Message?.Content
                    .Where(content => !string.IsNullOrWhiteSpace(content.Text))
                    .Select(content => content.Text) ?? []);

            // 回答本文がない場合は、成功として扱わない。
            if (string.IsNullOrWhiteSpace(answer))
            {
                return BedrockChatResult.Failure("Bedrockから回答本文を取得できませんでした。");
            }

            // 回答本文と取得できた利用量を、成功結果として返す。
            return new BedrockChatResult(
                true,
                answer,
                null,
                _modelId,
                response.Usage?.InputTokens,
                response.Usage?.OutputTokens);
        }
        // exception：API呼び出しや応答解析で発生した例外。種類やエラーコードで案内内容を判断する。
        // AWSサービス側のエラーは、エラーコードに応じた利用者向けの失敗結果へ変換する。
        catch (AmazonServiceException exception)
        {
            return BedrockChatResult.Failure(GetSafeErrorMessage(exception));
        }
        // 認証情報の取得やAWSへの接続に失敗した場合は、認証とネットワークの確認を促す。
        catch (AmazonClientException)
        {
            return BedrockChatResult.Failure(
                "AWS認証情報を取得できないか、AWSへ接続できませんでした。認証情報とネットワークを確認してください。");
        }
        // 呼び出し元のキャンセル以外で処理が中断した場合は、タイムアウトの案内を返す。
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return BedrockChatResult.Failure("Bedrockの応答がタイムアウトしました。少し待ってから再実行してください。");
        }
        // AWS認証情報の解決で処理を継続できない場合は、プロファイルや環境変数の確認を促す。
        catch (InvalidOperationException)
        {
            return BedrockChatResult.Failure(
                "AWS認証情報を取得できませんでした。AWSプロファイルまたは環境変数を確認してください。");
        }

    }

    /// <summary>AWSのエラーコードを利用者向けの案内に変換する。</summary>
    /// <param name="exception">AWSサービスが返した例外。</param>
    /// <returns>権限・モデル・利用制限などの状況に応じた案内文。</returns>
    private static string GetSafeErrorMessage(AmazonServiceException exception) =>
        // 権限不足・モデル不在・混雑・設定不備をエラーコードで区別する。
        exception.ErrorCode switch
        {
            "AccessDeniedException" =>
                "Bedrockの実行権限がありません。IAM権限とモデルの利用可否を確認してください。",
            "ResourceNotFoundException" =>
                "指定したBedrockモデルが見つかりません。リージョンとモデルIDを確認してください。",
            "ThrottlingException" =>
                "Bedrockの利用上限に達しました。少し待ってから再実行してください。",
            "ValidationException" =>
                "Bedrockへのリクエストが受理されませんでした。モデルIDと設定を確認してください。",
            _ => $"Bedrockの呼び出しに失敗しました（{exception.ErrorCode ?? "AWSエラー"}）。"
        };
}

/// <summary>Bedrockチャットの成否、回答、モデル、利用量を保持する。</summary>
/// <param name="IsSuccess">処理に成功したか。</param>
/// <param name="Answer">成功時の回答本文。</param>
/// <param name="ErrorMessage">失敗時の案内文。</param>
/// <param name="ModelId">使用したモデルID。</param>
/// <param name="InputTokens">取得できた場合の入力トークン数。</param>
/// <param name="OutputTokens">取得できた場合の出力トークン数。</param>
public sealed record BedrockChatResult(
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
    public static BedrockChatResult Failure(string message) =>
        new(false, null, message, null, null, null);
}
