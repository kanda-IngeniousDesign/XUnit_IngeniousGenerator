using System.Collections.Immutable;
using System.Reflection;
using XUnit_IngeniousGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Text;

namespace XUnit_IngeniousGenerator.Tests.Analyzer;

/// <summary>
/// TEST001 の「テストコードを生成」Fix が、別プロジェクト（テストプロジェクト）にテストファイルを追加・追記することと、
/// TEST002 の Ignore を検証するテスト
/// </summary>
public class GenerateTestFixTests
{
    private const string CalculatorSource = """
        using System;
        namespace Product.Domain;
        public class Calculator
        {
            public int Divide(int dividend, int divisor)
            {
                if (divisor == 0) throw new ArgumentOutOfRangeException(nameof(divisor));
                return dividend / divisor;
            }

            public int Twice(int value) => value * 2;

            private int Helper(int value) => value;
        }
        """;

    private const string GaugeSource = """
        using System;
        namespace Product.Domain;
        public class Gauge
        {
            private int _limit;

            public Gauge(int limit)
            {
                if (limit < 0) throw new ArgumentOutOfRangeException(nameof(limit));
                _limit = limit;
            }

            public int Limit
            {
                get => _limit;
                set
                {
                    if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
                    _limit = value;
                }
            }
        }
        """;

    private static readonly MetadataReference CorLib = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
    private static readonly MetadataReference XUnitCore = MetadataReference.CreateFromFile(typeof(FactAttribute).Assembly.Location);

    /// <summary>
    /// Fix に「テストコードを生成」と「Ignore」が出て、生成するとテストプロジェクトに CalculatorTests.cs が追加されることを確認する
    /// </summary>
    [Fact]
    public async Task Fix_TestProjectExists_AddsGeneratedTestFile()
    {
        using var workspace = new AdhocWorkspace();
        var product = AddProductProject(workspace);
        var tests = AddProject(workspace, "Product.Tests", [CorLib, XUnitCore], product.Id);

        var actions = await ComputeFixesAsync(workspace);

        Assert.Equal(["Fix : テストコードを生成する（Product.Tests）", "Ignore : テストコードの存在チェックを無視する"], actions.Select(a => a.Title));
        var newSolution = await ApplyAsync(actions[0]);
        var added = Assert.Single(newSolution.GetProject(tests.Id)!.Documents);
        Assert.Equal("CalculatorTests.cs", added.Name);
        Assert.Equal(["Domain"], added.Folders);

        var text = (await added.GetTextAsync()).ToString();
        Assert.Contains("namespace Product.Tests.Domain;", text);
        Assert.Contains("public void Divide_DivisorIsZero_ThrowsArgumentOutOfRangeException()", text);
        Assert.Contains("public void Divide_BoundaryValues_ReturnsExpected(int dividend, int divisor, int expected)", text);
    }

    /// <summary>
    /// テストプロジェクトがなければ、「テストプロジェクトを作成して生成」と Ignore が出ることを確認する。
    /// Visual Studio（言語サーバー以外）では、作成はソリューションの変更ではなく、ディスクに書き出す独自の操作になる
    /// （追加ファイルにすると、VS はプロダクトの csproj に項目を書き足してしまうため）
    /// </summary>
    [Fact]
    public async Task Fix_NoTestProject_OffersCreateTestProjectAndIgnore()
    {
        using var workspace = new AdhocWorkspace();
        AddProductProject(workspace);

        var actions = await ComputeFixesAsync(workspace);

        Assert.Equal(
            ["Fix : テストプロジェクト（Product.Tests）を作成してテストコードを生成する", "Ignore : テストコードの存在チェックを無視する"],
            actions.Select(a => a.Title));
        Assert.Equal("CreateTestProject:TEST001", actions[0].EquivalenceKey);
        var operation = Assert.Single(await actions[0].GetOperationsAsync(CancellationToken.None));
        Assert.IsNotType<ApplyChangesOperation>(operation);
        Assert.Empty(await actions[0].GetPreviewOperationsAsync(CancellationToken.None));
    }

