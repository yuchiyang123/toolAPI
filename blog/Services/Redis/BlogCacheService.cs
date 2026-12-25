using System.Text.Json;
using AutoMapper;
using AutoMapper.QueryableExtensions;
using blog.Common.Enum;
using blog.Common.Helper;
using blog.Common.Helper.Key;
using blog.Dtos;
using blog.Repository;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using StackExchange.Redis;

namespace blog.Services.Redis
{
    public class BlogCacheService(
        IDistributedCache cache,
        IConnectionMultiplexer connectionMultiplexer,
        CacheHelper cacheHelper,
        PostRepository repository
    )
    {
        private readonly IDatabase _database = connectionMultiplexer.GetDatabase();

        #region PostDetail Cache
        public async Task<PostDetailDto?> GetPostDetailAsync(int id, CancellationToken ct = default)
        {
            var key = CacheKeys.Post(id);
            var cached = await cache.GetStringAsync(key, ct);
            if (cached.IsCachedNull())
                return null;

            var dto = cached is not null
                ? JsonSerializer.Deserialize<PostDetailDto>(cached)
                : await cacheHelper.SaveCacheAsync<PostDetailDto>(
                    key,
                    () => repository.GetPostDetail(),
                    x => x.Id == id,
                    ct
                );
            if (dto is null)
                return null;

            // 不管內容來自快取還是剛從 DB 撈的，瀏覽數一律以 Redis 為準。
            // DB 的 View 是定時回寫的舊值，以前快取過期後的第一個讀者會直接看到它（通常是 0）。
            dto.View = (await GetViewCountAsync(id)).ToString();
            return dto;
        }

        public async Task InvalidatePostAsync(int id)
        {
            await cache.RemoveAsync(CacheKeys.Post(id));
        }
        #endregion

        #region PostList
        public async Task InvalidatePostListAsync()
        {
            await cache.BumpListVersionAsync(PageEnums.PostList);
        }
        #endregion

        #region Post Views
        // 瀏覽數全部放在同一個 Redis hash：field = 文章 Id，value = 次數。
        // Redis 是即時值，DB 的 Posts.View 由 PostViewSyncWorker 定時回寫，當作 Redis 資料遺失時的底。

        /// <summary>瀏覽數 +1（HINCRBY），回傳加完後的值；文章不存在時回 0、不寫入。</summary>
        public async Task<long> IncrementViewAsync(int id)
        {
            if (
                !await _database.HashExistsAsync(CacheKeys.PostViews, id)
                && (await SeedViewsAsync([id])).Count == 0
            )
                return 0;
            return await _database.HashIncrementAsync(CacheKeys.PostViews, id);
        }

        public async Task<long> GetViewCountAsync(int id)
        {
            return (await GetViewCountsAsync([id])).GetValueOrDefault(id);
        }

        /// <summary>
        /// 一次讀多篇文章的瀏覽數（HMGET）。列表整頁快取，瀏覽數要在快取命中後用這裡的即時值蓋上去。
        /// </summary>
        public async Task<Dictionary<int, long>> GetViewCountsAsync(IEnumerable<int> ids)
        {
            var idList = ids.Distinct().ToList();
            if (idList.Count == 0)
                return [];

            // 沒有值的 RedisValue 做 TryParse 會回 true 和 0，所以下面一定要先看 HasValue
            var values = await _database.HashGetAsync(
                CacheKeys.PostViews,
                idList.Select(id => (RedisValue)id).ToArray()
            );

            var result = new Dictionary<int, long>();
            var missing = new List<int>();
            for (var i = 0; i < idList.Count; i++)
            {
                if (values[i].HasValue && values[i].TryParse(out long v))
                    result[idList[i]] = v;
                else
                    missing.Add(idList[i]);
            }

            if (missing.Count > 0)
            {
                foreach (var (id, view) in await SeedViewsAsync(missing))
                    result[id] = view;
            }
            return result;
        }

        /// <summary>把 Redis 的瀏覽數寫回 DB，只會往上加，回傳更新的篇數。</summary>
        public async Task<int> FlushViewsToDbAsync(CancellationToken ct = default)
        {
            var updated = 0;
            foreach (var entry in await _database.HashGetAllAsync(CacheKeys.PostViews))
            {
                if (!entry.Name.TryParse(out int id) || !entry.Value.TryParse(out int view))
                    continue;
                updated += await repository
                    .GetPostNoIncludeAny()
                    .Where(x => x.Id == id && x.View < view)
                    .ExecuteUpdateAsync(x => x.SetProperty(p => p.View, view), ct);
            }
            return updated;
        }

        public Task RemoveViewAsync(int id) => _database.HashDeleteAsync(CacheKeys.PostViews, id);

        /// <summary>
        /// hash 裡還沒有的文章：取「舊版 views:{id} 字串 key」和 DB 之中較大的值帶進來。
        /// HSETNX 不會蓋掉同時間別的請求剛寫入的值。不存在的文章不會出現在結果裡。
        /// </summary>
        private async Task<Dictionary<int, long>> SeedViewsAsync(List<int> ids)
        {
            var dbViews = await repository
                .GetPostNoIncludeAny()
                .Where(x => ids.Contains(x.Id))
                .Select(x => new { x.Id, x.View })
                .ToListAsync();

            var result = new Dictionary<int, long>();
            foreach (var item in dbViews)
            {
                var legacy = await _database.StringGetAsync(CacheKeys.LegacyPostViews(item.Id));
                var seed =
                    legacy.HasValue && legacy.TryParse(out long v)
                        ? Math.Max(v, item.View)
                        : item.View;
                await _database.HashSetAsync(CacheKeys.PostViews, item.Id, seed, When.NotExists);
                result[item.Id] = seed;
            }
            return result;
        }
        #endregion
    }
}
