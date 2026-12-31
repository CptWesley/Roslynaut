using Roslynaut.Boards;
using Roslynaut.Tools;

namespace Roslynaut.Tests.EndToEnd;

/// <summary>
/// The tools on issues and pull requests, on repositories of real servers in containers: that they recognize the server, get by with the tokens
/// the README asks for, and understand the commits that merging makes there. Needs Docker, without which these are skipped; leave them out with
/// --filter "TestCategory!=Containers".
/// </summary>
/// <remarks>
/// The repository has two issues and three pull requests, all of branches that were pushed: "Raise the retry limit" closes the issue "Uploads
/// time out" and was merged, "Number the pages" was squashed, and "Show progress", a draft that closes the issue of that name, is open and its
/// branch checked out.
/// </remarks>
[TestFixture(typeof(GiteaServer))]
[TestFixture(typeof(ForgejoServer))]
[TestFixture(typeof(GitLabServer))]
[Category("Containers")]
public class SelfHostedBoardTests<TServer> : BoardToolTest
    where TServer : ForgeServer, new()
{
    private readonly TServer _forge = new();
    private readonly List<TestRepository> _repositories = [];
    private TestRepository _repository = null!;
    private string _gitToken = null!;
    private string _apiToken = null!;
    private string _path = null!;
    private string _publicPath = null!;
    private string _uploadsIssue = null!;
    private string _progressIssue = null!;
    private string _publicIssue = null!;
    private string _retryPull = null!;
    private string _pagesPull = null!;
    private string _progressPull = null!;
    private string _retryCommit = null!;
    private string _mergeCommit = null!;
    private string _squashCommit = null!;

    protected override string Project => Path.Combine(_repository.Root, "Client.csproj");

    [OneTimeSetUp]
    public async Task CreateAsync()
    {
        Assume.That(await ForgeServer.IsDockerAvailableAsync(), "Start Docker, with Linux containers, to run the tests on real servers.");
        await _forge.StartAsync();
        _gitToken = await _forge.CreateTokenAsync(_forge.GitScopes);
        _apiToken = await _forge.CreateTokenAsync(_forge.ApiScopes);
        Secrets.AddRange([_gitToken, _apiToken]);
        if (_forge.Password is { } password)
            Secrets.Add(password);

        _path = await _forge.CreateRepositoryAsync("app", isPrivate: true);
        _publicPath = await _forge.CreateRepositoryAsync("site", isPrivate: false);
        _publicIssue = await _forge.CreateIssueAsync(_publicPath, "Typo on the home page", "");
        _uploadsIssue = await _forge.CreateIssueAsync(_path, "Uploads time out", "<!-- Describe the problem. -->Users on slow networks give up.", "network");
        await _forge.CommentOnIssueAsync(_path, _uploadsIssue, "Same here");
        _progressIssue = await _forge.CreateLinkedIssueAsync(_path, "Show progress", _uploadsIssue);

        // As the README sets it up: git's own token only pushes, and the one for the user name roslynaut reads the rest.
        _repository = await CloneAsync(_path,
            $"if grep -q '^username=roslynaut'; then {Credential("roslynaut", _apiToken)}; else {Credential(_forge.UserName, _gitToken)}; fi");
        File.WriteAllText(Path.Combine(_repository.Root, ".gitignore"), "bin/\nobj/\n");
        File.WriteAllText(Project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        await _repository.CommitAsync("Client.cs", Code(retries: 1, pages: 0), "Add the client");
        await _repository.GitAsync("push", "-q", "origin", "main");

        (_retryCommit, _retryPull) = await ProposeAsync("feature/retry", Code(retries: 3, pages: 0), "Raise the retry limit", _uploadsIssue);
        await _forge.CommentOnPullRequestAsync(_path, _retryPull, "Looks good");
        await _forge.CommentOnLineAsync(_path, _retryPull, "Client.cs", 3, "Why three and not five?");
        _mergeCommit = await _forge.MergeAsync(_path, _retryPull);
        await ForgeServer.WaitForAsync(() => _forge.IsClosedAsync(_path, _uploadsIssue), closed => closed);
        await PullAsync();

        (_, _pagesPull) = await ProposeAsync("feature/pages", Code(retries: 3, pages: 1), "Number the pages");
        _squashCommit = await _forge.MergeAsync(_path, _pagesPull, squash: true);
        await PullAsync();

        (_, _progressPull) = await ProposeAsync("feature/progress", Code(retries: 3, pages: 1) + "\nclass Progress;\n", "Show progress", _progressIssue, isDraft: true);

        async Task PullAsync()
        {
            await _repository.GitAsync("checkout", "-q", "main");
            await _repository.GitAsync("pull", "-q", "--ff-only", "origin", "main");
        }

        async Task<(string Commit, string PullRequest)> ProposeAsync(string branch, string code, string title, string? closes = null, bool isDraft = false)
        {
            await _repository.GitAsync("checkout", "-q", "-b", branch);
            var commit = await _repository.CommitAsync("Client.cs", code, title);
            await _repository.GitAsync("push", "-q", "origin", branch);
            return (commit, await _forge.CreatePullRequestAsync(_path, branch, title, closes, isDraft));
        }
    }

    [OneTimeTearDown]
    public async Task DeleteAsync()
    {
        foreach (var repository in _repositories)
            repository.Dispose();
        await _forge.DisposeAsync();
    }

    private static string Code(int retries, int pages) => $"class Client\n{{\n    int Retries => {retries};\n\n    int Pages => {pages};\n}}\n";

    private static string Credential(string userName, string password) => $"echo username={userName}; echo password={password}";

    /// <summary>A new local repository with one on the server as its remote.</summary>
    /// <param name="helper">The shell command of its credential helper.</param>
    private async Task<TestRepository> CloneAsync(string path, string helper)
    {
        var repository = new TestRepository();
        _repositories.Add(repository);
        await repository.InitializeAsync(new Uri(_forge.Address, $"{path}.git"), helper);
        return repository;
    }

    private async Task<ChangeContextTool.ChangeContext> ExplainAsync(params (string, object?)[] arguments)
    {
        var result = await CallAsync<ChangeContextTool.ChangeContext>("change_context", arguments);
        (result.Platform, result.Workspace, result.Note).Should().Be((_forge.Platform, _path, null));
        return result.Result;
    }

    private async Task<IReadOnlyList<string>> ListAsync(params (string, object?)[] arguments) =>
        [.. (await CallAsync<PagedResult<WorkItemEntry>>("work_items", arguments)).Result.Items.Select(item => item.Id)];

    // Asked directly, as the server remembers the answer longer than the container lives.
    [Test]
    public async Task Probe_TellsThePlatform() =>
        (await PlatformDetector.ProbeAsync(_forge.Address, CancellationToken.None)).Should().Be(_forge.Platform);

    // The commit on the branch, which the platform has to connect to the pull request, as its message says nothing.
    [Test]
    public async Task ChangeContext_ExplainsWhatChangedASymbol()
    {
        var context = await ExplainAsync(("symbol", "Client.Retries"), ("maxCommits", 1));

        var commit = context.Commits.Single();
        (commit.Hash, commit.Message, commit.Note).Should().Be((_retryCommit, "Raise the retry limit", null));
        var pull = context.PullRequests.Single();
        commit.PullRequests.Should().Equal(pull.PullRequest.Url);
        (pull.PullRequest.Id, pull.PullRequest.State, pull.PullRequest.MergeCommit).Should().Be((_retryPull, "Merged", _mergeCommit));
        var issue = context.WorkItems.Single();
        (issue.Item.Id, issue.Item.Title, issue.Item.State).Should().Be((_uploadsIssue, "Uploads time out", "Closed"));
        issue.Description.Should().Be("Users on slow networks give up.");
        issue.Discussions!.Single().Comments.Single().Text.Should().Be("Same here");
    }

    // With the messages that the platform itself gives these commits.
    [Test]
    public async Task ChangeContext_ExplainsTheCommitsThatMergingMakes()
    {
        var merge = await ExplainAsync(("commit", _mergeCommit));
        merge.PullRequests.Select(pull => pull.PullRequest.Id).Should().Equal(_retryPull);
        merge.WorkItems.Select(item => item.Item.Id).Should().Equal(_uploadsIssue);

        var squash = await ExplainAsync(("filePath", "Client.cs"), ("line", 5), ("maxCommits", 1));
        squash.Commits.Single().Hash.Should().Be(_squashCommit);
        squash.PullRequests.Select(pull => pull.PullRequest.Id).Should().Equal(_pagesPull);
        squash.WorkItems.Should().BeEmpty();

        // Checked by itself, as the pull request is also found, but slowly, when the message is not understood.
        if (_forge.Platform is BoardPlatform.Gitea or BoardPlatform.Forgejo)
        {
            ChangeContextTool.NumberOf(merge.Commits.Single().Message).Should().Be(_retryPull);
            ChangeContextTool.NumberOf(squash.Commits.Single().Message).Should().Be(_pagesPull);
        }
    }

    [Test]
    public async Task ChangeContext_ExplainsTheCurrentBranch()
    {
        var context = await ExplainAsync();

        context.Branch.Should().Be("feature/progress");
        var pull = context.PullRequests.Single();
        (pull.PullRequest.Id, pull.PullRequest.State, pull.PullRequest.IsDraft).Should().Be((_progressPull, "Open", true));
        pull.WorkItems.Single().Relationship.Should().Contain("Closes");
        context.WorkItems[0].Item.Id.Should().Be(_progressIssue);
        // Only GitLab's is part of another issue, which then comes along.
        context.WorkItems.Skip(1).Select(item => item.Item.Id).Should().Equal(_forge.Relationship == "Parent" ? [_uploadsIssue] : []);
    }

    [Test]
    public async Task WorkItems_SearchesFiltersAndPages()
    {
        (await ListAsync(("state", "Open"))).Should().Equal(_progressIssue);
        (await ListAsync(("state", "Closed"))).Should().Equal(_uploadsIssue);
        (await ListAsync(("query", "networks uploads"))).Should().Equal(_uploadsIssue);
        (await ListAsync(("query", "networks uploads"), ("state", "Open"))).Should().BeEmpty();
        (await ListAsync(("label", "Network"), ("assignee", _forge.UserName))).Should().Equal(_uploadsIssue);
        (await ListAsync(("kind", _forge.LinkedKind))).Should().Contain(_progressIssue);

        (await ListAsync(("pageSize", 1))).Should().Equal(_progressIssue);
        (await ListAsync(("pageSize", 1), ("page", 1))).Should().Equal(_uploadsIssue);
    }

    [Test]
    public async Task WorkItem_HasItsLinksAndPullRequests()
    {
        var issue = (await CallAsync<WorkItemDetails>("work_item", ("id", $"#{_uploadsIssue}"))).Result;
        (issue.Item.Title, issue.Item.State, issue.Item.Author, issue.HasMoreDiscussions).Should().Be(("Uploads time out", "Closed", _forge.UserName, false));
        issue.Item.ClosedAt.Should().NotBeNull();
        issue.Item.Labels.Should().Equal("network");
        issue.Links!.Where(link => link.Relationship.Contains(_forge.InverseRelationship)).Select(link => link.Item.Id).Should().Equal(_progressIssue);
        var closing = issue.PullRequests!.Single(link => link.Relationship.Contains("Closes")).PullRequest;
        (closing.Id, closing.MergeCommit).Should().Be((_retryPull, _mergeCommit));

        // By the address that the platform gives it.
        var linked = issue.Links!.First(link => link.Item.Id == _progressIssue).Item;
        var other = (await CallAsync<WorkItemDetails>("work_item", ("id", linked.Url))).Result;
        (other.Item.Id, other.Item.Kind).Should().Be((_progressIssue, _forge.LinkedKind));
        other.Links!.Where(link => link.Relationship.Contains(_forge.Relationship)).Select(link => link.Item.Id).Should().Equal(_uploadsIssue);

        (await CallFailingAsync("work_item", ("id", "999"))).Should().Contain($"{_path} has no work item 999");
    }

    [Test]
    public async Task PullRequest_HasItsDiscussions()
    {
        var pull = (await CallAsync<PullRequestDetails>("pull_request", ("id", _retryPull))).Result;
        (pull.PullRequest.SourceBranch, pull.PullRequest.TargetBranch, pull.HasMoreDiscussions).Should().Be(("feature/retry", "main", false));
        pull.Description.Should().Be($"Closes #{_uploadsIssue}");
        pull.WorkItems.Single().Item.Id.Should().Be(_uploadsIssue);
        pull.Discussions!.Select(discussion => discussion.Comments.Single().Text).Should().Equal("Looks good", "Why three and not five?");
        var thread = pull.Discussions![1];
        (thread.FilePath, thread.Line, thread.IsResolved).Should().Be(("Client.cs", 3, false));

        var first = (await CallAsync<PullRequestDetails>("pull_request", ("id", pull.PullRequest.Url), ("maxDiscussions", 1))).Result;
        (first.PullRequest.Id, first.Discussions!.Count, first.HasMoreDiscussions).Should().Be((_retryPull, 1, true));
    }

    // Also the user's own password, which git can have for Gitea and Forgejo, and a token in the remote's URL.
    [Test]
    public async Task Credentials_CanBeWhateverGitUses()
    {
        var helpers = new List<string> { Credential(_forge.UserName, _apiToken) };
        if (_forge.Password is { } password)
            helpers.Add(Credential(_forge.UserName, password));
        foreach (var helper in helpers)
            await ReadAsync(await CloneAsync(_path, helper));

        var embedded = await CloneAsync(_path, "true");
        await embedded.GitAsync("remote", "set-url", "origin", $"http://{_forge.UserName}:{_apiToken}@{_forge.Address.Authority}/{_path}.git");
        await ReadAsync(embedded);

        // Such as git@localhost:group/app.git, which says nothing about the port of the website.
        var ssh = await CloneAsync(_path, Credential(_forge.UserName, _apiToken));
        await ssh.GitAsync("remote", "set-url", "origin", $"ssh://git@localhost:2222/{_path}.git");
        await ssh.GitAsync("config", "roslynaut.https://localhost.address", _forge.Address.AbsoluteUri);
        await ReadAsync(ssh);

        async Task ReadAsync(TestRepository repository)
        {
            var issue = await CallAsync<WorkItemDetails>("work_item", ("projectPath", repository.Root), ("id", _uploadsIssue));
            (issue.Platform, issue.Workspace, issue.Note, issue.Result.Item.Title).Should().Be((_forge.Platform, _path, null, "Uploads time out"));
        }
    }

    [Test]
    public async Task Credentials_ThatCannotReadIssues_AreReported()
    {
        foreach (var token in new[] { _gitToken, "no-such-token" })
        {
            var repository = await CloneAsync(_path, Credential(_forge.UserName, token));
            foreach (var (tool, id) in new[] { ("work_item", _uploadsIssue), ("pull_request", _retryPull) })
            {
                var error = await CallFailingAsync(tool, ("projectPath", repository.Root), ("id", id));
                error.Should().Contain($"Could not read {_path} on {_forge.Platform}").And.Contain("With git's credential:").And.Contain("With no credentials:");
                _forge.ApiScopes.Should().AllSatisfy(scope => error.Should().Contain(scope));
            }
        }
    }

    [Test]
    public async Task PublicRepository_IsReadWithoutCredentials()
    {
        foreach (var helper in new[] { "true", Credential(_forge.UserName, "no-such-token") })
        {
            var repository = await CloneAsync(_publicPath, helper);
            var issues = await CallAsync<PagedResult<WorkItemEntry>>("work_items", ("projectPath", repository.Root));
            (issues.Workspace, issues.Result.Items.Single().Id).Should().Be((_publicPath, _publicIssue));
            issues.Note.Should().Contain("without credentials");
        }
    }
}
