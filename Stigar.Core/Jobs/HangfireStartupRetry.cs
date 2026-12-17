using StackExchange.Redis;

namespace Stigar.Core.Jobs;

/// <summary>Retries idempotent Hangfire registration while Redis is replaying its dataset.</summary>
public static class HangfireStartupRetry
{
    public static async Task ExecuteAsync(Action operation, CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromSeconds(1);
        for (;;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                operation();
                return;
            }
            catch (RedisServerException ex) when (ex.Message.StartsWith("LOADING ", StringComparison.Ordinal))
            {
                await Task.Delay(delay, cancellationToken);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }
    }
}
