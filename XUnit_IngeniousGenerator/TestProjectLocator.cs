using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using XUnit_IngeniousGenerator.Core;

namespace XUnit_IngeniousGenerator;

// テストプロジェクトを作る場所を決める（targets が渡す IngeniousTestProjectDirectory を優先し、なければ隣の「プロジェクト名.Tests」）
internal static class TestProjectLocator
{
    /// <summary>
    /// テストプロジェクトを作成してテストコードを生成するアクションを作る（作れない場合は null）
    /// </summary>
    /// <param name="document">対象のドキュメント</param>
    /// <param name="targetType">テスト対象のクラス</param>
    /// <param name="compilation">コンパイル</param>
    /// <param name="onlyMember">この関数・プロパティのテストだけを生成する（null ならクラス全体）</param>
    /// <param name="equivalenceKey">全体の Fix のための等価キー</param>
    /// <returns>アクション（作れない場合はnull）</returns>
    public static CodeAction? TryCreateAction(
        Document document, INamedTypeSymbol targetType, Compilation compilation, ISymbol? onlyMember = null, string? equivalenceKey = null)
    {
        var directory = GetCreatableDirectory(document.Project);
        if (directory is null) return null;

        return new CreateTestProjectCodeAction(document, targetType, compilation, directory, UsesFileEdits(document.Project.Solution), onlyMember, equivalenceKey);
    }

    /// <summary>
    /// テストプロジェクトを作れるフォルダを返す（求められない・既に csproj がある場合は null）
    /// </summary>
    /// <param name="project">プロダクトのプロジェクト</param>
    /// <returns>テストプロジェクトのフォルダ（作れなければnull）</returns>
    public static string? GetCreatableDirectory(Project project)
    {
        var directory = GetTestProjectDirectory(project);
        return directory is not null && TestProjectScaffolder.CanCreate(directory) ? directory : null;
    }

    /// <summary>
    /// テストプロジェクトを追加ファイルとして作らせる環境（VS Code など）かを判定する
    /// </summary>
    /// <param name="solution">ソリューション</param>
    /// <returns>追加ファイルとして作らせるならtrue</returns>
    public static bool UsesFileEdits(Solution solution)
    {
        return IsLanguageServer(solution.Workspace);
    }

    /// <summary>
    /// VS Code などの Roslyn 言語サーバー上で動いているかを判定する（独自の CodeActionOperation が実行されない環境）
    /// </summary>
    /// <param name="workspace">ワークスペース</param>
    /// <returns>言語サーバー上ならtrue</returns>
    private static bool IsLanguageServer(Workspace workspace)
    {
        return workspace.GetType().FullName?.Contains(".LanguageServer.") == true;
    }

    /// <summary>
    /// テストプロジェクトのフォルダを求める
    /// </summary>
    /// <param name="project">プロダクトのプロジェクト</param>
    /// <returns>テストプロジェクトのフォルダ（求められなければnull）</returns>
    private static string? GetTestProjectDirectory(Project project)
    {
        var options = project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions;
        if (options.TryGetValue(MissingTest.TestProjectDirectoryKey, out var configured) && !string.IsNullOrWhiteSpace(configured)) return configured;

        var projectDirectory = Path.GetDirectoryName(project.FilePath);
        if (string.IsNullOrEmpty(projectDirectory)) return null;

        var parent = Path.GetDirectoryName(projectDirectory) ?? projectDirectory;
        return Path.Combine(parent, project.Name + ".Tests");
    }
}
