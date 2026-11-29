using XUnit_IngeniousGenerator.Core.Evaluation;
using XUnit_IngeniousGenerator.Core.Guards;
using XUnit_IngeniousGenerator.Core.Values;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace XUnit_IngeniousGenerator.Core.Generation;

/// <summary>
/// 戻り値テストを計画する（静的に計算できれば期待値をリテラルで書き、できなければ実行結果を Verify で記録する）
/// </summary>
internal sealed class ReturnValueTestPlanner
{
    private const string TasksNamespace = "System.Threading.Tasks";

    private readonly GenerationContext _context;

    /// <summary>
    /// 計画を立てる準備をする
    /// </summary>
    /// <param name="context">生成の情報</param>
    public ReturnValueTestPlanner(GenerationContext context)
    {
        _context = context;
    }

    /// <summary>
    /// 型が境界値の入力・計算した期待値として扱えるか（int, long, double, decimal, bool, string）を判定する
    /// </summary>
    /// <param name="type">型</param>
    /// <returns>扱えるならtrue</returns>
    public static bool IsSupportedType(ITypeSymbol type)
    {
        // コレクションは、要素が基本の型・列挙型のもの（期待値を書いて Assert.Equal で要素ごとに比べられる）
        return DataTypes.IsPrimitive(type) || DataTypes.IsEnum(type)
            || (DataTypes.TryGetCollectionElement(type, out var element) && (DataTypes.IsPrimitive(element) || DataTypes.IsEnum(element)));
    }

    /// <summary>
    /// メソッド1つ分の戻り値テストを計画する
    /// </summary>
    /// <param name="member">メソッド</param>
    /// <param name="declaration">メソッドの宣言</param>
    /// <param name="model">セマンティックモデル</param>
    /// <param name="guards">先頭のガード</param>
    /// <param name="display">レポート用の表示名</param>
    /// <returns>戻り値テスト（作らない場合はnull）</returns>
    public PlannedTest? Plan(IMethodSymbol member, BaseMethodDeclarationSyntax declaration, SemanticModel model, MemberGuards guards, string display)
    {
        if (member.MethodKind != MethodKind.Ordinary) return null;

        // ファイル・DB・通信などは環境によって失敗するため、テストを作らずにUIオーケストレーター側へ回す
        var dependency = ExternalDependencyDetector.Find(declaration, model);
        if (dependency is { NonDeterministic: false })
        {
            _context.NotGeneratableItems.Add($"{display}: {Messages.Get("ExternalDependencyNotTested", dependency.Value.Reason)}");
            return null;
        }

        // 戻り値がない、または時刻・乱数で戻り値が変わるメソッドは、境界値の入力で例外が出ないことだけを確かめる
        var checksOnlyNoThrow = member.ReturnsVoid || IsTaskWithoutResult(member.ReturnType) || dependency is not null;

        // 作れずに null を渡した依存を使う関数は、テストを実行すると NullReferenceException になるため作らない
        if (NullDependencyDetector.FindUsed(declaration, model, _context.Instance, _context.Compilation) is { } nullDependency)
        {
            var hint = _context.Options.UseMoq ? string.Empty : Messages.Get("MoqHint");
            return Manual(display, Messages.Get("NullDependencyUsed", nullDependency.Name, hint), checksOnlyNoThrow);
        }
        var inputs = BoundaryInputGenerator.Generate(
            member, declaration, model, guards, _context.Options.UseMoq, varyCollections: true, out var failedParameter,
            construct: _context.Constructor.CreateDependency, instance: _context.Instance);
        if (inputs is null)
        {
            var hint = _context.Options.UseMoq ? string.Empty : Messages.Get("MoqHint");
            return Manual(display, Messages.Get("CannotCreateArgument", failedParameter!.Name, hint), checksOnlyNoThrow);
        }

        if (checksOnlyNoThrow) return PlanNoThrow(member, display, dependency, inputs);

        var reason = GetStaticReason(member, inputs);
        if (reason is null)
        {
            var computed = TryCompute(member, declaration, model, inputs, out reason);
            if (computed is not null || reason is null) return computed;
        }

        return PlanSnapshot(member, declaration, model, guards, display, inputs, reason);
    }

    /// <summary>
    /// 例外が出ないことを確かめるテストを計画する（時刻・乱数を使う場合は、レポートの「生成不可」にも載せる）
    /// </summary>
    /// <param name="member">メソッド</param>
    /// <param name="display">レポート用の表示名</param>
    /// <param name="dependency">時刻・乱数などの外部依存（なければnull）</param>
    /// <param name="inputs">テストの入力</param>
    /// <returns>例外が出ないことを確かめるテスト</returns>
    private NoThrowTestCase PlanNoThrow(IMethodSymbol member, string display, (bool NonDeterministic, string Reason)? dependency, BoundaryInputs inputs)
    {
        if (dependency is not null)
        {
            _context.NotGeneratableItems.Add($"{display}: {Messages.Get("ExternalDependencyNoThrowOnly", dependency.Value.Reason)}");
        }

        var suffix = inputs.DataParameters.Count == 0 ? "_DefaultInputs_DoesNotThrow" : "_BoundaryValues_DoesNotThrow";
        return new NoThrowTestCase(member, MemberDisplay.GetTestName(member) + suffix, inputs);
    }

