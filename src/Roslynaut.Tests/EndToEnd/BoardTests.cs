using System.Text;
using Roslynaut.Boards;
using Roslynaut.Tools;

namespace Roslynaut.Tests.EndToEnd;

/// <summary>The base of the tests of the tools on issues and pull requests, which check that no token gets out of the server's memory.</summary>
public abstract class BoardToolTest : EndToEndTest
{
    private readonly StringBuilder _results = new();

    /// <summary>The tokens and passwords that the tests gave the server.</summary>
    protected List<string> Secrets { get; } = [];

    /// <summary>The project to pass to the tools.</summary>
    protected abstract string Project { get; }

    // Whatever the tests of this class got back, logged and cached.
    [TearDown]
    public void TheTokens_StayInMemory()
    {
        var (results, log) = (_results.ToString(), Server.Log);
        foreach (var secret in Secrets)
        {
            results.Should().NotContain(secret);
            log.Should().NotContain(secret);
        }

        var cache = Path.Combine(Path.GetTempPath(), "Roslynaut", "Cache", typeof(Program).Assembly.GetName().Version!.ToString(3));
        foreach (var file in Directory.EnumerateFiles(cache))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var content = new MemoryStream();
            stream.CopyTo(content);
            foreach (var secret in Secrets)
                content.GetBuffer().AsSpan(0, (int)content.Length).IndexOf(Encoding.UTF8.GetBytes(secret)).Should().Be(-1, file);
        }
    }

    /// <summary>Calls a tool on <see cref="Project"/>, unless the arguments have another projectPath.</summary>
    protected async Task<BoardResult<T>> CallAsync<T>(string tool, params (string Name, object? Value)[] arguments)
    {
        var text = await Server.CallTextAsync(tool, Arguments(arguments));
        _results.Append(text);
        return System.Text.Json.JsonSerializer.Deserialize<BoardResult<T>>(text, ServerProcess.Json)!;
    }

    /// <summary>Calls a tool that has to fail, and returns the error it gives.</summary>
    protected async Task<string> CallFailingAsync(string tool, params (string Name, object? Value)[] arguments)
    {
        var error = await Server.CallFailingAsync(tool, Arguments(arguments));
        _results.Append(error);
        return error;
    }

    private Dictionary<string, object?> Arguments((string Name, object? Value)[] arguments)
    {
        var all = arguments.ToDictionary(argument => argument.Name, argument => argument.Value);
        all.TryAdd("projectPath", Project);
        return all;
    }
}

/// <summary>
/// The tools on issues and pull requests, on a repository whose remote is a stand-in for Gitea on localhost, which only answers requests with
/// the token that the repository's credential helper gives. <see cref="SelfHostedBoardTests{TServer}"/> runs them on real servers.
/// </summary>
public class BoardTests : BoardToolTest
{
    private readonly string _token = $"marker{Guid.NewGuid():N}";
    private FakeForge _forge = null!;
    private string _merge = null!;

    protected override string Project => Path.Combine(_forge.Root, "Client.csproj");

