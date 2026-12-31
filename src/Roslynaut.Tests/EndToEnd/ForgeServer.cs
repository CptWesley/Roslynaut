using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Roslynaut.Boards;
using Win32Exception = System.ComponentModel.Win32Exception;

namespace Roslynaut.Tests.EndToEnd;

/// <summary>
/// The server of a self-hosted platform in a container, and what <see cref="SelfHostedBoardTests{TServer}"/> does there as its users would.
/// To add a platform, derive from this and add it to the fixtures of those tests.
/// </summary>
public abstract class ForgeServer : IAsyncDisposable
{
    /// <summary>Leaves the containers running for the next run, as GitLab takes minutes to start. They then have to be removed by hand.</summary>
    private static readonly bool Reuse = Environment.GetEnvironmentVariable("ROSLYNAUT_REUSE_CONTAINERS") == "true";

    private HttpClient? _client;
    private IContainer? _container;

    /// <summary>The address of the website.</summary>
    public Uri Address { get; private set; } = null!;

    public abstract BoardPlatform Platform { get; }

    /// <summary>The user that creates everything.</summary>
    public abstract string UserName { get; }

    /// <summary>What the user signs in with, where the API takes that too.</summary>
    public virtual string? Password => null;

    /// <summary>The scopes of a token that can only push code, as those that credential managers get.</summary>
    public abstract string[] GitScopes { get; }

    /// <summary>The scopes that Roslynaut's README asks for.</summary>
    public abstract string[] ApiScopes { get; }

    /// <summary>What <see cref="CreateLinkedIssueAsync"/> makes the other issue to the new one.</summary>
    public abstract string Relationship { get; }

    /// <summary>And what the new one is to the other.</summary>
    public abstract string InverseRelationship { get; }

    /// <summary>The platform's name for the kind of issue that <see cref="CreateLinkedIssueAsync"/> creates.</summary>
    public virtual string LinkedKind => "Issue";

    /// <summary>The image, with the tag of an exact version, so that it is downloaded once and results are reproducible.</summary>
    protected abstract string Image { get; }

    protected abstract int ContainerPort { get; }

    /// <summary>
    /// The first of a hundred ports to try on the host. The server remembers for a month which platform is at an address, so each platform has
    /// ports of its own, outside those that systems give out as free ones, as <see cref="FakeForge"/> gets.
    /// </summary>
    protected abstract int FirstPort { get; }

    /// <summary>A path that anyone can get as soon as the server is ready.</summary>
    protected abstract string ReadyPath { get; }

    protected IContainer Container => _container!;