    /// <summary>
    /// VS Code 向け（独自の操作が実行されない環境）では、csproj とテストファイルを
    /// プロダクトのプロジェクトの追加ファイルとして作らせ（＝ファイルの作成として反映される）、テストファイルに案内のコメントを入れないことを確認する
    /// </summary>
    [Fact]
    public async Task CreateTestProject_AddsProjectFileAndTestFileAsNewFiles()
    {
        using var workspace = new AdhocWorkspace();
        AddProductProject(workspace);
        var document = GetCalculatorDocument(workspace);
        var compilation = (await document.Project.GetCompilationAsync())!;
        var targetType = compilation.GetTypeByMetadataName("Product.Domain.Calculator")!;
        var testProjectDirectory = Path.Combine("/src", "Product.Tests");

        var action = new CreateTestProjectCodeAction(document, targetType, compilation, testProjectDirectory, useFileEdits: true);
        var newSolution = await ApplyAsync(action);

        Assert.Equal("Fix : テストプロジェクト（Product.Tests）を作成してテストコードを生成する", action.Title);
        var changes = newSolution.GetChanges(workspace.CurrentSolution).GetProjectChanges().Single();
        var added = changes.GetAddedAdditionalDocuments().Select(id => newSolution.GetAdditionalDocument(id)!).OrderBy(d => d.FilePath).ToList();
        Assert.Equal(
            [Path.Combine(testProjectDirectory, "Domain", "CalculatorTests.cs"), Path.Combine(testProjectDirectory, "Product.Tests.csproj")],
            added.Select(d => d.FilePath));
        Assert.Empty(changes.GetAddedDocuments());

        var projectFile = (await added[1].GetTextAsync()).ToString();
        Assert.Contains("<PackageReference Include=\"Verify.Xunit\"", projectFile);
        Assert.Contains("<ProjectReference Include=", projectFile);

        var testCode = (await added[0].GetTextAsync()).ToString();
        Assert.StartsWith("using ", testCode);
        Assert.DoesNotContain("dotnet sln", testCode);
        Assert.Contains("namespace Product.Tests.Domain;", testCode);
    }

    /// <summary>
    /// 関数名の TEST001 では、その関数のテストだけを既存のテストファイルに追加することを確認する
    /// </summary>
    [Fact]
    public async Task Fix_OnMember_AddsTestsForThatMemberOnly()
    {
        using var workspace = new AdhocWorkspace();
        var product = AddProductProject(workspace);
        var tests = AddProject(workspace, "Product.Tests", [CorLib, XUnitCore], product.Id);
        var existing = workspace.AddDocument(DocumentInfo.Create(
            DocumentId.CreateNewId(tests.Id), "CalculatorTests.cs", ["Domain"],
            loader: TextLoader.From(TextAndVersion.Create(
                SourceText.From("namespace Product.Tests.Domain;\n\npublic class CalculatorTests\n{\n    // 人間が書いたテスト\n}\n"), VersionStamp.Create()))));

        var actions = await ComputeFixesAsync(workspace, "Twice", MissingTest.MemberRule);

        Assert.Equal(["Fix : この関数のテストコードを追加する（Product.Tests）", "Ignore : テストコードの存在チェックを無視する"], actions.Select(a => a.Title));
        var merged = (await (await ApplyAsync(actions[0])).GetDocument(existing.Id)!.GetTextAsync()).ToString();
        Assert.Contains("// 人間が書いたテスト", merged);
        Assert.Contains("Twice_BoundaryValues_ReturnsExpected", merged);
        Assert.DoesNotContain("Divide", merged);
    }

    /// <summary>
    /// TEST002 には「一覧に載せる」と Ignore が出て、Ignore では関数の直前に「// Ignore TEST002」が挿入されることを確認する
    /// </summary>
    [Fact]
    public async Task Fix_NotGeneratable_OffersListAndIgnoreBeforeMember()
    {
        using var workspace = new AdhocWorkspace();
        var product = AddProductProject(workspace);
        AddProject(workspace, "Product.Tests", [CorLib, XUnitCore], product.Id);

        var actions = await ComputeFixesAsync(workspace, "Twice", MissingTest.NotGeneratableRule);

        Assert.Equal(
            ["Fix : テストしていない一覧（スキップのテスト）に載せる（Product.Tests）", "Ignore : 自動生成できないテストの警告を無視する（別の方法で確認済み）"],
            actions.Select(a => a.Title));
        var document = (await ApplyAsync(actions[1])).Projects.Single(p => p.Name == "Product").Documents.Single();
        Assert.Contains("    // Ignore TEST002\n    public int Twice(int value)", (await document.GetTextAsync()).ToString());
    }

