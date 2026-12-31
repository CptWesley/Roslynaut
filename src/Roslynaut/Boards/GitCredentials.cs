using System.Diagnostics;
using System.Globalization;

namespace Roslynaut.Boards;

/// <summary>
/// A user name with a password or token. Deliberately not a record, whose ToString would print the password: it must never reach a log, an
/// error, a result or <see cref="Caching.ICache"/>.
/// </summary>
internal sealed class GitCredential(string userName, string password, DateTimeOffset? expiresAt)
{
    public string UserName => userName;

    public string Password => password;

    public DateTimeOffset? ExpiresAt => expiresAt;
}

/// <summary>Asks git for the credentials it would use itself, from whichever credential helper the user configured.</summary>
internal static class GitCredentials
{
    /// <summary>The user name under which users can keep a token for Roslynaut alone, for where git's own token cannot read issues.</summary>
    public const string OwnUserName = "roslynaut";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The credential git has for an address, or null when it has none without asking the user. Never tells git that a credential was wrong
    /// (git credential reject), which would delete it: one that cannot read issues is still good for pushing.
    /// </summary>
    /// <remarks>Does not use <see cref="DotnetCli"/>, which returns standard error with the output, to be quoted in errors.</remarks>
    public static async Task<GitCredential?> FillAsync(string directory, Uri address, string? userName, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("git")
        {
            ArgumentList = { "-C", directory, "-c", "credential.interactive=false", "credential", "fill" },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = DotnetCli.Utf8,
            StandardOutputEncoding = DotnetCli.Utf8,
            Environment =
            {
                // No prompt in a terminal, a window or a browser: nobody may be there to answer it. Set but empty, GIT_ASKPASS also turns
                // off core.askPass and SSH_ASKPASS.
                ["GIT_TERMINAL_PROMPT"] = "0", ["GIT_ASKPASS"] = "", ["GCM_INTERACTIVE"] = "never",
            },
        };
        start.Environment.Remove("GCM_TRACE_SECRETS");

        // Git ends a value at a line break, so one in a path or name could add a line of its own, such as another host.
        var path = Uri.UnescapeDataString(address.AbsolutePath).TrimStart('/');
        if (path.Any(char.IsControl) || userName?.Any(char.IsControl) == true)
            return null;

        try
        {
            using var process = Process.Start(start)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                // Read, so that the helper does not block on a full pipe, and dropped, as it may say anything.
                _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                await process.StandardInput.WriteAsync(
                    $"protocol={address.Scheme}\nhost={address.Authority}\npath={path}\n{(userName is null ? "" : $"username={userName}\n")}\n");
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token);
                return process.ExitCode == 0 ? Parse(await output) : null;
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static GitCredential? Parse(string output)
    {
        var values = new Dictionary<string, string>();
        foreach (var line in output.Split('\n'))
        {
            if (line.TrimEnd('\r').Split('=', 2) is [var name, var value])
                values[name] = value;
        }

        return values.GetValueOrDefault("password") is { Length: > 0 } password
            ? new(values.GetValueOrDefault("username", ""), password,
                long.TryParse(values.GetValueOrDefault("password_expiry_utc"), NumberStyles.None, CultureInfo.InvariantCulture, out var expiry)
                    ? DateTimeOffset.FromUnixTimeSeconds(expiry) : null)
            : null;
    }
}