    /// <summary>Whether Docker runs here, with Linux containers: GitHub's Windows runners only have Windows containers.</summary>
    public static async Task<bool> IsDockerAvailableAsync()
    {
        try
        {
            var (exitCode, output) = await DotnetCli.RunAsync("docker", ["info", "--format", "{{.OSType}}"], TimeSpan.FromSeconds(30), CancellationToken.None);
            return exitCode == 0 && output.Trim().StartsWith("linux", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is Win32Exception or OperationCanceledException or TimeoutException || e.InnerException is Win32Exception)
        {
            return false;
        }
    }

    public async Task StartAsync()
    {
        // Servers put their own address in links, so it has to be known before they start.
        // ponytail: assumes Docker publishes ports on this machine; use the host of the container to support remote engines.
        var port = Reuse ? FirstPort : Enumerable.Range(FirstPort + 1, 99).First(IsFree);
        Address = new Uri($"http://localhost:{port}/");
        _client = new HttpClient { BaseAddress = Address };
        var builder = Configure(new ContainerBuilder(Image))
            .WithPortBinding(port, ContainerPort)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(
                request => request.ForPort((ushort)ContainerPort).ForPath(ReadyPath), wait => wait.WithTimeout(TimeSpan.FromMinutes(15))));
        if (Reuse)
            builder = builder.WithReuse(true).WithName($"roslynaut-{Platform}".ToLowerInvariant());
        _container = builder.Build();
        await _container.StartAsync();
        await SignInAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        // Disposing a reused container would stop it.
        if (_container is not null && !Reuse)
            await _container.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>Creates a token of the user.</summary>
    public abstract Task<string> CreateTokenAsync(params string[] scopes);

    /// <summary>Creates an empty repository in an organization or group of its own, and returns its path.</summary>
    public abstract Task<string> CreateRepositoryAsync(string name, bool isPrivate);

    /// <summary>Creates an issue assigned to the user, and returns its number.</summary>
    public abstract Task<string> CreateIssueAsync(string repository, string title, string description, string? label = null);

    /// <summary>Creates an issue that is linked to another, and returns its number.</summary>
    public abstract Task<string> CreateLinkedIssueAsync(string repository, string title, string other);

    public abstract Task CommentOnIssueAsync(string repository, string issue, string text);

    /// <summary>Creates a pull request of a pushed branch to main, and returns its number once the server has processed it.</summary>
    /// <param name="closes">The issue that it closes, according to its description.</param>
    public abstract Task<string> CreatePullRequestAsync(string repository, string branch, string title, string? closes = null, bool isDraft = false);

    public abstract Task CommentOnPullRequestAsync(string repository, string pullRequest, string text);

    /// <summary>Starts a review thread on a line that the pull request adds.</summary>
    public abstract Task CommentOnLineAsync(string repository, string pullRequest, string file, int line, string text);

    /// <summary>Merges a pull request, with a merge commit or, with squash, as one new commit, and returns the hash of that.</summary>
    public abstract Task<string> MergeAsync(string repository, string pullRequest, bool squash = false);

    public abstract Task<bool> IsClosedAsync(string repository, string issue);

    /// <summary>Adds the settings of the platform, which must be the same on every run for the container to be reused.</summary>
    protected abstract ContainerBuilder Configure(ContainerBuilder builder);

    /// <summary>Makes sure that the user exists, and passes a token of theirs to <see cref="Authenticate"/>.</summary>
    protected abstract Task SignInAsync();

    protected void Authenticate(string token) => _client!.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    protected Task<JsonElement> GetAsync(string path) => SendAsync(HttpMethod.Get, path);

    protected Task<JsonElement> PostAsync(string path, object body) => SendAsync(HttpMethod.Post, path, body);

    /// <summary>Sends a request to the platform's API and returns the JSON of the response, which can be empty.</summary>
    protected async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await _client!.SendAsync(request);
        var content = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{method} {path} failed with {response.StatusCode}: {content}", null, response.StatusCode);
        return content.Length == 0 ? default : JsonElement.Parse(content);
    }

    /// <summary>Opens a pull request, which fails until the server has processed the push of its branch, in the background.</summary>
    protected async Task<JsonElement> OpenPullRequestAsync(string path, object body)
    {
        return (await WaitForAsync(TryAsync, opened => opened is not null))!.Value;

        async Task<JsonElement?> TryAsync()
        {
            try
            {
                return await PostAsync(path, body);
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound || e.Message.Contains("does not exist", StringComparison.Ordinal))
            {
                return null;
            }
        }
    }

    /// <summary>Runs a command in the container and returns what it prints.</summary>
    protected async Task<string> ExecuteAsync(params string[] command)
    {
        var result = await Container.ExecAsync(command);
        return result.ExitCode == 0 ? result.Stdout.Trim() : throw new InvalidOperationException($"{command[0]} failed: {result.Stderr}");
    }

    /// <summary>Repeats a request until its result is as expected, for what servers process in the background.</summary>
    internal static async Task<T> WaitForAsync<T>(Func<Task<T>> send, Func<T, bool> isReady)
    {
        for (var attempt = 0; ; attempt++)
        {
            var result = await send();
            if (isReady(result))
                return result;
            if (attempt == 240)
                throw new TimeoutException($"The server did not finish processing. Last response: {result}");
            await Task.Delay(500);
        }
    }

    private static bool IsFree(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}

/// <summary>Gitea, and the base of <see cref="ForgejoServer"/>, as both have the same API.</summary>
public class GiteaServer : ForgeServer
{
    public override BoardPlatform Platform => BoardPlatform.Gitea;

    public override string UserName => "octocat";

    // Only good for the container.
    public override string Password => "roslynaut-container-password";

    public override string[] GitScopes => ["write:repository"];

    public override string[] ApiScopes => ["read:repository", "read:issue"];

    public override string Relationship => "Blocker";

    public override string InverseRelationship => "Blocked";

    protected override string Image => "gitea/gitea:29.0.0";

    protected override int ContainerPort => 3000;

    protected override int FirstPort => 21100;

    protected override string ReadyPath => "/api/healthz";

    protected override ContainerBuilder Configure(ContainerBuilder builder) => builder
        .WithEnvironment("GITEA__security__INSTALL_LOCK", "true")
        .WithEnvironment("GITEA__server__ROOT_URL", Address.AbsoluteUri);

