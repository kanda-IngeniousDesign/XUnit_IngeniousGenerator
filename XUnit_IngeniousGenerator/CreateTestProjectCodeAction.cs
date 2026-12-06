using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.Text;
using XUnit_IngeniousGenerator.Core;

namespace XUnit_IngeniousGenerator;

// テストプロジェクトがないときに、テストプロジェクトを作ってテストコードを生成する。
// Roslyn のコード修正（ApplyChangesOperation）ではプロジェクトを追加できないため、IDE ごとに作り方を変える。
// ・Visual Studio : 独自の操作でフォルダとファイルを書き出し、dotnet sln add でソリューションに追加する（ファイル操作は Core 側で行う）。
//                   追加ファイル（AdditionalDocument）にすると、VS はプロダクトの csproj に項目を書き足し、
//                   存在しないフォルダへの書き込みで例外になるうえ、プロダクト側にテストのファイルが入りビルドエラーになる（実機で確認）
// ・VS Code       : 独自の操作は実行されない（Roslyn の言語サーバーは ApplyChangesOperation 以外を読み飛ばす）ため、
//                   追加ファイルとして csproj とテストファイルを作らせる（ファイルの作成として反映され、csproj は変更されない）。
//                   ソリューションへの追加（dotnet sln add）も実行されないため、Fix の適用でエディターが csproj を書き出すのを
//                   裏で待ってから追加する（以前はテストファイルの先頭に案内コメントを入れていたが、残り続けるうえ重複したため廃止）
public sealed class CreateTestProjectCodeAction : CodeAction
{
    /// <summary>テストプロジェクトを作成する Fix の EquivalenceKey の先頭（続けてルールID）。全体の Fix で1つのアクションにまとめる</summary>
    public const string KeyPrefix = "CreateTestProject:";

    private readonly IReadOnlyList<TestProjectPlan> _plans;
    private readonly bool _useFileEdits;
    private readonly string? _equivalenceKey;
    private readonly string? _languageSetting;
    private readonly string _title;

    /// <summary>
    /// 1つのクラス（関数）のテストを生成して、テストプロジェクトを作るアクションを作る（個別の Fix）
    /// </summary>
    /// <param name="document">対象のドキュメント</param>
    /// <param name="targetType">テスト対象のクラス</param>
    /// <param name="compilation">コンパイル</param>
    /// <param name="testProjectDirectory">テストプロジェクトのフォルダ</param>
    /// <param name="useFileEdits">VS Code など、追加ファイルとして作らせる環境か</param>
    /// <param name="onlyMember">この関数・プロパティのテストだけを生成する（null ならクラス全体）</param>
    /// <param name="equivalenceKey">全体の Fix のための等価キー</param>
    public CreateTestProjectCodeAction(
        Document document, INamedTypeSymbol targetType, Compilation compilation, string testProjectDirectory, bool useFileEdits,
        ISymbol? onlyMember = null, string? equivalenceKey = null)
        : this([new TestProjectPlan(document.Project, testProjectDirectory, [(document, targetType, compilation, onlyMember)])], useFileEdits, equivalenceKey)
    {
    }

    /// <summary>
    /// テストプロジェクト（複数可）を作り、それぞれに複数のクラスのテストを生成するアクションを作る（全体の Fix）
    /// </summary>
    /// <param name="plans">作るテストプロジェクトごとの、プロダクトのプロジェクト・フォルダ・対象</param>
    /// <param name="useFileEdits">VS Code など、追加ファイルとして作らせる環境か</param>
    /// <param name="equivalenceKey">等価キー</param>
    internal CreateTestProjectCodeAction(IReadOnlyList<TestProjectPlan> plans, bool useFileEdits, string? equivalenceKey)
    {
        _plans = plans;
        _useFileEdits = useFileEdits;
        _equivalenceKey = equivalenceKey;
        _languageSetting = MissingTest.LanguageSetting(plans[0].ProductProject.AnalyzerOptions);

        // タイトルは IDE があとで読むため、言語を指定した Fix の登録の中で決めておく
        _title = Resources.Get("Fix_CreateTestProject", string.Join(", ", plans.Select(p => p.TestProjectName)));
    }

    public override string Title => _title;