    /// <summary>
    /// 戻り値を静的に計算できない関数のテストを計画する（Verify があればスナップショット、なければ要手動）
    /// </summary>
    /// <param name="member">メソッド</param>
    /// <param name="declaration">メソッドの宣言</param>
    /// <param name="model">セマンティックモデル</param>
    /// <param name="guards">先頭のガード</param>
    /// <param name="display">レポート用の表示名</param>
    /// <param name="inputs">テストの入力</param>
    /// <param name="reason">計算できない理由</param>
    /// <returns>スナップショットのテスト、または要手動</returns>
    private PlannedTest? PlanSnapshot(
        IMethodSymbol member, BaseMethodDeclarationSyntax declaration, SemanticModel model, MemberGuards guards, string display, BoundaryInputs inputs, string? reason)
    {
        if (!_context.Options.UseVerify)
        {
            return Manual(display, Messages.Get("ReturnNotComputable", reason));
        }

        // スナップショットは、入力ごとの記録ファイル名が重ならないよう、コレクションを空・null に変えない入力で作り直す
        inputs = BoundaryInputGenerator.Generate(
            member, declaration, model, guards, _context.Options.UseMoq, varyCollections: false, out _,
            construct: _context.Constructor.CreateDependency, instance: _context.Instance) ?? inputs;
        var testName = inputs.DataParameters.Count == 0
            ? $"{MemberDisplay.GetTestName(member)}_DefaultInputs_MatchesSnapshot"
            : $"{MemberDisplay.GetTestName(member)}_BoundaryValues_MatchesSnapshot";
        return new SnapshotTestCase(member, testName, inputs, reason!);
    }

