using System.Buffers.Binary;
using System.Net;
using System.Text;
using blog.Common.Enum;
using blog.Dtos.Judge;
using blog.Hubs;
using blog.Messaging.Consumers;
using blog.Services;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace blog.Tests.Integration;

/// <summary>沙盒的 stdout / stderr 取自正式站實際輸出的格式，Docker API 以 mock 取代。</summary>
public class JudgeSandboxTests : IntegrationTestBase
{
    private readonly Mock<IImageOperations> _images = new();
    private readonly Mock<IContainerOperations> _containers = new();

    public JudgeSandboxTests()
    {
        // JudgeService 目前把提交者寫死成使用者 2
        RunInScope(ctx =>
        {
            ctx.Users.Add(
                new blog.Entities.User.Users
                {
                    Id = 2,
                    UserName = "judge",
                    PasswordHash = "x",
                }
            );
            return ctx.SaveChanges();
        });
        Factory.DockerClient.Setup(d => d.Images).Returns(_images.Object);
        Factory.DockerClient.Setup(d => d.Containers).Returns(_containers.Object);
        _containers
            .Setup(c =>
                c.CreateContainerAsync(
                    It.IsAny<CreateContainerParameters>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(new CreateContainerResponse { ID = "c1" });
    }

    [Theory]
    [InlineData("===SPLIT======RESULT_1===3\n", "", 0, SubmissionStatus.AC, 1)]
    [InlineData("===SPLIT======RESULT_1===4\n", "", 0, SubmissionStatus.WA, 0)]
    [InlineData("===SPLIT======RESULT_1===\n", "", 0, SubmissionStatus.WA, 0)]
    [InlineData("", "IndentationError: expected", 1, SubmissionStatus.RE, 0)]
    [InlineData("", "", 124, SubmissionStatus.TLE, 0)]
    public async Task Test_ReportsStatus(
        string stdout,
        string stderr,
        int exitCode,
        SubmissionStatus expected,
        int passed
    )
    {
        SandboxReturns(stdout, stderr, exitCode);
        var res = await RunTestAsync();
        Assert.Equal(expected, res.Status);
        Assert.Equal(passed, res.PassedCount);
        Assert.Equal(1, res.TotalCount);
    }

    /// <summary>迴歸：編譯錯誤曾被記成 AC 0/0。</summary>
    [Fact]
    public async Task Submit_CompileError_IsSavedAsRuntimeError_WithCompilerMessage()
    {
        SandboxReturns(
            "/code/Program.cs(1,9): error CS1002: ; expected [/code/template.csproj]\n"
                + "/code/Program.cs(1,9): error CS1002: ; expected [/code/template.csproj]\n",
            "\nThe build failed. Fix the build errors and run again.\n",
            1
        );
        var res = await SubmitAsync();

        Assert.Equal(SubmissionStatus.RE, res.Status);
        Assert.Equal("(1,9): error CS1002: ; expected", res.ErrorMessage);
        Assert.Equal(
            (SubmissionStatus.RE, 0, 1),
            RunInScope(ctx =>
            {
                var s = ctx.Submissions.Single();
                return (s.Status, s.PassedCount, s.TotalCount);
            })
        );
    }

    /// <summary>迴歸：曾用題目 Id 當提交 Id 查結果，兩者相同時會回傳舊的那筆。</summary>
    [Fact]
    public async Task Submit_ReturnsThisSubmission_NotTheOneWhoseIdEqualsProblemId()
    {
        SandboxReturns("===SPLIT======RESULT_1===3\n", "", 0);
        var first = await SubmitAsync();
        Assert.Equal(SeedProblemId, first.Id);
        Assert.Equal(SubmissionStatus.AC, first.Status);

        SandboxReturns("===SPLIT======RESULT_1===4\n", "", 0);
        var second = await SubmitAsync();
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(SubmissionStatus.WA, second.Status);
        Assert.Equal("4", Assert.Single(second.Results!).ActualOutput);
    }

    [Fact]
    public async Task MissingCase_IsNotAccepted()
    {
        SandboxReturns("===SPLIT======RESULT_1===3\n", "Killed", 137);
        var res = await RunTestAsync(2);
        Assert.Equal(SubmissionStatus.RE, res.Status);
        Assert.Equal((1, 2), (res.PassedCount, res.TotalCount));
    }

    [Fact]
    public async Task ImagePresent_DoesNotPull()
    {
        SandboxReturns("===SPLIT======RESULT_1===3\n", "", 0);
        await RunTestAsync();
        VerifyPulls(Times.Never());
    }

    [Fact]
    public async Task ImageMissing_PullsOnce()
    {
        SandboxReturns("===SPLIT======RESULT_1===3\n", "", 0);
        _images
            .Setup(i => i.InspectImageAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DockerImageNotFoundException(HttpStatusCode.NotFound, ""));
        Assert.Equal(SubmissionStatus.AC, (await RunTestAsync()).Status);
        VerifyPulls(Times.Once());
    }

    /// <summary>迴歸：沙盒丟例外時以前不回覆，前端永遠停在「判題中」。</summary>
    [Fact]
    public async Task Consumer_SandboxDown_StillRepliesToClient()
    {
        _images
            .Setup(i => i.InspectImageAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection refused: judge-dind"));

        var sent = new TaskCompletionSource<object?[]>();
        var proxy = new Mock<ISingleClientProxy>();
        proxy
            .Setup(p =>
                p.SendCoreAsync("MqMessage", It.IsAny<object?[]>(), It.IsAny<CancellationToken>())
            )
            .Callback((string _, object?[] args, CancellationToken _) => sent.TrySetResult(args))
            .Returns(Task.CompletedTask);
        var hub = new Mock<IHubContext<MqHub>>();
        hub.Setup(h => h.Clients.Client("conn-1")).Returns(proxy.Object);

        var consumerReady = new TaskCompletionSource<IAsyncBasicConsumer>();
        Factory
            .Channel.Setup(c =>
                c.BasicConsumeAsync(
                    "judgeTest.judge",
                    false,
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<bool>(),
                    It.IsAny<IDictionary<string, object?>>(),
                    It.IsAny<IAsyncBasicConsumer>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Callback(
                (
                    string _,
                    bool _,
                    string _,
                    bool _,
                    bool _,
                    IDictionary<string, object?>? _,
                    IAsyncBasicConsumer consumer,
                    CancellationToken _
                ) => consumerReady.TrySetResult(consumer)
            )
            .ReturnsAsync("tag");

        using var worker = new JudgeTestConsumer(
            Factory.RabbitConnection.Object,
            hub.Object,
            Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<JudgeTestConsumer>.Instance
        );
        await worker.StartAsync(default);
        var consumer = await consumerReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await consumer.HandleBasicDeliverAsync(
            "tag",
            1,
            false,
            "",
            "judgeTest.judge",
            new BasicProperties(),
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(TestRequest(1))
        );

        var args = await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("JudgeTest", args[0]);
        var reply = System.Text.Json.JsonSerializer.Deserialize<SubmissionResponse>(
            (string)args[1]!,
            Json
        )!;
        Assert.Equal(SubmissionStatus.RE, reply.Status);
        Assert.Contains("判題系統", reply.ErrorMessage);
        Assert.DoesNotContain("judge-dind", reply.ErrorMessage);
        await worker.StopAsync(default);
    }

    private async Task<SubmissionResponse> SubmitAsync()
    {
        using var scope = Factory.Services.CreateScope();
        return await scope
            .ServiceProvider.GetRequiredService<JudgeService>()
            .GetJudgeResultById(Request());
    }

    private JudgeRequestDto Request() =>
        new()
        {
            Id = SeedProblemId,
            Language = JudgeLanguageEnum.python,
            Code = "x",
            ConnectId = "conn-1",
        };

    private JudgeTestRequestDto TestRequest(int cases) =>
        new()
        {
            Id = SeedProblemId,
            Language = JudgeLanguageEnum.python,
            Code = "x",
            ConnectId = "conn-1",
            TestCases =
            [
                .. Enumerable
                    .Range(1, cases)
                    .Select(i => new TestCasesWithKey
                    {
                        Id = i,
                        Input = """{"a":1,"b":2}""",
                        Output = "3",
                    }),
            ],
        };

    private async Task<SubmissionResponse> RunTestAsync(int cases = 1)
    {
        using var scope = Factory.Services.CreateScope();
        return await scope
            .ServiceProvider.GetRequiredService<JudgeService>()
            .GetJudgeTestResultById(TestRequest(cases));
    }

    private void SandboxReturns(string stdout, string stderr, int exitCode)
    {
        _containers
            .Setup(c => c.WaitContainerAsync("c1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerWaitResponse { StatusCode = exitCode });
        _containers
            .Setup(c =>
                c.GetContainerLogsAsync(
                    "c1",
                    false,
                    It.IsAny<ContainerLogsParameters>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(() =>
                new MultiplexedStream(
                    new MemoryStream([.. Frame(1, stdout), .. Frame(2, stderr)]),
                    true
                )
            );
    }

    private static byte[] Frame(byte stream, string text)
    {
        var body = Encoding.UTF8.GetBytes(text);
        if (body.Length == 0)
            return [];
        var header = new byte[8];
        header[0] = stream;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), body.Length);
        return [.. header, .. body];
    }

    private void VerifyPulls(Times times) =>
        _images.Verify(
            i =>
                i.CreateImageAsync(
                    It.IsAny<ImagesCreateParameters>(),
                    It.IsAny<AuthConfig>(),
                    It.IsAny<IProgress<JSONMessage>>(),
                    It.IsAny<CancellationToken>()
                ),
            times
        );
}
