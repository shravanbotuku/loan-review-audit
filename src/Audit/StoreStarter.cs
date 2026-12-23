namespace Audit;

// Prepares the store in the background, so the service starts listening at once.
// If the database is not reachable yet, it keeps trying (2 s, 4 s ... up to 30 s between tries).
// Until it works /readyz answers 503, so Kubernetes sends no traffic. The service neither
// crashes nor falls back to memory.
public sealed class StoreStarter(IEventStore store, ILogger<StoreStarter> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var wait = TimeSpan.FromSeconds(2);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await store.InitializeAsync(stoppingToken);
                log.LogInformation("store ready");
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Type and message only. The message never holds the sign-in token.
                log.LogWarning("store not ready, retrying in {seconds}s: {error} {message}",
                    wait.TotalSeconds, ex.GetType().Name, ex.Message);
            }

            try { await Task.Delay(wait, stoppingToken); }
            catch (OperationCanceledException) { return; }
            wait = TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds * 2, 30));
        }
    }
}
