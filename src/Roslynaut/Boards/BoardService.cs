using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using BoardHub.AzureDevOps;
using BoardHub.Core;
using BoardHub.Forgejo;
using BoardHub.Gitea;
using BoardHub.GitHub;
using BoardHub.GitLab;
using ModelContextProtocol;
using Roslynaut.Tools;

namespace Roslynaut.Boards;

/// <summary>The repository of a git remote, and what is needed to ask git for its credentials.</summary>
/// <param name="Directory">A directory in the local repository, whose git configuration applies.</param>
internal sealed record BoardTarget(string Directory, GitRemote Remote, BoardRepository Repository);

/// <summary>A repository opened with one credential, or none. Results that are cached per access never show what another credential can see.</summary>
internal sealed class BoardAccess(IWorkspace workspace, BoardPlatform platform, GitCredential? credential, string? note, DateTimeOffset expiresAt)
{
    public IWorkspace Workspace => workspace;

    public BoardPlatform Platform => platform;

    /// <summary>What it was opened with, to leave out of errors.</summary>
    public GitCredential? Credential => credential;

    /// <summary>What the results lack, if anything.</summary>
    public string? Note => note;

    public DateTimeOffset ExpiresAt => expiresAt;
}

/// <summary>
/// Opens the repository of a git remote on the platform that hosts it, through BoardHub, with the credentials git has for it. Tokens are only
/// ever kept in the private fields of <see cref="Authentication"/>, in memory, and go to no other host than the one they are for.
/// </summary>
public sealed class BoardService(PlatformDetector detector)
{
    /// <summary>How long to keep an opened repository, with its credential and the responses it got, before asking git and the platform again.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<(string Directory, string Remote, BoardRepository Repository), BoardAccess> _accesses = new();

    /// <summary>Finds the repository of a git remote and the platform that hosts it.</summary>
    /// <param name="remote">
    /// The name of the remote; without it upstream, as the issues of a fork are usually those of the original, else the remote of the current
    /// branch, else origin. Only a name: a URL would let an agent be talked into asking any host.
    /// </param>
    internal static async Task<GitRemote> RemoteAsync(string directory, string? remote, CancellationToken cancellationToken)
    {
        var remotes = (await AffectedTestsTool.GitAsync(directory, ["remote"], cancellationToken))
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (remotes.Length == 0)
            throw new McpException("The git repository has no remote, so there is no telling where its issues and pull requests are.");

        if (remote is null)
        {
            string?[] preferred = ["upstream", await ConfiguredAsync(), "origin", remotes[0]];
            remote = preferred.First(name => remotes.Contains(name))!;
        }
        else if (!remotes.Contains(remote))
        {
            // Not what was given instead, which can be a URL with a password.
            throw new McpException($"The git repository has no such remote; it has {string.Join(", ", remotes)}.");
        }

        // With url.<base>.insteadOf applied.
        var url = (await AffectedTestsTool.GitAsync(directory, ["remote", "get-url", remote], cancellationToken)).Split('\n')[0].Trim();
        var parsed = GitRemote.Parse(remote, url);

        // Such as github-work, which ~/.ssh/config gives another key for the same host.
        if (parsed.IsSsh && !parsed.Address.Host.Contains('.'))
        {
            var (exitCode, output) = await DotnetCli.RunAsync("ssh", ["-G", parsed.Address.Host], TimeSpan.FromSeconds(10), cancellationToken);
            if (exitCode == 0 && output.Split('\n').FirstOrDefault(line => line.StartsWith("hostname ", StringComparison.Ordinal)) is { } hostName)
                parsed = GitRemote.Parse(remote, url, hostName["hostname ".Length..].Trim());
        }

        return parsed;

        async Task<string?> ConfiguredAsync()
        {
            var branch = await BranchAsync(directory, cancellationToken);
            if (branch is null)
                return null;
            var (exitCode, output) = await DotnetCli.RunAsync("git", ["-C", directory, "config", $"branch.{branch}.remote"], TimeSpan.FromMinutes(1), cancellationToken);
            return exitCode == 0 ? output.Trim() : null;
        }
    }