    /// <summary>
    /// 静的な計算の対象外となる理由を返す（引数・戻り値の型で判断できるもの）
    /// </summary>
    /// <param name="member">メソッド</param>
    /// <param name="inputs">テストの入力</param>
    /// <returns>対象外の理由（計算を試せる場合はnull）</returns>
    private static string? GetStaticReason(IMethodSymbol member, BoundaryInputs inputs)
    {
        var structured = inputs.DataParameters.FirstOrDefault(
            p => p.RefKind != RefKind.Out && !IsSupportedType(p.Type) && !ObjectTypes.TryGetShape(p.Type, out _, out _) && !DataTypes.TryGetCollectionElement(p.Type, out _));
        if (structured is not null)
        {
            return Messages.Get("ParameterTypeNotComputable", structured.Name, structured.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
        }

        if (0 < inputs.FixedValues.Count)
        {
            var parameter = inputs.FixedValues.Keys.First();
            return Messages.Get("ParameterTypeNotComputable", parameter.Name, parameter.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
        }

        if (!IsSupportedType(member.ReturnType)) return Messages.Get("ReturnType", member.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
        return null;
    }

    /// <summary>
    /// 境界値の入力ごとに戻り値を静的に計算する
    /// </summary>
    /// <param name="member">メソッド</param>
    /// <param name="declaration">メソッドの宣言</param>
    /// <param name="model">セマンティックモデル</param>
    /// <param name="inputs">テストの入力（すべての引数が境界値の対象）</param>
    /// <param name="reason">計算できない場合の理由（計算できた、またはすべて例外になった場合はnull）</param>
    /// <returns>戻り値テスト（計算できない、またはすべて例外になった場合はnull）</returns>
    private ReturnValueTestCase? TryCompute(
        IMethodSymbol member, BaseMethodDeclarationSyntax declaration, SemanticModel model, BoundaryInputs inputs, out string? reason)
    {
        // 判定の成立・不成立や、複合条件の要素ごとの変化が足りなければ、それを満たす入力を加える
        var candidates = inputs.Rows;
        IReadOnlyList<string> uncovered = [];
        if (ConditionCoverageSearch.Enabled) candidates = ImproveCoverage(member, declaration, model, candidates, out uncovered);

        var rows = new List<(IReadOnlyList<object?>, object?)>(candidates.Count);
        var thrown = new List<object?[]>();
        foreach (var input in candidates)
        {
            var result = MethodInterpreter.Evaluate(declaration, model, member, input, _context.Instance);
            reason = NotComputableReason(result);
            if (reason is not null) return null;

            // 例外になる入力は、例外テストの対象のため戻り値テストには含めない（実行時の例外は、あとで例外テストにする）
            if (result.Kind == EvaluationKind.Threw) thrown.Add(input);
            if (result.Kind != EvaluationKind.Returned) continue;

            // 列挙型の戻り値は、評価では整数で持つため、期待値に書けるメンバー（Rank.Gold など）に戻す
            var value = ToExpectedValue(member.ReturnType, result.Value);
            if (value is null)
            {
                reason = Messages.Get("UnsupportedEnumValue");
                return null;
            }

            rows.Add((input, value));
        }

        reason = null;
        return rows.Count == 0 ? null : new ReturnValueTestCase(member, $"{MemberDisplay.GetTestName(member)}_BoundaryValues_ReturnsExpected", rows, thrown, uncovered);
    }

    /// <summary>
    /// 評価の結果から、戻り値を期待値にできない理由を返す（計算できない、null、NaN・無限大）
    /// </summary>
    /// <param name="result">評価の結果</param>
    /// <returns>理由（期待値にできる、または例外になった場合はnull）</returns>
    private static string? NotComputableReason(EvaluationResult result)
    {
        return result switch
        {
            { Kind: EvaluationKind.Unsupported } => result.Reason,
            { Kind: EvaluationKind.Returned, Value: null } => Messages.Get("ReturnsNull"),
            { Kind: EvaluationKind.Returned, Value: double d } when double.IsNaN(d) || double.IsInfinity(d) => Messages.Get("ReturnsNaN"),
            _ => null,
        };
    }

    /// <summary>
    /// 条件の網羅が足りなければ、それを満たす入力を加える（関数の中の数値・文字列の定数を候補に使う）
    /// </summary>
    /// <param name="member">メソッド</param>
    /// <param name="declaration">メソッドの宣言</param>
    /// <param name="model">セマンティックモデル</param>
    /// <param name="candidates">入力</param>
    /// <param name="uncovered">探しても見つからなかった入力の説明</param>
    /// <returns>入力</returns>
    private IReadOnlyList<object?[]> ImproveCoverage(
        IMethodSymbol member, BaseMethodDeclarationSyntax declaration, SemanticModel model, IReadOnlyList<object?[]> candidates, out IReadOnlyList<string> uncovered)
    {
        var literals = declaration.DescendantNodes().OfType<LiteralExpressionSyntax>().Select(l => model.GetConstantValue(l)).Where(c => c.HasValue).ToList();
        var constants = literals.Where(c => c.Value is int or long)
            .Select(c => System.Convert.ToInt64(c.Value, System.Globalization.CultureInfo.InvariantCulture)).Distinct().ToList();
        var texts = literals.Where(c => c.Value is string { Length: > 0 }).Select(c => (string)c.Value!).Distinct().Take(10).ToList();
        var fixedColumns = new HashSet<int>(member.Parameters.Where(p => p.RefKind == RefKind.Out).Select(p => p.Ordinal));
        return ConditionCoverageSearch.Improve(candidates, constants, fixedColumns, texts, input =>
        {
            var tracker = new ConditionTracker();
            var evaluated = MethodInterpreter.Evaluate(declaration, model, member, input, _context.Instance, tracker);
            return (evaluated, tracker.Observations);
        }, out uncovered);
    }

    /// <summary>
    /// 評価の結果を、期待値に書ける値にする（列挙型は、整数からメンバーに戻す）
    /// </summary>
    /// <param name="returnType">戻り値の型</param>
    /// <param name="value">評価の結果</param>
    /// <returns>期待値（列挙型のメンバーに当たらなければnull）</returns>
    internal static object? ToExpectedValue(ITypeSymbol returnType, object? value)
    {
        // コレクションは、要素ごとに期待値に書ける値にする
        if (value is ListValue list)
        {
            return DataTypes.TryGetCollectionElement(returnType, out var element) ? list.ToCollectionValue(returnType, element, ToExpectedValue) : null;
        }

        if (!DataTypes.IsEnum(returnType) || value is not (int or long)) return value;

        var number = System.Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
        var field = returnType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(f => f.HasConstantValue && System.Convert.ToInt64(f.ConstantValue, System.Globalization.CultureInfo.InvariantCulture) == number);
        return field is null ? null : new EnumMemberValue(returnType, field.Name);
    }

    /// <summary>
    /// 値を持たない Task / ValueTask かを判定する（記録する戻り値がない）
    /// </summary>
    /// <param name="type">戻り値の型</param>
    /// <returns>値を持たない Task / ValueTask ならtrue</returns>
    private static bool IsTaskWithoutResult(ITypeSymbol type)
    {
        return type is INamedTypeSymbol { Name: "Task" or "ValueTask", IsGenericType: false } named
            && named.ContainingNamespace?.ToDisplayString() == TasksNamespace;
    }

    /// <summary>
    /// 要手動として記録し、テストは作らない
    /// </summary>
    /// <param name="display">レポート用の表示名</param>
    /// <param name="reason">理由</param>
    /// <param name="checksOnlyNoThrow">例外が出ないことの確認か（false なら戻り値テスト）</param>
    /// <returns>常にnull</returns>
    private PlannedTest? Manual(string display, string reason, bool checksOnlyNoThrow = false)
    {
        var kind = checksOnlyNoThrow ? Messages.Get("KindNoThrow") : Messages.Get("KindReturnValue");
        _context.ManualItems.Add($"{display}: {kind}: {reason}");
        return null;
    }
}
