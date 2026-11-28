using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace XUnit_IngeniousGenerator.Core.Evaluation;

/// <summary>
/// 結果がカルチャに依存しない string のインスタンスメソッドを評価する
/// （ToUpper() などは、実行環境のカルチャで結果が変わるため対象外。StringComparison を指定しない StartsWith・EndsWith は、
/// どのカルチャでも結果が同じになる文字列のときだけ計算する）
/// </summary>
internal static class StringMethods
{
    // 評価で作る文字列の長さの上限。IDE の解析の中で動くため、int.MaxValue などで巨大な文字列を作らないようにする
    private const int MaxResultLength = 10_000;

    // 2文字で1文字として比べる言語がある組（ハンガリー語の "cs"、デンマーク語の "aa"、ウェールズ語の "ll" など）。
    // StartsWith・EndsWith の境目がこの組の真ん中にあると、カルチャによって結果が変わる
    private static readonly HashSet<string> Contractions =
    [
        "aa", "ch", "cs", "dd", "dh", "dz", "ff", "gj", "gy", "ie", "lj", "ll", "ly", "ng", "nj", "ny", "ph", "rh", "rr", "sh", "sz", "th", "ty", "xh", "zh", "zs",
    ];

    /// <summary>
    /// string のインスタンスメソッドを評価する
    /// </summary>
    /// <param name="text">レシーバーの文字列</param>
    /// <param name="method">呼び出すメソッド</param>
    /// <param name="invocation">呼び出し式</param>
    /// <param name="model">セマンティックモデル</param>
    /// <param name="evaluate">引数を評価する処理</param>
    /// <returns>呼び出しの結果</returns>
    public static object? Invoke(
        string text, IMethodSymbol method, InvocationExpressionSyntax invocation, SemanticModel model, Func<ExpressionSyntax, object?> evaluate)
    {
        var arguments = invocation.ArgumentList.Arguments;
        var types = string.Join(",", method.Parameters.Select(p => p.Type.ToDisplayString()));
        try
        {
            return (method.Name, types) switch
            {
                ("Trim", "") => text.Trim(),
                ("TrimStart", "") => text.TrimStart(),
                ("TrimEnd", "") => text.TrimEnd(),
                ("ToUpperInvariant", "") => text.ToUpperInvariant(),
                ("ToLowerInvariant", "") => text.ToLowerInvariant(),
                ("Substring", "int") => text.Substring((int)evaluate(arguments[0].Expression)!),
                ("Substring", "int,int") => text.Substring((int)evaluate(arguments[0].Expression)!, (int)evaluate(arguments[1].Expression)!),
                ("Contains", "string") => text.Contains((string)evaluate(arguments[0].Expression)!),
                ("Contains", "char") => 0 <= text.IndexOf((char)evaluate(arguments[0].Expression)!),
                ("Replace", "string,string?") or ("Replace", "string,string") =>
                    text.Replace((string)evaluate(arguments[0].Expression)!, (string?)evaluate(arguments[1].Expression)),
                ("Replace", "char,char") => text.Replace((char)evaluate(arguments[0].Expression)!, (char)evaluate(arguments[1].Expression)!),
                ("PadLeft", "int") => text.PadLeft(CheckWidth((int)evaluate(arguments[0].Expression)!)),
                ("PadLeft", "int,char") => text.PadLeft(CheckWidth((int)evaluate(arguments[0].Expression)!), (char)evaluate(arguments[1].Expression)!),
                ("PadRight", "int") => text.PadRight(CheckWidth((int)evaluate(arguments[0].Expression)!)),
                ("PadRight", "int,char") => text.PadRight(CheckWidth((int)evaluate(arguments[0].Expression)!), (char)evaluate(arguments[1].Expression)!),
                ("StartsWith", "char") => 0 < text.Length && text[0] == (char)evaluate(arguments[0].Expression)!,
                ("EndsWith", "char") => 0 < text.Length && text[text.Length - 1] == (char)evaluate(arguments[0].Expression)!,
                ("StartsWith", "string") => CultureAffix(text, (string?)evaluate(arguments[0].Expression), atStart: true, invocation),
                ("EndsWith", "string") => CultureAffix(text, (string?)evaluate(arguments[0].Expression), atStart: false, invocation),
                ("StartsWith", "string,System.StringComparison") =>
                    text.StartsWith((string)evaluate(arguments[0].Expression)!, GetOrdinalComparison(arguments[1], model)),
                ("EndsWith", "string,System.StringComparison") =>
                    text.EndsWith((string)evaluate(arguments[0].Expression)!, GetOrdinalComparison(arguments[1], model)),
                ("Equals", "string?") or ("Equals", "string") => string.Equals(text, (string?)evaluate(arguments[0].Expression), StringComparison.Ordinal),
                _ => throw new UnsupportedSyntaxException(Messages.Get("UnsupportedMethodCall", invocation.Expression)),
            };
        }
        catch (ArgumentException ex)
        {
            // Substring の範囲外などは、実行時にも例外になる
            throw new GuestThrowException(null, ex.GetType().FullName, ex.ParamName, invocation);
        }
    }

