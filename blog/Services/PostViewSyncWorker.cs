using blog.Services.Redis;

namespace blog.Services
{
    /// <summary>每 5 分鐘把 Redis 的文章瀏覽數寫回 DB，Redis 資料遺失時最多少算幾分鐘。</summary>
    public class PostViewSyncWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<PostViewSyncWorker> logger
    ) : BackgroundService
    {
        private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(Interval);
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    try
                    {
                        await using var scope = scopeFactory.CreateAsyncScope();
                        await scope
                            .ServiceProvider.GetRequiredService<BlogCacheService>()
                            .FlushViewsToDbAsync(stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError(ex, "瀏覽數寫回 DB 失敗，下一輪再試");
                    }
                }
            }
            catch (OperationCanceledException) { }
        }
    }
}
