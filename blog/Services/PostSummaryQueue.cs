using System.Threading.Channels;

namespace blog.Services
{
    /// <summary>
    /// 待產生摘要的文章佇列（process 內）。同一篇不會重複排隊；失敗後有冷卻時間，
    /// 避免前端輪詢讓 LLM 一直重跑。重啟會清空佇列，但 DB 沒有有效摘要的文章下次被讀取時會再排入。
    /// </summary>
    public class PostSummaryQueue(TimeProvider timeProvider)
    {
        public static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(5);

        private readonly Channel<int> _channel = Channel.CreateUnbounded<int>();
        private readonly Lock _gate = new();
        private readonly HashSet<int> _queued = [];
        private readonly HashSet<int> _running = [];
        private readonly Dictionary<int, DateTimeOffset> _failedUntil = [];

        public bool IsPending(int postId)
        {
            lock (_gate)
                return _queued.Contains(postId) || _running.Contains(postId);
        }

        /// <summary>讀取時補生成：已在排隊/執行中就不動作；冷卻中回傳 false。</summary>
        public bool TryEnsureQueued(int postId)
        {
            lock (_gate)
            {
                if (_queued.Contains(postId) || _running.Contains(postId))
                    return true;
                if (
                    _failedUntil.TryGetValue(postId, out var until)
                    && until > timeProvider.GetUtcNow()
                )
                    return false;
                Add(postId);
                return true;
            }
        }

        /// <summary>文章或摘要異動後重新產生：忽略冷卻，正在執行中也會再排一次。</summary>
        public void Requeue(int postId)
        {
            lock (_gate)
            {
                if (!_queued.Contains(postId))
                    Add(postId);
            }
        }

        public async Task<int> DequeueAsync(CancellationToken ct)
        {
            var postId = await _channel.Reader.ReadAsync(ct);
            lock (_gate)
            {
                _queued.Remove(postId);
                _running.Add(postId);
            }
            return postId;
        }

        public void Complete(int postId, bool succeeded)
        {
            lock (_gate)
            {
                _running.Remove(postId);
                if (succeeded || _queued.Contains(postId))
                    _failedUntil.Remove(postId);
                else
                    _failedUntil[postId] = timeProvider.GetUtcNow() + FailureCooldown;
            }
        }

        private void Add(int postId)
        {
            _failedUntil.Remove(postId);
            _queued.Add(postId);
            _channel.Writer.TryWrite(postId);
        }
    }
}