    /// <summary>
    /// TEST002 の「一覧に載せる」で、既存のテストファイルに理由つきのスキップのテスト（関数名_NotTested）が追加されることを確認する
    /// </summary>
    [Fact]
    public async Task Fix_NotGeneratable_AddsSkippedTestToList()
    {
        const string loaderSource = """
            using System.IO;
            namespace Product.Domain;
            public class Loader
            {
                public string Load(string path) => File.ReadAllText(path);
            }
            """;
        using var workspace = new AdhocWorkspace();
        var product = AddProductProject(workspace, loaderSource, "Loader.cs");
        var tests = AddProject(workspace, "Product.Tests", [CorLib, XUnitCore], product.Id);
        var existing = workspace.AddDocument(DocumentInfo.Create(
            DocumentId.CreateNewId(tests.Id), "LoaderTests.cs", ["Domain"],
            loader: TextLoader.From(TextAndVersion.Create(
                SourceText.From("namespace Product.Tests.Domain;\n\npublic class LoaderTests\n{\n}\n"), VersionStamp.Create()))));

        var actions = await ComputeFixesAsync(workspace, "Load", MissingTest.NotGeneratableRule);
        var merged = (await (await ApplyAsync(actions[0])).GetDocument(existing.Id)!.GetTextAsync()).ToString();

        Assert.Contains("[Fact(Skip = \"未テスト: 'File' は外部環境", merged);
        Assert.Contains("public void Load_NotTested()", merged);
    }

    /// <summary>
    /// ブロック本体を持つ関数では、CSharp_IngeniousAnalyzer の関数のルールと同じく、「// Ignore TEST002」を本体の1行目に挿入することを確認する
    /// </summary>
    [Fact]
    public async Task Fix_NotGeneratableOnBlockBody_InsertsIgnoreAtFirstLineOfBody()
    {
        using var workspace = new AdhocWorkspace();
        var product = AddProductProject(workspace);
        AddProject(workspace, "Product.Tests", [CorLib, XUnitCore], product.Id);

        var actions = await ComputeFixesAsync(workspace, "Divide", MissingTest.NotGeneratableRule);

        var document = (await ApplyAsync(actions[1])).Projects.Single(p => p.Name == "Product").Documents.Single();
        Assert.Contains("    public int Divide(int dividend, int divisor)\n    {\n        // Ignore TEST002\n        if (divisor == 0)", (await document.GetTextAsync()).ToString());
    }

    /// <summary>
    /// コンストラクタ名・プロパティ名の TEST001 でも、そのメンバーのテストだけを既存のテストファイルに追加することを確認する
    /// （コンストラクタ名はクラス名と同じため、2つ目の出現を警告の位置にする）
    /// </summary>
    [Theory]
    [InlineData("Gauge", 1, "Constructor_LimitIsMinus1_ThrowsArgumentOutOfRangeException", "Limit_")]
    [InlineData("Limit", 0, "Limit_ValueIsMinus1_ThrowsArgumentOutOfRangeException", "Constructor_")]
    public async Task Fix_OnConstructorOrPropertySetter_AddsTestsForThatMemberOnly(string identifierText, int occurrence, string expectedTest, string unexpectedPrefix)
    {
        using var workspace = new AdhocWorkspace();
        var product = AddProductProject(workspace, GaugeSource, "Gauge.cs");
        var tests = AddProject(workspace, "Product.Tests", [CorLib, XUnitCore], product.Id);
        var existing = workspace.AddDocument(DocumentInfo.Create(
            DocumentId.CreateNewId(tests.Id), "GaugeTests.cs", ["Domain"],
            loader: TextLoader.From(TextAndVersion.Create(
                SourceText.From("namespace Product.Tests.Domain;\n\npublic class GaugeTests\n{\n}\n"), VersionStamp.Create()))));

        var actions = await ComputeFixesAsync(workspace, identifierText, MissingTest.MemberRule, occurrence);

        Assert.Equal("Fix : この関数のテストコードを追加する（Product.Tests）", actions[0].Title);
        var merged = (await (await ApplyAsync(actions[0])).GetDocument(existing.Id)!.GetTextAsync()).ToString();
        Assert.Contains(expectedTest, merged);
        Assert.DoesNotContain(unexpectedPrefix, merged);
    }

