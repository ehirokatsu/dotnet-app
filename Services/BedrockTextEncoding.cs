using System.Text;

namespace OMMS.Services;

/// <summary>検証・変換済みの保存内容と画面確認用の情報を保持する。</summary>
/// <param name="Name">元のファイル名。</param>
/// <param name="Bytes">保存する全データ。テキストはBOMなしUTF-8、PDF・Officeは元のバイト列。</param>
/// <param name="EncodingLabel">読み取りに使った文字コードの表示名。</param>
/// <param name="Preview">画面で確認する本文の先頭部分。テキスト以外はnull。</param>
/// <param name="Converted">変換前と保存用のバイト列が異なるか。</param>
public sealed record PreparedBedrockDocument(string Name, byte[] Bytes, string EncodingLabel, string? Preview, bool Converted);

/// <summary>テキストを厳密に復号し、プレビュー確認後にUTF-8で保存する。</summary>
public static class BedrockTextEncoding
{
    // Utf8：BOMを付けず、不正なバイト列や文字を置換せずに例外として扱うUTF-8。
    private static readonly UTF8Encoding Utf8 = new(false, true);
    /// <summary>画面の選択値と文字コードの表示名を共通化する。</summary>
    public static IReadOnlyDictionary<string, string> Choices { get; } = new Dictionary<string, string>
    {
        ["auto"] = "自動判別", ["utf-8"] = "UTF-8", ["shift_jis"] = "Shift-JIS（Windows ANSI / CP932）",
        ["euc-jp"] = "EUC-JP", ["iso-2022-jp"] = "ISO-2022-JP（JIS）",
        ["utf-16le"] = "UTF-16 LE", ["utf-16be"] = "UTF-16 BE",
        ["utf-32le"] = "UTF-32 LE", ["utf-32be"] = "UTF-32 BE"
    };

    // 標準のUnicode系に加え、CP932・EUC-JP・JISなどのコードページを利用可能にする。
    static BedrockTextEncoding() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    /// <summary>文字コード変換とプレビューの対象となるTXT・Markdown・CSVかを判定する。</summary>
    public static bool IsText(string name) => Path.GetExtension(name).ToLowerInvariant() is ".txt" or ".md" or ".csv";

    /// <summary>原本を上限内で読み取り、保存する内容と確認用プレビューを準備する。</summary>
    /// <param name="name">ファイル名。拡張子からテキスト変換の対象かを判断する。</param>
    /// <param name="declaredLength">選択時に通知された変換前のバイト数。</param>
    /// <param name="input">原本の読み取りストリーム。</param>
    /// <param name="selection">自動判別または明示する文字コードの選択値。</param>
    /// <param name="token">読み取りのキャンセル通知。</param>
    /// <returns>検証済みの保存内容と文字コード・プレビュー情報。</returns>
    /// <remarks>ここではAWSへの保存を行わない。画面の事前確認とサービスの保存前検証で共通利用する。</remarks>
    public static async Task<PreparedBedrockDocument> PrepareAsync(string name, long declaredLength, Stream input,
        string selection = "auto", CancellationToken token = default)
    {
        BedrockDocumentPolicy.Validate(name, declaredLength);
        // data：実際の読み取り量も制限した入力内容。申告サイズとの一致を確認する。
        using var data = new MemoryStream();
        await BedrockDocumentPolicy.CopyBoundedAsync(input, data, BedrockDocumentPolicy.MaxUploadBytes, token);
        if (data.Length != declaredLength) throw new ArgumentException("ファイルサイズを確認できません。選択し直してください。");
        // PDF・Officeは文字コード変換せず、基本構造を検証して元のバイト列を維持する。
        if (!IsText(name))
        {
            BedrockDocumentPolicy.ValidateContent(name, data);
            return new(name, data.ToArray(), "変換なし", null, false);
        }

        // original：変換前の内容。保存用データとの差分から変換の有無を判断する。
        var original = data.ToArray();
        // text・encoding：厳密に読み取った本文と採用した文字コードの表示名。
        var (text, encoding) = Decode(original, selection);
        // bytes：S3へ保存する全文。文字コード変換でサイズが増える場合も再度上限を検証する。
        var bytes = Utf8.GetBytes(text);
        if (bytes.Length == 0 || bytes.LongLength > BedrockDocumentPolicy.MaxUploadBytes)
            throw new ArgumentException("UTF-8への変換後も、空でない20MB以内のテキストにしてください。");
        // previewLength：画面に表示する先頭部分の長さ。保存する本文自体は短縮しない。
        var previewLength = Math.Min(1200, text.Length);
        // サロゲートペアの途中で切らず、絵文字などの文字を壊さない。
        if (previewLength < text.Length && char.IsHighSurrogate(text[previewLength - 1])) previewLength--;
        var preview = previewLength < text.Length ? text[..previewLength] + "\n（先頭部分のみ表示）" : text;
        return new(name, bytes, encoding, preview, !original.AsSpan().SequenceEqual(bytes));
    }