    [OneTimeSetUp]
    public async Task CreateAsync()
    {
        Secrets.Add(_token);
        _forge = FakeForge.Gitea(() => _merge, FakeForge.Basic("ann", _token));
        await _forge.InitializeAsync($"echo username=ann; echo password={_token}");
        File.WriteAllText(Path.Combine(_forge.Root, ".gitignore"), "bin/\nobj/\n");
        File.WriteAllText(Project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        await _forge.CommitAsync("Client.cs", "class Client\n{\n    int Retries => 1;\n\n    int Other => 0;\n}\n", "Add the client");
        _merge = await _forge.CommitAsync("Client.cs", "class Client\n{\n    int Retries => 3;\n\n    int Other => 0;\n}\n", "Raise the retry limit (#7)");
    }

    [OneTimeTearDown]
    public void Delete() => _forge.Dispose();

    [Test]
    public async Task ChangeContext_ExplainsWhatChangedASymbol()
    {
        var context = await CallAsync<ChangeContextTool.ChangeContext>("change_context", ("symbol", "Client.Retries"), ("maxCommits", 1));

        (context.Platform, context.Workspace, context.Note).Should().Be((BoardPlatform.Gitea, "octo/app", null));
        var commit = context.Result.Commits.Single();
        (commit.Hash, commit.Author, commit.Message).Should().Be((_merge, "Ann", "Raise the retry limit (#7)"));
        var pull = context.Result.PullRequests.Single();
        commit.PullRequests.Should().Equal(pull.PullRequest.Url);
        (pull.PullRequest.Id, pull.PullRequest.State, pull.PullRequest.MergeCommit).Should().Be(("7", "Merged", _merge));
        pull.Discussions!.Single().Comments.Single().Text.Should().Be("Why three and not five?");
        pull.WorkItems.Single().Relationship.Should().Contain("Closes");
        var issue = context.Result.WorkItems.Single();
        (issue.Item.Id, issue.Item.Title, issue.Description).Should().Be(("5", "Uploads time out", "Users on slow networks give up."));
    }

    [Test]
    public async Task ChangeContext_TakesACommit_ALine_AFile_AndTheBranch()
    {
        async Task<ChangeContextTool.ChangeContext> ExplainAsync(params (string, object?)[] arguments) => (await CallAsync<ChangeContextTool.ChangeContext>("change_context", arguments)).Result;

        var head = await ExplainAsync(("commit", "HEAD"));
        (head.Commits.Single().Hash, head.PullRequests.Single().PullRequest.Id).Should().Be((_merge, "7"));
        (await ExplainAsync(("commit", "HEAD~1..HEAD"))).Commits.Single().Hash.Should().Be(_merge);
        (await ExplainAsync(("filePath", "Client.cs"), ("line", 3))).Commits.Select(commit => commit.Message).Should().Equal("Raise the retry limit (#7)", "Add the client");
        (await ExplainAsync(("filePath", "Client.cs"), ("maxCommits", 1))).Commits.Single().Hash.Should().Be(_merge);
        (await ExplainAsync(("filePath", "Client.csproj"))).Commits.Select(commit => commit.Message).Should().Equal("Add the client");

        // Lines are those of the file as it is, not as it was committed.
        var client = Path.Combine(_forge.Root, "Client.cs");
        var committed = File.ReadAllText(client);
        File.WriteAllText(client, "// New.\n// Lines.\n" + committed);
        (await ExplainAsync(("filePath", "Client.cs"), ("line", 5), ("maxCommits", 1))).Commits.Single().Hash.Should().Be(_merge);
        (await CallFailingAsync("change_context", ("filePath", "Client.cs"), ("line", 1))).Should().Contain("not committed yet");
        File.WriteAllText(client, committed);

        await _forge.GitAsync("checkout", "-q", "-b", "feature/retry");
        var branch = await ExplainAsync();
        (branch.Branch, branch.PullRequests.Single().PullRequest.Id, branch.Commits.Count).Should().Be(("feature/retry", "7", 0));
    }

    [Test]
    public async Task WorkItems_SearchesAndPages()
    {
        var open = await CallAsync<PagedResult<WorkItemEntry>>("work_items", ("state", "Open"));
        open.Result.Items.Select(item => (item.Id, item.State)).Should().Equal(("9", "Open"));

        var found = await CallAsync<PagedResult<WorkItemEntry>>("work_items", ("query", "uploads time"), ("label", "Network"), ("assignee", "bob"), ("kind", "issue"));
        found.Result.Items.Select(item => item.Title).Should().Equal("Uploads time out");
        found.Result.TotalCount.Should().Be(1);

        var page = await CallAsync<PagedResult<WorkItemEntry>>("work_items", ("pageSize", 1));
        (page.Result.Items.Single().Id, page.Result.HasMore).Should().Be(("9", true));
    }

    [Test]
    public async Task WorkItem_AndPullRequest_TakeNumbersAndUrls()
    {
        var issue = await CallAsync<WorkItemDetails>("work_item", ("id", "#5"));
        (issue.Result.Item.Title, issue.Result.HasMoreDiscussions).Should().Be(("Uploads time out", false));

        var pull = await CallAsync<PullRequestDetails>("pull_request", ("id", $"{_forge.Address}octo/app/pulls/7"), ("maxDiscussions", 0));
        (pull.Result.PullRequest.Title, pull.Result.Discussions).Should().Be(("Raise the retry limit", null));
        pull.Result.WorkItems.Single().Item.Id.Should().Be("5");

        (await CallFailingAsync("work_item", ("id", "404"))).Should().Contain("octo/app has no work item 404");
    }
}
