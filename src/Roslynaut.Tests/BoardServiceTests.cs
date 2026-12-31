using System.Net;
using BoardHub.Core;
using ModelContextProtocol;
using Roslynaut.Boards;
using Roslynaut.Caching;
using Roslynaut.Tools;

namespace Roslynaut.Tests;

/// <summary>Which platform and repository a git remote is, and which credential its requests carry.</summary>
public class BoardServiceTests
{
    private static BoardService Service() => new(new PlatformDetector(new InMemoryCache(16)));

    [TestCase("https://github.com/octo/app.git", ExpectedResult = "https://github.com/octo/app")]
    [TestCase("https://ann:secret@git.example.com:8443/octo/app", ExpectedResult = "https://git.example.com:8443/octo/app")]
    [TestCase("http://git.example.com/octo/app/", ExpectedResult = "http://git.example.com/octo/app")]
    [TestCase("git@github.com:octo/app.git", ExpectedResult = "https://github.com/octo/app")]
    [TestCase("git.example.com:group/sub/app.git", ExpectedResult = "https://git.example.com/group/sub/app")]
    [TestCase("ssh://git@git.example.com:2222/octo/app.git", ExpectedResult = "https://git.example.com/octo/app")]
    [TestCase("ssh://git@ssh.github.com:443/octo/app.git", ExpectedResult = "https://github.com/octo/app")]
    [TestCase("git@ssh.dev.azure.com:v3/org/My%20Project/app", ExpectedResult = "https://dev.azure.com/org/My%20Project/_git/app")]
    [TestCase("https://org.visualstudio.com/DefaultCollection/Project/_git/app", ExpectedResult = "https://dev.azure.com/org/Project/_git/app")]
    public string Remote_GivesTheAddressOnTheWebsite(string url) => GitRemote.Parse("origin", url).Address.AbsoluteUri;

    [TestCase(@"C:\repositories\app")]
    [TestCase("C:/repositories/app")]
    [TestCase("../app")]
    [TestCase("file:///srv/ann:secret/app.git")]
    public void Remote_WithoutAHost_SaysSo_WithoutItsUrl(string url) =>
        FluentActions.Invoking(() => GitRemote.Parse("backup", url)).Should().Throw<McpException>().Which.Message.Should().Contain("backup").And.NotContain("app");

    [TestCase(BoardPlatform.GitHub, "octo/app", ExpectedResult = "https://h/ octo/app")]
    [TestCase(BoardPlatform.GitLab, "group/sub/app", ExpectedResult = "https://h/ group/sub/app")]
    [TestCase(BoardPlatform.AzureDevOps, "org/Project/_git/app", ExpectedResult = "https://h/ org/Project/app")]
    [TestCase(BoardPlatform.AzureDevOps, "org/_git/app", ExpectedResult = "https://h/ org/app/app")]
    [TestCase(BoardPlatform.AzureDevOps, "tfs/Collection/_git/app", ExpectedResult = "https://h/tfs/ Collection/app/app")]
    [TestCase(BoardPlatform.AzureDevOps, "tfs/Collection/Project/_git/_full/app", ExpectedResult = "https://h/tfs/ Collection/Project/app")]
    public string Repository_IsThePathThatThePlatformTakes(BoardPlatform platform, string path)
    {
        var repository = PlatformDetector.Repository(platform, new Uri("https://h/"), path.Split('/'));
        return $"{repository.BaseAddress} {repository.Path}";
    }

    [Test]
    public void Repository_WithTooManyParts_IsRefused() =>
        FluentActions.Invoking(() => PlatformDetector.Repository(BoardPlatform.GitHub, new Uri("https://h/"), ["a", "b", "c"])).Should().Throw<McpException>();

