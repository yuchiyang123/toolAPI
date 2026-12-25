using System.Net;
using System.Net.Http.Json;
using blog.Dtos;
using blog.Dtos.Flow;
using blog.Dtos.Page;

namespace blog.Tests.Integration;

public class FlowTests : IntegrationTestBase
{
    [Fact]
    public async Task List_ReturnsSeedFlowWithVersions()
    {
        var res = await Client.GetAsync("/api/Flow/list?pageIndex=1&pageSize=10");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var page = await ReadJson<PageResponseDto<FlowList>>(res);
        var flow = Assert.Single(page.Items);
        Assert.Equal("seed flow", flow.FlowName);
        Assert.Equal(SeedUserName, flow.CreateUserData.Name);
        Assert.Single(flow.FlowVersionList);
    }

    [Fact]
    public async Task List_FilterByName_NoMatch_ReturnsEmpty()
    {
        var page = await ReadJson<PageResponseDto<FlowList>>(
            await Client.GetAsync("/api/Flow/list?pageIndex=1&pageSize=10&flowName=zzz")
        );
        Assert.Empty(page.Items);
    }

    [Theory]
    [InlineData("eed")]
    [InlineData("  seed flow  ")]
    [InlineData("searchable")]
    public async Task List_FilterByKeyword_MatchesPartOfNameOrDescription(string keyword)
    {
        RunInScope(ctx =>
        {
            ctx.Flows.Single(f => f.Id == SeedFlowId).Description = "searchable text";
            return ctx.SaveChanges();
        });

        var page = await ReadJson<PageResponseDto<FlowList>>(
            await Client.GetAsync(
                $"/api/Flow/list?pageIndex=1&pageSize=10&flowName={Uri.EscapeDataString(keyword)}"
            )
        );
        Assert.Equal("seed flow", Assert.Single(page.Items).FlowName);
    }

    [Fact]
    public async Task Dropdown_ReturnsSeedFlow()
    {
        var res = await Client.GetAsync("/api/Flow/list/dropdown");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var items = await ReadJson<List<DropDownListDto>>(res);
        Assert.Contains(items, i => i.Label == "seed flow");
    }

