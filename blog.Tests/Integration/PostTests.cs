using System.Net;
using System.Net.Http.Json;
using blog.Dtos;
using blog.Dtos.Page;
using blog.Services.Redis;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace blog.Tests.Integration;

public class PostTests : IntegrationTestBase
{
    [Fact]
    public async Task List_ReturnsPagedSeedPost()
    {
        var res = await Client.GetAsync("/api/Post?pageIndex=1&pageSize=10");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var page = await ReadJson<PageResponseDto<PostDto>>(res);
        Assert.Equal(1, page.PageIndex);
        Assert.Equal(10, page.PageSize);
        Assert.Equal(1, page.TotalSize);
        Assert.Equal(1, page.PageTotal);
        Assert.False(page.HasNextPage);
        var item = Assert.Single(page.Items);
        Assert.Equal("seed post", item.Title);
        Assert.Equal(SeedUserName, item.CreateUserName);
        Assert.Contains("seed", item.Tags ?? []);
    }

    [Theory]
    [InlineData("pageIndex=1&pageSize=1000")]
    [InlineData("pageIndex=0&pageSize=10")]
    [InlineData("pageIndex=1&pageSize=0")]
    public async Task List_OutOfRangePaging_Returns400(string query)
    {
        var res = await Client.GetAsync($"/api/Post?{query}");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Detail_Existing_Returns200()
    {
        var res = await Client.GetAsync($"/api/Post/{SeedPostId}");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var dto = await ReadJson<PostDetailDto>(res);
        Assert.Equal(SeedPostId, dto.Id);
        Assert.Equal("seed post", dto.Title);
    }

    [Fact]
    public async Task Detail_Missing_Returns404()
    {
        var res = await Client.GetAsync("/api/Post/999999");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task ViewIncrement_ReflectsInBothDetailAndList()
    {
        // 迴歸測試：文章列表整頁快取，瀏覽數不能跟著卡在快取寫入當下的舊值，
        // 一定要在快取命中之後用 Redis 即時蓋寫（見 BlogCacheService.GetViewCountsAsync）。
        var before = await ReadJson<PostDetailDto>(
            await Client.GetAsync($"/api/Post/{SeedPostId}")
        );
        var startView = int.Parse(before.View);

        // 先讓列表快取存在（快取命中的那條分支才是這個 bug 真正發生的地方）
        await Client.GetAsync("/api/Post?pageIndex=1&pageSize=10");

        var view = await Client.PatchAsync($"/api/Post/view/{SeedPostId}", null);
        Assert.Equal(HttpStatusCode.OK, view.StatusCode);

        var afterDetail = await ReadJson<PostDetailDto>(
            await Client.GetAsync($"/api/Post/{SeedPostId}")
        );
        Assert.Equal(startView + 1, int.Parse(afterDetail.View));

        var afterList = await ReadJson<PageResponseDto<PostDto>>(
            await Client.GetAsync("/api/Post?pageIndex=1&pageSize=10")
        );
        var listItem = Assert.Single(afterList.Items, x => x.Id == SeedPostId);
        Assert.Equal(startView + 1, int.Parse(listItem.View));
    }

    private async Task<int> DetailView() =>
        int.Parse(
            (
                await ReadJson<PostDetailDto>(await Client.GetAsync($"/api/Post/{SeedPostId}"))
            ).View
        );

    [Fact]
    public async Task Detail_WhenPostCacheIsGone_StillShowsLiveViews()
    {
        // 迴歸測試：文章快取過期後，第一個讀者曾經看到 DB 的舊值（0 views）
        for (var i = 0; i < 3; i++)
            await Client.PatchAsync($"/api/Post/view/{SeedPostId}", null);

        Assert.Equal(3, await DetailView()); // 快取還沒建立
        Assert.Equal(3, await DetailView()); // 快取命中
    }

    [Fact]
    public async Task Views_CarryOverFromLegacyStringKey()
    {
        Factory.RedisStrings[$"views:{SeedPostId}"] = 12;

        Assert.Equal(12, await DetailView());
        await Client.PatchAsync($"/api/Post/view/{SeedPostId}", null);
        Assert.Equal(13, await DetailView());
    }

    [Fact]
    public async Task Views_FlushToDb_SurviveRedisLoss_AndNeverGoDown()
    {
        for (var i = 0; i < 2; i++)
            await Client.PatchAsync($"/api/Post/view/{SeedPostId}", null);

        async Task<int> Flush()
        {
            using var scope = Factory.Services.CreateScope();
            return await scope
                .ServiceProvider.GetRequiredService<BlogCacheService>()
                .FlushViewsToDbAsync();
        }

        Assert.Equal(1, await Flush());
        Factory.Views.Clear();
        Assert.Equal(2, await DetailView());

        Factory.Views[SeedPostId] = 1;
        Assert.Equal(0, await Flush());
        Assert.Equal(2, RunInScope(ctx => ctx.Posts.Single(p => p.Id == SeedPostId).View));
    }

    [Fact]
    public async Task ViewIncrement_MissingPost_DoesNotCreateCounter()
    {
        await Client.PatchAsync("/api/Post/view/999999", null);
        Assert.Empty(Factory.Views);
    }

    [Fact]
    public async Task Create_WithoutToken_Returns401()
    {
        var res = await Client.PostAsJsonAsync(
            "/api/Post",
            new
            {
                title = "x",
                content = "y",
                createUserId = SeedUserId,
            }
        );
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Create_Update_View_Delete_RoundTrip()
    {
        // create
        var create = await AuthClient.PostAsJsonAsync(
            "/api/Post",
            new
            {
                title = "new post",
                content = "<p>body</p>",
                createUserId = SeedUserId,
                tags = new[] { "seed", "fresh" },
            }
        );
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var id = RunInScope(ctx =>
            ctx.Posts.Where(p => p.Title == "new post").Select(p => p.Id).Single()
        );

        // 標籤 upsert：既有的 "seed" 不重複建立
        var seedTagCount = RunInScope(ctx => ctx.PostsTags.Count(t => t.Tag == "seed"));
        Assert.Equal(1, seedTagCount);

        // list now has 2
        var list = await ReadJson<PageResponseDto<PostDto>>(
            await Client.GetAsync("/api/Post?pageIndex=1&pageSize=10")
        );
        Assert.Equal(2, list.TotalSize);

        // update
        var update = await AuthClient.PutAsJsonAsync(
            "/api/Post",
            new
            {
                id,
                title = "updated title",
                content = "<p>changed</p>",
                createUserId = SeedUserId,
                tags = new[] { "fresh" },
            }
        );
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var detail = await ReadJson<PostDetailDto>(await Client.GetAsync($"/api/Post/{id}"));
        Assert.Equal("updated title", detail.Title);
        Assert.Equal(["fresh"], detail.Tags);

        // view counter
        var view = await Client.PatchAsync($"/api/Post/view/{id}", null);
        Assert.Equal(HttpStatusCode.OK, view.StatusCode);

        // delete by another user → 403
        using (var other = Factory.CreateClient())
        {
            RunInScope(ctx =>
            {
                ctx.Users.Add(
                    new blog.Entities.User.Users
                    {
                        Id = 2,
                        UserName = "other",
                        PasswordHash = "x",
                        CreateDate = DateTime.UtcNow,
                        LogInDate = DateTime.UtcNow,
                    }
                );
                return ctx.SaveChanges();
            });
            other.DefaultRequestHeaders.Authorization = new("Bearer", TokenFor(2));
            var forbidden = await other.DeleteAsync($"/api/Post/{id}");
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        }

        // delete by owner
        var del = await AuthClient.DeleteAsync($"/api/Post/{id}");
        Assert.Equal(HttpStatusCode.OK, del.StatusCode);
        Assert.False(RunInScope(ctx => ctx.Posts.Any(p => p.Id == id)));
    }

    [Fact]
    public async Task Update_Missing_Returns403()
    {
        var res = await AuthClient.PutAsJsonAsync(
            "/api/Post",
            new
            {
                id = 999999,
                title = "x",
                content = "y",
                createUserId = SeedUserId,
            }
        );
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Tags_ReturnsDistinctTags()
    {
        var res = await Client.GetAsync("/api/Post/tags");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var tags = await ReadJson<List<string>>(res);
        Assert.Equal(["seed"], tags);
    }
}
