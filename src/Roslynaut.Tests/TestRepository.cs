namespace Roslynaut.Tests;

/// <summary>
/// A git repository in a temporary directory, with a credential helper of its own, so that the tests never use the credentials of whoever runs
/// them.
/// </summary>
internal class TestRepository : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("roslynaut-forge-");

    public string Root => _directory.FullName;

    /// <summary>Makes the directory a git repository with a platform as origin, whose credential helper runs a shell command.</summary>
    /// <param name="helper">Prints username= and password= lines; reads what git asks for from standard input.</param>
    public async Task InitializeAsync(Uri remote, string helper)
    {
        await GitAsync("init", "-q", "-b", "main");
        await GitAsync("remote", "add", "origin", remote.AbsoluteUri);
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

    public virtual void Dispose()
    {
        foreach (var file in _directory.EnumerateFiles("*", SearchOption.AllDirectories))
            file.Attributes = FileAttributes.Normal;
        _directory.Delete(recursive: true);
    }
}
