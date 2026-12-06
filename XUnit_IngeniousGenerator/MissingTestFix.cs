using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Roslyn_IngeniousCommon;
using XUnit_IngeniousGenerator.Core;

namespace XUnit_IngeniousGenerator;

// プロダクトコードは書き換えない。テストコードの生成はテストプロジェクトへのファイル追加・追記だけで、
// もう一方は「// Ignore TEST001」「// Ignore TEST002」を挿入する抑制専用のFix。
// ・TEST001（クラス名）: クラス全体のテストを生成する（テストプロジェクトがなければ作成する）
// ・TEST001（関数名）  : その関数のテストだけを既存のテストファイルに追加する
// ・TEST002（関数名）  : 自動では生成できないため、テストしていない一覧（スキップのテスト）に載せるか、Ignore を出す
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(MissingTestFix)), Shared]
public class MissingTestFix : CodeFixProvider
{
    public sealed override ImmutableArray<string> FixableDiagnosticIds => [MissingTest.DiagnosticId, MissingTest.NotGeneratableDiagnosticId];

    public sealed override FixAllProvider GetFixAllProvider() => GenerateTestsFixAllProvider.Instance;

    public sealed override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        // Fix のタイトルは、csproj で指定された言語（なければ自動で決めた言語）で、ここで決めておく
        using var language = UiLanguage.Use(MissingTest.LanguageSetting(context.Document.Project.AnalyzerOptions));
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null) return;

        var diagnostic = context.Diagnostics.First();
        var declaration = FindDeclaration(root, diagnostic);
        if (declaration is null) return;

        if (diagnostic.Id == MissingTest.NotGeneratableDiagnosticId)
        {
            await RegisterGenerateAsync(context, declaration).ConfigureAwait(false);
            RegisterIgnore(context, declaration, MissingTest.NotGeneratableDiagnosticId, Resources.Get("Ignore_NotGeneratable"));
            return;
        }

        await RegisterGenerateAsync(context, declaration).ConfigureAwait(false);
        RegisterIgnore(context, declaration, MissingTest.DiagnosticId, Resources.Get("Ignore_MissingTest"));
    }

    /// <summary>
    /// 警告が出ているクラス・関数の宣言を返す
    /// </summary>
    /// <param name="root">ドキュメントの構文木</param>
    /// <param name="diagnostic">警告</param>
    /// <returns>宣言（見つからなければnull）</returns>
    internal static MemberDeclarationSyntax? FindDeclaration(SyntaxNode root, Diagnostic diagnostic)
    {
        return root.FindToken(diagnostic.Location.SourceSpan.Start).Parent switch
        {
            ClassDeclarationSyntax classDecl => classDecl,
            MethodDeclarationSyntax method => method,
            ConstructorDeclarationSyntax constructor => constructor,
            PropertyDeclarationSyntax property => property,
            IndexerDeclarationSyntax indexer => indexer,
            OperatorDeclarationSyntax op => op,
            ConversionOperatorDeclarationSyntax conversion => conversion,
            _ => null,
        };
    }

    /// <summary>
    /// テストを生成するクラスと、対象の関数（クラス全体なら null）を返す。入れ子のクラスの関数は、一番外側のクラスのテストファイルで扱う
    /// </summary>
    /// <param name="semanticModel">セマンティックモデル</param>
    /// <param name="declaration">警告が出ているクラス・関数の宣言</param>
    /// <param name="cancellationToken">キャンセルトークン</param>
    /// <returns>クラスと対象の関数（分からなければnull）</returns>
    internal static (INamedTypeSymbol TargetType, ISymbol? OnlyMember)? ResolveTarget(
        SemanticModel semanticModel, MemberDeclarationSyntax declaration, CancellationToken cancellationToken)
    {
        var classDecl = declaration.AncestorsAndSelf().OfType<ClassDeclarationSyntax>().LastOrDefault();
        if (classDecl is null || semanticModel.GetDeclaredSymbol(classDecl, cancellationToken) is not INamedTypeSymbol targetType) return null;
        if (declaration is ClassDeclarationSyntax) return (targetType, null);

        var onlyMember = MissingTest.GetMemberSymbol(semanticModel, declaration, cancellationToken);
        return onlyMember is null ? null : (targetType, onlyMember);
    }

    /// <summary>
    /// テストコードを生成する Fix を、テストプロジェクトごとに登録する（なければテストプロジェクトを作成する Fix）
    /// </summary>
    /// <param name="context">Fix の登録先</param>
    /// <param name="declaration">警告が出ているクラス・関数の宣言</param>
    private static async Task RegisterGenerateAsync(CodeFixContext context, MemberDeclarationSyntax declaration)
    {
        var document = context.Document;
        var semanticModel = await document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (semanticModel is null) return;

        if (ResolveTarget(semanticModel, declaration, context.CancellationToken) is not { } target) return;

        var (targetType, onlyMember) = target;

        var diagnostic = context.Diagnostics.First();
        var testProjects = TestProjectFinder.Find(document.Project.Solution, document.Project);
        if (testProjects.Count == 0)
        {
            var createAction = TestProjectLocator.TryCreateAction(
                document, targetType, semanticModel.Compilation, onlyMember, CreateTestProjectCodeAction.KeyPrefix + diagnostic.Id);
            if (createAction is not null) context.RegisterCodeFix(createAction, diagnostic);
            return;
        }

        foreach (var testProject in testProjects)
        {
            var testProjectId = testProject.Id;
            context.RegisterCodeFix(
                CodeAction.Create(
                    title: GetGenerateTitle(diagnostic.Id, onlyMember, testProject.Name),
                    createChangedSolution: c =>
                    {
                        // テストの生成は Fix を選んだときに別の流れで動くため、そこでも言語を指定する
                        using (UiLanguage.Use(MissingTest.LanguageSetting(document.Project.AnalyzerOptions)))
                        {
                            return TestDocumentWriter.AddOrMergeTestDocumentAsync(document, targetType, semanticModel.Compilation, testProjectId, onlyMember, c);
                        }
                    },
                    equivalenceKey: GenerateTestsFixAllProvider.KeyPrefix + diagnostic.Id + ":" + testProject.Name),
                diagnostic);
        }
    }

    /// <summary>
    /// テストファイルに書き込む Fix のタイトルを返す
    /// </summary>
    /// <param name="diagnosticId">ルールID</param>
    /// <param name="onlyMember">対象の関数・プロパティ（クラス全体なら null）</param>
    /// <param name="testProjectName">テストプロジェクト名</param>
    /// <returns>タイトル</returns>
    private static string GetGenerateTitle(string diagnosticId, ISymbol? onlyMember, string testProjectName)
    {
        if (diagnosticId == MissingTest.NotGeneratableDiagnosticId) return Resources.Get("Fix_AddToNotTestedList", testProjectName);
        return onlyMember is null ? Resources.Get("Fix_GenerateTests", testProjectName) : Resources.Get("Fix_AddMemberTests", testProjectName);
    }

    /// <summary>
    /// 「// Ignore ルールID」を挿入する Fix を登録する。
    /// ブロック本体を持つメソッド・コンストラクタは、CSharp_IngeniousAnalyzer の関数のルールと同じく本体の1行目に、
    /// それ以外（クラス・式本体のメソッド・プロパティ）は宣言の直前に挿入する
    /// </summary>
    /// <param name="context">Fix の登録先</param>
    /// <param name="declaration">コメントを挿入する宣言</param>
    /// <param name="diagnosticId">ルールID</param>
    /// <param name="title">Fix のタイトル</param>
    private static void RegisterIgnore(CodeFixContext context, MemberDeclarationSyntax declaration, string diagnosticId, string title)
    {
        context.RegisterCodeFix(
            CodeAction.Create(
                title: title,
                createChangedDocument: c => declaration is BaseMethodDeclarationSyntax { Body: not null } method
                    ? context.Document.InsertIgnoreCommentInMethodAsync(method, diagnosticId, c)
                    : context.Document.InsertIgnoreCommentBeforeAsync(declaration, diagnosticId, c),
                equivalenceKey: "Ignore" + diagnosticId),
            context.Diagnostics.First());
    }
}