    // As the platforms themselves answered in December 2026.
    [TestCase("/api/v1/version", 200, """{"version":"17.0.0-190-c0ac754+gitea-1.22.0"}""", null, ExpectedResult = BoardPlatform.Forgejo)]
    [TestCase("/api/v1/version", 200, """{"version":"29.0.0+dev-888-gd82631f102"}""", null, ExpectedResult = BoardPlatform.Gitea)]
    [TestCase("/api/v1/version", 403, """{"message":"Only signed in user is allowed to call APIs."}""", null, ExpectedResult = BoardPlatform.Gitea)]
    [TestCase("/api/v1/version", 302, "{}", "X-Gitlab-Meta: {}", ExpectedResult = BoardPlatform.GitLab)]
    [TestCase("/api/v4/version", 401, """{"message":"401 Unauthorized"}""", null, ExpectedResult = BoardPlatform.GitLab)]
    [TestCase("/api/v1/version", 302, "{}", "X-GitHub-Request-Id: 1", ExpectedResult = BoardPlatform.GitHub)]
    [TestCase("/api/v3/meta", 200, """{"installed_version":"3.20.1"}""", null, ExpectedResult = BoardPlatform.GitHub)]
    [TestCase("/api/v1/version", 404, "{}", "X-TFS-ProcessId: 1", ExpectedResult = BoardPlatform.AzureDevOps)]
    [TestCase("/", 200, "{}", null, ExpectedResult = null)]
    public async Task<BoardPlatform?> Probe_TellsThePlatform_WithoutCredentials(string path, int status, string body, string? header)
    {
        using var forge = new FakeForge(asked => asked == path ? (status, System.Text.Json.JsonDocument.Parse(body).RootElement, header) : (404, new { }, null));

        var platform = await PlatformDetector.ProbeAsync(forge.Address, CancellationToken.None);

        forge.Requests.Should().OnlyContain(request => request.Authorization == null);
        return platform;
    }

    [Test]
    public async Task Detection_IsRemembered_UnlessTheHostIsUnknown()
    {
        var version = "";
        using var forge = new FakeForge(path => path == "/git/api/v1/version" && version != "" ? (200, new { version }, null) : (404, new { }, null));
        await forge.InitializeAsync("true", "git/octo/app");
        var detector = new PlatformDetector(new InMemoryCache(16));
        var address = new Uri(forge.Address, "git/octo/app");

        (await FluentActions.Awaiting(() => detector.DetectAsync(forge.Root, address, CancellationToken.None)).Should().ThrowAsync<McpException>())
            .Which.Message.Should().Contain("git config --global roslynaut.");
        version = "1.24.0";
        var expected = new BoardRepository(BoardPlatform.Gitea, new Uri(forge.Address, "git/"), "octo/app");
        (await detector.DetectAsync(forge.Root, address, CancellationToken.None)).Should().Be(expected);
        version = "";
        (await detector.DetectAsync(forge.Root, address, CancellationToken.None)).Should().Be(expected);
    }

    [Test]
    public async Task Detection_FollowsTheGitConfiguration_WithoutAskingTheHost()
    {
        using var forge = new FakeForge(_ => (404, new { }, null));
        await forge.InitializeAsync("true");
        async Task<BoardRepository> DetectAsync() => await new PlatformDetector(new InMemoryCache(16)).DetectAsync(forge.Root, new Uri("https://git.example.com/octo/app"), CancellationToken.None);

        await forge.GitAsync("config", "credential.https://git.example.com.provider", "gitlab");
        (await DetectAsync()).Should().Be(new BoardRepository(BoardPlatform.GitLab, new Uri("https://git.example.com/"), "octo/app"));

        await forge.GitAsync("config", "roslynaut.https://git.example.com.platform", "azure-devops");
        await FluentActions.Awaiting(DetectAsync).Should().ThrowAsync<McpException>();

        await forge.GitAsync("config", "roslynaut.https://git.example.com.platform", "forgejo");
        await forge.GitAsync("config", "roslynaut.https://git.example.com.address", "https://web.example.com/code");
        (await DetectAsync()).Should().Be(new BoardRepository(BoardPlatform.Forgejo, new Uri("https://web.example.com/code/"), "octo/app"));
        forge.Requests.Should().BeEmpty();
    }