    protected override async Task SignInAsync()
    {
        // Fails when the container is reused, as the user exists already; creating the token fails if it is anything else.
        await Container.ExecAsync(Command(
            $"user create --admin --username {UserName} --password {Password} --email {UserName}@example.com --must-change-password=false"));
        Authenticate(await CreateTokenAsync("all"));
    }

    // With the command line, as the API takes a password for it.
    public override Task<string> CreateTokenAsync(params string[] scopes) => ExecuteAsync(Command(
        $"user generate-access-token --username {UserName} --token-name {Guid.NewGuid():N} --scopes {string.Join(',', scopes)} --raw"));

    public override async Task<string> CreateRepositoryAsync(string name, bool isPrivate)
    {
        var owner = $"org-{Guid.NewGuid():N}";
        await PostAsync("api/v1/orgs", new { username = owner, visibility = "public" });
        await PostAsync($"api/v1/orgs/{owner}/repos", new { name, @private = isPrivate, default_branch = "main" });
        return $"{owner}/{name}";
    }

    public override async Task<string> CreateIssueAsync(string repository, string title, string description, string? label = null)
    {
        var labels = label is null ? [] : new[] { (await PostAsync($"{Api(repository)}/labels", new { name = label, color = "#ff0000" })).GetProperty("id").GetInt64() };
        var issue = Number(await PostAsync($"{Api(repository)}/issues", new { title, body = description, labels, assignees = new[] { UserName } }));
        // Issues are indexed in the background, and only found by a search after that.
        await WaitForAsync(
            () => GetAsync($"{Api(repository)}/issues?type=issues&state=all&q={Uri.EscapeDataString(title.Split(' ')[0])}"),
            found => found.EnumerateArray().Any(other => Number(other) == issue));
        return issue;
    }

    public override async Task<string> CreateLinkedIssueAsync(string repository, string title, string other)
    {
        var issue = await CreateIssueAsync(repository, title, "");
        var parts = repository.Split('/');
        await PostAsync($"{Api(repository)}/issues/{issue}/dependencies", new { owner = parts[0], repo = parts[1], index = long.Parse(other) });
        return issue;
    }

    public override Task CommentOnIssueAsync(string repository, string issue, string text) =>
        PostAsync($"{Api(repository)}/issues/{issue}/comments", new { body = text });

    public override async Task<string> CreatePullRequestAsync(string repository, string branch, string title, string? closes = null, bool isDraft = false) =>
        Number(await OpenPullRequestAsync($"{Api(repository)}/pulls", new
        {
            title = isDraft ? $"WIP: {title}" : title, body = closes is null ? "" : $"Closes #{closes}", head = branch, @base = "main",
        }));

    // A pull request is an issue to Gitea.
    public override Task CommentOnPullRequestAsync(string repository, string pullRequest, string text) => CommentOnIssueAsync(repository, pullRequest, text);

    public override Task CommentOnLineAsync(string repository, string pullRequest, string file, int line, string text) =>
        PostAsync($"{Api(repository)}/pulls/{pullRequest}/reviews", new { @event = "COMMENT", comments = new[] { new { path = file, body = text, new_position = line } } });

    public override async Task<string> MergeAsync(string repository, string pullRequest, bool squash = false)
    {
        var merged = await WaitForAsync(TryMergeAsync, pull => pull.GetProperty("merged").GetBoolean());
        return merged.GetProperty("merge_commit_sha").GetString()!;

        async Task<JsonElement> TryMergeAsync()
        {
            try
            {
                await PostAsync($"{Api(repository)}/pulls/{pullRequest}/merge", new { Do = squash ? "squash" : "merge", delete_branch_after_merge = true });
            }
            catch (HttpRequestException e) when (e.Message.Contains("try again later", StringComparison.OrdinalIgnoreCase))
            {
                // It is still checking whether it can be merged, which the pull request does not tell.
            }

            return await GetAsync($"{Api(repository)}/pulls/{pullRequest}");
        }
    }

    public override async Task<bool> IsClosedAsync(string repository, string issue) =>
        (await GetAsync($"{Api(repository)}/issues/{issue}")).GetProperty("state").GetString() == "closed";

    private static string Api(string repository) => $"api/v1/repos/{repository}";

    private static string Number(JsonElement item) => item.GetProperty("number").GetInt64().ToString();