    /// <summary>The current branch, or null when a commit is checked out instead.</summary>
    internal static async Task<string?> BranchAsync(string directory, CancellationToken cancellationToken)
    {
        var (exitCode, output) = await DotnetCli.RunAsync("git", ["-C", directory, "symbolic-ref", "--quiet", "--short", "HEAD"], TimeSpan.FromMinutes(1), cancellationToken);
        return exitCode == 0 ? output.Trim() : null;
    }

    /// <summary>The directory of a project or solution, to run git in.</summary>
    internal static string DirectoryOf(string projectPath)
    {
        var path = Path.GetFullPath(projectPath);
        return Directory.Exists(path) ? path
            : File.Exists(path) ? Path.GetDirectoryName(path)!
            : throw new McpException($"{projectPath} does not exist.");
    }

    internal async Task<BoardTarget> TargetAsync(string projectPath, string? remote, CancellationToken cancellationToken)
    {
        var directory = DirectoryOf(projectPath);
        var found = await RemoteAsync(directory, remote, cancellationToken);
        return new(directory, found, await detector.DetectAsync(directory, found.Address, cancellationToken));
    }

    /// <summary>
    /// Runs a query on a repository with the credential that worked last, else with each one there is until the platform accepts one for all
    /// that the query asks: git's own token can be good for the code but not for the issues.
    /// </summary>
    internal async Task<BoardResult<T>> QueryAsync<T>(BoardTarget target, Func<BoardAccess, Task<T>> query, CancellationToken cancellationToken)
    {
        var (platform, website, path) = target.Repository;
        var key = (target.Directory, target.Remote.Name, target.Repository);
        var problems = new List<string>();
        foreach (var (other, access) in _accesses)
        {
            if (access.ExpiresAt <= DateTimeOffset.UtcNow)
                _accesses.TryRemove(new(other, access));
        }

        if (_accesses.TryGetValue(key, out var known))
        {
            if (await TryAsync("the credential used before", known.Credential, () => Task.FromResult<BoardAccess?>(known)) is { } result)
                return result;
            _accesses.TryRemove(new(key, known));
            problems.Clear();
        }

        await foreach (var (source, credential) in CredentialsAsync(target, cancellationToken))
        {
            if (await TryAsync(source, credential, () => OpenAsync(credential)) is { } result)
                return result;
        }

        throw new McpException($"Could not read {path} on {platform} ({website}). {string.Join(" ", problems)} {Advice(platform, website)}");

        async Task<BoardResult<T>?> TryAsync(string source, GitCredential? credential, Func<Task<BoardAccess?>> open)
        {
            try
            {
                if (await open() is not { } access)
                {
                    problems.Add($"With {source}: it does not exist, or is hidden.");
                    return null;
                }

                var result = await query(access);
                _accesses[key] = access;
                return new(platform, access.Workspace.Path, access.Note, result);
            }
            catch (PlatformException e)
            {
                // Without the exception itself, and in case the platform repeats what it was sent.
                var message = credential is null ? e.Message : e.Message.Replace(credential.Password, "***");
                if (!IsRefusal(e))
                    throw new McpException(message);
                problems.Add($"With {source}: {message.TrimEnd('.')}.");
                return null;
            }
        }

        async Task<BoardAccess?> OpenAsync(GitCredential? credential)
        {
            var opened = Create(platform, website, credential);
            if (await opened.GetWorkspaceAsync(path, cancellationToken) is not { } workspace)
                return null;
            var expiresAt = DateTimeOffset.UtcNow + MaxAge;
            return new(workspace, platform, credential, credential is null ? AnonymousNote(platform) : null, credential?.ExpiresAt < expiresAt ? credential.ExpiresAt.Value : expiresAt);
        }
    }

    /// <summary>
    /// Whether another credential may do better. Azure DevOps answers a credential it does not accept with its sign-in page, as a success or
    /// a redirect; JSON that could not be read, which has an inner exception, is no sign-in page.
    /// </summary>
    private static bool IsRefusal(PlatformException e) =>
        e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || e.StatusCode < HttpStatusCode.BadRequest && e.InnerException is null;

    private static string? AnonymousNote(BoardPlatform platform) => platform == BoardPlatform.GitHub
        ? "Read without credentials, as git has none that work: GitHub then does not tell which issues a pull request closes, only which it mentions."
        : "Read without credentials, as git has none that work: links to what is not public are missing.";

