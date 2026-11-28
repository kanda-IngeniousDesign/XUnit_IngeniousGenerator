using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace XUnit_IngeniousGenerator.Core.Evaluation;

/// <summary>
/// 入力だけで結果が決まる標準のメソッド・プロパティを評価する
/// </summary>
internal static class KnownMethods
{
    /// <summary>
    /// 標準メソッド（string.IsNullOrEmpty, Math.Abs など）の呼び出しを評価する
    /// </summary>
    /// <param name="invocation">呼び出し式</param>
    /// <param name="model">セマンティックモデル</param>
    /// <param name="evaluate">引数を評価する処理</param>
    /// <returns>呼び出しの結果</returns>
    public static object? Invoke(InvocationExpressionSyntax invocation, SemanticModel model, Func<ExpressionSyntax, object?> evaluate)
    {
        if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method)
        {
            throw new UnsupportedSyntaxException(Messages.Get("UnsupportedMethodCall", invocation.Expression));
        }

        if (TemporalMethods.TryInvoke(invocation, method, evaluate, out var temporal)) return temporal;

        // 整数・bool・char・列挙型の ToString() は、カルチャに依存しない文字列にする
        if (!method.IsStatic && method.Name == nameof(ToString) && method.Parameters.Length == 0
            && invocation.Expression is MemberAccessExpressionSyntax target && method.ContainingType.SpecialType != SpecialType.System_String)
        {
            return TextFormatting.ToText(evaluate(target.Expression), model.GetTypeInfo(target.Expression).Type);
        }

        if (method.IsStatic && method.ContainingType.SpecialType == SpecialType.System_String
            && TextFormatting.TryInvokeStringStatic(method.Name, invocation, model, evaluate, out var formatted))
        {
            return formatted;
        }

        if (!method.IsStatic)
        {
            if (method.ContainingType.SpecialType != SpecialType.System_String || invocation.Expression is not MemberAccessExpressionSyntax receiver)
            {
                throw new UnsupportedSyntaxException(Messages.Get("UnsupportedMethodCall", invocation.Expression));
            }

            // null のメソッド呼び出しは実行時に NullReferenceException になる
            var text = evaluate(receiver.Expression) as string
                ?? throw new GuestThrowException(null, "System.NullReferenceException", null, invocation);
            return StringMethods.Invoke(text, method, invocation, model, evaluate);
        }

        var arguments = invocation.ArgumentList.Arguments.Select(a => evaluate(a.Expression)).ToList();
        if (PathMethods.TryInvoke(method, arguments, invocation, out var path)) return path;

