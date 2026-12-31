using ModelContextProtocol;
using Roslynaut.Boards;
using Roslynaut.Tools;

namespace Roslynaut.Tests.Tools;

public class BoardToolsTests
{
    private static BoardTarget Target(BoardPlatform platform, string website, string path) =>
        new("", GitRemote.Parse("origin", $"{website}{path}"), new(platform, new Uri(website), path));

    [TestCase(BoardPlatform.GitHub, "https://github.com/", "12", ExpectedResult = "octo/app 12")]
    [TestCase(BoardPlatform.GitHub, "https://github.com/", "#12", ExpectedResult = "octo/app 12")]
    [TestCase(BoardPlatform.GitHub, "https://github.com/", "https://github.com/other/lib/issues/3#issuecomment-1", ExpectedResult = "other/lib 3")]
    [TestCase(BoardPlatform.GitHub, "https://github.com/", "https://github.com/other/lib/pull/3/files", ExpectedResult = "other/lib 3")]
    [TestCase(BoardPlatform.GitLab, "https://h/git/", "https://h/git/group/sub/app/-/merge_requests/4", ExpectedResult = "group/sub/app 4")]
    [TestCase(BoardPlatform.Gitea, "https://h/", "https://h/other/lib/pulls/3", ExpectedResult = "other/lib 3")]
    [TestCase(BoardPlatform.AzureDevOps, "https://dev.azure.com/", "https://dev.azure.com/org/My%20Project/_workitems/edit/5", ExpectedResult = "org/My Project 5")]
    [TestCase(BoardPlatform.AzureDevOps, "https://dev.azure.com/", "https://dev.azure.com/org/P/_git/app/pullrequest/5", ExpectedResult = "org/P/app 5")]
    public string Locate_TakesNumbersAndUrls(BoardPlatform platform, string website, string id)
    {
        var (target, number) = BoardItems.Locate(Target(platform, website, "octo/app"), id);
        return $"{target.Repository.Path} {number}";
    }

    [TestCase("https://evil.example/octo/app/issues/1")]
    [TestCase("https://github.com.evil.example/octo/app/issues/1")]
    [TestCase("http://github.com/octo/app/issues/1")]
    [TestCase("retry")]
    [TestCase("#")]
    public void Locate_RefusesOtherHosts(string id) =>
        FluentActions.Invoking(() => BoardItems.Locate(Target(BoardPlatform.GitHub, "https://github.com/", "octo/app"), id)).Should().Throw<McpException>();

    [TestCase("Raise the limit (#12)", ExpectedResult = "12")]
    [TestCase("Merge pull request 'Raise the limit' (#12) from feature into main", ExpectedResult = "12")]
    [TestCase("Raise the limit\n\nReviewed-on: https://h/octo/app/pulls/12\nReviewed-by: Ann", ExpectedResult = "12")]
    [TestCase("Raise the limit\n\nSee (#12)", ExpectedResult = null)]
    public string? NumberOf_ReadsMergeAndSquashMessages(string message) => ChangeContextTool.NumberOf(message);

    [Test]
    public void Text_LeavesOutWhatPeopleDoNotSee()
    {
        BoardItems.Text("<!-- Fill\nthis in -->\nUse `List<T>`.\n\n\n\nDone", BoardPlatform.GitHub, 100).Should().Be("Use `List<T>`.\n\nDone");
        BoardItems.Text("<!-- Fill this in -->", BoardPlatform.GitHub, 100).Should().BeNull();
        BoardItems.Text("0123456789", BoardPlatform.GitHub, 4).Should().Be("0123\n... (6 more characters)");
    }

    [Test]
    public void Text_OfAzureDevOps_LosesItsTags()
    {
        BoardItems.Text("<div>As a user&nbsp;I &lt;3 it<br></div><ul><li>one</li><li><b>two</b></li></ul><a href=\"https://h/x\">spec</a>", BoardPlatform.AzureDevOps, 200)
            .Should().Be("As a user I <3 it\n\n- one\n- two\nspec (https://h/x)");
        BoardItems.Text("Markdown with `List<T>` &amp; more", BoardPlatform.AzureDevOps, 200).Should().Be("Markdown with `List<T>` &amp; more");
    }
}
