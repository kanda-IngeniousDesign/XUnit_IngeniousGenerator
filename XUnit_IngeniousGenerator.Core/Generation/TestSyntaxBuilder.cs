using XUnit_IngeniousGenerator.Core.Values;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace XUnit_IngeniousGenerator.Core.Generation;

/// <summary>
/// テストクラスのメンバー（Sutフィールド・テストメソッド）の構文を組み立てる
/// </summary>
internal sealed class TestSyntaxBuilder
{
    /// <summary>テスト対象のインスタンスを持つフィールド名</summary>
    public const string SutFieldName = "_sut";

    private const string TasksNamespace = "System.Threading.Tasks";

    private readonly INamedTypeSymbol _targetType;
    private readonly ValueRenderer _renderer;

    /// <summary>
    /// 構文の組み立てを準備する
    /// </summary>
    /// <param name="targetType">テスト対象のクラス</param>
    /// <param name="renderer">値・型の出力と名前空間の収集</param>
    public TestSyntaxBuilder(INamedTypeSymbol targetType, ValueRenderer renderer)
    {
        _targetType = targetType;
        _renderer = renderer;
    }

    /// <summary>
    /// private readonly T _sut = new T(...); を作る
    /// </summary>
    /// <param name="sut">テスト対象のインスタンスの作り方</param>
    /// <returns>フィールド宣言</returns>
    public FieldDeclarationSyntax BuildSutField(SutPlan sut)
    {
        var creation = ObjectCreationExpression(_renderer.RenderType(_targetType))
            .WithArgumentList(BuildArguments(sut.Constructor!, sut.Arguments));
        var declarator = VariableDeclarator(SutFieldName).WithInitializer(EqualsValueClause(creation));

        return FieldDeclaration(VariableDeclaration(_renderer.RenderType(_targetType)).AddVariables(declarator))
            .AddModifiers(Token(SyntaxKind.PrivateKeyword), Token(SyntaxKind.ReadOnlyKeyword));
    }

    /// <summary>
    /// 例外テストのメソッドを作る
    /// </summary>
    /// <param name="test">例外テストの内容</param>
    /// <returns>テストメソッドの宣言</returns>
    public MethodDeclarationSyntax BuildExceptionTest(ExceptionTestCase test)
    {
        var arguments = BuildArguments(test.Member, test.Arguments);
        return BuildThrowsTest(test.Member, test.TestName, test.ExceptionType, test.ParamName, arguments);
    }

    /// <summary>
    /// テストしていない関数を一覧に載せる、中身が空のスキップのテストを作る
    /// （[Fact(Skip = "未テスト: 理由")] public void 名前_NotTested() { }）
    /// </summary>
    /// <param name="test">スキップのテストの内容</param>
    /// <returns>テストメソッドの宣言</returns>
    public MethodDeclarationSyntax BuildNotTestedTest(NotTestedTestCase test)
    {
        var reason = Messages.OneLine(Messages.Get("NotTestedPrefix") + string.Join(" / ", test.Reasons));
        var skip = AttributeArgument(LiteralExpression(SyntaxKind.StringLiteralExpression, Literal(reason)))
            .WithNameEquals(NameEquals(IdentifierName("Skip")));
        return MethodDeclaration(PredefinedType(Token(SyntaxKind.VoidKeyword)), test.TestName)
            .AddModifiers(Token(SyntaxKind.PublicKeyword))
            .AddAttributeLists(AttributeList(SingletonSeparatedList(Attribute(IdentifierName("Fact"), AttributeArgumentList(SingletonSeparatedList(skip))))))
            .WithBody(Block());
    }

