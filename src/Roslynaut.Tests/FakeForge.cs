using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Roslynaut.Tests;

/// <summary>
/// Stands in for a self-hosted platform on localhost, with a git repository that has it as its remote and a credential helper of its own, so
/// that the tests never use the credentials of whoever runs them.
/// </summary>
internal sealed class FakeForge : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Func<string, (int Status, object? Body, string? Header)> _answer;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("roslynaut-forge-");

    /// <param name="answer">Answers a path with a query: the status, what to send as JSON, and a header to add.</param>
    /// <param name="authorization">What a request needs to be answered at all, except for the version.</param>
    public FakeForge(Func<string, (int Status, object? Body, string? Header)> answer, string? authorization = null)
    {
        _answer = answer;
        Authorization = authorization;
        using (var free = new TcpListener(IPAddress.Loopback, 0))
        {
            free.Start();
            Address = new Uri($"http://localhost:{((IPEndPoint)free.LocalEndpoint).Port}/");
        }

        _listener.Prefixes.Add(Address.AbsoluteUri);
        _listener.Start();
        _ = ServeAsync();
    }

    public Uri Address { get; }

    public string? Authorization { get; }

    public string Root => _directory.FullName;

    public ConcurrentQueue<(string Path, string? Authorization)> Requests { get; } = new();

    public static string Basic(string userName, string password) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{password}"));

    /// <summary>A Gitea with one merged pull request, 7, that closes issue 5, whose merge made <paramref name="commit"/>.</summary>
    public static FakeForge Gitea(Func<string?> commit, string? authorization)
    {
        FakeForge forge = null!;
        object User(string login) => new { login };
        object Issue(int number, string title, string state) => new
        {
            number, title, state, body = "<!-- template --> Users on slow networks give up.", user = User("ann"), repository = new { full_name = "octo/app" },
            html_url = $"{forge.Address}octo/app/issues/{number}", labels = new[] { new { name = "network" } }, assignees = new[] { User("bob") },
            created_at = "2026-01-02T00:00:00Z", updated_at = "2026-01-03T00:00:00Z", closed_at = state == "closed" ? "2026-01-05T00:00:00Z" : null,
        };
        object Pull() => new
        {
            number = 7, title = "Raise the retry limit", state = "closed", merged = true, body = "Fixes #5", user = User("bob"),
            html_url = $"{forge.Address}octo/app/pulls/7", head = new { @ref = "feature/retry", sha = "" }, @base = new { @ref = "main", sha = "" },
            created_at = "2026-01-04T00:00:00Z", closed_at = "2026-01-05T00:00:00Z", merged_at = "2026-01-05T00:00:00Z", merge_commit_sha = commit(),
        };
        return forge = new(path => path.Split('?')[0] switch
        {
            "/api/v1/version" => (200, new { version = "1.24.0" }, null),
            "/api/v1/repos/octo/app" => (200, new { full_name = "octo/app", name = "app", html_url = $"{forge.Address}octo/app" }, null),
            "/api/v1/repos/octo/app/pulls/7" => (200, Pull(), null),
            "/api/v1/repos/octo/app/pulls" => (200, new[] { Pull() }, null),
            "/api/v1/repos/octo/app/issues/5" => (200, Issue(5, "Uploads time out", "closed"), null),
            "/api/v1/repos/octo/app/issues" => (200, path.Contains("state=open") ? new[] { Issue(9, "Show progress", "open") }
                : [Issue(9, "Show progress", "open"), Issue(5, "Uploads time out", "closed")], null),
            "/api/v1/repos/octo/app/issues/7/comments" => (200, new[] { new { user = User("ann"), body = "Why three and not five?", created_at = "2026-01-04T01:00:00Z" } }, null),
            var other when other == $"/api/v1/repos/octo/app/git/commits/{commit()}" => (200, new { sha = commit(), created = "2026-01-05T00:00:00Z", commit = new { message = "" } }, null),
            "/api/v1/repos/octo/app/issues/404" => (404, new { message = "Not Found" }, null),
            var other when other.StartsWith("/api/v1/repos/octo/app/issues/") || other.StartsWith("/api/v1/repos/octo/app/pulls/7/") => (200, Array.Empty<object>(), null),
            _ => (404, new { message = "Not Found" }, null),
        }, authorization);
    }

    /// <summary>Makes the directory a git repository with the platform as origin, whose credential helper runs a shell command.</summary>
    /// <param name="helper">Prints username= and password= lines; reads what git asks for from standard input.</param>
    public async Task InitializeAsync(string helper, string repository = "octo/app")
    {
        await GitAsync("init", "-q", "-b", "main");
        await GitAsync("remote", "add", "origin", $"{Address}{repository}.git");
        // The empty one drops those of the machine and the user.
        await GitAsync("config", "--add", "credential.helper", "");
        await GitAsync("config", "--add", "credential.helper", $"!f() {{ {helper}; }}; f");
    }

    /// <summary>Commits a file and returns the hash of the commit.</summary>
    public async Task<string> CommitAsync(string file, string text, string message)
    {
        File.WriteAllText(Path.Combine(Root, file), text.ReplaceLineEndings("\n"));
        await GitAsync("add", ".");
        await GitAsync("-c", "user.name=Ann", "-c", "user.email=ann@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", message);
        return (await GitAsync("rev-parse", "HEAD")).Trim();
    }

    public async Task<string> GitAsync(params string[] arguments)
    {
        var (exitCode, output) = await DotnetCli.RunAsync("git", ["-C", Root, .. arguments], TimeSpan.FromMinutes(1), CancellationToken.None);
        exitCode.Should().Be(0, output);
        return output;
    }

    public void Dispose()
    {
        _listener.Close();
        foreach (var file in _directory.EnumerateFiles("*", SearchOption.AllDirectories))
            file.Attributes = FileAttributes.Normal;
        _directory.Delete(recursive: true);
    }

    private async Task ServeAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            var (path, sent) = (context.Request.RawUrl!, context.Request.Headers["Authorization"]);
            Requests.Enqueue((path, sent));
            var (status, body, header) = Authorization is not null && sent != Authorization && !path.EndsWith("/version")
                ? (401, new { message = "token is required" }, null)
                : _answer(path);
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            if (header?.Split(": ", 2) is [var name, var value])
                context.Response.Headers[name] = value;
            context.Response.Close(JsonSerializer.SerializeToUtf8Bytes(body), willBlock: false);
        }
    }
}