    private static string Advice(BoardPlatform platform, Uri website)
    {
        var scopes = platform switch
        {
            BoardPlatform.GitHub => "repo, or read access to Issues, Pull requests and Contents",
            BoardPlatform.GitLab => "read_api, which the one Git Credential Manager gets for GitLab lacks",
            BoardPlatform.AzureDevOps => "Work Items (Read) and Code (Read)",
            _ => "read:repository and read:issue",
        };
        // Git Credential Manager would take a token stored for Azure DevOps under another user name as signing that user in instead.
        var how = platform != BoardPlatform.AzureDevOps ? $"give git one for {website.Host} under the user name {GitCredentials.OwnUserName}"
            : website.Host == "dev.azure.com" ? "set one in the environment variable AZURE_DEVOPS_EXT_PAT"
            : $"have git use a personal access token for {website.Host}, as Windows sign-in is not supported";
        return $"The token needs the scopes {scopes}. The user can {how}, as Roslynaut's README explains; never ask for a token in the conversation.";
    }

    /// <summary>
    /// The credentials to try, looked up one at a time: that in the remote's URL, git's own, git's for the user name roslynaut, the platform's
    /// environment variables, and none.
    /// </summary>
    private static async IAsyncEnumerable<(string Source, GitCredential? Credential)> CredentialsAsync(
        BoardTarget target, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var website = target.Repository.BaseAddress;
        // Git's credentials are per host, so a remote on another one than the website's says nothing about the credential for the website.
        var isSameHost = !target.Remote.IsSsh && target.Remote.Address.Authority == website.Authority && target.Remote.Address.Scheme == website.Scheme;
        var address = target.Remote.Address.Authority == website.Authority ? target.Remote.Address : new Uri(website, target.Repository.Path);
        var tried = new HashSet<string>();

        if (isSameHost && target.Remote.Embedded is { } embedded && tried.Add(embedded.Password))
            yield return ("the password in the remote's URL", embedded);
        if (await GitCredentials.FillAsync(target.Directory, address, isSameHost ? target.Remote.UserName : null, cancellationToken) is { } own && tried.Add(own.Password))
            yield return ("git's credential", own);
        if (await GitCredentials.FillAsync(target.Directory, address, GitCredentials.OwnUserName, cancellationToken) is { } named && tried.Add(named.Password))
            yield return ($"git's credential for the user name {GitCredentials.OwnUserName}", named);
        if (EnvironmentToken(target.Repository.Platform, website, Environment.GetEnvironmentVariable) is var (variable, token) && tried.Add(token))
            yield return ($"the environment variable {variable}", new("", token, null));
        yield return ("no credentials", null);
    }

    /// <summary>
    /// The token in the environment variable that the platform's own command line reads, only for the host that it is for: a repository's
    /// remote can name any host, which must not get the token by looking like the platform.
    /// </summary>
    internal static (string Variable, string Token)? EnvironmentToken(BoardPlatform platform, Uri website, Func<string, string?> get)
    {
        if (website.Scheme != Uri.UriSchemeHttps)
            return null;
        string[] variables = platform switch
        {
            BoardPlatform.GitHub when website.Host == "github.com" => ["GH_TOKEN", "GITHUB_TOKEN"],
            BoardPlatform.GitHub when IsHost(get("GH_HOST")) => ["GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN"],
            BoardPlatform.GitLab when IsHost(get("GITLAB_HOST") is { Length: > 0 } host ? host : "gitlab.com") => ["GITLAB_TOKEN"],
            BoardPlatform.AzureDevOps when website.Host == "dev.azure.com" => ["AZURE_DEVOPS_EXT_PAT"],
            _ => [],
        };
        foreach (var variable in variables)
        {
            if (get(variable) is { } token && !string.IsNullOrWhiteSpace(token))
                return (variable, token.Trim());
        }

        return null;

        // GITLAB_HOST can be a host or an address.
        bool IsHost(string? value) => value is { Length: > 0 }
            && Uri.TryCreate(value.Contains("://") ? value : $"https://{value}", UriKind.Absolute, out var uri)
            && uri.Scheme == website.Scheme && uri.Authority == website.Authority;
    }