    /// <summary>
    /// StringComparison を指定しない（カルチャで比べる）StartsWith・EndsWith を、どのカルチャでも結果が同じになる場合だけ計算する。
    /// 文字が ASCII の表示できる文字（カルチャによって無視される - と ' を除く）だけで、境目が2文字で1文字になる組の真ん中でなければ、
    /// 序数（Ordinal）で比べた結果と同じになる
    /// </summary>
    /// <param name="text">レシーバーの文字列</param>
    /// <param name="value">先頭・末尾にあるかを調べる文字列</param>
    /// <param name="atStart">StartsWith なら true、EndsWith なら false</param>
    /// <param name="invocation">呼び出し式</param>
    /// <returns>先頭・末尾にあれば true</returns>
    private static bool CultureAffix(string text, string? value, bool atStart, InvocationExpressionSyntax invocation)
    {
        if (value is null) throw new GuestThrowException(null, "System.ArgumentNullException", "value", invocation);
        if (!IsCultureNeutral(text) || !IsCultureNeutral(value)) throw new UnsupportedSyntaxException(Messages.Get("UnsupportedCultureComparison"));

        var matches = atStart ? text.StartsWith(value, StringComparison.Ordinal) : text.EndsWith(value, StringComparison.Ordinal);
        if (!matches || value.Length == 0 || value.Length == text.Length) return matches;

        var pair = atStart
            ? new string([value[value.Length - 1], text[value.Length]])
            : new string([text[text.Length - value.Length - 1], value[0]]);
        if (Contractions.Contains(pair.ToLowerInvariant())) throw new UnsupportedSyntaxException(Messages.Get("UnsupportedCultureComparison"));
        return true;
    }

    /// <summary>
    /// カルチャで比べても序数で比べた結果と変わらない文字（ASCII の表示できる文字。- と ' を除く）だけの文字列かを判定する
    /// </summary>
    /// <param name="text">文字列</param>
    /// <returns>変わらない文字だけならtrue</returns>
    private static bool IsCultureNeutral(string text)
    {
        return text.All(c => c is >= ' ' and <= '~' and not '-' and not '\'');
    }

    /// <summary>
    /// 詰め物（PadLeft / PadRight）の幅が上限以内かを確かめる（超える場合は評価しない）
    /// </summary>
    /// <param name="width">幅</param>
    /// <returns>幅</returns>
    private static int CheckWidth(int width)
    {
        return width <= MaxResultLength ? width : throw new UnsupportedSyntaxException(Messages.Get("UnsupportedLongString", width));
    }

    /// <summary>
    /// StringComparison の引数が Ordinal / OrdinalIgnoreCase の定数なら、その値を返す（カルチャに依存する比較は対象外）
    /// </summary>
    /// <param name="argument">StringComparison の引数</param>
    /// <param name="model">セマンティックモデル</param>
    /// <returns>比較の種類</returns>
    private static StringComparison GetOrdinalComparison(ArgumentSyntax argument, SemanticModel model)
    {
        var constant = model.GetConstantValue(argument.Expression);
        if (constant.Value is int value && (StringComparison)value is StringComparison.Ordinal or StringComparison.OrdinalIgnoreCase)
        {
            return (StringComparison)value;
        }

        throw new UnsupportedSyntaxException(Messages.Get("UnsupportedCultureComparison"));
    }
}