    [Fact]
    public async Task Detail_Missing_Returns404()
    {
        var res = await Client.GetAsync("/api/Flow/999999");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Create_WithoutToken_Returns401()
    {
        var res = await Client.PostAsJsonAsync("/api/Flow", new { flowName = "x" });
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Create_AddDetail_Get_Delete_RoundTrip()
    {
        var create = await AuthClient.PostAsJsonAsync(
            "/api/Flow",
            new { flowName = "approval", description = "leave approval" }
        );
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var flowId = RunInScope(ctx =>
            ctx.Flows.Where(f => f.Name == "approval").Select(f => f.Id).Single()
        );

        var start = Guid.NewGuid();
        var end = Guid.NewGuid();
        var detail = await AuthClient.PostAsJsonAsync(
            "/api/Flow/detail",
            new
            {
                flowId,
                flowVersion = "v1",
                nodes = new object[]
                {
                    new
                    {
                        id = start,
                        stageName = "start",
                        type = 1,
                        positionX = 0,
                        positionY = 0,
                        rules = Array.Empty<object>(),
                    },
                    new
                    {
                        id = end,
                        stageName = "end",
                        type = 3,
                        positionX = 200,
                        positionY = 0,
                        rules = new object[]
                        {
                            new
                            {
                                sort = 1,
                                condition = new
                                {
                                    @operator = "and",
                                    leaves = new[]
                                    {
                                        new
                                        {
                                            field = "days",
                                            op = ">",
                                            value = "3",
                                        },
                                    },
                                },
                                action = new
                                {
                                    type = 1,
                                    targetUser = SeedUserId,
                                    message = "notify",
                                },
                            },
                        },
                    },
                },
                edges = new[]
                {
                    new
                    {
                        sourceNodeId = start,
                        targetNodeId = end,
                        condition = (object?)null,
                    },
                },
            }
        );
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);

        var versionId = RunInScope(ctx =>
            ctx.FlowVersions.Where(v => v.FlowId == flowId && v.IsActive).Select(v => v.Id).Single()
        );
        var get = await Client.GetAsync($"/api/Flow/{versionId}");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var dto = await ReadJson<FlowDetailResponseDto>(get);
        Assert.Equal(2, dto.Nodes.Count);
        Assert.Single(dto.Edges);
        Assert.Equal("v1", dto.FlowVersion);

        // second version deactivates the first
        var v2 = await AuthClient.PostAsJsonAsync(
            "/api/Flow/detail",
            new
            {
                flowId,
                flowVersion = "v2",
                nodes = Array.Empty<object>(),
                edges = Array.Empty<object>(),
            }
        );
        Assert.Equal(HttpStatusCode.OK, v2.StatusCode);
        Assert.Equal(
            1,
            RunInScope(ctx => ctx.FlowVersions.Count(v => v.FlowId == flowId && v.IsActive))
        );

        var delVersion = await AuthClient.DeleteAsync($"/api/Flow/detail/{versionId}");
        Assert.Equal(HttpStatusCode.OK, delVersion.StatusCode);
        Assert.False(RunInScope(ctx => ctx.FlowVersions.Any(v => v.Id == versionId)));

        var del = await AuthClient.DeleteAsync($"/api/Flow/{flowId}");
        Assert.Equal(HttpStatusCode.OK, del.StatusCode);
        Assert.False(RunInScope(ctx => ctx.Flows.Any(f => f.Id == flowId)));
    }

    [Fact]
    public async Task AddDetail_UnknownFlow_Returns404()
    {
        var res = await AuthClient.PostAsJsonAsync(
            "/api/Flow/detail",
            new
            {
                flowId = 999999,
                flowVersion = "v1",
                nodes = Array.Empty<object>(),
                edges = Array.Empty<object>(),
            }
        );
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    private static object TwoNodeGraph(int flowId, string version, Guid start, Guid end, object x) =>
        new
        {
            flowId,
            flowVersion = version,
            nodes = new object[]
            {
                new
                {
                    id = start,
                    stageName = "start",
                    type = 0,
                    positionX = x,
                    positionY = 0,
                    rules = Array.Empty<object>(),
                },
                new
                {
                    id = end,
                    stageName = "end",
                    type = -1,
                    positionX = 200,
                    positionY = -40.4,
                    rules = Array.Empty<object>(),
                },
            },
            edges = new[]
            {
                new
                {
                    sourceNodeId = start,
                    targetNodeId = end,
                    condition = (object?)null,
                },
            },
        };

    // 編輯既有版本時，前端會把原本的節點 ID 原樣送回來存成新版本。
    [Fact]
    public async Task AddDetail_ResavingTheSameNodeIds_CreatesAnotherVersion()
    {
        var start = Guid.NewGuid();
        var end = Guid.NewGuid();

        var first = await AuthClient.PostAsJsonAsync(
            "/api/Flow/detail",
            TwoNodeGraph(SeedFlowId, "v2", start, end, 0)
        );
        var second = await AuthClient.PostAsJsonAsync(
            "/api/Flow/detail",
            TwoNodeGraph(SeedFlowId, "v3", start, end, 0)
        );
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        var versionIds = RunInScope(ctx =>
            ctx.FlowVersions.Where(v => v.FlowId == SeedFlowId && v.Version != "v1")
                .OrderBy(v => v.Id)
                .Select(v => v.Id)
                .ToList()
        );
        Assert.Equal(2, versionIds.Count);

        var nodeIds = new HashSet<Guid>();
        foreach (var versionId in versionIds)
        {
            var dto = await ReadJson<FlowDetailResponseDto>(
                await Client.GetAsync($"/api/Flow/{versionId}")
            );
            Assert.Equal(2, dto.Nodes.Count);
            var edge = Assert.Single(dto.Edges);
            // 連線要跟著指到這個版本自己的節點
            Assert.Equal(dto.Nodes.Single(n => n.StageName == "start").Id, edge.SourceNodeId);
            Assert.Equal(dto.Nodes.Single(n => n.StageName == "end").Id, edge.TargetNodeId);
            nodeIds.UnionWith(dto.Nodes.Select(n => n.Id));
        }
        Assert.Equal(4, nodeIds.Count);
        Assert.Equal(
            "v3",
            RunInScope(ctx =>
                ctx.FlowVersions.Single(v => v.FlowId == SeedFlowId && v.IsActive).Version
            )
        );
    }

    [Fact]
    public async Task AddDetail_FractionalPositions_AreRounded()
    {
        var res = await AuthClient.PostAsJsonAsync(
            "/api/Flow/detail",
            TwoNodeGraph(SeedFlowId, "v2", Guid.NewGuid(), Guid.NewGuid(), 213.5)
        );
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var positions = RunInScope(ctx =>
            ctx.FlowNodes.Where(n => n.FlowVersion.Version == "v2")
                .OrderBy(n => n.PositionX)
                .Select(n => new { n.PositionX, n.PositionY })
                .ToList()
        );
        Assert.Equal(200, positions[0].PositionX);
        Assert.Equal(-40, positions[0].PositionY);
        Assert.Equal(214, positions[1].PositionX);
    }

    [Fact]
    public async Task AddDetail_EdgeToUnknownNode_Returns400AndKeepsActiveVersion()
    {
        var start = Guid.NewGuid();
        var res = await AuthClient.PostAsJsonAsync(
            "/api/Flow/detail",
            new
            {
                flowId = SeedFlowId,
                flowVersion = "v2",
                nodes = new object[]
                {
                    new
                    {
                        id = start,
                        stageName = "start",
                        type = 0,
                        positionX = 0,
                        positionY = 0,
                        rules = Array.Empty<object>(),
                    },
                },
                edges = new[]
                {
                    new
                    {
                        sourceNodeId = start,
                        targetNodeId = Guid.NewGuid(),
                        condition = (object?)null,
                    },
                },
            }
        );
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(
            "v1",
            RunInScope(ctx =>
                ctx.FlowVersions.Single(v => v.FlowId == SeedFlowId && v.IsActive).Version
            )
        );
    }
}
