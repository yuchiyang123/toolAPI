using System.Net;
using System.Net.Http.Json;
using blog.Common.Helper.Key;
using blog.Entities.Blog;
using blog.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace blog.Tests.Integration;

public class PostSummaryTests : IntegrationTestBase
{
    private string Url => $"/api/Post/{SeedPostId}/summary";
    private PostSummaryQueue Queue => Factory.Services.GetRequiredService<PostSummaryQueue>();
    private IDistributedCache Cache => Factory.Services.GetRequiredService<IDistributedCache>();

    [Fact]
    public async Task FirstRequest_GeneratesInBackground_ThenServesFromDbAndRedis()
    {
        Assert.Equal(HttpStatusCode.Accepted, (await Client.GetAsync(Url)).StatusCode);
        // 輪詢不會重複排隊
        Assert.Equal(HttpStatusCode.Accepted, (await Client.GetAsync(Url)).StatusCode);
        await RunWorkerAsync();

        Assert.Equal("摘要", Row()!.Summary);
        Assert.Equal("摘要", await CachedAsync());
        await AssertReadyAsync("摘要");

        // Redis 沒有時改讀 DB 並回填，不再呼叫 LLM
        await Cache.RemoveAsync(CacheKeys.PostSummary(SeedPostId));
        await AssertReadyAsync("摘要");
        Assert.Equal("摘要", await CachedAsync());
        Assert.Single(Factory.Ollama.SummaryPrompts);
    }

    [Fact]
    public async Task GenerateFalse_DoesNotQueue()
    {
        var res = await Client.GetAsync($"{Url}?generate=false");
        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        Assert.False(Queue.IsPending(SeedPostId));
    }

    [Fact]
    public async Task MissingPost_Returns404()
    {
        var res = await Client.GetAsync("/api/Post/999999/summary");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Failure_IsNotStored_AndCoolsDown()
    {
        Factory.Ollama.OnSummary = (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        await Client.GetAsync(Url);
        await RunWorkerAsync();

        Assert.Null(Row());
        Assert.Null(await CachedAsync());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Client.GetAsync(Url)).StatusCode);
        Assert.Single(Factory.Ollama.SummaryPrompts);
    }

    [Fact]
    public async Task TruncatedOutput_IsNotStored()
    {
        Factory.Ollama.OnSummary = (_, _) =>
            Task.FromResult(FakeOllama.Reply("寫到一半", "length"));
        await Client.GetAsync(Url);
        await RunWorkerAsync();
        Assert.Null(Row());
        Assert.Null(await CachedAsync());
    }

    [Fact]
    public async Task LegacyNullInRedis_IsIgnored()
    {
        await Cache.SetStringAsync(CacheKeys.PostSummary(SeedPostId), "null");
        Assert.Equal(HttpStatusCode.Accepted, (await Client.GetAsync(Url)).StatusCode);
    }

    [Fact]
    public async Task ContentUpdate_RegeneratesAndUpdatesSameRow()
    {
        await GenerateAsync("舊摘要");
        var rowId = Row()!.Id;

        Factory.Ollama.OnSummary = (_, _) => Task.FromResult(FakeOllama.Reply("新摘要"));
        await UpdatePostAsync("t", "<p>changed</p>");

        // 還沒重新產生前，不能回舊摘要
        Assert.Null(await CachedAsync());
        Assert.Equal(HttpStatusCode.Accepted, (await Client.GetAsync(Url)).StatusCode);

        await RunWorkerAsync();
        var row = Row()!;
        Assert.Equal(rowId, row.Id);
        Assert.Equal("新摘要", row.Summary);
        Assert.Equal(PostSummaryService.ComputeHash("<p>changed</p>"), row.ContentHash);
        Assert.Equal("新摘要", await CachedAsync());
    }

    [Fact]
    public async Task TitleOnlyUpdate_KeepsSummary()
    {
        await GenerateAsync("摘要");
        await UpdatePostAsync("new title", "<p>hello</p>");
        await RunWorkerAsync();
        await AssertReadyAsync("摘要");
        Assert.Single(Factory.Ollama.SummaryPrompts);
    }

