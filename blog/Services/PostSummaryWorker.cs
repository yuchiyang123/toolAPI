namespace blog.Services
{
    /// <summary>
    /// 背景產生文章摘要。正式機只有 CPU，一篇要跑好幾分鐘，不能放在 HTTP request 內
    /// （proxy 30 秒、Cloudflare 約 100 秒就會斷），也一次只跑一篇。
    /// </summary>
    public class PostSummaryWorker(
        PostSummaryQueue queue,
        IServiceScopeFactory scopeFactory,
        ILogger<PostSummaryWorker> logger
    ) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                int postId;
                try
                {
                    postId = await queue.DequeueAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var succeeded = false;
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var service = scope.ServiceProvider.GetRequiredService<PostSummaryService>();
                    succeeded = await service.GenerateAsync(postId, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "產生文章摘要失敗 PostId={PostId}", postId);
                }
                finally
                {
                    queue.Complete(postId, succeeded);
                }
            }
        }
    }
}