    private static IPlatform Create(BoardPlatform platform, Uri website, GitCredential? credential)
    {
        // Without one, BoardHub skips what the platform does not tell anonymous users; it does not for GitLab, which then still gets the user agent.
        var authentication = credential is null && platform != BoardPlatform.GitLab ? null : new Authentication(platform, credential);
        var responses = new ResponseCache();
        return platform switch
        {
            BoardPlatform.GitHub => new GitHubPlatform(new() { BaseAddress = website, Authentication = authentication, Cache = responses }),
            BoardPlatform.GitLab => new GitLabPlatform(new() { BaseAddress = website, Authentication = authentication, Cache = responses }),
            BoardPlatform.Gitea => new GiteaPlatform(new() { BaseAddress = website, Authentication = authentication, Cache = responses }),
            BoardPlatform.Forgejo => new ForgejoPlatform(new() { BaseAddress = website, Authentication = authentication, Cache = responses }),
            _ => new AzureDevOpsPlatform(new() { BaseAddress = website, Authentication = authentication, Cache = responses }),
        };
    }

    /// <summary>
    /// Sends a credential of git, if any, the way the platform's API takes it. BoardHub only sends it to the host of the platform. Also adds the
    /// user agent that BoardHub leaves out for GitLab and Azure DevOps, as some hosts refuse requests without one.
    /// </summary>
    internal sealed class Authentication(BoardPlatform platform, GitCredential? credential)
        : IGitHubAuthentication, IGitLabAuthentication, IGiteaAuthentication, IForgejoAuthentication, IAzureDevOpsAuthentication
    {
        private readonly AuthenticationHeaderValue? _header = credential is null ? null : platform switch
        {
            BoardPlatform.GitHub or BoardPlatform.GitLab => new("Bearer", credential.Password),
            // Git Credential Manager gets an OAuth token by default, a JSON web token, but can also hold a personal access token.
            BoardPlatform.AzureDevOps => credential.Password.StartsWith("eyJ", StringComparison.Ordinal) && credential.Password.Count(character => character == '.') == 2
                ? new("Bearer", credential.Password)
                : Basic("", credential.Password),
            // As git sends it: it can be a token or the user's own password.
            _ => Basic(credential.UserName, credential.Password),
        };

        public Task AuthenticateAsync(HttpRequestMessage request, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            request.Headers.Authorization = _header;
            if (request.Headers.UserAgent.Count == 0)
                request.Headers.UserAgent.ParseAdd("Roslynaut");
            return Task.CompletedTask;
        }

        private static AuthenticationHeaderValue Basic(string userName, string password) =>
            new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{password}")));
    }
}

/// <summary>
/// Keeps the responses for one credential, in memory only: they can be private, so they do not belong in the database that
/// <see cref="Caching.ICache"/> keeps in the temporary directory. Leaves out those with a token: GitHub's of a repository has one to clone it with
/// (temp_clone_token), and GitLab's of a project one for its runners (runners_token), and BoardHub hands responses over as they came.
/// </summary>
internal sealed partial class ResponseCache : IPlatformRequestCache
{
    private readonly PlatformRequestCache _responses = new(new() { MaxAge = TimeSpan.FromMinutes(5), MaxBytes = 50_000_000 });

    public Task<string?> GetAsync(string key, TimeProvider timeProvider, CancellationToken cancellationToken) => _responses.GetAsync(key, timeProvider, cancellationToken);

    public Task SetAsync(string key, string response, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        Token().IsMatch(response) ? Task.CompletedTask : _responses.SetAsync(key, response, timeProvider, cancellationToken);

    // A property with a value; within a text, such as that of an issue, the quotes are escaped.
    [GeneratedRegex("""(?<!\\)"[^"\\]*token[^"\\]*"\s*:\s*"[^"]""", RegexOptions.IgnoreCase)]
    private static partial Regex Token();
}

/// <summary>What a query on a platform returns.</summary>
/// <param name="Workspace">The repository or project that was asked.</param>
/// <param name="Note">What the result lacks, such as when git has no credentials for the platform.</param>
public sealed record BoardResult<T>(BoardPlatform Platform, string Workspace, string? Note, T Result);