    /// <summary>
    /// 静的な評価で例外になると分かった入力の例外テストを作る（入力はテストデータの値をそのまま渡す）
    /// </summary>
    /// <param name="test">例外テストの内容</param>
    /// <returns>テストメソッドの宣言</returns>
    public MethodDeclarationSyntax BuildComputedExceptionTest(ComputedExceptionTestCase test)
    {
        var withCast = MemberDisplay.HasSameArityOverload(test.Member);
        var arguments = ArgumentList(SeparatedList(test.Member.Parameters.Select((p, i) =>
        {
            // null 非許容の引数にも渡せるよう、null は null! にする
            var value = test.Inputs[i] is null
                ? PostfixUnaryExpression(SyntaxKind.SuppressNullableWarningExpression, LiteralExpression(SyntaxKind.NullLiteralExpression))
                : _renderer.RenderData(test.Inputs[i]);
            return Argument(withCast ? CastExpression(_renderer.RenderType(p.Type), value) : value);
        })));
        return BuildThrowsTest(test.Member, test.TestName, test.ExceptionType, test.ParamName, arguments);
    }

    /// <summary>
    /// Assert.Throws（必要なら ParamName の確認も）を行うテストメソッドを作る
    /// </summary>
    /// <param name="member">テスト対象のメソッド・コンストラクタ</param>
    /// <param name="testName">テストメソッド名</param>
    /// <param name="exceptionType">期待する例外の型</param>
    /// <param name="paramName">期待する ParamName（確定できなければnull）</param>
    /// <param name="arguments">呼び出しの引数</param>
    /// <returns>テストメソッドの宣言</returns>
    private MethodDeclarationSyntax BuildThrowsTest(
        IMethodSymbol member, string testName, INamedTypeSymbol exceptionType, string? paramName, ArgumentListSyntax arguments)
    {
        var awaitKind = GetAwaitKind(member);
        var isAsync = awaitKind != AwaitKind.None;
        var assertion = BuildThrowsAssertion(member, exceptionType, arguments, awaitKind);

        var statements = new List<StatementSyntax>(2);
        if (paramName is not null && InheritsArgumentException(exceptionType))
        {
            // ParamName まで確認し、別の引数のガードで同じ例外型が投げられた場合に誤って成功しないようにする
            statements.Add(LocalDeclarationStatement(VariableDeclaration(IdentifierName("var"))
                .AddVariables(VariableDeclarator("exception").WithInitializer(EqualsValueClause(assertion)))));
            statements.Add(ExpressionStatement(InvocationExpression(
                AssertMember(IdentifierName("Equal")),
                ArgumentList(SeparatedList([
                    Argument(LiteralExpression(SyntaxKind.StringLiteralExpression, Literal(paramName))),
                    Argument(MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, IdentifierName("exception"), IdentifierName("ParamName")))])))));
        }
        else
        {
            statements.Add(ExpressionStatement(assertion));
        }

        if (isAsync) _renderer.AddNamespace(TasksNamespace);
        var method = MethodDeclaration(
                isAsync ? IdentifierName("Task") : PredefinedType(Token(SyntaxKind.VoidKeyword)),
                testName)
            .AddAttributeLists(AttributeList(SingletonSeparatedList(Attribute(IdentifierName("Fact")))))
            .AddModifiers(Token(SyntaxKind.PublicKeyword))
            .WithBody(Block(statements));

