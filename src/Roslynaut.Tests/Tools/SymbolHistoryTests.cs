using Roslynaut.Tools;

namespace Roslynaut.Tests.Tools;

/// <summary>symbol_source's history, in a git repository of its own.</summary>
public class SymbolHistoryTests
{
    [Test]
    public async Task History_HasTheCommitsThatChangedTheDeclaration_NewestFirst()
    {
        var directory = Directory.CreateTempSubdirectory("roslynaut-history-");
        try
        {
            async Task Git(params string[] arguments) =>
                (await DotnetCli.RunAsync("git", ["-C", directory.FullName, "-c", "user.name=Ann", "-c", "user.email=ann@example.com", .. arguments], TimeSpan.FromMinutes(1), CancellationToken.None))
                    .ExitCode.Should().Be(0);

            var file = Path.Combine(directory.FullName, "Calc.cs");
            File.WriteAllText(file, "class Calc\n{\n    int Add(int a, int b) => a + b;\n\n    int Other() => 0;\n}\n");
            await Git("init", "-q");
            await Git("add", ".");
            await Git("commit", "-q", "-m", "Add Calc");
            File.WriteAllText(file, "class Calc\n{\n    int Add(int a, int b) => checked(a + b);\n\n    int Other() => 0;\n}\n");
            await Git("commit", "-q", "-am", "Check overflow");
            File.WriteAllText(file, "class Calc\n{\n    int Add(int a, int b) => checked(a + b);\n\n    int Other() => 1;\n}\n");
            await Git("commit", "-q", "-am", "Change Other");

            var history = await SymbolSourceTool.HistoryAsync(new("int Calc.Add(int, int)", new(file, 3, 5, ""), "    int Add(int a, int b) => checked(a + b);"), 10, CancellationToken.None);

            history.Select(commit => (commit.Message, commit.Author)).Should().Equal(("Check overflow", "Ann"), ("Add Calc", "Ann"));
            history.Should().OnlyContain(commit => commit.Hash.Length == 40);
            history[0].Diff.Should().Contain("+    int Add(int a, int b) => checked(a + b);");

            // Edits that are not committed move the lines away from where git has them.
            File.WriteAllText(file, "// One.\n// Two.\nclass Calc\n{\n    int New() => 2;\n\n    int Add(int a, int b) => checked(a + b);\n\n    int Other() => 1;\n}\n");
            (await SymbolSourceTool.HistoryAsync(new("int Calc.Add(int, int)", new(file, 7, 5, ""), "    int Add(int a, int b) => checked(a + b);"), 10, CancellationToken.None))
                .Select(commit => commit.Message).Should().Equal("Check overflow", "Add Calc");
            (await SymbolSourceTool.HistoryAsync(new("int Calc.New()", new(file, 5, 5, ""), "    int New() => 2;"), 10, CancellationToken.None)).Should().BeEmpty();
        }
        finally
        {
            foreach (var entry in directory.EnumerateFiles("*", SearchOption.AllDirectories))
                entry.Attributes = FileAttributes.Normal;
            directory.Delete(recursive: true);
        }
    }

    [TestCase("", 3, 5, ExpectedResult = "3-5")]
    [TestCase("@@ -1,0 +2,3 @@", 1, 1, ExpectedResult = "1-1")]
    [TestCase("@@ -1,0 +2,3 @@", 5, 6, ExpectedResult = "2-3")]
    [TestCase("@@ -1,0 +2,3 @@", 2, 4, ExpectedResult = null)]
    [TestCase("@@ -1,0 +2,3 @@", 4, 5, ExpectedResult = "2-2")]
    [TestCase("@@ -2,3 +1,0 @@", 2, 2, ExpectedResult = "5-5")]
    [TestCase("@@ -2,3 +1,0 @@", 1, 2, ExpectedResult = "1-5")]
    [TestCase("@@ -4,2 +4,2 @@", 5, 5, ExpectedResult = "5-5")]
    [TestCase("@@ -4 +4,3 @@", 5, 7, ExpectedResult = "4-5")]
    [TestCase("@@ -0,0 +1,9 @@", 3, 4, ExpectedResult = null)]
    [TestCase("@@ -1 +0,0 @@\n@@ -5,0 +5,2 @@ class A", 7, 8, ExpectedResult = "6-7")]
    public string? CommittedLines_UndoesTheEdits(string diff, int start, int end) =>
        SymbolSourceTool.CommittedLines(diff, start, end) is var (first, last) ? $"{first}-{last}" : null;

    [Test]
    public async Task History_OutsideARepository_IsEmpty()
    {
        var file = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, $"roslynaut-{Guid.NewGuid():N}.cs");
        (await SymbolSourceTool.HistoryAsync(new("x", new(file, 1, 1, ""), "x"), 5, CancellationToken.None)).Should().BeEmpty();
    }
}