    [Test]
    public async Task Remote_IsUpstream_ThenThatOfTheBranch_ThenOrigin()
    {
        using var forge = new FakeForge(_ => (404, new { }, null));
        await forge.InitializeAsync("true");
        async Task<string> NameAsync(string? remote = null) => (await BoardService.RemoteAsync(forge.Root, remote, CancellationToken.None)).Name;

        (await NameAsync()).Should().Be("origin");
        await forge.GitAsync("remote", "add", "work", "https://github.com/work/app");
        await forge.GitAsync("config", "branch.main.remote", "work");
        (await NameAsync()).Should().Be("work");
        await forge.GitAsync("remote", "add", "upstream", "https://github.com/octo/app");
        (await NameAsync()).Should().Be("upstream");
        (await NameAsync("origin")).Should().Be("origin");
        (await FluentActions.Awaiting(() => NameAsync("https://ann:secret@evil.example/a/b")).Should().ThrowAsync<McpException>()).Which.Message.Should().NotContain("secret");
    }

    // Git's own token can be good for pushing only, as the one Git Credential Manager gets for GitLab.
    [Test]
    public async Task Query_TriesTheNextCredential_WhenThePlatformRefusesOne_AndKeepsTheOneThatWorks()
    {
        using var forge = FakeForge.Gitea(() => null, FakeForge.Basic("roslynaut", "API-token"));
        await forge.InitializeAsync("if grep -q '^username=roslynaut'; then echo username=roslynaut; echo password=API-token; else echo username=ann; echo password=PUSH-token; fi");
        var service = Service();
        var target = await service.TargetAsync(forge.Root, null, CancellationToken.None);
        async Task<BoardResult<string>> TitleAsync() => await service.QueryAsync(target, async access => (await access.Workspace.GetWorkItemAsync("5"))!.Title, CancellationToken.None);

        (await TitleAsync()).Should().Be(new BoardResult<string>(BoardPlatform.Gitea, "octo/app", null, "Uploads time out"));
        (await TitleAsync()).Result.Should().Be("Uploads time out");

        forge.Requests.Where(request => request.Path == "/api/v1/repos/octo/app").Select(request => request.Authorization)
            .Should().Equal(FakeForge.Basic("ann", "PUSH-token"), FakeForge.Basic("roslynaut", "API-token"));
        forge.Requests.Count(request => request.Path == "/api/v1/repos/octo/app/issues/5").Should().Be(1, "the response is kept for a while");
    }

    [Test]
    public async Task Query_ThatNoCredentialAllows_SaysWhatWasTried_WithoutTheTokens()
    {
        using var forge = FakeForge.Gitea(() => null, "none will do");
        await forge.InitializeAsync("echo username=ann; echo password=PUSH-token");
        await forge.GitAsync("remote", "set-url", "origin", $"http://ann:URL-token@{forge.Address.Authority}/octo/app.git");
        var service = Service();
        var target = await service.TargetAsync(forge.Root, null, CancellationToken.None);

        var error = (await FluentActions.Awaiting(() => service.QueryAsync(target, access => Task.FromResult(1), CancellationToken.None)).Should().ThrowAsync<McpException>()).Which;

        error.Message.Should().Contain("the password in the remote's URL").And.Contain("git's credential").And.Contain("no credentials").And.Contain("read:issue");
        error.ToString().Should().NotContain("URL-token").And.NotContain("PUSH-token");
    }

    [Test]
    public async Task Query_WithoutCredentials_IsAnonymous_AndSaysSo()
    {
        using var forge = FakeForge.Gitea(() => null, null);
        await forge.InitializeAsync("true");
        var service = Service();

        var result = await service.QueryAsync(await service.TargetAsync(forge.Root, null, CancellationToken.None), access => Task.FromResult(access.Workspace.Path), CancellationToken.None);

        result.Result.Should().Be("octo/app");
        result.Note.Should().Contain("without credentials");
        forge.Requests.Should().OnlyContain(request => request.Authorization == null);
    }

    // The answer of an askpass program would be a window in front of the user, or a prompt that nobody answers.
    [Test]
    [NonParallelizable]
    public async Task Fill_NeverPrompts()
    {
        using var forge = new FakeForge(_ => (404, new { }, null));
        await forge.InitializeAsync("true");
        await forge.GitAsync("config", "core.askPass", "echo");
        var before = Environment.GetEnvironmentVariable("GIT_ASKPASS");
        Environment.SetEnvironmentVariable("GIT_ASKPASS", "echo");
        try
        {
            (await GitCredentials.FillAsync(forge.Root, forge.Address, null, CancellationToken.None)).Should().BeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_ASKPASS", before);
        }
    }

