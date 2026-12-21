using Microsoft.EntityFrameworkCore.Storage;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>How a transient failure is retried: how many times, and the longest delay between attempts.</summary>
/// <param name="MaxRetryCount">The number of retries after the first attempt.</param>
/// <param name="MaxRetryDelay">The longest delay before a retry.</param>
public sealed record RetryPolicy(int MaxRetryCount, TimeSpan MaxRetryDelay);

/// <summary>
/// The execution strategy that retries a unit of work when it fails with a transient <see cref="RelationalInMemoryException"/>
/// (a deadlock, a lost connection or a write conflict). Any other error is raised at once.
/// </summary>
/// <remarks>
/// Like the strategies of the other providers, it retries the whole operation, so a transaction opened inside the operation
/// is rolled back and begun again. Enable it with <c>RetryTransientFailures</c>.
/// </remarks>
public sealed class RelationalInMemoryExecutionStrategy : ExecutionStrategy
{
    /// <summary>Creates the strategy with the given retry limits.</summary>
    public RelationalInMemoryExecutionStrategy(ExecutionStrategyDependencies dependencies, int maxRetryCount, TimeSpan maxRetryDelay)
        : base(dependencies, maxRetryCount, maxRetryDelay)
    {
    }

    /// <inheritdoc />
    protected override bool ShouldRetryOn(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is RelationalInMemoryException { IsTransient: true })
            {
                return true;
            }
        }

        return false;
    }
}
