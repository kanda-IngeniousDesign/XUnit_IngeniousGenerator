using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace XUnit_IngeniousGenerator.Core.Evaluation;

/// <summary>
/// int.TryParse・long.TryParse（文字列と out の2引数）を、どのカルチャでも結果が同じになる文字列のときだけ計算する
/// </summary>
internal static class NumberParsing
{
    /// <summary>
    /// 呼び出しが int.TryParse(string, out int)・long.TryParse(string, out long) かを判定する
    /// </summary>
    /// <param name="invocation">呼び出し式</param>
    /// <param name="model">セマンティックモデル</param>
    /// <param name="type">変換先の型</param>
    /// <returns>対象ならtrue</returns>
    public static bool IsTryParse(InvocationExpressionSyntax invocation, SemanticModel model, out SpecialType type)
    {
        type = SpecialType.None;
        if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol { Name: "TryParse", IsStatic: true, Parameters.Length: 2 } method) return false;
        if (method.Parameters[0].Type.SpecialType != SpecialType.System_String || method.Parameters[1].RefKind != RefKind.Out) return false;

        type = method.ContainingType.SpecialType;
        return type is SpecialType.System_Int32 or SpecialType.System_Int64;
    }

    /// <summary>
    /// 文字列を数値に変換する。前後の空白と ASCII の数字だけなら変換し、ほかの ASCII の文字を含むなら失敗にする
    /// （符号や ASCII 以外の文字は、カルチャの設定で受け付けるかが変わるため対象外）
    /// </summary>
    /// <param name="text">文字列</param>
    /// <param name="type">変換先の型</param>
    /// <returns>変換できたかと、out に入る値</returns>
    public static (bool Success, object Value) Parse(string? text, SpecialType type)
    {
        object zero = type == SpecialType.System_Int32 ? 0 : 0L;
        if (text is null) return (false, zero);
        if (text.Any(c => c > '~' || (c < ' ' && c is not (>= '\t' and <= '\r'))))
        {
            throw new UnsupportedSyntaxException(Messages.Get("UnsupportedCultureParse"));
        }

        var trimmed = text.Trim('\t', '\n', '\v', '\f', '\r', ' ');
        if (0 < trimmed.Length && trimmed[0] is '+' or '-') throw new UnsupportedSyntaxException(Messages.Get("UnsupportedCultureParse"));
        if (trimmed.Length == 0 || !trimmed.All(c => c is >= '0' and <= '9')) return (false, zero);

        // 桁あふれは、実行時と同じく失敗（out は 0）
        return type == SpecialType.System_Int32
            ? int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? (true, i) : (false, zero)
            : long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var l) ? (true, l) : (false, zero);
    }
}
