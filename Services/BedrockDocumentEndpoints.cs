using Microsoft.Net.Http.Headers;

namespace OMMS.Services;

/// <summary>RAG原本の閲覧・ダウンロード用HTTPエンドポイントを定義する。</summary>
public static class BedrockDocumentEndpoints
{
    /// <summary>S3の原本をOMMS経由で返すGETルートを登録する。</summary>
    /// <param name="app">ルートを登録するWebアプリケーション。</param>
    /// <remarks>追加・削除・同期はこのGETルートでは実行しない。</remarks>
    public static void MapBedrockDocumentEndpoints(this WebApplication app)
    {
        // 原本はサーバー経由で返す。バケットの公開設定や署名URLの配布は行わない。
        app.MapGet("/bedrock-documents/file", async (string key, string etag, bool? download,
            HttpContext context, BedrockDocumentService service, CancellationToken token) =>
        {
            try
            {
                // file：キーとETagを検証して取得した原本。保存先をそのまま公開せず本文を返す。
                var file = await service.ReadAsync(key, etag, token);
                // 応答をキャッシュせず、内容からのMIME推測や埋め込みスクリプトの実行を抑止する。
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                context.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
                // disposition：要求がダウンロード、またはプレビュー非対応なら添付として返す。
                var disposition = new ContentDispositionHeaderValue(download == true || !file.Inline ? "attachment" : "inline")
                {
                    // 日本語などのファイル名をContent-Dispositionで扱える形式に設定する。
                    FileNameStar = file.Name
                };
                context.Response.Headers.ContentDisposition = disposition.ToString();
                return Results.File(file.Bytes, file.ContentType);
            }
            // ブラウザーの切断などによるキャンセルと、一般的な処理失敗を分けて扱う。
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return Results.StatusCode(499); }
            catch (Exception ex)
            {
                return Results.Text(BedrockDocumentService.SafeError(ex), "text/plain; charset=utf-8", statusCode: 400);
            }
        });
    }
}
