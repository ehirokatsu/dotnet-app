using Microsoft.Extensions.Configuration;
using OMMS.Models;

namespace OMMS.Services;

/// <summary>会話自体は打ち切らず、1回のRAGでモデルへ送信する量を制限する。</summary>
/// <param name="configuration">BedrockRag配下の履歴・検索結果・出力の上限。</param>
public sealed class BedrockRagContextPolicy(IConfiguration configuration)
{
    /// <summary>送信対象にする直近の往復数。保存する会話全体の上限ではない。</summary>
    public int HistoryExchanges { get; } = Math.Clamp(configuration.GetValue("BedrockRag:HistoryExchanges", 6), 1, 20);
    /// <summary>過去の質問・回答の本文に使う文字数上限。トークン数や料金そのものではない。</summary>
    public int MaxHistoryCharacters { get; } = Math.Clamp(configuration.GetValue("BedrockRag:MaxHistoryCharacters", 6000), 256, 40_000);
    /// <summary>1回の検索で回答生成に採用する最大抜粋数。</summary>
    public int NumberOfResults { get; } = Math.Clamp(configuration.GetValue("BedrockRag:NumberOfResults", 3), 1, 10);
    /// <summary>検索した抜粋1件からモデルへ送る文字数上限。</summary>
    public int MaxSourceCharacters { get; } = Math.Clamp(configuration.GetValue("BedrockRag:MaxSourceCharacters", 2000), 200, 10_000);
    /// <summary>検索した抜粋全体からモデルへ送る文字数上限。</summary>
    public int MaxContextCharacters { get; } = Math.Clamp(configuration.GetValue("BedrockRag:MaxContextCharacters", 6000), 200, 20_000);
    /// <summary>回答1回の最大出力トークン数。</summary>
    public int MaxOutputTokens { get; } = Math.Clamp(configuration.GetValue("BedrockRag:MaxOutputTokens", 800), 64, 2000);
    /// <summary>続きの質問を検索用に書き直す際の最大出力トークン数。</summary>
    public int RewriteMaxOutputTokens { get; } = Math.Clamp(configuration.GetValue("BedrockRag:RewriteMaxOutputTokens", 256), 32, 256);

    /// <summary>直近の往復から、件数と文字数の両方に収まる送信用履歴を選ぶ。</summary>
    /// <param name="history">OMMSで保存した、質問・回答が交互に並ぶ完了済みの履歴。</param>
    /// <returns>送信用の質問・回答と、除外・短縮の有無。元の履歴は変更しない。</returns>
    public BedrockRagHistoryWindow SelectHistory(IReadOnlyList<BedrockRagTurn> history)
    {
        // 履歴の一部を別の役割として送らないよう、送信対象を選ぶ前に形式を検証する。
        if (history.Count % 2 != 0 || history.Where((turn, index) =>
            turn.Role != (index % 2 == 0 ? "user" : "assistant") || string.IsNullOrWhiteSpace(turn.Text)).Any())
            throw new ArgumentException("会話履歴の形式が正しくありません。履歴を開き直してください。");

        // selected：新しい往復から集め、最後に時系列へ戻す。文書抜粋は履歴として再送しない。
        var selected = new List<(string Question, string Answer)>();
        var remaining = MaxHistoryCharacters;
        var shortened = false;
        for (var i = history.Count - 2; i >= 0 && selected.Count < HistoryExchanges && remaining >= 2; i -= 2)
        {
            var question = history[i].Text;
            var answer = history[i + 1].Text;
            if ((long)question.Length + answer.Length > remaining)
            {
                // 長い1往復も直近の文脈として使う。最低限の両発言を残し、短縮は画面で知らせる。
                var questionLimit = Math.Min(question.Length, remaining / 2);
                var answerLimit = Math.Min(answer.Length, remaining - questionLimit);
                questionLimit = Math.Min(question.Length, remaining - answerLimit);
                question = Clip(question, questionLimit);
                answer = Clip(answer, answerLimit);
                shortened = true;
            }
            selected.Add((question, answer));
            remaining -= question.Length + answer.Length;
            if (shortened) break;
        }
        selected.Reverse();
        var messages = selected.SelectMany(pair => new[]
        {
            new BedrockChatTurn("user", pair.Question), new BedrockChatTurn("assistant", pair.Answer)
        }).ToArray();
        return new(messages, selected.Count, history.Count / 2 - selected.Count, shortened);
    }

    /// <summary>指定文字数内で末尾に省略記号を付け、サロゲートペアの途中で切らない。</summary>
    internal static string Clip(string text, int limit)
    {
        if (text.Length <= limit) return text;
        if (limit <= 0) return "";
        var length = limit - 1;
        if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + "…";
    }
}

/// <summary>送信する履歴と、省コストのために除外・短縮した範囲を保持する。</summary>
public sealed record BedrockRagHistoryWindow(IReadOnlyList<BedrockChatTurn> Messages,
    int IncludedExchanges, int OmittedExchanges, bool Shortened)
{
    /// <summary>保存済み履歴の全文が今回のモデル入力には含まれていないか。</summary>
    public bool Limited => OmittedExchanges > 0 || Shortened;
}
