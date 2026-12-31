using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using Roslynaut.Caching;
using Roslynaut.Tools;

namespace Roslynaut.Boards;

[JsonConverter(typeof(JsonStringEnumConverter<BoardPlatform>))]
public enum BoardPlatform
{
    GitHub,
    GitLab,
    Gitea,
    Forgejo,
    AzureDevOps,
}

/// <summary>A repository on a platform.</summary>
/// <param name="BaseAddress">The address of the platform's website, which can be below a path of its host. Ends with a slash.</param>
/// <param name="Path">The path of the workspace, as BoardHub takes it: "owner/repository", "group/subgroup/project", "organization/project/repository".</param>
internal sealed record BoardRepository(BoardPlatform Platform, Uri BaseAddress, string Path);

/// <summary>
/// Tells which platform serves a repository: by its host or the shape of its address, else by the user's git configuration, else by asking the
/// host, which is remembered.
/// </summary>
public sealed class PlatformDetector(ICache cache)
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        // Where a host redirects to, such as its sign-in page, says less than its own headers.
        AllowAutoRedirect = false,
        UseCookies = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 4_000_000,
        DefaultRequestHeaders = { { "User-Agent", "Roslynaut" }, { "Accept", "application/json" } },
    };

    internal async Task<BoardRepository> DetectAsync(string directory, Uri address, CancellationToken cancellationToken)
    {
        var root = new Uri(address.GetLeftPart(UriPartial.Authority) + "/");
        var segments = address.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        switch (address.Host)
        {
            case "github.com":
                return Repository(BoardPlatform.GitHub, root, segments);
            case "gitlab.com":
                return Repository(BoardPlatform.GitLab, root, segments);
            case "gitea.com":
                return Repository(BoardPlatform.Gitea, root, segments);
            case "codeberg.org":
                return Repository(BoardPlatform.Forgejo, root, segments);
            case "dev.azure.com":
                return Repository(BoardPlatform.AzureDevOps, root, segments);
            case "bitbucket.org":
            case var host when host.EndsWith(".ghe.com", StringComparison.Ordinal):
                throw new McpException($"The issues and pull requests of {address.Host} cannot be read: only GitHub, GitHub Enterprise Server, GitLab, Gitea, Forgejo and Azure DevOps are supported.");
        }

        var configured = await ConfigurationAsync(directory, "roslynaut", address, cancellationToken);
        Uri? website = null;
        if (configured.TryGetValue("roslynaut.address", out var text))
        {
            if (!Uri.TryCreate(text.TrimEnd('/') + "/", UriKind.Absolute, out website) || website.Scheme is not ("https" or "http") || website.UserInfo != "")
                throw new McpException($"The git setting roslynaut.<url>.address for {address.Host} has to be an http(s) address without a user.");
            // The remote of a website below a path can have that path too.
            var prefix = website.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Take(prefix.Length).SequenceEqual(prefix, StringComparer.OrdinalIgnoreCase))
                segments = segments[prefix.Length..];
        }

        if (configured.TryGetValue("roslynaut.platform", out var name))
        {
            return Enum.TryParse<BoardPlatform>(name.Replace("-", ""), ignoreCase: true, out var platform) && Enum.IsDefined(platform)
                ? Repository(platform, website ?? root, segments)
                : throw new McpException($"The git setting roslynaut.<url>.platform for {address.Host} has to be one of {string.Join(", ", Enum.GetNames<BoardPlatform>())}, not {name}.");
        }

        if (segments.Any(IsAzureMarker))
            return Repository(BoardPlatform.AzureDevOps, website ?? root, segments);

        // What users of Git Credential Manager set for a host that it does not recognize.
        var provider = (await ConfigurationAsync(directory, "credential.provider", address, cancellationToken)).Values.FirstOrDefault()?.ToLowerInvariant();
        if (provider is "github" or "gitlab" && website is null)
            return Repository(provider == "github" ? BoardPlatform.GitHub : BoardPlatform.GitLab, root, segments);

        // The website itself can be below a path, as in https://example.com/git/owner/repository.
        // ponytail: such a host is asked at its root first on every call, as only what was found is remembered; roslynaut.<url>.address saves that.
        for (var depth = 0; depth <= Math.Min(website is null ? 2 : 0, segments.Length - 2); depth++)
        {
            var candidate = website ?? new Uri(root, string.Concat(segments.Take(depth).Select(segment => Uri.EscapeDataString(segment) + "/")));
            if (await RecallAsync(candidate, cancellationToken) is { } found)
                return Repository(found, candidate, segments[depth..]);
        }

        throw new McpException(
            $"Could not tell which platform {address.Host} is: it answers like none of {string.Join(", ", Enum.GetNames<BoardPlatform>())}. The user can set it with "
            + $"git config --global roslynaut.https://{address.Authority}.platform <platform>, and if the website has another address, with ....address <url>.");
    }

    private static bool IsAzureMarker(string segment) => segment is "_git" or "_ssh";

    /// <summary>The path of the repository on its platform, from the parts of its address below that of the website.</summary>
    internal static BoardRepository Repository(BoardPlatform platform, Uri website, string[] segments)
    {
        if (platform == BoardPlatform.AzureDevOps)
        {
            var marker = Array.FindIndex(segments, IsAzureMarker);
            var name = segments.Skip(marker + 1).FirstOrDefault(segment => segment is not ("_full" or "_optimized"));
            if (marker >= 1 && name is not null)
            {
                // A server can be below a path, /tfs by default. The project is left out when its repository has the same name.
                var parents = segments[..marker];
                var prefix = parents[0].Equals("tfs", StringComparison.OrdinalIgnoreCase) ? 1 : Math.Max(0, parents.Length - 2);
                if (parents[prefix..] is [var organization, .. var project] && project.Length <= 1)
                {
                    return new(platform, new Uri(website, string.Concat(parents[..prefix].Select(segment => Uri.EscapeDataString(segment) + "/"))),
                        $"{organization}/{(project is [var other] ? other : name)}/{name}");
                }
            }
        }
        else if (segments.Length == 2 || segments.Length > 2 && platform == BoardPlatform.GitLab)
        {
            return new(platform, website, string.Join('/', segments));
        }

        throw new McpException($"{website}{string.Join('/', segments)} is not the address of a repository on {platform}.");
    }

    /// <summary>The settings of a section, or one of them, that apply to an address, by their names in lower case.</summary>
    private static async Task<Dictionary<string, string>> ConfigurationAsync(string directory, string name, Uri address, CancellationToken cancellationToken)
    {
        // Fails when there are none. For a single setting, git returns just its value.
        var (exitCode, output) = await DotnetCli.RunAsync(
            "git", ["-C", directory, "config", "--get-urlmatch", name, address.AbsoluteUri], TimeSpan.FromMinutes(1), cancellationToken);
        var lines = exitCode == 0 ? output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : [];
        return name.Contains('.')
            ? lines.Take(1).ToDictionary(_ => name)
            : lines.Select(line => line.Split(' ', 2)).Where(parts => parts.Length == 2).ToDictionary(parts => parts[0], parts => parts[1].Trim());
    }

    /// <summary>What a website is, from the cache or else from asking it. The answer holds no more than the platform's name.</summary>
    private async Task<BoardPlatform?> RecallAsync(Uri website, CancellationToken cancellationToken)
    {
        // The cache never drops an entry, so the month makes it ask again some time after a host moved to another platform.
        var key = $"platform {DateTime.UtcNow:yyyy-MM} {website.AbsoluteUri}";
        try
        {
            return await Task.Run(() => cache.GetOrAdd(key, () => ProbeAsync(website, cancellationToken).GetAwaiter().GetResult() ?? throw new UnknownPlatformException()), cancellationToken);
        }
        catch (UnknownPlatformException)
        {
            return null;
        }
    }

    /// <summary>Keeps an unknown answer out of the cache, as it can be that of a proxy or a server that is down.</summary>
    private sealed class UnknownPlatformException : Exception;

    /// <summary>
    /// Asks a website what it is, without credentials, as it is not known yet whether they are meant for it. Every platform gives itself away
    /// in its headers whatever the request, except Gitea and Forgejo, which tell their version at the first address asked for.
    /// </summary>
    internal static async Task<BoardPlatform?> ProbeAsync(Uri website, CancellationToken cancellationToken)
    {
        var first = await GetAsync("api/v1/version");
        if (first.Headers.Contains("X-TFS-ProcessId"))
            return BoardPlatform.AzureDevOps;
        if (first.Headers.Contains("X-Gitlab-Meta"))
            return BoardPlatform.GitLab;
        if (first.Headers.Contains("X-GitHub-Request-Id") || first.Headers.Contains("X-GitHub-Enterprise-Version"))
            return BoardPlatform.GitHub;
        // Forgejo adds the version of Gitea it is compatible with to its own, as in 11.0.0+gitea-1.22.0.
        if (first.Status == HttpStatusCode.OK && Text(first, "version") is { } version)
            return version.Contains("+gitea-") ? BoardPlatform.Forgejo : BoardPlatform.Gitea;

        // An instance that only answers users who signed in says so.
        if (RequiresSignIn(first))
            return RequiresSignIn(await GetAsync("api/forgejo/v1/version")) ? BoardPlatform.Forgejo : BoardPlatform.Gitea;
        // Behind a proxy that drops headers it does not know.
        if (await GetAsync("api/v4/version") is { Status: HttpStatusCode.Unauthorized } gitLab && Text(gitLab, "message") == "401 Unauthorized")
            return BoardPlatform.GitLab;
        return Text(await GetAsync("api/v3/meta"), "installed_version") is not null ? BoardPlatform.GitHub : null;

        async Task<(HttpStatusCode Status, System.Net.Http.Headers.HttpResponseHeaders Headers, string Body)> GetAsync(string path)
        {
            try
            {
                using var response = await Http.GetAsync(new Uri(website, path), cancellationToken);
                return (response.StatusCode, response.Headers, await response.Content.ReadAsStringAsync(cancellationToken));
            }
            catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                throw new McpException($"Could not reach {website} to tell which platform it is: {e.Message} If its website has another address, the user can set it with "
                    + $"git config --global roslynaut.https://{website.Authority}.address <url>.");
            }
        }

        static bool RequiresSignIn((HttpStatusCode Status, System.Net.Http.Headers.HttpResponseHeaders, string) response) =>
            response.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && Text(response, "message")?.Contains("signed in", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static string? Text((HttpStatusCode, System.Net.Http.Headers.HttpResponseHeaders, string Body) response, string property)
    {
        try
        {
            using var json = JsonDocument.Parse(response.Body);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
