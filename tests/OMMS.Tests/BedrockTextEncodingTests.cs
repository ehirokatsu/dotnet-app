using System.IO.Compression;
using System.Text;
using OMMS.Services;

namespace OMMS.Tests;

/// <summary>文字コード変換の本文保持、曖昧な判別の拒否、プレビュー境界を検証する。</summary>
public sealed class BedrockTextEncodingTests
{
    // 日本語・英数字・改行を含む共通本文。変換で文字や改行が変わらないことを確認する。
    private const string Sample = "日本語の資料です。Linuxコマンドを確認します。\r\n次の行です。";
    static BedrockTextEncodingTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    [Theory]
    [InlineData(65001)]
    [InlineData(932)]
    [InlineData(51932)]
    [InlineData(50220)]
    public async Task CommonJapaneseEncodings_AreConvertedWithoutChangingText(int codePage)
    {
        var bytes = Encoding.GetEncoding(codePage).GetBytes(Sample);
        var result = await BedrockTextEncoding.PrepareAsync("linux.txt", bytes.Length, new MemoryStream(bytes));
        Assert.Equal(Sample, new UTF8Encoding(false, true).GetString(result.Bytes));
        Assert.Equal(Sample, result.Preview);
        Assert.Equal(codePage != 65001, result.Converted);
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16le")]
    [InlineData("utf-16be")]
    [InlineData("utf-32le")]
    [InlineData("utf-32be")]
    public async Task UnicodeBom_IsDetectedAndRemovedFromStoredUtf8(string name)
    {
        var enc = Unicode(name, true);
        var bytes = enc.GetPreamble().Concat(enc.GetBytes(Sample + " 😀")).ToArray();
        var result = await BedrockTextEncoding.PrepareAsync("linux.md", bytes.Length, new MemoryStream(bytes));
        Assert.Equal(Sample + " 😀", Encoding.UTF8.GetString(result.Bytes));
        Assert.Contains("BOM", result.EncodingLabel);
        Assert.False(result.Bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }));
    }

    [Theory]
    [InlineData("utf-16le")]
    [InlineData("utf-16be")]
    [InlineData("utf-32le")]
    [InlineData("utf-32be")]
    public async Task UnicodeWithoutBom_CanBeSelectedExplicitly(string name)
    {
        var bytes = Unicode(name, false).GetBytes("ABC\n日本語😀");
        var result = await BedrockTextEncoding.PrepareAsync("linux.csv", bytes.Length, new MemoryStream(bytes), name);
        Assert.Equal("ABC\n日本語😀", Encoding.UTF8.GetString(result.Bytes));
    }

    [Fact]
    public void AmbiguousJapaneseBytes_RequireSelectionInsteadOfGuessing()
    {
        byte[] bytes = [0xa4, 0xa2]; // EUC-JPの「あ」とCP932の半角文字の両方として妥当。
        Assert.Contains("候補が複数", Assert.Throws<ArgumentException>(() => BedrockTextEncoding.Decode(bytes, "auto")).Message);
        Assert.Equal("あ", BedrockTextEncoding.Decode(bytes, "euc-jp").Text);
    }

    [Fact]
    public void ConflictingBomOrMalformedUnicode_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => BedrockTextEncoding.Decode([0xff, 0xfe, 0x41, 0], "utf-8"));
        Assert.Throws<ArgumentException>(() => BedrockTextEncoding.Decode([0xff, 0xfe, 0x41], "auto"));
        Assert.Throws<ArgumentException>(() => BedrockTextEncoding.Decode([0x41, 0x00, 0x42, 0x00], "auto"));
    }

    [Fact]
    public void InvalidExplicitEncoding_DoesNotReplaceUndecodableBytes()
    {
        Assert.Throws<ArgumentException>(() => BedrockTextEncoding.Decode([0x82], "shift_jis"));
        Assert.Throws<ArgumentException>(() => BedrockTextEncoding.Decode([0xc3, 0x28], "utf-8"));
        Assert.Throws<ArgumentException>(() => BedrockTextEncoding.Decode([1, 2, 3], "auto"));
    }

    [Fact]
    public async Task OfficeAndPdf_ArePreservedByteForByte()
    {
        byte[] pdf = "%PDF-1.7\nテスト"u8.ToArray();
        var result = await BedrockTextEncoding.PrepareAsync("sample.pdf", pdf.Length, new MemoryStream(pdf), "shift_jis");
        Assert.Equal(pdf, result.Bytes); Assert.False(result.Converted); Assert.Null(result.Preview);
        using var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create, true))
        {
            zip.CreateEntry("[Content_Types].xml"); zip.CreateEntry("word/document.xml");
        }
        var original = data.ToArray();
        var office = await BedrockTextEncoding.PrepareAsync("sample.docx", original.Length, new MemoryStream(original));
        Assert.Equal(original, office.Bytes);
    }

    [Fact]
    public async Task Preview_DoesNotSplitSurrogatePairsOrTruncateStoredText()
    {
        // プレビュー上限の直前に絵文字を置き、サロゲートペアを途中で切らないことを検証する。
        var original = new string('a', 1199) + "😀continued";
        var bytes = Encoding.UTF8.GetBytes(original);
        var result = await BedrockTextEncoding.PrepareAsync("sample.txt", bytes.Length, new MemoryStream(bytes));
        Assert.Equal(original, Encoding.UTF8.GetString(result.Bytes));
        Assert.DoesNotContain('\ud83d', result.Preview!);
    }

    /// <summary>BOMの有無とバイト順を切り替えたUnicode検証用データの生成方式を返す。</summary>
    private static Encoding Unicode(string name, bool bom) => name switch
    {
        "utf-8" => new UTF8Encoding(bom, true),
        "utf-16le" => new UnicodeEncoding(false, bom, true),
        "utf-16be" => new UnicodeEncoding(true, bom, true),
        "utf-32le" => new UTF32Encoding(false, bom, true),
        "utf-32be" => new UTF32Encoding(true, bom, true),
        _ => throw new ArgumentException(name)
    };
}