    /// <summary>明示指定またはBOM・候補の検証により文字コードを決め、本文を復号する。</summary>
    /// <param name="bytes">変換前のテキストデータ。</param>
    /// <param name="selection">Choicesで定義した文字コードの選択値。</param>
    /// <returns>復号した本文と読み取りに使用した文字コードの表示名。</returns>
    /// <remarks>異なる本文になる候補が複数あれば自動確定せず、手動選択とプレビュー確認を求める。</remarks>
    public static (string Text, string EncodingLabel) Decode(byte[] bytes, string selection)
    {
        if (!Choices.ContainsKey(selection)) throw new ArgumentException("対応する文字コードを選択してください。");
        // bom：ファイル先頭の文字コード識別情報。見つかった場合は手動指定との一致も調べる。
        var bom = DetectBom(bytes);
        // 手動指定は優先するが、BOMと矛盾する指定や読み取れない内容は拒否する。
        if (selection != "auto")
        {
            if (bom is { } marker && marker.Encoding != selection)
                throw new ArgumentException("ファイル先頭の文字コード情報（BOM）と選択が一致しません。");
            try { return (DecodeStrict(bytes, selection, bom?.Length ?? 0), Choices[selection]); }
            catch (DecoderFallbackException) { throw new ArgumentException("選択した文字コードで読み取れません。別の文字コードを指定してください。"); }
        }
        // 自動判別ではBOMを最優先し、本文からは識別情報を除いて復号する。
        if (bom is { } detected)
        {
            try { return (DecodeStrict(bytes, detected.Encoding, detected.Length), Choices[detected.Encoding] + "（BOM）"); }
            catch (DecoderFallbackException) { throw new ArgumentException("文字コード情報（BOM）と本文が一致しません。ファイルの内容を確認してください。"); }
        }

        // JISのエスケープ列はASCIIとして通過するため、UTF-8より先に扱う。
        if (bytes.Contains((byte)0x1b))
        {
            try { return (DecodeStrict(bytes, "iso-2022-jp", 0), Choices["iso-2022-jp"]); }
            catch (DecoderFallbackException) { throw new ArgumentException("JISの文字コードを確認できません。文字コードを指定してください。"); }
        }
        // BOMなしの場合はJISを確認した後、UTF-8で全文を厳密に読めるか試す。
        try { return (DecodeStrict(bytes, "utf-8", 0), "UTF-8"); }
        catch (DecoderFallbackException) { }

        // candidates：UTF-8で読めなかった場合のCP932・EUC-JPの候補。読めない候補だけを除外する。
        var candidates = new List<(string Text, string Label)>();
        foreach (var encoding in new[] { "shift_jis", "euc-jp" })
        {
            try { candidates.Add((DecodeStrict(bytes, encoding, 0), Choices[encoding])); }
            catch (DecoderFallbackException) { }
        }
        // 候補が1つ、または全候補が同じ本文になる場合だけ自動確定する。
        if (candidates.Count == 1) return candidates[0];
        if (candidates.Count > 1 && candidates.All(c => c.Text == candidates[0].Text)) return candidates[0];
        throw new ArgumentException(candidates.Count > 1
            ? "文字コードの候補が複数あります。Shift-JISかEUC-JPなどを指定し、プレビューを確認してください。"
            : "文字コードを自動判別できません。UTF-16などを指定するか、対応形式へ変換してください。");
    }

    /// <summary>選択した方式で置換せずに復号し、テキストとして扱わない制御文字を拒否する。</summary>
    /// <param name="bytes">復号対象の全バイト列。</param>
    /// <param name="encoding">復号に使う文字コードの選択値。</param>
    /// <param name="skip">本文として読み取らない先頭BOMのバイト数。</param>
    /// <returns>文字コードと制御文字の検証を通過した本文。</returns>
    private static string DecodeStrict(byte[] bytes, string encoding, int skip)
    {
        // decoder：不正な入力を代替文字へ置換せず、復号失敗として検出するデコーダー。
        Encoding decoder = encoding switch
        {
            "utf-8" => Utf8,
            "utf-16le" => new UnicodeEncoding(false, false, true),
            "utf-16be" => new UnicodeEncoding(true, false, true),
            "utf-32le" => new UTF32Encoding(false, false, true),
            "utf-32be" => new UTF32Encoding(true, false, true),
            "shift_jis" => Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
            "euc-jp" => Encoding.GetEncoding(51932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
            "iso-2022-jp" => Encoding.GetEncoding(50220, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
            _ => throw new ArgumentException("未対応の文字コードです。")
        };
        // text：BOMを除いた本文。改行・タブ・改ページ以外の制御文字は許可しない。
        var text = decoder.GetString(bytes, skip, bytes.Length - skip);
        if (text.Any(c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t' and not '\f'))
            throw new DecoderFallbackException("テキスト以外の制御文字が含まれます。");
        return text;
    }

    /// <summary>先頭バイトからUnicodeのBOMを判定し、文字コードとBOM長を返す。</summary>
    /// <param name="bytes">ファイル先頭を含むバイト列。</param>
    /// <returns>BOMの文字コードとバイト数。見つからなければnull。</returns>
    private static (string Encoding, int Length)? DetectBom(ReadOnlySpan<byte> bytes)
    {
        // UTF-32 LEのBOMはUTF-16 LEと先頭2バイトが同じなので、長いBOMから照合する。
        if (bytes.StartsWith(new byte[] { 0xff, 0xfe, 0, 0 })) return ("utf-32le", 4);
        if (bytes.StartsWith(new byte[] { 0, 0, 0xfe, 0xff })) return ("utf-32be", 4);
        if (bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) return ("utf-8", 3);
        if (bytes.StartsWith(new byte[] { 0xff, 0xfe })) return ("utf-16le", 2);
        if (bytes.StartsWith(new byte[] { 0xfe, 0xff })) return ("utf-16be", 2);
        return null;
    }
}
