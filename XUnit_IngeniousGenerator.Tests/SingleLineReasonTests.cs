using Microsoft.CodeAnalysis.CSharp;
using XUnit_IngeniousGenerator.Core;
using XUnit_IngeniousGenerator.Tests.Support;

namespace XUnit_IngeniousGenerator.Tests;

/// <summary>
/// 理由・コメントに埋め込むコードが複数行でも、1行にすることを確かめる
/// （0.1.15 までは、改行したメソッドチェーンの理由でコメントが途中で切れ、次の行がコードになってビルドエラーになった）
/// </summary>
public class SingleLineReasonTests
{
    /// <summary>
    /// 改行と字下げを空白1つにまとめ、メソッドチェーンや括弧の内側は空白を入れずにつなぐことを確かめる
    /// </summary>
    [Theory]
    [InlineData("name\n            .Trim()\n            .Normalize", "name.Trim().Normalize")]
    [InlineData("name\r\n    ?.Trim()", "name?.Trim()")]
    [InlineData("age < 20 &&\n            name.Length > 3", "age < 20 && name.Length > 3")]
    [InlineData("Compute(\n    a,\n    b\n)", "Compute(a, b)")]
    [InlineData("x ? 1 :\n    2", "x ? 1 : 2")]
    [InlineData("cond\n    ? 1\n    : 2", "cond ? 1 : 2")]
    [InlineData("one line", "one line")]
    public void OneLine_MultiLineCode_JoinsIntoSingleLine(string text, string expected)
    {
        Assert.Equal(expected, Messages.OneLine(text));
    }

    /// <summary>
    /// 引数を改行した関数で、改行したメソッドチェーンが計算できない場合に、スナップショットの理由のコメントが1行に収まり、
    /// 生成したテストファイルが構文エラーにならないことを確かめる
    /// </summary>
    [Fact]
    public void Generate_MultiLineMethodChain_SnapshotCommentStaysOnOneLine()
    {
        const string source = """
            using System.Text;
            namespace Sample;
            public class Greeter
            {
                public string MakeMessage(
                    string name,
                    int visits,
                    bool isMember)
                {
                    var normalized = name
                        .Trim()
                        .Normalize(NormalizationForm.FormKC);
                    var bonus = isMember ? visits * 2 : visits;
                    return $"{normalized} {bonus}";
                }
            }
            """;

        var result = TargetCompiler.Generate(source, "Sample.Greeter", options: new GenerationOptions(useMoq: true, useVerify: true));

        Assert.Contains("// 戻り値を静的に計算できない理由: メソッド呼び出し 'name.Trim().Normalize'", result.Code);
        Assert.Empty(CSharpSyntaxTree.ParseText(result.Code).GetDiagnostics());
    }
}