    /// <summary>The image of Forgejo has a command with this name too. It refuses to run as root.</summary>
    private static string[] Command(string arguments) => ["su", "git", "-c", $"gitea admin {arguments}"];
}

public sealed class ForgejoServer : GiteaServer
{
    public override BoardPlatform Platform => BoardPlatform.Forgejo;

    protected override string Image => "codeberg.org/forgejo/forgejo:17.0.5";

    protected override int FirstPort => 21200;
}

/// <summary>The Community Edition of GitLab. It takes about three minutes to start, and 3 GB of memory.</summary>
public sealed class GitLabServer : ForgeServer
{
    /// <summary>Only good for the container.</summary>
    private const string AdminToken = "glpat-roslynaut-container-token";

    public override BoardPlatform Platform => BoardPlatform.GitLab;

    public override string UserName => "root";

    public override string[] GitScopes => ["read_repository", "write_repository"];

    public override string[] ApiScopes => ["read_api"];

    public override string Relationship => "Parent";

    public override string InverseRelationship => "Child";

    public override string LinkedKind => "Task";

    protected override string Image => "gitlab/gitlab-ce:19.7.0-ce.0";

    protected override int ContainerPort => 80;

    protected override int FirstPort => 21300;

    protected override string ReadyPath => "/users/sign_in";

    // Leaves out what the tests don't use, to start faster and with less memory.
    protected override ContainerBuilder Configure(ContainerBuilder builder) => builder
        .WithEnvironment("GITLAB_OMNIBUS_CONFIG", $"""
            external_url '{Address.AbsoluteUri.TrimEnd('/')}'
            nginx['listen_port'] = {ContainerPort}
            puma['worker_processes'] = 0
            sidekiq['concurrency'] = 5
            prometheus_monitoring['enable'] = false
            gitlab_kas['enable'] = false
            """)
        .WithCreateParameterModifier(parameters => parameters.HostConfig!.ShmSize = 256 * 1024 * 1024);