        return (method.ContainingType.ToDisplayString(), method.Name, arguments.Count) switch
        {
            ("string", "IsNullOrEmpty", 1) => string.IsNullOrEmpty((string?)arguments[0]),
            ("string", "IsNullOrWhiteSpace", 1) => string.IsNullOrWhiteSpace((string?)arguments[0]),
            ("System.Math", "Abs", 1) => Abs(arguments[0]),
            ("System.Math", "Max", 2) => ClrOperations.CompareNumbers(arguments[0]!, arguments[1]!) < 0 ? arguments[1] : arguments[0],
            ("System.Math", "Min", 2) => ClrOperations.CompareNumbers(arguments[1]!, arguments[0]!) < 0 ? arguments[1] : arguments[0],
            ("System.Math", "Clamp", 3) => Clamp(arguments[0]!, arguments[1]!, arguments[2]!),
            ("System.Math", "Floor", 1) => Rounding(arguments[0], Math.Floor, Math.Floor),
            ("System.Math", "Ceiling", 1) => Rounding(arguments[0], Math.Ceiling, Math.Ceiling),
            ("System.Math", "Round", 1) => Rounding(arguments[0], Math.Round, Math.Round),
            ("System.Math", "Round", 2 or 3) => Round(method, arguments, invocation),
            ("string", "Equals", 2) when method.Parameters[0].Type.SpecialType == SpecialType.System_String =>
                string.Equals((string?)arguments[0], (string?)arguments[1], StringComparison.Ordinal),
            _ => throw new UnsupportedSyntaxException(Messages.Get("UnsupportedMethodCall", invocation.Expression)),
        };
    }

    /// <summary>
    /// 標準のプロパティ（string.Length）を評価する
    /// </summary>
    /// <param name="memberAccess">メンバーアクセス式</param>
    /// <param name="model">セマンティックモデル</param>
    /// <param name="evaluate">レシーバーを評価する処理</param>
    /// <returns>プロパティの値</returns>
    public static object? ReadMember(MemberAccessExpressionSyntax memberAccess, SemanticModel model, Func<ExpressionSyntax, object?> evaluate)
    {
        if (TemporalMethods.TryReadMember(memberAccess, model.GetSymbolInfo(memberAccess).Symbol, evaluate, out var temporal)) return temporal;
        if (model.GetSymbolInfo(memberAccess).Symbol is IFieldSymbol { Name: nameof(string.Empty), ContainingType.SpecialType: SpecialType.System_String }) return string.Empty;
        if (PathMethods.TryReadField(model.GetSymbolInfo(memberAccess).Symbol, out var separator)) return separator;

        if (model.GetSymbolInfo(memberAccess).Symbol is IPropertySymbol { Name: "Length", ContainingType.SpecialType: SpecialType.System_String })
        {
            // null の Length は実行時に NullReferenceException になる
            return evaluate(memberAccess.Expression) is string s
                ? s.Length
                : throw new GuestThrowException(null, "System.NullReferenceException", null, memberAccess);
        }

        // List・配列の要素数（list.Count・array.Length）
        if (model.GetSymbolInfo(memberAccess).Symbol is IPropertySymbol { Name: "Count" or "Length", IsStatic: false })
        {
            var receiver = evaluate(memberAccess.Expression);
            if (receiver is null) throw new GuestThrowException(null, "System.NullReferenceException", null, memberAccess);
            if (CollectionMethods.TryReadMember(receiver, memberAccess.Name.Identifier.ValueText, out var count)) return count;
        }

        throw new UnsupportedSyntaxException(Messages.Get("UnsupportedMember", memberAccess));
    }

    /// <summary>
    /// Math.Floor / Ceiling / Round を double・decimal ごとに評価する（Round は C# と同じく偶数丸め）
    /// </summary>
    /// <param name="value">値</param>
    /// <param name="forDouble">double の場合の計算</param>
    /// <param name="forDecimal">decimal の場合の計算</param>
    /// <returns>計算結果</returns>
    private static object Rounding(object? value, Func<double, double> forDouble, Func<decimal, decimal> forDecimal)
    {
        return value switch
        {
            double d => forDouble(d),
            decimal m => forDecimal(m),
            _ => throw new UnsupportedSyntaxException(Messages.Get("UnsupportedMathRounding")),
        };
    }

    /// <summary>
    /// 桁数・丸め方を指定した Math.Round を評価する（引数の型で、桁数（int）と丸め方（MidpointRounding）を見分ける）
    /// </summary>
    /// <param name="method">呼び出すメソッド</param>
    /// <param name="arguments">評価した引数</param>
    /// <param name="invocation">呼び出し式</param>
    /// <returns>丸めた値</returns>
    private static object Round(IMethodSymbol method, List<object?> arguments, InvocationExpressionSyntax invocation)
    {
        var digits = 0;
        var mode = MidpointRounding.ToEven;
        for (var i = 1; i < arguments.Count; i++)
        {
            if (method.Parameters[i].Type.SpecialType == SpecialType.System_Int32 && arguments[i] is int value)
            {
                digits = value;
            }
            else if (method.Parameters[i].Type.TypeKind == TypeKind.Enum && arguments[i] is int or MidpointRounding)
            {
                mode = (MidpointRounding)System.Convert.ToInt32(arguments[i], System.Globalization.CultureInfo.InvariantCulture);
            }
            else
            {
                throw new UnsupportedSyntaxException(Messages.Get("UnsupportedMathRounding"));
            }
        }

        // ToZero などの丸め方は、計算する側（.NET Standard 2.0）にないため対象外
        if (mode is not (MidpointRounding.ToEven or MidpointRounding.AwayFromZero))
        {
            throw new UnsupportedSyntaxException(Messages.Get("UnsupportedMathRoundingMode"));
        }

        switch (arguments[0])
        {
            case decimal m:
                if (digits is < 0 or > 28) throw new GuestThrowException(null, "System.ArgumentOutOfRangeException", "decimals", invocation);
                return Math.Round(m, digits, mode);
            case double d:
                if (digits is < 0 or > 15) throw new GuestThrowException(null, "System.ArgumentOutOfRangeException", "digits", invocation);
                return RoundDouble(d, digits, mode);
            default:
                throw new UnsupportedSyntaxException(Messages.Get("UnsupportedMathRounding"));
        }
    }

    /// <summary>
    /// double の Math.Round を、テストを実行する .NET と同じ手順で計算する
    /// （.NET Framework と .NET では AwayFromZero の計算方法が違うため、IDE の中の Math.Round には任せない）
    /// </summary>
    /// <param name="value">値</param>
    /// <param name="digits">小数点以下の桁数</param>
    /// <param name="mode">丸め方</param>
    /// <returns>丸めた値</returns>
    private static double RoundDouble(double value, int digits, MidpointRounding mode)
    {
        if (1e16 <= Math.Abs(value) || double.IsNaN(value)) return value;

        double[] powers = [1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15];
        var scaled = value * powers[digits];

        // 0.5 のすぐ下の値（BitDecrement(0.5)）を、元の値と同じ符号で足して切り捨てる
        const double justBelowHalf = 0.49999999999999994;
        var rounded = mode == MidpointRounding.ToEven
            ? Math.Round(scaled)
            : Math.Truncate(scaled + (BitConverter.DoubleToInt64Bits(scaled) < 0 ? -justBelowHalf : justBelowHalf));
        return rounded / powers[digits];
    }

    /// <summary>
    /// Math.Clamp を評価する（min が max より大きい場合、実行時は ArgumentException になるが、ここでは計算の対象外にする）
    /// </summary>
    /// <param name="value">値</param>
    /// <param name="min">下限</param>
    /// <param name="max">上限</param>
    /// <returns>下限と上限の間に収めた値</returns>
    private static object Clamp(object value, object min, object max)
    {
        if (0 < ClrOperations.CompareNumbers(min, max)) throw new UnsupportedSyntaxException(Messages.Get("UnsupportedMathClamp"));
        if (ClrOperations.CompareNumbers(value, min) < 0) return min;
        return 0 < ClrOperations.CompareNumbers(value, max) ? max : value;
    }

    /// <summary>
    /// Math.Abs を型ごとに評価する（int.MinValue などは実行時と同じく例外になる）
    /// </summary>
    /// <param name="value">値</param>
    /// <returns>絶対値</returns>
    private static object Abs(object? value)
    {
        return value switch
        {
            int i => Math.Abs(i),
            long l => Math.Abs(l),
            double d => Math.Abs(d),
            decimal m => Math.Abs(m),
            _ => throw new UnsupportedSyntaxException(Messages.Get("UnsupportedMathAbs")),
        };
    }
}
