using System.Net.Http.Json;
using System.Text.Json;

namespace OMMS.Services;

/// <summary>入力テキストをGeminiへ送り、日本語の要約と対応案を取得する。</summary>
/// <param name="httpClient">Gemini APIとの通信用クライアント。</param>
/// <param name="configuration">APIキーとモデル名を取得する設定。</param>
public class AIService(HttpClient httpClient, IConfiguration configuration)
{
    /// <summary>モデルへの生成リクエストを送るAPIの基底URL。</summary>
    private const string ApiBaseUrl = "https://generativelanguage.googleapis.com/v1beta/models";
    /// <summary>設定から取得したGemini APIの認証キー。</summary>
    private readonly string _apiKey = configuration["Gemini:ApiKey"] ?? string.Empty;
    /// <summary>回答や解析に使用するGeminiモデル名。</summary>
    private readonly string _model = configuration["Gemini:Model"] ?? "gemini-3.6-flash";

    /// <summary>入力とAPIキーを確認し、テキスト解析を依頼する。</summary>
    /// <param name="inputText">要約・解析する入力文。</param>
    /// <returns>解析結果、または入力不備・通信失敗などの案内文を返すタスク。</returns>
    public async Task<string> AnalyzeTextAsync(string inputText)
    {
        // 空の入力ではAPIを呼び出さず、入力を促す。
        if (string.IsNullOrWhiteSpace(inputText))
        {
            return "解析するテキストを入力してください。";
        }

        // APIキーが未設定なら、通信せず設定方法を案内する。
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            return "Gemini APIキーが設定されていません。開発環境のシークレットに Gemini:ApiKey を設定してください。";
        }

        // requestBody：システム指示と送信内容をまとめたAPIリクエスト本文。
        var requestBody = new
        {
            systemInstruction = new
            {
                parts = new[]
                {
                    new { text = "あなたは業務支援アシスタントです。入力文を日本語で簡潔に要約し、重要なポイントと次の対応案を箇条書きで示してください。" }
                }
            },
            contents = new[]
            {
                new
                {
                    parts = new[] { new { text = inputText } }
                }
            }
        };

        // request：APIへ送信する要求と、その設定を保持するリクエスト。
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiBaseUrl}/{_model}:generateContent");
        request.Headers.Add("x-goog-api-key", _apiKey);
        request.Content = JsonContent.Create(requestBody);

        try
        {
            // Geminiへ解析を依頼し、HTTP応答から解析結果の本文を取り出す。
            // response：API呼び出しの結果として受け取った応答。
            // 解析要求を送信し、HTTPステータスと応答本文を取得する。
            using var response = await httpClient.SendAsync(request);
            // responseJson：HTTP応答本文を文字列として読み込んだJSON。
            var responseJson = await response.Content.ReadAsStringAsync();

            // HTTPエラーの場合は、ステータスとAPIの案内文を返す。
            if (!response.IsSuccessStatusCode)
            {
                return $"Gemini APIの呼び出しに失敗しました（HTTP {(int)response.StatusCode}）。{GetErrorMessage(responseJson)}";
            }

            // document：API応答を解析したJSONドキュメント。使用後に破棄する。
            // 応答JSONを解析し、必要なメッセージを取り出す。
            using var document = JsonDocument.Parse(responseJson);
            // text：Geminiの最初の回答候補・パートから取り出した解析結果の本文。
            var text = document.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")[0]
                .GetProperty("text")
                .GetString();

            // 回答本文が空の場合は、取得失敗の案内に置き換える。
            return string.IsNullOrWhiteSpace(text)
                ? "Geminiから解析結果を取得できませんでした。"
                : text;
        }
        // HTTP通信に失敗した場合は、ネットワーク接続の確認を促す案内を返す。
        catch (HttpRequestException)
        {
            return "Gemini APIへ接続できませんでした。ネットワーク接続を確認してください。";
        }
        // 応答をJSONとして解析できない場合は、モデルやAPI設定の確認を促す。
        catch (JsonException)
        {
            return "Gemini APIの応答を読み取れませんでした。モデル名またはAPI設定を確認してください。";
        }
    }

    /// <summary>APIのエラーJSONからメッセージを取り出す。</summary>
    /// <param name="responseJson">APIが返したエラー応答のJSON文字列。</param>
    /// <returns>error.messageの値。JSON解析に失敗した場合や値がnullの場合は空文字列。</returns>
    private static string GetErrorMessage(string responseJson)
    {
        try
        {
            // エラー応答のJSONを解析し、APIが返した案内文を取り出す。
            // document：API応答を解析したJSONドキュメント。使用後に破棄する。
            // 応答JSONを解析し、必要なメッセージを取り出す。
            using var document = JsonDocument.Parse(responseJson);
            return document.RootElement
                .GetProperty("error")
                .GetProperty("message")
                .GetString() ?? string.Empty;
        }
        // エラー応答もJSONとして解析できない場合は、追加の案内文を空にする。
        catch (JsonException)
        {
            return string.Empty;
        }
    }
}