    /// <summary>GitLab has no API to create the first token, only a console, which takes a while to start.</summary>
    protected override async Task SignInAsync()
    {
        Authenticate(AdminToken);
        try
        {
            await GetAsync("api/v4/user");
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
        {
            await ExecuteAsync("gitlab-rails", "runner", $"""
                token = User.find_by_username('{UserName}').personal_access_tokens.build(name: 'admin', scopes: ['api'], expires_at: 364.days.from_now)
                token.set_token('{AdminToken}')
                token.save!
                """);
        }
    }

    public override async Task<string> CreateTokenAsync(params string[] scopes) =>
        (await PostAsync($"api/v4/users/{await UserIdAsync()}/personal_access_tokens", new
        {
            name = "roslynaut", scopes, expires_at = DateTime.UtcNow.AddDays(7).ToString("yyyy-MM-dd"),
        })).GetProperty("token").GetString()!;

    // In a subgroup, which only GitLab has.
    public override async Task<string> CreateRepositoryAsync(string name, bool isPrivate)
    {
        var (path, visibility) = ($"group-{Guid.NewGuid():N}", isPrivate ? "private" : "public");
        var group = await PostAsync("api/v4/groups", new { name = path, path, visibility });
        var subgroup = await PostAsync("api/v4/groups", new { name = "subgroup", path = "subgroup", visibility, parent_id = group.GetProperty("id").GetInt64() });
        var project = await PostAsync("api/v4/projects", new { name, path = name, visibility, namespace_id = subgroup.GetProperty("id").GetInt64(), default_branch = "main" });
        return project.GetProperty("path_with_namespace").GetString()!;
    }

    public override async Task<string> CreateIssueAsync(string repository, string title, string description, string? label = null) =>
        Number(await PostAsync($"{Api(repository)}/issues", new { title, description, labels = label ?? "", assignee_ids = new[] { await UserIdAsync() } }));

    /// <summary>Creates a task below an issue, which only GraphQL can do.</summary>
    public override async Task<string> CreateLinkedIssueAsync(string repository, string title, string other)
    {
        var types = await QueryAsync("query($path: ID!) { namespace(fullPath: $path) { workItemTypes { nodes { id name } } } }", new { path = repository });
        var type = types.GetProperty("namespace").GetProperty("workItemTypes").GetProperty("nodes").EnumerateArray()
            .Single(node => node.GetProperty("name").GetString() == "Task").GetProperty("id").GetString();
        var parent = $"gid://gitlab/WorkItem/{(await GetAsync($"{Api(repository)}/issues/{other}")).GetProperty("id").GetInt64()}";
        var created = await QueryAsync(
            """
            mutation($path: ID!, $title: String!, $type: WorkItemsTypeID!, $parent: WorkItemID!) {
              workItemCreate(input: { namespacePath: $path, title: $title, workItemTypeId: $type, hierarchyWidget: { parentId: $parent } }) { errors workItem { iid } }
            }
            """,
            new { path = repository, title, type, parent });
        return created.GetProperty("workItemCreate").GetProperty("workItem").GetProperty("iid").GetString()!;
    }

    public override Task CommentOnIssueAsync(string repository, string issue, string text) =>
        PostAsync($"{Api(repository)}/issues/{issue}/notes", new { body = text });

    public override async Task<string> CreatePullRequestAsync(string repository, string branch, string title, string? closes = null, bool isDraft = false)
    {
        var pull = Number(await OpenPullRequestAsync($"{Api(repository)}/merge_requests", new
        {
            title = isDraft ? $"Draft: {title}" : title, description = closes is null ? "" : $"Closes #{closes}", source_branch = branch, target_branch = "main",
        }));
        var processed = await WaitForAsync(
            () => GetAsync($"{Api(repository)}/merge_requests/{pull}"), found => found.GetProperty("detailed_merge_status").GetString() is "mergeable" or "draft_status");

        // GitLab links merge requests to commits and issues in the background. Its jobs for the push and for the merge request can both store the
        // link to an issue, so wait for at least one.
        await WaitForAsync(
            () => GetAsync($"{Api(repository)}/repository/commits/{processed.GetProperty("sha").GetString()}/merge_requests"), found => found.GetArrayLength() > 0);
        if (closes is not null)
        {
            await WaitForAsync(
                () => QueryAsync(
                    """
                    query($path: ID!, $number: String!) {
                      namespace(fullPath: $path) { workItem(iid: $number) { features { development { closingMergeRequests { nodes { id } } } } } }
                    }
                    """,
                    new { path = repository, number = closes }),
                data => data.GetProperty("namespace").GetProperty("workItem").GetProperty("features").GetProperty("development")
                    .GetProperty("closingMergeRequests").GetProperty("nodes").GetArrayLength() > 0);
        }

        return pull;
    }

    public override Task CommentOnPullRequestAsync(string repository, string pullRequest, string text) =>
        PostAsync($"{Api(repository)}/merge_requests/{pullRequest}/notes", new { body = text });

    public override async Task CommentOnLineAsync(string repository, string pullRequest, string file, int line, string text)
    {
        var refs = (await GetAsync($"{Api(repository)}/merge_requests/{pullRequest}")).GetProperty("diff_refs");
        await PostAsync($"{Api(repository)}/merge_requests/{pullRequest}/discussions", new
        {
            body = text,
            position = new
            {
                position_type = "text", old_path = file, new_path = file, new_line = line, base_sha = refs.GetProperty("base_sha").GetString(),
                start_sha = refs.GetProperty("start_sha").GetString(), head_sha = refs.GetProperty("head_sha").GetString(),
            },
        });
    }

    // Squashing also makes a merge commit, unless the project is set to fast-forward.
    public override async Task<string> MergeAsync(string repository, string pullRequest, bool squash = false) =>
        (await SendAsync(HttpMethod.Put, $"{Api(repository)}/merge_requests/{pullRequest}/merge", new { squash, should_remove_source_branch = true }))
            .GetProperty(squash ? "squash_commit_sha" : "merge_commit_sha").GetString()!;

    public override async Task<bool> IsClosedAsync(string repository, string issue) =>
        (await GetAsync($"{Api(repository)}/issues/{issue}")).GetProperty("state").GetString() == "closed";

    private static string Api(string repository) => $"api/v4/projects/{Uri.EscapeDataString(repository)}";

    private static string Number(JsonElement item) => item.GetProperty("iid").GetInt64().ToString();

    private async Task<long> UserIdAsync() => (await GetAsync("api/v4/user")).GetProperty("id").GetInt64();

    private async Task<JsonElement> QueryAsync(string query, object variables)
    {
        var response = await PostAsync("api/graphql", new { query, variables });
        return response.TryGetProperty("errors", out var errors) ? throw new InvalidOperationException($"GitLab rejected a query: {errors}") : response.GetProperty("data");
    }
}
