using System.Collections.Concurrent;
using BoardHub.Core;
using ModelContextProtocol;

namespace Roslynaut.Boards;

/// <summary>
/// Makes the requests for the parts of one result, a few at a time, and lets the result do without the parts that fail, which
/// <see cref="Notes"/> then tells. A refused credential still fails the whole result, as another one may get all of it.
/// </summary>
internal sealed class BoardParts(GitCredential? credential, CancellationToken cancellationToken)
{
    /// <summary>Platforms limit how many requests a user makes at once, and a part can take a few.</summary>
    private const int MaxParallel = 8;
    private const int MaxNamed = 5;

    private readonly SemaphoreSlim _slots = new(MaxParallel);
    private readonly ConcurrentQueue<(string Part, Exception Error)> _failures = new();
    private volatile Exception? _rateLimit;

    /// <summary>Which parts are missing and why, or null when none are.</summary>
    public IReadOnlyList<string>? Notes => _failures.IsEmpty ? null :
    [
        .. _failures.GroupBy(failure => BoardService.MessageOf(failure.Error, credential), failure => failure.Part).Select(group =>
        {
            var parts = group.Distinct().ToList();
            var more = parts.Count > MaxNamed ? $" and {parts.Count - MaxNamed} more" : "";
            return $"Left out {string.Join(", ", parts.Take(MaxNamed))}{more}: {group.Key}";
        }),
    ];

    /// <summary>Gets a part. Do not call it within another part, which would wait for itself once all slots are taken.</summary>
    /// <param name="part">What it is, for <see cref="Notes"/>.</param>
    /// <param name="missing">What to return when it fails.</param>
    public async Task<T> TryAsync<T>(string part, Func<Task<T>> get, T missing)
    {
        await _slots.WaitAsync(cancellationToken);
        try
        {
            // More requests would only prolong a rate limit.
            if (_rateLimit is { } limit)
            {
                _failures.Enqueue((part, limit));
                return missing;
            }

            return await get();
        }
        catch (Exception e) when (e is PlatformException platform ? !BoardService.IsRefusal(platform)
            : e is HttpRequestException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            if (e is PlatformException failed && BoardService.IsRateLimit(failed))
                _rateLimit = e;
            _failures.Enqueue((part, e));
            return missing;
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary>Fails with the first error, for when nothing is left to return.</summary>
    public void Throw()
    {
        if (_failures.TryPeek(out var first))
            throw first.Error as PlatformException ?? (Exception)new McpException(BoardService.MessageOf(first.Error, credential));
    }
}
