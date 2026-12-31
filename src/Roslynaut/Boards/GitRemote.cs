using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace Roslynaut.Boards;

/// <summary>Where a git remote's repository is on the web. Not a record, which would print the password a remote's URL can hold.</summary>
internal sealed partial class GitRemote
{
    private GitRemote(string name, Uri address, bool isSsh, string? userName, GitCredential? embedded) =>
        (Name, Address, IsSsh, UserName, Embedded) = (name, address, isSsh, userName, embedded);

    public string Name { get; }

    /// <summary>The address of the repository without user, password and .git: for an SSH remote, the one it most likely has over https.</summary>
    public Uri Address { get; }

    public bool IsSsh { get; }

    /// <summary>The user in the URL of an http remote, which picks the credential where git has several for a host.</summary>
    public string? UserName { get; }

    /// <summary>The password in the URL of an http remote, if it has one.</summary>
    public GitCredential? Embedded { get; }

    /// <summary>Reads the URL of a remote. The errors leave it out, as it can hold a password.</summary>
    /// <param name="host">The host to use instead of the URL's, such as what an alias in the SSH configuration stands for.</param>
    public static GitRemote Parse(string name, string url, string? host = null)
    {
        string path;
        var (isSsh, authority) = (true, "");
        var (scheme, userName, password) = ("https", (string?)null, (string?)null);
        if (url.Contains("://") && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" or "ssh" or "git" or "git+ssh")
        {
            isSsh = uri.Scheme.EndsWith("ssh", StringComparison.Ordinal);
            path = uri.AbsolutePath;
            // The port of SSH and git:// says nothing about that of the website.
            authority = uri.Scheme is "https" or "http" ? uri.Authority : uri.Host;
            scheme = uri.Scheme == "http" ? "http" : "https";
            if (uri.Scheme is "https" or "http" && uri.UserInfo.Split(':', 2) is [{ Length: > 0 } user, .. var rest])
                (userName, password) = (Uri.UnescapeDataString(user), rest is [{ Length: > 0 } secret] ? Uri.UnescapeDataString(secret) : null);
        }
        else if (!url.Contains("://") && ScpForm().Match(url) is { Success: true } scp)
        {
            (authority, path) = (scp.Groups["host"].Value, scp.Groups["path"].Value);
        }
        else
        {
            throw new McpException($"The git remote {name} is not on a host with issues and pull requests, but a local path or a URL of another kind.");
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToList();
        (authority, segments) = Normalize((host ?? authority).ToLowerInvariant(), segments);
        if (segments is [.., var last] && !segments.Contains("_git") && last.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            segments[^1] = last[..^4];
        return Uri.TryCreate($"{scheme}://{authority}/{string.Join('/', segments.Select(Uri.EscapeDataString))}", UriKind.Absolute, out var address)
            ? new(name, address, isSsh, userName, password is null ? null : new(userName!, password, null))
            : throw new McpException($"The URL of the git remote {name} has no valid host.");
    }

    /// <summary>The address on the website of what official hosts serve under other names: SSH over port 443, and Azure DevOps' SSH and older host.</summary>
    private static (string Authority, List<string> Segments) Normalize(string authority, List<string> segments)
    {
        switch (authority)
        {
            case "ssh.github.com":
                return ("github.com", segments);
            case "altssh.gitlab.com":
                return ("gitlab.com", segments);
            case "ssh.dev.azure.com" or "vs-ssh.visualstudio.com" when segments is ["v3", var organization, var project, var repository]:
                return ("dev.azure.com", [organization, project, "_git", repository]);
        }

        if (!authority.EndsWith(".visualstudio.com", StringComparison.Ordinal))
            return (authority, segments);
        if (segments is [var collection, ..] && collection.Equals("DefaultCollection", StringComparison.OrdinalIgnoreCase))
            segments.RemoveAt(0);
        return ("dev.azure.com", [authority[..authority.IndexOf('.')], .. segments]);
    }

    // git@host:owner/repository.git; a single letter before the colon is a drive.
    [GeneratedRegex(@"^(?:[^@/:]+@)?(?<host>[^@/:\\-][^@/:\\]+):(?<path>.+)$")]
    private static partial Regex ScpForm();
}