    [Fact]
    public async Task ContentChangedWhileGenerating_DiscardsStaleResult()
    {
        Factory.Ollama.OnSummary = (prompt, _) =>
        {
            if (!prompt.Contains("hello"))
                return Task.FromResult(FakeOllama.Reply("新摘要"));
            RunInScope(ctx =>
                ctx.Posts.ExecuteUpdate(s => s.SetProperty(p => p.Content, "<p>edited</p>"))
            );
            return Task.FromResult(FakeOllama.Reply("舊摘要"));
        };
        await Client.GetAsync(Url);
        await RunWorkerAsync();

        Assert.Equal("新摘要", Row()!.Summary);
        Assert.Equal("新摘要", await CachedAsync());
        Assert.Equal(2, Factory.Ollama.SummaryPrompts.Count);
    }

    [Fact]
    public async Task PostDeletedWhileGenerating_StoresNothing()
    {
        Factory.Ollama.OnSummary = (_, _) =>
        {
            RunInScope(ctx => ctx.Posts.ExecuteDelete());
            return Task.FromResult(FakeOllama.Reply("摘要"));
        };
        await Client.GetAsync(Url);
        await RunWorkerAsync();
        Assert.Null(Row());
        Assert.Null(await CachedAsync());
    }

    [Fact]
    public async Task PostDelete_RemovesRowAndCache()
    {
        await GenerateAsync("摘要");
        var res = await AuthClient.DeleteAsync($"/api/Post/{SeedPostId}");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Null(Row());
        Assert.Null(await CachedAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync(Url)).StatusCode);
    }

    [Fact]
    public async Task RowMissing_IsRegeneratedOnNextRead()
    {
        await GenerateAsync("摘要");
        RunInScope(ctx => ctx.PostsSummaries.ExecuteDelete());
        await Cache.RemoveAsync(CacheKeys.PostSummary(SeedPostId));

        Assert.Equal(HttpStatusCode.Accepted, (await Client.GetAsync(Url)).StatusCode);
        await RunWorkerAsync();
        Assert.NotNull(Row());
    }

    [Fact]
    public async Task SummaryDelete_RegeneratesInBackground()
    {
        await GenerateAsync("舊摘要");
        Factory.Ollama.OnSummary = (_, _) => Task.FromResult(FakeOllama.Reply("新摘要"));

        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.DeleteAsync(Url)).StatusCode);
        using (var other = Factory.CreateClient())
        {
            other.DefaultRequestHeaders.Authorization = new("Bearer", TokenFor(2));
            Assert.Equal(HttpStatusCode.Forbidden, (await other.DeleteAsync(Url)).StatusCode);
        }
        await AssertReadyAsync("舊摘要");

        Assert.Equal(HttpStatusCode.Accepted, (await AuthClient.DeleteAsync(Url)).StatusCode);
        Assert.Null(Row());
        Assert.Null(await CachedAsync());

        await RunWorkerAsync();
        await AssertReadyAsync("新摘要");
    }

    [Fact]
    public async Task Prompt_ContainsPlainTextOnly()
    {
        await UpdatePostAsync("t", "<p>A &amp; B</p><img src=\"data:image/png;base64,AAAA\">");
        await RunWorkerAsync();
        var prompt = Assert.Single(Factory.Ollama.SummaryPrompts);
        Assert.EndsWith("\nA & B", prompt);
    }

    private async Task GenerateAsync(string summary)
    {
        Factory.Ollama.OnSummary = (_, _) => Task.FromResult(FakeOllama.Reply(summary));
        await Client.GetAsync(Url);
        await RunWorkerAsync();
        await AssertReadyAsync(summary);
    }

    private async Task UpdatePostAsync(string title, string content)
    {
        var res = await AuthClient.PutAsJsonAsync(
            "/api/Post",
            new
            {
                id = SeedPostId,
                title,
                content,
                createUserId = SeedUserId,
            }
        );
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    private async Task AssertReadyAsync(string expected)
    {
        var res = await Client.GetAsync(Url);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(expected, await res.Content.ReadAsStringAsync());
    }

    private PostsSummary? Row() =>
        RunInScope(ctx =>
            ctx.PostsSummaries.AsNoTracking().SingleOrDefault(x => x.FK_PostsId == SeedPostId)
        );

    private Task<string?> CachedAsync() => Cache.GetStringAsync(CacheKeys.PostSummary(SeedPostId));

    /// <summary>啟動真正的 worker，等佇列清空後停止。</summary>
    private async Task RunWorkerAsync()
    {
        using var worker = new PostSummaryWorker(
            Queue,
            Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<PostSummaryWorker>.Instance
        );
        await worker.StartAsync(default);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (Queue.IsPending(SeedPostId))
        {
            Assert.True(DateTime.UtcNow < deadline, "worker 沒有在時限內完成");
            await Task.Delay(10);
        }
        await worker.StopAsync(default);
    }
}
