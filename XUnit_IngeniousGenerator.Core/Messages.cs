using System.Globalization;
using System.Text.RegularExpressions;

namespace XUnit_IngeniousGenerator.Core;

/// <summary>
/// 文言（警告・Fix のタイトル・テストしていない理由・テストのコメント）を、UiLanguage で決めた言語で取り出す。
/// 文言はコードの中（MessageTexts）に持つ
/// </summary>
public static class Messages
{
    // 改行と、その前後の空白（次の行の字下げ）。直前の文字と、次の行の最初の文字も見る
    private static readonly Regex LineBreak = new(@"(?<before>.?)[ \t]*(?:\r\n|\r|\n)\s*(?=(?<after>.?))");

    /// <summary>
    /// 文言を取り出し、引数を埋め込む
    /// </summary>
    /// <param name="name">文言の名前</param>
    /// <param name="arguments">埋め込む値</param>
    /// <returns>文言</returns>
    public static string Get(string name, params object?[] arguments)
    {
        if (!MessageTexts.All.TryGetValue(name, out var texts)) throw new InvalidOperationException($"Message '{name}' is not defined.");

        var format = UiLanguage.IsJapanese() ? texts.Ja : texts.En;
        if (arguments.Length == 0) return format;

        // 埋め込む値はコードの一部（複数行にわたる条件式など）のことがあるため、1行にする。
        // 改行が残ると、テストのコメントが途中で切れて次の行がコードになり、Skip の理由にも「\n」と字下げが入る
        var singleLine = arguments.Select(a => a is string text ? OneLine(text) : a).ToArray();
        return string.Format(CultureInfo.InvariantCulture, format, singleLine);
    }

    /// <summary>
    /// 改行と、その前後の空白（次の行の字下げ）を、空白1つにまとめて1行にする。
    /// 改行したメソッドチェーン（次の行が「.Trim()」）や括弧の内側は、空白を入れずにつなぐ（name.Trim().Normalize）
    /// </summary>
    /// <param name="text">文字列</param>
    /// <returns>1行にした文字列</returns>
    public static string OneLine(string text)
    {
        return LineBreak.Replace(text, m =>
        {
            var before = m.Groups["before"].Value;
            var after = m.Groups["after"].Value;
            var joinTight = before is "(" or "[" || after is "." or ")" or "]" or "," or ";" || (after == "?" && NextIsMemberAccess(text, m));
            return before + (joinTight ? string.Empty : " ");
        });
    }

    /// <summary>
    /// 改行の次が「?.」（null 条件のメンバーアクセス）かを判定する
    /// </summary>
    /// <param name="text">文字列</param>
    /// <param name="match">改行の一致</param>
    /// <returns>「?.」ならtrue</returns>
    private static bool NextIsMemberAccess(string text, Match match)
    {
        var next = match.Index + match.Length;
        return next + 1 < text.Length && text[next + 1] == '.';
    }
}
