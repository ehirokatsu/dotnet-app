using System.IO.Compression;
using System.Text;

namespace OMMS.Services;

/// <summary>RAG原本の名前・サイズ・内容をサーバー側で検証する。</summary>
public static class BedrockDocumentPolicy
{
    // MaxUploadBytes：画面・サービス共通の新規アップロード上限（20MB）。
    public const long MaxUploadBytes = 20 * 1024 * 1024;
    // MaxReadBytes：既存原本を閲覧・ダウンロードする際の読み取り上限（50MB）。
    public const long MaxReadBytes = 50 * 1024 * 1024;
    // Accept：ファイル選択ダイアログの候補。実際の許可判定はサーバー側でも行う。
    public const string Accept = ".pdf,.txt,.md,.csv,.docx,.xlsx";
    // Extensions：新規追加を許可する拡張子。管理可能な既存形式とは分けて定義する。
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".txt", ".md", ".csv", ".docx", ".xlsx" };

    /// <summary>新規アップロードで許可する拡張子かを大文字・小文字を区別せず判定する。</summary>
    public static bool Supported(string name) => Extensions.Contains(Path.GetExtension(name));
    // 既存の原本はアップロード対応形式以外も一覧・ダウンロード・削除できる。
    /// <summary>既存原本の一覧表示・取得・削除を許可する拡張子かを判定する。</summary>
    /// <remarks>管理可能でも、現在のナレッジベース設定で取り込めるとは限らない。</remarks>
    public static bool CanManage(string name) => Supported(name) ||
        new[] { ".doc", ".xls", ".ppt", ".pptx", ".html", ".png", ".jpg", ".jpeg" }
            .Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);
    /// <summary>ファイル名・対応拡張子・申告サイズを検証する。</summary>
    /// <param name="name">ブラウザーから渡されたファイル名。保存先の区切り文字は許可しない。</param>
    /// <param name="length">ファイルの申告バイト数。実データの上限は読み取り時にも検証する。</param>
    public static void Validate(string name, long length)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name is "." or ".." ||
            name.Any(c => char.IsControl(c) || c is '/' or '\\') || name != name.Trim())
            throw new ArgumentException("ファイル名は180文字以内で、区切り文字・制御文字を含めずに指定してください。");
        if (!Supported(name)) throw new ArgumentException("PDF、TXT、Markdown、CSV、DOCX、XLSXに対応しています。");
        if (length <= 0 || length > MaxUploadBytes) throw new ArgumentException("空でない20MB以内のファイルを選択してください。");
    }

    /// <summary>拡張子に対応する基本構造、または変換後のUTF-8テキストを検証する。</summary>
    /// <param name="name">検証するファイルの名前。</param>
    /// <param name="data">メモリーに読み込んだ内容。検証後は読み取り位置を先頭へ戻す。</param>
    /// <remarks>ファイル形式の基本的な整合性を調べる処理であり、KBへの取り込み成功を保証するものではない。</remarks>
    public static void ValidateContent(string name, MemoryStream data)
    {
        // bytes・ext：読み込んだ実データと検証方式を決める拡張子。
        var bytes = data.ToArray();
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (ext == ".pdf")
        {
            if (!bytes.AsSpan().StartsWith("%PDF-"u8)) throw new ArgumentException("PDFの内容を確認できません。");
        }
        else if (ext is ".docx" or ".xlsx")
        {
            try
            {
                // DOCX・XLSXはZIP構造を持つため、形式を識別する必須エントリーの存在を確認する。
                using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
                if (zip.GetEntry("[Content_Types].xml") is null ||
                    zip.GetEntry(ext == ".docx" ? "word/document.xml" : "xl/workbook.xml") is null)
                    throw new InvalidDataException();
            }
            catch (InvalidDataException) { throw new ArgumentException("Office文書の内容を確認できません。"); }
        }
        else
        {
            // この検証のテキスト入力は変換後のUTF-8を前提とし、不正なバイト列の置換を許可しない。
            try { _ = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { throw new ArgumentException("テキスト資料はUTF-8形式で保存してください。"); }
            if (bytes.Contains((byte)0)) throw new ArgumentException("テキスト形式の内容を確認できません。");
        }
        data.Position = 0;
    }

    /// <summary>ファイルの拡張子から応答のMIMEタイプを選択する。</summary>
    /// <param name="name">保存または返却するファイルの名前。</param>
    /// <returns>既知の形式のMIMEタイプ。その他はダウンロード用のバイナリー形式。</returns>
    public static string ContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".txt" or ".md" or ".csv" => "text/plain; charset=utf-8",
        _ => "application/octet-stream"
    };

    /// <summary>別タブでの表示を許可するPDF・テキスト・画像形式かを判定する。</summary>
    public static bool Inline(string name) => Path.GetExtension(name).ToLowerInvariant() is ".pdf" or ".txt" or ".md" or ".csv" or ".png" or ".jpg" or ".jpeg";

    /// <summary>申告サイズに依存せず、実際に読み取った量が上限を超えたら中断する。</summary>
    /// <param name="source">入力ストリーム。</param>
    /// <param name="target">上限以内の内容を書き込む出力ストリーム。</param>
    /// <param name="limit">許可する最大バイト数。</param>
    /// <param name="token">読み取り・書き込みのキャンセル通知。</param>
    public static async Task CopyBoundedAsync(Stream source, Stream target, long limit, CancellationToken token)
    {
        // buffer・total・count：読み取りバッファー、累積受信量、今回読み取ったバイト数。
        var buffer = new byte[81920];
        long total = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, token)) > 0)
        {
            total += count;
            if (total > limit) throw new ArgumentException("ファイルのサイズ上限を超えています。");
            await target.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }
}