    /// <summary>
    /// ソリューション全体の Fix で、警告が出ているクラスごとのテストファイルがすべて追加されることを確認する
    /// （標準の BatchFixer では、別プロジェクトへのファイルの追加がまとめられず、何も起きなかった）
    /// </summary>
    [Fact]
    public async Task FixAll_Solution_AddsTestFileForEachClass()
    {
        using var workspace = new AdhocWorkspace();
        var product = AddProductProject(workspace);
        workspace.AddDocument(DocumentInfo.Create(
            DocumentId.CreateNewId(product.Id), "Counter.cs", ["Domain"],
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From("""
                namespace Product.Domain;
                public class Counter
                {
                    public int Next(int value) => value + 1;
                }
                """), VersionStamp.Create())),
            filePath: Path.Combine("/src", "Product", "Domain", "Counter.cs")));
        var tests = AddProject(workspace, "Product.Tests", [CorLib, XUnitCore], product.Id);

        var diagnostics = new List<Diagnostic>();
        foreach (var document in workspace.CurrentSolution.GetProject(product.Id)!.Documents)
        {
            var root = (await document.GetSyntaxRootAsync())!;
            var identifier = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>().Single().Identifier;
            diagnostics.Add(Diagnostic.Create(MissingTest.ClassRule, identifier.GetLocation(), "x"));
        }

        var first = workspace.CurrentSolution.GetProject(product.Id)!.Documents.First();
        var context = new FixAllContext(
            first, new MissingTestFix(), FixAllScope.Solution, "GenerateTest:TEST001:Product.Tests", [MissingTest.DiagnosticId],
            new FixedDiagnosticProvider(diagnostics), CancellationToken.None);
        var action = await new MissingTestFix().GetFixAllProvider().GetFixAsync(context);

        var newSolution = await ApplyAsync(action!);
        Assert.Equal(["CalculatorTests.cs", "CounterTests.cs"], newSolution.GetProject(tests.Id)!.Documents.Select(d => d.Name).Order());
    }

    /// <summary>
    /// テストプロジェクトがなくても、ソリューション全体の Fix で、テストプロジェクトを1回だけ作り、
    /// 警告が出ているクラスごとのテストファイルをまとめて書き出すことを確認する（同じクラスの関数の警告は1つのファイルにマージする）。
    /// Visual Studio と同じく、独自の操作でディスクに書き出す
    /// </summary>
    [Fact]
    public async Task FixAll_NoTestProject_CreatesTestProjectWithTestFileForEachClass()
    {
        var root = Path.Combine(Path.GetTempPath(), "ingenious-xunit-fixall", Guid.NewGuid().ToString("N"));
        try
        {
            using var workspace = new AdhocWorkspace();
            var product = workspace.AddProject(ProjectInfo.Create(
                ProjectId.CreateNewId(), VersionStamp.Create(), "Product", "Product", LanguageNames.CSharp,
                filePath: Path.Combine(root, "Product", "Product.csproj"), metadataReferences: [CorLib]).WithDefaultNamespace("Product"));
            const string counterSource = """
                namespace Product.Domain;
                public class Counter
                {
                    public int Next(int value) => value + 1;
                }
                """;
            foreach (var (name, source) in new[] { ("Calculator.cs", CalculatorSource), ("Counter.cs", counterSource) })
            {
                workspace.AddDocument(DocumentInfo.Create(
                    DocumentId.CreateNewId(product.Id), name, ["Domain"],
                    loader: TextLoader.From(TextAndVersion.Create(SourceText.From(source), VersionStamp.Create())),
                    filePath: Path.Combine(root, "Product", "Domain", name)));
            }

            // Counter はクラス名、Calculator は関数名（Divide と Twice）の警告
            var diagnostics = new List<Diagnostic>();
            foreach (var document in workspace.CurrentSolution.GetProject(product.Id)!.Documents)
            {
                var tokens = (await document.GetSyntaxRootAsync())!.DescendantTokens().ToList();
                diagnostics.AddRange(document.Name == "Counter.cs"
                    ? [Diagnostic.Create(MissingTest.ClassRule, tokens.First(t => t.ValueText == "Counter").GetLocation(), "x")]
                    : new[] { "Divide", "Twice" }.Select(n => Diagnostic.Create(MissingTest.MemberRule, tokens.First(t => t.ValueText == n).GetLocation(), n, "x")));
            }

            var first = workspace.CurrentSolution.GetProject(product.Id)!.Documents.First();
            var context = new FixAllContext(
                first, new MissingTestFix(), FixAllScope.Solution, "CreateTestProject:TEST001", [MissingTest.DiagnosticId],
                new FixedDiagnosticProvider(diagnostics), CancellationToken.None);
            var action = await new MissingTestFix().GetFixAllProvider().GetFixAsync(context);

            Assert.Equal("Fix : テストプロジェクト（Product.Tests）を作成してテストコードを生成する", action!.Title);

            // VS の全体の Fix は、操作とは別に変更後のソリューションも求める（内部のメソッド）。例外にならず、ソリューションは元のままであること
            var getChangedSolution = typeof(CodeAction).GetMethod("GetChangedSolutionInternalAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var changedSolution = await (Task<Solution?>)getChangedSolution.Invoke(action, [workspace.CurrentSolution, null, false, CancellationToken.None])!;
            Assert.Empty(changedSolution!.GetChanges(workspace.CurrentSolution).GetProjectChanges());

            var operation = Assert.Single(await action.GetOperationsAsync(CancellationToken.None));
            operation.Apply(workspace, CancellationToken.None);

            var testProjectDirectory = Path.Combine(root, "Product.Tests");
            Assert.True(File.Exists(Path.Combine(testProjectDirectory, "Product.Tests.csproj")));
            Assert.Equal(
                ["CalculatorTests.cs", "CounterTests.cs"],
                Directory.GetFiles(Path.Combine(testProjectDirectory, "Domain")).Select(Path.GetFileName).Order());
            var calculatorTests = File.ReadAllText(Path.Combine(testProjectDirectory, "Domain", "CalculatorTests.cs"));
            Assert.Contains("Divide_DivisorIsZero_ThrowsArgumentOutOfRangeException", calculatorTests);
            Assert.Contains("Twice_BoundaryValues_ReturnsExpected", calculatorTests);
            Assert.Contains("Next_BoundaryValues_ReturnsExpected", File.ReadAllText(Path.Combine(testProjectDirectory, "Domain", "CounterTests.cs")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// 決まった警告を返す（全体の Fix のテスト用）
    /// </summary>
    private sealed class FixedDiagnosticProvider(IReadOnlyList<Diagnostic> diagnostics) : FixAllContext.DiagnosticProvider
    {
        public override Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, CancellationToken cancellationToken)
        {
            return Task.FromResult(diagnostics.Where(d => d.Location.SourceTree?.FilePath == document.FilePath));
        }

        public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(Project project, CancellationToken cancellationToken)
        {
            return Task.FromResult(Enumerable.Empty<Diagnostic>());
        }

        public override Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(Project project, CancellationToken cancellationToken)
        {
            return Task.FromResult<IEnumerable<Diagnostic>>(diagnostics);
        }
    }

    private static Task<List<CodeAction>> ComputeFixesAsync(AdhocWorkspace workspace)
    {
        return ComputeFixesAsync(workspace, "Calculator", new MissingTest().SupportedDiagnostics[0]);
    }

    private static async Task<List<CodeAction>> ComputeFixesAsync(AdhocWorkspace workspace, string identifierText, DiagnosticDescriptor descriptor, int occurrence = 0)
    {
        var document = GetCalculatorDocument(workspace);
        var root = (await document.GetSyntaxRootAsync())!;
        var identifier = root.DescendantTokens().Where(t => t.ValueText == identifierText).ElementAt(occurrence);
        var diagnostic = Diagnostic.Create(descriptor, identifier.GetLocation(), identifierText, "x");

        var actions = new List<CodeAction>();
        var context = new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), CancellationToken.None);
        await new MissingTestFix().RegisterCodeFixesAsync(context);
        return actions;
    }

    private static async Task<Solution> ApplyAsync(CodeAction action)
    {
        var operations = await action.GetOperationsAsync(CancellationToken.None);
        return Assert.IsType<ApplyChangesOperation>(Assert.Single(operations)).ChangedSolution;
    }

    private static Document GetCalculatorDocument(AdhocWorkspace workspace)
    {
        return workspace.CurrentSolution.Projects.Single(p => p.Name == "Product").Documents.Single();
    }

    private static Project AddProductProject(AdhocWorkspace workspace, string source = CalculatorSource, string fileName = "Calculator.cs")
    {
        var project = AddProject(workspace, "Product", [CorLib]);
        workspace.AddDocument(DocumentInfo.Create(
            DocumentId.CreateNewId(project.Id), fileName, ["Domain"],
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(source), VersionStamp.Create())),
            filePath: Path.Combine("/src", "Product", "Domain", fileName)));
        return project;
    }

    private static Project AddProject(AdhocWorkspace workspace, string name, MetadataReference[] references, ProjectId? referencedProject = null)
    {
        var info = ProjectInfo.Create(
            ProjectId.CreateNewId(), VersionStamp.Create(), name, name, LanguageNames.CSharp,
            filePath: Path.Combine("/src", name, name + ".csproj"),
            metadataReferences: references,
            projectReferences: referencedProject is null ? [] : [new ProjectReference(referencedProject)])
            .WithDefaultNamespace(name);
        return workspace.AddProject(info);
    }
}
