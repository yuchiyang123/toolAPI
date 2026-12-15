using blog.Common.Helper;
using blog.Dtos.AI;
using blog.Services;
using blog.Tests.Integration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace blog.Tests;

public class OllamaAndQueueTests
{
    private sealed class SlowHandler(TimeSpan delay) : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken ct
        )
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            await Task.Delay(delay, ct);
            return FakeOllama.Reply(" ok ");
        }
    }

    private static OllamaHelper Create(HttpMessageHandler handler, string summaryTimeout) =>
        new(
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Ollama:Url"] = "http://ollama.test/api/generate",
                        ["Ollama:Model"] = "test-model",
                        ["Ollama:SummaryTimeoutSeconds"] = summaryTimeout,
                        ["Ollama:SummaryMaxInputChars"] = "5",
                    }
                )
                .Build(),
            new HttpClient(handler),
            NullLogger<OllamaHelper>.Instance
        );

    /// <summary>迴歸：原本 30 秒就逾時，CPU 推論永遠跑不完。</summary>
    [Fact]
    public async Task Summary_SurvivesPastOldThirtySecondLimit()
    {
        var handler = new SlowHandler(TimeSpan.FromSeconds(32));
        Assert.Equal("ok", await Create(handler, "120").GenerateSummaryAsync("1234567"));
        Assert.Contains("\"model\":\"test-model\"", handler.Body);
        Assert.Contains("\"think\":false", handler.Body);
        Assert.Contains("\"num_ctx\":8192", handler.Body);
        Assert.Contains("12345\"", handler.Body);
        Assert.DoesNotContain("123456", handler.Body);
    }

    [Fact]
    public async Task Summary_TimesOut_ReturnsNull()
    {
        var helper = Create(new SlowHandler(TimeSpan.FromMinutes(1)), "1");
        Assert.Null(await helper.GenerateSummaryAsync("x"));
    }

    [Fact]
    public async Task CallerCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource(50);
        var helper = Create(new SlowHandler(TimeSpan.FromMinutes(1)), "60");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            helper.GetOllamaResponse(new AiDtoRequest { Prompt = "x" }, cts.Token)
        );
    }

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Queue_FailureCooldown_ExpiresOrIsClearedByRequeue()
    {
        var time = new FakeTime();
        var queue = new PostSummaryQueue(time);
        Assert.True(queue.TryEnsureQueued(1));
        Assert.Equal(1, await queue.DequeueAsync(default));
        queue.Complete(1, succeeded: false);

        Assert.False(queue.TryEnsureQueued(1));
        time.Now += PostSummaryQueue.FailureCooldown;
        Assert.True(queue.TryEnsureQueued(1));

        Assert.Equal(1, await queue.DequeueAsync(default));
        // 執行中又被修改：失敗也不進冷卻，因為已重新排隊
        queue.Requeue(1);
        queue.Complete(1, succeeded: false);
        Assert.True(queue.IsPending(1));
        Assert.Equal(1, await queue.DequeueAsync(default));
        queue.Complete(1, succeeded: true);
        Assert.False(queue.IsPending(1));
    }
}