    // 全体の Fix は GenerateTestsFixAllProvider が1つのアクションにまとめるため、プロジェクトの作成が重ねて走ることはない
    public override string? EquivalenceKey => _equivalenceKey;

    protected override Task<IEnumerable<CodeActionOperation>> ComputeOperationsAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(BuildOperations(addToSolution: true, cancellationToken));
    }

    /// <summary>
    /// 変更後のソリューションを返す。VS の全体の Fix は、操作とは別にこれを求める（実装しないと NotSupportedException になり、
    /// VS が GenerateTestsFixAllProvider を無効にした）。VS では、作成は独自の操作でディスクに書き出すため、ソリューションは元のまま返す
    /// （追加ファイルにしたソリューションを返して適用されると、プロダクトの csproj に項目が書き足されるため）
    /// </summary>
    /// <param name="cancellationToken">キャンセル</param>
    /// <returns>変更後のソリューション</returns>
    protected override Task<Solution?> GetChangedSolutionAsync(CancellationToken cancellationToken)
    {
        var solution = _plans[0].ProductProject.Solution;
        if (!_useFileEdits) return Task.FromResult<Solution?>(solution);

        var changed = BuildOperations(addToSolution: false, cancellationToken).OfType<ApplyChangesOperation>().FirstOrDefault()?.ChangedSolution;
        return Task.FromResult<Solution?>(changed ?? solution);
    }

    /// <summary>
    /// 変更のプレビューを作る（Visual Studio の独自の操作はディスクへ書き込むため、プレビューでは何も表示しない。
    /// VS Code でも、プレビューではソリューションへの追加を始めない）
    /// </summary>
    /// <param name="cancellationToken">キャンセル</param>
    /// <returns>プレビューの操作</returns>
    protected override Task<IEnumerable<CodeActionOperation>> ComputePreviewOperationsAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(_useFileEdits ? BuildOperations(addToSolution: false, cancellationToken) : []);
    }

    /// <summary>
    /// テストプロジェクトを作る操作を組み立てる
    /// </summary>
    /// <param name="addToSolution">VS Code で、csproj ができたらソリューションへ追加する処理を始めるか</param>
    /// <param name="cancellationToken">キャンセル</param>
    /// <returns>操作</returns>
    private IEnumerable<CodeActionOperation> BuildOperations(bool addToSolution, CancellationToken cancellationToken)
    {
        var projects = new List<ProjectToCreate>();
        var solution = _plans[0].ProductProject.Solution;
        foreach (var plan in _plans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<(string RelativePath, string Code)> files;
            using (UiLanguage.Use(_languageSetting))
            {
                files = TestDocumentWriter.GenerateFilesForNewProject(plan.Targets, plan.TestProjectName);
            }
            var productProjectPath = plan.ProductProject.FilePath!;

            // VS Code（C# Dev Kit）では Solution.FilePath が内部で生成したソリューションを指すため使わず、
            // プロダクトのプロジェクトから上へたどって、利用者のソリューションを探す
            var solutionPath = TestProjectScaffolder.FindSolution(productProjectPath);

            if (!_useFileEdits)
            {
                projects.Add(new ProjectToCreate(plan.Directory, productProjectPath, solutionPath, files));
                continue;
            }

            // VS Code は操作の実行（dotnet sln add）を読み飛ばすため、エディターが csproj を書き出したら、裏でソリューションに追加する
            if (addToSolution) _ = TestProjectScaffolder.AddToSolutionWhenCreatedAsync(solutionPath, plan.ProjectFilePath);
            solution = AddProjectFiles(solution, plan, productProjectPath, files);
        }

        // VS では、複数のテストプロジェクトも1つの独自の操作で順に作る
        return _useFileEdits ? [new ApplyChangesOperation(solution)] : [new CreateTestProjectOperation(Title, projects)];
    }

    /// <summary>
    /// csproj とテストファイルを、プロダクトのプロジェクトの追加ファイルとして加えたソリューションを作る。
    /// VS Code はこれを「ファイルの作成」として反映する（プロダクトの csproj は変更されない）
    /// </summary>
    /// <param name="solution">追加先のソリューション</param>
    /// <param name="plan">作るテストプロジェクト</param>
    /// <param name="productProjectPath">プロダクトの csproj のパス</param>
    /// <param name="files">テストプロジェクト内のテストファイルの相対パスと内容</param>
    /// <returns>ファイルを加えたソリューション</returns>
    private static Solution AddProjectFiles(
        Solution solution, TestProjectPlan plan, string productProjectPath, IReadOnlyList<(string RelativePath, string Code)> files)
    {
        var projectId = plan.ProductProject.Id;
        solution = solution.AddAdditionalDocument(
            DocumentId.CreateNewId(projectId),
            plan.TestProjectName + ".csproj",
            SourceText.From(TestProjectScaffolder.BuildProjectFile(plan.Directory, productProjectPath)),
            filePath: plan.ProjectFilePath);
        foreach (var (relativePath, code) in files)
        {
            solution = solution.AddAdditionalDocument(
                DocumentId.CreateNewId(projectId),
                Path.GetFileName(relativePath),
                SourceText.From(code),
                filePath: Path.Combine(plan.Directory, relativePath));
        }

        return solution;
    }

    /// <summary>
    /// 作るテストプロジェクト1つ分：プロダクトのプロジェクト・テストプロジェクトのフォルダ・テストを生成する対象
    /// </summary>
    internal sealed class TestProjectPlan
    {
        /// <summary>
        /// 内容を設定する
        /// </summary>
        /// <param name="productProject">プロダクトのプロジェクト</param>
        /// <param name="directory">テストプロジェクトのフォルダ</param>
        /// <param name="targets">テストを生成する対象</param>
        public TestProjectPlan(
            Project productProject, string directory,
            IReadOnlyList<(Document Document, INamedTypeSymbol TargetType, Compilation Compilation, ISymbol? OnlyMember)> targets)
        {
            ProductProject = productProject;
            Directory = directory;
            Targets = targets;
        }

        /// <summary>プロダクトのプロジェクト</summary>
        public Project ProductProject { get; }

        /// <summary>テストプロジェクトのフォルダ</summary>
        public string Directory { get; }

        /// <summary>テストを生成する対象</summary>
        public IReadOnlyList<(Document Document, INamedTypeSymbol TargetType, Compilation Compilation, ISymbol? OnlyMember)> Targets { get; }

        /// <summary>テストプロジェクト名（フォルダ名）</summary>
        public string TestProjectName => Path.GetFileName(Directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        /// <summary>テストプロジェクトの csproj のパス</summary>
        public string ProjectFilePath => Path.Combine(Directory, TestProjectName + ".csproj");
    }

    /// <summary>
    /// ディスクに書き出すテストプロジェクト1つ分の内容
    /// </summary>
    /// <param name="directory">テストプロジェクトのフォルダ</param>
    /// <param name="productProjectPath">プロダクトの csproj のパス</param>
    /// <param name="solutionPath">利用者のソリューションのパス（見つからなければnull）</param>
    /// <param name="testFiles">テストプロジェクト内のテストファイルの相対パスと内容</param>
    private sealed class ProjectToCreate(
        string directory, string productProjectPath, string? solutionPath, IReadOnlyList<(string RelativePath, string Code)> testFiles)
    {
        /// <summary>
        /// フォルダとファイルを作成し、ソリューションに追加する
        /// </summary>
        public void Create()
        {
            TestProjectScaffolder.Create(directory, productProjectPath, solutionPath, testFiles);
        }
    }

    /// <summary>
    /// Visual Studio 向けの独自の操作：フォルダ・csproj・テストファイルをディスクに書き出し、ソリューションに追加する
    /// </summary>
    /// <param name="title">操作のタイトル</param>
    /// <param name="projects">作るテストプロジェクト</param>
    private sealed class CreateTestProjectOperation(string title, IReadOnlyList<ProjectToCreate> projects) : CodeActionOperation
    {
        public override string Title => title;

        /// <summary>
        /// テストプロジェクトを順に作成する
        /// </summary>
        /// <param name="workspace">ワークスペース</param>
        /// <param name="cancellationToken">キャンセル</param>
        public override void Apply(Workspace workspace, CancellationToken cancellationToken)
        {
            foreach (var project in projects) project.Create();
        }
    }
}