        return isAsync ? method.AddModifiers(Token(SyntaxKind.AsyncKeyword)) : method;
    }

    /// <summary>
    /// Assert.Throws&lt;T&gt;(() =&gt; ...) または await Assert.ThrowsAsync&lt;T&gt;(() =&gt; ...) を作る
    /// </summary>
    /// <param name="member">テスト対象のメソッド・コンストラクタ</param>
    /// <param name="exceptionType">期待する例外の型</param>
    /// <param name="arguments">呼び出しの引数</param>
    /// <param name="awaitKind">戻り値の待機の種類</param>
    /// <returns>アサーションの式</returns>
    private ExpressionSyntax BuildThrowsAssertion(IMethodSymbol member, INamedTypeSymbol exceptionType, ArgumentListSyntax arguments, AwaitKind awaitKind)
    {
        var call = BuildCall(member, arguments);

        // ValueTask は Func<Task> に渡せないため、async ラムダで待機して Task にする
        LambdaExpressionSyntax lambda = awaitKind == AwaitKind.ValueTask
            ? ParenthesizedLambdaExpression(AwaitExpression(call)).WithAsyncKeyword(Token(SyntaxKind.AsyncKeyword))
            : ParenthesizedLambdaExpression(call);

        var throws = GenericName(awaitKind == AwaitKind.None ? "Throws" : "ThrowsAsync")
            .WithTypeArgumentList(TypeArgumentList(SingletonSeparatedList(_renderer.RenderType(exceptionType))));
        var invocation = InvocationExpression(AssertMember(throws), ArgumentList(SingletonSeparatedList(Argument(lambda))));

        return awaitKind == AwaitKind.None ? invocation : AwaitExpression(invocation);
    }

    /// <summary>
    /// 戻り値テスト（[Theory] と、境界値ごとの InlineData または MemberData）を作る
    /// </summary>
    /// <param name="test">戻り値テストの内容</param>
    /// <returns>テストメソッド（decimal を含む場合はテストデータのプロパティも）</returns>
    public IEnumerable<MemberDeclarationSyntax> BuildReturnValueTest(ReturnValueTestCase test)
    {
        var member = test.Member;
        var expectedName = member.Parameters.Any(p => p.Name == "expected") ? "expectedResult" : "expected";

        // null を渡す行がある引数（型の端の値）は、テストの引数を null 許容にし、呼び出しでは null 許容の警告を抑止する
        var nullable = GetNullColumns(test);
        var inputTypes = member.Parameters.Select((p, i) => nullable[i] ? p.Type.WithNullableAnnotation(NullableAnnotation.Annotated) : p.Type).ToList();
        var assertion = ExpressionStatement(InvocationExpression(
            AssertMember(IdentifierName("Equal")),
            ArgumentList(SeparatedList([Argument(IdentifierName(expectedName)), Argument(BuildCall(member, ReturnValueArguments(member, nullable)))]))));

        var method = MethodDeclaration(PredefinedType(Token(SyntaxKind.VoidKeyword)), test.TestName)
            .AddModifiers(Token(SyntaxKind.PublicKeyword))
            .AddParameterListParameters([.. ReturnValueParameters(member, inputTypes, expectedName)])
            .WithBody(Block(assertion));

        var columnTypes = inputTypes.Where((_, i) => IsInputColumn(member.Parameters[i])).Append(member.ReturnType).ToList();
        IReadOnlyList<IParameterSymbol> columns = member.Parameters;
        var rows = InputColumnsOnly(columns, test.Rows.Select(r => (IReadOnlyList<object?>)r.Inputs.Append(r.Expected).ToList()))
            .Select(r => r.ToList()).ToList();
        var members = WithTheoryData(method, MemberDisplay.GetTestName(member) + "_BoundaryValues", columnTypes, rows);
        return test.Uncovered.Count == 0 ? members : WithUncoveredComment(members, test.Uncovered);
    }

    /// <summary>
    /// 戻り値テストの引数（入力の列と期待値）を作る
    /// </summary>
    /// <param name="member">テスト対象のメソッド</param>
    /// <param name="inputTypes">引数ごとの型（null を渡す列は null 許容）</param>
    /// <param name="expectedName">期待値の引数の名前</param>
    /// <returns>引数</returns>
    private IEnumerable<ParameterSyntax> ReturnValueParameters(IMethodSymbol member, List<ITypeSymbol> inputTypes, string expectedName)
    {
        return member.Parameters
            .Select((p, i) => (p, i))
            .Where(x => IsInputColumn(x.p))
            .Select(x => Parameter(Identifier(EscapeIdentifier(x.p.Name))).WithType(_renderer.RenderType(inputTypes[x.i])))
            .Append(Parameter(Identifier(expectedName)).WithType(_renderer.RenderType(member.ReturnType)));
    }

    /// <summary>
    /// テスト対象の呼び出しの引数を作る（null を渡す列は、null 許容の警告を抑止する）
    /// </summary>
    /// <param name="member">テスト対象のメソッド</param>
    /// <param name="nullable">引数ごとの、null を渡す行があるか</param>
    /// <returns>引数</returns>
    private static ArgumentListSyntax ReturnValueArguments(IMethodSymbol member, IReadOnlyList<bool> nullable)
    {
        return ArgumentList(SeparatedList(member.Parameters.Select((p, i) =>
        {
            ExpressionSyntax value = IdentifierName(EscapeIdentifier(p.Name));
            return Argument(nullable[i] ? PostfixUnaryExpression(SyntaxKind.SuppressNullableWarningExpression, value) : value);
        })));
    }

    /// <summary>
    /// 条件の網羅で見つからなかった入力を、やっていないことが分かるように、テストメソッドの直前にコメントで書く
    /// </summary>
    /// <param name="members">テストメソッドとテストデータ</param>
    /// <param name="uncovered">見つからなかった入力の説明</param>
    /// <returns>コメントを付けたもの</returns>
    private static IEnumerable<MemberDeclarationSyntax> WithUncoveredComment(IEnumerable<MemberDeclarationSyntax> members, IReadOnlyList<string> uncovered)
    {
        var lines = uncovered.Select(u => "//   - " + Messages.OneLine(u)).Prepend("// " + Messages.Get("CoverageNoteHeader"));
        var comment = lines.SelectMany(l => new[] { Comment(l), CarriageReturnLineFeed }).ToList();
        return members.Select(m => m is MethodDeclarationSyntax ? m.WithLeadingTrivia(comment) : m);
    }

    /// <summary>
    /// スナップショットテスト（実行結果を Verify で記録し、2回目以降は記録と比較する）を作る
    /// </summary>
    /// <param name="test">スナップショットテストの内容</param>
    /// <returns>テストメソッド（decimal を含む場合はテストデータのプロパティも）</returns>
    public IEnumerable<MemberDeclarationSyntax> BuildSnapshotTest(SnapshotTestCase test)
    {
        var member = test.Member;
        var inputs = test.Inputs;
        var parameters = BuildInputParameters(inputs);
        var arguments = BuildInputArguments(member, inputs);

        ExpressionSyntax verify = InvocationExpression(
            MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, IdentifierName("Verifier"), IdentifierName("Verify")),
            ArgumentList(SingletonSeparatedList(Argument(BuildCall(member, arguments)))));
        if (0 < inputs.DataParameters.Count)
        {
            // 入力ごとに別のファイルへ記録する
            verify = InvocationExpression(
                MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, verify, IdentifierName("UseParameters")),
                ArgumentList(SeparatedList(inputs.DataParameters.Where(IsInputColumn).Select(p => Argument(IdentifierName(EscapeIdentifier(p.Name)))))));
        }

        // 記録がまだない初回だけ自動で記録し、2回目以降は記録との違いを失敗として検出する。
        // CI（ビルドサーバー）では自動記録せず、記録のコミット漏れを失敗として検出する。
        // 引数をすべて名前付きで渡すのは、古いコンパイラでオーバーロードが曖昧にならないようにするため
        var firstRunOnly = SimpleLambdaExpression(
            Parameter(Identifier("verifiedFile")),
            PrefixUnaryExpression(SyntaxKind.LogicalNotExpression, InvocationExpression(
                MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, IdentifierName("File"), IdentifierName("Exists")),
                ArgumentList(SingletonSeparatedList(Argument(IdentifierName("verifiedFile")))))));
        var autoVerify = InvocationExpression(
            MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, verify, IdentifierName("AutoVerify")),
            ArgumentList(SeparatedList([
                Argument(firstRunOnly),
                Argument(LiteralExpression(SyntaxKind.FalseLiteralExpression)).WithNameColon(NameColon("includeBuildServer")),
                Argument(LiteralExpression(SyntaxKind.FalseLiteralExpression)).WithNameColon(NameColon("throwException"))])));

        _renderer.AddNamespace("VerifyXunit");
        _renderer.AddNamespace("System.IO");
        _renderer.AddNamespace(TasksNamespace);
        var method = MethodDeclaration(IdentifierName("Task"), test.TestName)
            .AddModifiers(Token(SyntaxKind.PublicKeyword))
            .AddParameterListParameters([.. parameters])
            .WithBody(Block(ReturnStatement(autoVerify)));

        var members = inputs.DataParameters.Count == 0
            ? [method.AddAttributeLists(AttributeList(SingletonSeparatedList(Attribute(IdentifierName("Fact")))))]
            : WithTheoryData(
                method, MemberDisplay.GetTestName(member) + "_SnapshotInputs", inputs.DataParameters.Where(IsInputColumn).Select(p => p.Type).ToList(),
                InputColumnsOnly(inputs.DataParameters, inputs.Rows.Select(r => (IReadOnlyList<object?>)r)));

        // なぜ期待値を書けず記録で確かめるのかを、テストの直前にコメントで残す（レビューと、計算できる範囲を広げる手がかりにする）
        var comment = Comment("// " + Messages.OneLine(Messages.Get("SnapshotReason", test.Reason)));
        return members.Select(m => m is MethodDeclarationSyntax ? m.WithLeadingTrivia(comment, CarriageReturnLineFeed) : m);
    }

    /// <summary>
    /// 例外が出ないことのテスト（Record.Exception の結果が null であること）を作る
    /// </summary>
    /// <param name="test">例外が出ないことのテストの内容</param>
    /// <returns>テストメソッド（decimal を含む場合はテストデータのプロパティも）</returns>
    public IEnumerable<MemberDeclarationSyntax> BuildNoThrowTest(NoThrowTestCase test)
    {
        var member = test.Member;
        var inputs = test.Inputs;
        var call = BuildCall(member, BuildInputArguments(member, inputs));
        var awaitKind = GetAwaitKind(member);
        var isAsync = awaitKind != AwaitKind.None;

        // ValueTask は Func<Task> に渡せないため、async ラムダで待機して Task にする
        LambdaExpressionSyntax lambda = awaitKind == AwaitKind.ValueTask
            ? ParenthesizedLambdaExpression(AwaitExpression(call)).WithAsyncKeyword(Token(SyntaxKind.AsyncKeyword))
            : ParenthesizedLambdaExpression(call);
        ExpressionSyntax record = InvocationExpression(
            MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, IdentifierName("Record"), IdentifierName(isAsync ? "ExceptionAsync" : "Exception")),
            ArgumentList(SingletonSeparatedList(Argument(lambda))));
        if (isAsync) record = AwaitExpression(record);

        var statements = new StatementSyntax[]
        {
            LocalDeclarationStatement(VariableDeclaration(IdentifierName("var"))
                .AddVariables(VariableDeclarator("exception").WithInitializer(EqualsValueClause(record)))),
            ExpressionStatement(InvocationExpression(
                AssertMember(IdentifierName("Null")),
                ArgumentList(SingletonSeparatedList(Argument(IdentifierName("exception")))))),
        };

        if (isAsync) _renderer.AddNamespace(TasksNamespace);
        var method = MethodDeclaration(isAsync ? IdentifierName("Task") : PredefinedType(Token(SyntaxKind.VoidKeyword)), test.TestName)
            .AddModifiers(Token(SyntaxKind.PublicKeyword))
            .AddParameterListParameters([.. BuildInputParameters(inputs)])
            .WithBody(Block(statements));
        if (isAsync) method = method.AddModifiers(Token(SyntaxKind.AsyncKeyword));

        if (inputs.DataParameters.Count == 0) return [method.AddAttributeLists(AttributeList(SingletonSeparatedList(Attribute(IdentifierName("Fact")))))];

        var rows = InputColumnsOnly(inputs.DataParameters, inputs.Rows.Select(r => (IReadOnlyList<object?>)r));
        return WithTheoryData(method, MemberDisplay.GetTestName(member) + "_NoThrowInputs", inputs.DataParameters.Where(IsInputColumn).Select(p => p.Type).ToList(), rows);
    }

    /// <summary>
    /// 境界値を変える引数を、テストメソッドの引数にする
    /// </summary>
    /// <param name="inputs">テストの入力</param>
    /// <returns>テストメソッドの引数</returns>
    private IEnumerable<ParameterSyntax> BuildInputParameters(BoundaryInputs inputs)
    {
        return inputs.DataParameters.Where(IsInputColumn).Select(p => Parameter(Identifier(EscapeIdentifier(p.Name))).WithType(_renderer.RenderType(p.Type)));
    }

    /// <summary>
    /// 呼び出しの引数を作る（境界値を変える引数はテストの引数から、それ以外（モックなど）は固定の値を直接渡す）
    /// </summary>
    /// <param name="member">呼び出すメソッド</param>
    /// <param name="inputs">テストの入力</param>
    /// <returns>引数リスト</returns>
    private ArgumentListSyntax BuildInputArguments(IMethodSymbol member, BoundaryInputs inputs)
    {
        var withCast = MemberDisplay.HasSameArityOverload(member);
        return ArgumentList(SeparatedList(member.Parameters.Select(p => Argument(inputs.FixedValues.TryGetValue(p, out var fixedValue)
            ? _renderer.Render(fixedValue, p.Type, withCast)
            : IdentifierName(EscapeIdentifier(p.Name))))));
    }

    /// <summary>
    /// テストメソッドに [Theory] とデータ（InlineData、decimal を含む場合は TheoryData のプロパティ）を付ける
    /// </summary>
    /// <param name="method">テストメソッド</param>
    /// <param name="dataName">TheoryData のプロパティ名</param>
    /// <param name="columnTypes">データの列の型</param>
    /// <param name="rows">データの行</param>
    /// <returns>テストメソッド（と、必要ならテストデータのプロパティ）</returns>
    private IEnumerable<MemberDeclarationSyntax> WithTheoryData(
        MethodDeclarationSyntax method, string dataName, IReadOnlyList<ITypeSymbol> columnTypes, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        // decimal とコレクションは属性の引数に書けないため、TheoryData のプロパティから渡す
        if (!DataTypes.RequiresTheoryData(columnTypes))
        {
            var inlineData = rows.Select(r => AttributeList(SingletonSeparatedList(Attribute(
                IdentifierName("InlineData"),
                AttributeArgumentList(SeparatedList(r.Select(v => AttributeArgument(_renderer.RenderData(v)))))))));
            return [method.AddAttributeLists([TheoryAttribute(), .. inlineData])];
        }

        var memberData = AttributeList(SingletonSeparatedList(Attribute(
            IdentifierName("MemberData"),
            AttributeArgumentList(SingletonSeparatedList(AttributeArgument(
                InvocationExpression(IdentifierName("nameof"), ArgumentList(SingletonSeparatedList(Argument(IdentifierName(dataName)))))))))));
        return [BuildTheoryData(dataName, columnTypes, rows), method.AddAttributeLists(TheoryAttribute(), memberData)];
    }

    /// <summary>
    /// public static TheoryData&lt;...&gt; 名前 =&gt; new TheoryData&lt;...&gt; { { 値, ... }, ... }; を作る
    /// </summary>
    /// <param name="dataName">プロパティ名</param>
    /// <param name="columnTypes">データの列の型</param>
    /// <param name="rows">データの行</param>
    /// <returns>プロパティの宣言</returns>
    private PropertyDeclarationSyntax BuildTheoryData(string dataName, IReadOnlyList<ITypeSymbol> columnTypes, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        var theoryDataType = GenericName("TheoryData").WithTypeArgumentList(TypeArgumentList(SeparatedList(columnTypes.Select(_renderer.RenderType))));
        var elements = rows.Select(r =>
        {
            var values = r.Select(_renderer.RenderData).ToList();
            return values.Count == 1
                ? values[0]
                : InitializerExpression(SyntaxKind.ComplexElementInitializerExpression, SeparatedList(values));
        });
        var creation = ObjectCreationExpression(theoryDataType)
            .WithInitializer(InitializerExpression(SyntaxKind.CollectionInitializerExpression, SeparatedList(elements)));

        return PropertyDeclaration(theoryDataType, dataName)
            .AddModifiers(Token(SyntaxKind.PublicKeyword), Token(SyntaxKind.StaticKeyword))
            .WithExpressionBody(ArrowExpressionClause(creation))
            .WithSemicolonToken(Token(SyntaxKind.SemicolonToken));
    }

    /// <summary>
    /// 戻り値テストの引数のうち、null を渡す行がある参照型の列を判定する
    /// </summary>
    /// <param name="test">戻り値テストの内容</param>
    /// <returns>引数ごとに、null を渡す行があればtrue</returns>
    private static List<bool> GetNullColumns(ReturnValueTestCase test)
    {
        return test.Member.Parameters.Select((p, i) => p.Type.IsReferenceType && test.Rows.Any(r => r.Inputs[i] is null)).ToList();
    }

    /// <summary>
    /// [Theory] 属性を作る
    /// </summary>
    /// <returns>属性リスト</returns>
    private static AttributeListSyntax TheoryAttribute()
    {
        return AttributeList(SingletonSeparatedList(Attribute(IdentifierName("Theory"))));
    }

    /// <summary>
    /// C# のキーワードと同じ名前の識別子に @ を付ける
    /// </summary>
    /// <param name="name">識別子</param>
    /// <returns>エスケープした識別子</returns>
    private static string EscapeIdentifier(string name)
    {
        return SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None ? name : "@" + name;
    }

    /// <summary>
    /// ref / out の引数を、呼び出しで渡せる形にする。out は out _ で受け、ref はテストの引数ならそのまま ref で、
    /// 値なら ref new T[] { 値 }[0]（配列の要素は ref で渡せる）にする。in は値をそのまま渡せる
    /// </summary>
    /// <param name="member">呼び出すメソッド・コンストラクタ</param>
    /// <param name="arguments">引数リスト</param>
    /// <returns>引数リスト</returns>
    private ArgumentListSyntax WithRefKinds(IMethodSymbol member, ArgumentListSyntax arguments)
    {
        if (member.Parameters.All(p => p.RefKind is RefKind.None or RefKind.In)) return arguments;

        return ArgumentList(SeparatedList(arguments.Arguments.Select((argument, i) =>
        {
            if (member.Parameters.Length <= i) return argument;

            var parameter = member.Parameters[i];
            switch (parameter.RefKind)
            {
                case RefKind.Out:
                    return Argument(IdentifierName("_")).WithRefKindKeyword(Token(SyntaxKind.OutKeyword));
                case RefKind.Ref:
                    var value = argument.Expression is CastExpressionSyntax cast ? cast.Expression : argument.Expression;
                    ExpressionSyntax target = value is IdentifierNameSyntax
                        ? value
                        : ElementAccessExpression(
                            ArrayCreationExpression(ArrayType(_renderer.RenderType(parameter.Type), SingletonList(ArrayRankSpecifier(SingletonSeparatedList<ExpressionSyntax>(OmittedArraySizeExpression())))))
                                .WithInitializer(InitializerExpression(SyntaxKind.ArrayInitializerExpression, SingletonSeparatedList(value))),
                            BracketedArgumentList(SingletonSeparatedList(Argument(LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(0))))));
                    return Argument(target).WithRefKindKeyword(Token(SyntaxKind.RefKeyword));
                default:
                    return argument;
            }
        })));
    }

    /// <summary>
    /// テストの入力の列にする引数か（out の引数は入力ではないため、テストの引数・データに出さない）を判定する
    /// </summary>
    /// <param name="parameter">引数</param>
    /// <returns>入力の列ならtrue</returns>
    private static bool IsInputColumn(IParameterSymbol parameter)
    {
        return parameter.RefKind != RefKind.Out;
    }

    /// <summary>
    /// 行から入力の列だけを残し、同じになった行をまとめる
    /// </summary>
    /// <param name="parameters">列ごとの引数</param>
    /// <param name="rows">行</param>
    /// <returns>行</returns>
    private static List<IReadOnlyList<object?>> InputColumnsOnly(IReadOnlyList<IParameterSymbol> parameters, IEnumerable<IReadOnlyList<object?>> rows)
    {
        if (parameters.All(IsInputColumn)) return rows.ToList();

        var result = new List<IReadOnlyList<object?>>();
        foreach (var row in rows)
        {
            var kept = row.Where((_, i) => parameters.Count <= i || IsInputColumn(parameters[i])).ToList();
            if (!result.Any(r => r.SequenceEqual(kept))) result.Add(kept);
        }

        return result;
    }

    /// <summary>
    /// テスト対象の呼び出し（new T(...) / T.M(...) / _sut.M(...) / _sut.P = value）を作る
    /// </summary>
    /// <param name="member">呼び出すメソッド・コンストラクタ</param>
    /// <param name="arguments">引数リスト</param>
    /// <returns>呼び出しの式</returns>
    private ExpressionSyntax BuildCall(IMethodSymbol member, ArgumentListSyntax arguments)
    {
        arguments = WithRefKinds(member, arguments);
        if (member.MethodKind == MethodKind.Constructor)
        {
            return ObjectCreationExpression(_renderer.RenderType(_targetType)).WithArgumentList(arguments);
        }

        ExpressionSyntax receiver = member.IsStatic ? _renderer.RenderType(_targetType) : IdentifierName(SutFieldName);
        if (member is { MethodKind: MethodKind.PropertySet, AssociatedSymbol: { } property })
        {
            // set アクセサーは、ただ1つの引数（value）を代入する
            return AssignmentExpression(
                SyntaxKind.SimpleAssignmentExpression,
                MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, receiver, IdentifierName(property.Name)),
                arguments.Arguments[0].Expression);
        }

        return InvocationExpression(
            MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, receiver, IdentifierName(member.Name)),
            arguments);
    }

    /// <summary>
    /// 呼び出しの引数リストを作る（同じ引数の数のオーバーロードがあればキャストで呼び分ける）
    /// </summary>
    /// <param name="member">呼び出すメソッド・コンストラクタ</param>
    /// <param name="values">渡す値</param>
    /// <returns>引数リスト</returns>
    private ArgumentListSyntax BuildArguments(IMethodSymbol member, IReadOnlyList<(TestValue Value, ITypeSymbol Type)> values)
    {
        var withCast = MemberDisplay.HasSameArityOverload(member);
        return ArgumentList(SeparatedList(values.Select(v => Argument(_renderer.Render(v.Value, v.Type, withCast)))));
    }

    /// <summary>
    /// Assert.名前 のメンバーアクセスを作る
    /// </summary>
    /// <param name="name">メンバー名</param>
    /// <returns>メンバーアクセスの式</returns>
    private static MemberAccessExpressionSyntax AssertMember(SimpleNameSyntax name)
    {
        return MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, IdentifierName("Assert"), name);
    }

    /// <summary>
    /// 戻り値の型から、待機の要否と種類を判定する
    /// </summary>
    /// <param name="member">メソッド・コンストラクタ</param>
    /// <returns>待機の種類</returns>
    private static AwaitKind GetAwaitKind(IMethodSymbol member)
    {
        if (member.MethodKind is MethodKind.Constructor or MethodKind.PropertySet) return AwaitKind.None;

        var returnType = member.ReturnType.OriginalDefinition;
        if (returnType.ContainingNamespace?.ToDisplayString() != TasksNamespace) return AwaitKind.None;

        return returnType.Name switch
        {
            "Task" => AwaitKind.Task,
            "ValueTask" => AwaitKind.ValueTask,
            _ => AwaitKind.None,
        };
    }

    /// <summary>
    /// ArgumentException（またはその派生）かを判定する
    /// </summary>
    /// <param name="type">例外の型</param>
    /// <returns>ArgumentException の系統ならtrue</returns>
    private static bool InheritsArgumentException(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (current.ToDisplayString() == "System.ArgumentException") return true;
        }

        return false;
    }

    /// <summary>
    /// 戻り値の待機の種類
    /// </summary>
    private enum AwaitKind
    {
        /// <summary>待機しない</summary>
        None,

        /// <summary>Task / Task&lt;T&gt;</summary>
        Task,

        /// <summary>ValueTask / ValueTask&lt;T&gt;</summary>
        ValueTask,
    }
}
