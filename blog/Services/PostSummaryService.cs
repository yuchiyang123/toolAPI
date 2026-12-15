using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using blog.Common.Helper;
using blog.Common.Helper.Key;
using blog.Entities;
using blog.Entities.Blog;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;

namespace blog.Services
{
    public enum PostSummaryStatus
    {
        Ready,
        Pending,
        None,
        Failed,
        PostNotFound,
    }

    public record PostSummaryResult(PostSummaryStatus Status, string? Summary = null);

    /// <summary>
    /// 文章 AI 摘要：讀取順序 Redis → DB → 背景產生。DB 是真相來源，
    /// 只有成功的結果會寫進 DB 與 Redis。
    /// </summary>
    public partial class PostSummaryService(
        BlogContext context,
        IDistributedCache cache,
        OllamaHelper ollamaHelper,
        PostSummaryQueue queue,
        ILogger<PostSummaryService> logger
    )
    {
        /// <summary>產生期間文章又被修改時，最多重做幾次</summary>
        private const int MaxRegenerations = 3;

        /// <param name="generate">沒有有效摘要時是否排入背景產生</param>
        public async Task<PostSummaryResult> GetAsync(
            int postId,
            bool generate,
            CancellationToken ct = default
        )
        {
            var cached = await cache.GetStringAsync(CacheKeys.PostSummary(postId), ct);
            // 舊版會把失敗存成 "null"，視為沒有快取
            if (!string.IsNullOrEmpty(cached) && !cached.IsCachedNull())
                return new(PostSummaryStatus.Ready, cached);

            var post = await LoadAsync(postId, ct);
            if (post is null)
                return new(PostSummaryStatus.PostNotFound);

            if (post.IsCurrent)
            {
                await CacheAsync(postId, post.Summary!, post.SummaryHash!, ct);
                return new(PostSummaryStatus.Ready, post.Summary);
            }

            if (ToPlainText(post.Content).Length == 0)
                return new(PostSummaryStatus.None);
            if (!generate)
                return new(
                    queue.IsPending(postId) ? PostSummaryStatus.Pending : PostSummaryStatus.None
                );

            return new(
                queue.TryEnsureQueued(postId) ? PostSummaryStatus.Pending : PostSummaryStatus.Failed
            );
        }

        /// <summary>文章修改後：清掉 Redis 並排入背景；內文沒變的話背景會直接沿用 DB 的摘要。</summary>
        public async Task OnPostUpdatedAsync(int postId)
        {
            await cache.RemoveAsync(CacheKeys.PostSummary(postId));
            queue.Requeue(postId);
        }

        /// <summary>文章刪除後：DB 由 cascade 處理，這裡清 Redis。</summary>
        public Task OnPostDeletedAsync(int postId) =>
            cache.RemoveAsync(CacheKeys.PostSummary(postId));

        /// <summary>刪除摘要（DB + Redis）並重新產生。</summary>
        public async Task ResetAsync(int postId, CancellationToken ct = default)
        {
            await context.PostsSummaries.Where(x => x.FK_PostsId == postId).ExecuteDeleteAsync(ct);
            await OnPostUpdatedAsync(postId);
        }

        /// <summary>由背景 worker 呼叫。回傳 false 代表 LLM 沒有產生可用的結果。</summary>
        public async Task<bool> GenerateAsync(int postId, CancellationToken ct)
        {
            for (var i = 0; i < MaxRegenerations; i++)
            {
                var post = await LoadAsync(postId, ct);
                if (post is null || post.IsCurrent)
                    return true;

                var text = ToPlainText(post.Content);
                if (text.Length == 0)
                    return true;

                var summary = await ollamaHelper.GenerateSummaryAsync(text, ct);
                if (summary is null)
                    return false;

                // LLM 跑了幾分鐘，這段期間文章可能被改掉或刪掉，過期的結果不能寫入
                var latest = await LoadAsync(postId, ct);
                if (latest is null)
                    return true;
                if (latest.ContentHash != post.ContentHash)
                    continue;

                await SaveAsync(postId, summary, post.ContentHash, ct);
                try
                {
                    await CacheAsync(postId, summary, post.ContentHash, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // DB 已存好，Redis 下次讀取會回填
                    logger.LogWarning(ex, "摘要寫入 Redis 失敗 PostId={PostId}", postId);
                }
                return true;
            }

            logger.LogWarning("文章在產生摘要期間持續被修改，放棄本次 PostId={PostId}", postId);
            return false;
        }

        private async Task SaveAsync(int postId, string summary, string hash, CancellationToken ct)
        {
            var now = DateTime.Now;
            var entity = await context.PostsSummaries.FirstOrDefaultAsync(
                x => x.FK_PostsId == postId,
                ct
            );
            if (entity is null)
            {
                context.PostsSummaries.Add(
                    new PostsSummary
                    {
                        FK_PostsId = postId,
                        Summary = summary,
                        ContentHash = hash,
                        CreateDate = now,
                        UpdateDate = now,
                    }
                );
            }
            else
            {
                entity.Summary = summary;
                entity.ContentHash = hash;
                entity.UpdateDate = now;
            }
            await context.SaveChangesAsync(ct);
        }

        /// <summary>
        /// 寫入 Redis 後再確認一次 DB：若剛好有人修改/刪除，對方的 Remove 可能早於這裡的 Set，
        /// 不複查的話舊摘要會留在 Redis 直到 TTL 到期。
        /// </summary>
        private async Task CacheAsync(int postId, string summary, string hash, CancellationToken ct)
        {
            var key = CacheKeys.PostSummary(postId);
            await cache.SaveRedisForStringAsync(key, summary, ct);
            var latest = await LoadAsync(postId, ct);
            if (latest is null || !latest.IsCurrent || latest.SummaryHash != hash)
                await cache.RemoveAsync(key, ct);
        }

        private async Task<PostSnapshot?> LoadAsync(int postId, CancellationToken ct)
        {
            var row = await context
                .Posts.Where(x => x.Id == postId)
                .Select(x => new
                {
                    x.Content,
                    Summary = x.PostsSummary == null ? null : x.PostsSummary.Summary,
                    Hash = x.PostsSummary == null ? null : x.PostsSummary.ContentHash,
                })
                .FirstOrDefaultAsync(ct);
            return row is null
                ? null
                : new PostSnapshot(row.Content, ComputeHash(row.Content), row.Summary, row.Hash);
        }

        private sealed record PostSnapshot(
            string Content,
            string ContentHash,
            string? Summary,
            string? SummaryHash
        )
        {
            public bool IsCurrent => Summary is not null && SummaryHash == ContentHash;
        }

        public static string ComputeHash(string content) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

        /// <summary>去掉 HTML（含內嵌 base64 圖片），只把文字送給 LLM。</summary>
        public static string ToPlainText(string html)
        {
            var text = WebUtility.HtmlDecode(HtmlTag().Replace(html, " "));
            return Whitespace().Replace(text, " ").Trim();
        }

        [GeneratedRegex("</?[a-zA-Z][^>]*>|<!--.*?-->", RegexOptions.Singleline)]
        private static partial Regex HtmlTag();

        [GeneratedRegex(@"\s+")]
        private static partial Regex Whitespace();
    }
}