    // A remote can name any host, which must not get a token by looking like GitLab.
    [TestCase(BoardPlatform.GitHub, "https://github.com/", null, ExpectedResult = "GH_TOKEN")]
    [TestCase(BoardPlatform.GitHub, "https://evil.example/", null, ExpectedResult = null)]
    [TestCase(BoardPlatform.GitHub, "https://git.example.com/", "GH_HOST=git.example.com", ExpectedResult = "GH_ENTERPRISE_TOKEN")]
    [TestCase(BoardPlatform.GitLab, "https://gitlab.com/", null, ExpectedResult = "GITLAB_TOKEN")]
    [TestCase(BoardPlatform.GitLab, "https://evil.example/", null, ExpectedResult = null)]
    [TestCase(BoardPlatform.GitLab, "https://git.example.com/", "GITLAB_HOST=https://git.example.com", ExpectedResult = "GITLAB_TOKEN")]
    [TestCase(BoardPlatform.GitLab, "http://git.example.com/", "GITLAB_HOST=git.example.com", ExpectedResult = null)]
    [TestCase(BoardPlatform.GitLab, "https://gitlab.com/", "GITLAB_HOST=git.example.com", ExpectedResult = null)]
    [TestCase(BoardPlatform.AzureDevOps, "https://dev.azure.com/", null, ExpectedResult = "AZURE_DEVOPS_EXT_PAT")]
    [TestCase(BoardPlatform.AzureDevOps, "https://evil.example/", null, ExpectedResult = null)]
    public string? EnvironmentToken_OnlyGoesToItsHost(BoardPlatform platform, string website, string? host) =>
        BoardService.EnvironmentToken(platform, new Uri(website), name => name.EndsWith("_HOST") ? host?.StartsWith(name + "=") == true ? host[(name.Length + 1)..] : null : "token")?.Variable;

    [TestCase(BoardPlatform.GitHub, "gho_1", ExpectedResult = "Bearer gho_1")]
    [TestCase(BoardPlatform.GitLab, "glpat-1", ExpectedResult = "Bearer glpat-1")]
    [TestCase(BoardPlatform.AzureDevOps, "eyJ0.eyJ1.c2ln", ExpectedResult = "Bearer eyJ0.eyJ1.c2ln")]
    [TestCase(BoardPlatform.AzureDevOps, "pat", ExpectedResult = "Basic OnBhdA==")]
    [TestCase(BoardPlatform.Forgejo, "pat", ExpectedResult = "Basic YW5uOnBhdA==")]
    public async Task<string> Authentication_SendsTheCredentialAsThePlatformTakesIt(BoardPlatform platform, string password)
    {
        var request = new HttpRequestMessage();
        await new BoardService.Authentication(platform, new("ann", password, null)).AuthenticateAsync(request, TimeProvider.System, CancellationToken.None);
        // Some hosts refuse requests without one.
        request.Headers.UserAgent.ToString().Should().Be("Roslynaut");
        return request.Headers.Authorization!.ToString();
    }

    [TestCase("""{"name":"app","temp_clone_token":"ABC"}""", ExpectedResult = false)]
    [TestCase("""[{"runners_token" : "ABC"}]""", ExpectedResult = false)]
    [TestCase("""{"name":"app","temp_clone_token":"","runners_token":null,"ci_job_token_scope_enabled":true}""", ExpectedResult = true)]
    [TestCase("""{"body":"config: {\"token\": \"ABC\"}"}""", ExpectedResult = true)]
    public async Task<bool> Responses_WithATokenAreNotKept(string response)
    {
        var cache = new ResponseCache();
        await cache.SetAsync("key", response, TimeProvider.System, CancellationToken.None);
        return await cache.GetAsync("key", TimeProvider.System, CancellationToken.None) is not null;
    }
}
