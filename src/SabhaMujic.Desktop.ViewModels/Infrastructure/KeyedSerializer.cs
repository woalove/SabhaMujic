namespace SabhaMujic.Desktop.ViewModels.Infrastructure;

/// <summary>
/// Runs operations one after another per key (e.g. per track), so two saves of the same track never race: an operation
/// on several keys waits for all of them, and later operations on any of those keys wait for it. Operations on
/// different keys run independently. UI thread only.
/// </summary>
public sealed class KeyedSerializer<TKey>
    where TKey : notnull
{
    private readonly Dictionary<TKey, Task> _tails = [];

    /// <summary>Number of operations queued or running.</summary>
    public int Pending { get; private set; }

    public bool IsBusy(TKey key) => _tails.ContainsKey(key);

    /// <summary>
    /// Queues <paramref name="operation"/> behind everything already queued for <paramref name="keys"/>. The operation
    /// should handle its own errors; an exception is swallowed so later operations still run.
    /// </summary>
    public Task Enqueue(IReadOnlyCollection<TKey> keys, Func<Task> operation)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(operation);
        var before = keys.Distinct().Select(k => _tails.GetValueOrDefault(k)).OfType<Task>().ToArray();
        Pending++;
        var task = RunAsync(before, operation);
        foreach (var key in keys)
        {
            _tails[key] = task;
        }

        if (task.IsCompleted)
        {
            Release(keys, task);
        }
        else
        {
            _ = task.ContinueWith(_ => Release(keys, task), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        return task;
    }

    /// <summary>Completes when everything queued so far for <paramref name="key"/> has finished.</summary>
    public Task WhenIdle(TKey key) => _tails.GetValueOrDefault(key) ?? Task.CompletedTask;

    /// <summary>Completes when everything queued so far has finished.</summary>
    public Task WhenAllIdle() => Task.WhenAll(_tails.Values.Distinct().ToArray());

    private async Task RunAsync(Task[] before, Func<Task> operation)
    {
        try
        {
            if (before.Length > 0)
            {
                try
                {
                    await Task.WhenAll(before).ConfigureAwait(true);
                }
                catch (Exception)
                {
                    // An earlier failure is that operation's business.
                }
            }

            await operation().ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Operations report their own errors.
        }
        finally
        {
            Pending--;
        }
    }

    private void Release(IReadOnlyCollection<TKey> keys, Task task)
    {
        foreach (var key in keys)
        {
            if (_tails.TryGetValue(key, out var tail) && ReferenceEquals(tail, task))
            {
                _tails.Remove(key);
            }
        }
    }
}
