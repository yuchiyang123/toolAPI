using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using blog.Common.Helper;
using blog.Entities;
using blog.Messaging.Consumers;
using blog.Services;
using Docker.DotNet;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Moq;
using RabbitMQ.Client;
using StackExchange.Redis;

namespace blog.Tests.Integration;

/// <summary>
/// 整個 API 跑在記憶體內：Sqlite in-memory 取代 SQL Server，
/// MemoryDistributedCache 取代 Redis cache，Redis / RabbitMQ / Docker / Ollama 全部 mock。
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "toolapi-tests",
        Guid.NewGuid().ToString("N")
    );

    public Mock<IChannel> Channel { get; } = new();
    public Mock<IConnection> RabbitConnection { get; } = new();
    public FakeOllama Ollama { get; } = new();

    /// <summary>假 Redis 的瀏覽數 hash 與字串 key</summary>
    public Dictionary<int, long> Views { get; } = [];
    public Dictionary<string, RedisValue> RedisStrings { get; } = [];
    public Mock<IDockerClient> DockerClient { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        _connection.Open();
        Directory.CreateDirectory(_tempDir);

        builder.UseEnvironment("Testing");
        // UseSetting 會進 host configuration，在 Program.cs 讀 builder.Configuration 之前就已生效；
        // ConfigureAppConfiguration 對 minimal hosting 太晚，JwtBearer 會拿到 appsettings 的 key。
        var settings = new Dictionary<string, string?>
        {
            ["Jwt:Key"] = "integration-test-signing-key-at-least-32-chars!!",
            ["Jwt:Issuer"] = "test",
            ["Jwt:Audience"] = "test",
            ["Jwt:ExpireMinutes"] = "60",
            ["ConnectionStrings:Redis"] = "localhost:1,abortConnect=false",
            ["ConnectionStrings:DefaultConnection"] = "Server=unused",
            ["RabbitMQ:HostName"] = "unused",
            ["RabbitMQ:UserName"] = "unused",
            ["RabbitMQ:Password"] = "unused",
            ["File:BasePath"] = Path.Combine(_tempDir, "files"),
            ["JudgeOptions:SandBoxPath"] = Path.Combine(_tempDir, "judge"),
            ["JudgeOptions:DockerEndpoint"] = "unix:///nonexistent",
            ["Ollama:Url"] = "http://ollama.test/api/generate",
            ["PathBase"] = "",
        };
        foreach (var (k, v) in settings)
            builder.UseSetting(k, v);

        builder.ConfigureServices(services =>
        {
            // ----- DB: Sqlite in-memory -----
            // EF 9 的 AddDbContext 會另外註冊 IDbContextOptionsConfiguration<T>（帶 UseSqlServer），
            // 不移除的話 Sqlite 與 SqlServer provider 會同時存在而炸掉
            foreach (
                var d in services
                    .Where(d =>
                        d.ServiceType == typeof(DbContextOptions<BlogContext>)
                        || d.ServiceType == typeof(DbContextOptions)
                        || d.ServiceType == typeof(BlogContext)
                        || (
                            d.ServiceType.IsGenericType
                            && d.ServiceType.Name.StartsWith("IDbContextOptionsConfiguration")
                        )
                    )
                    .ToList()
            )
                services.Remove(d);
            services.AddDbContext<BlogContext>(o =>
                o.UseSqlite(_connection).ReplaceService<IModelCustomizer, SqliteModelCustomizer>()
            );

            // ----- Cache -----
            services.RemoveAll<IDistributedCache>();
            services.AddDistributedMemoryCache();

            // ----- Redis -----
            var db = new Mock<IDatabase>();
            // StackExchange.Redis 的 StringSetAsync 有兩個「4 個位置參數」看起來很像但其實不同
            // 的多載：一個沒有 CommandFlags（CacheHelper.AcquireLock 用的是這個），一個有。
            // C# 選多載時優先選「參數個數剛好對上、不用補預設值」的那個，所以呼叫端沒帶
            // CommandFlags 時，實際打中的是沒有 CommandFlags 的那個多載——兩個都要 mock，
            // 只 mock 五參數那個的話，AcquireLock 永遠打不中 setup，Moq 用寬鬆模式回傳
            // default(bool)=false，鎖永遠搶不到，SaveCacheAsync 永遠重試到底、從來沒真的
            // 寫進快取過（這裡曾經真的踩過：偵錯了老半天才發現是這個多載沒接到）。
            db.Setup(d =>
                    d.StringSetAsync(
                        It.IsAny<RedisKey>(),
                        It.IsAny<RedisValue>(),
                        It.IsAny<TimeSpan?>(),
                        It.IsAny<When>()
                    )
                )
                .ReturnsAsync(true);
            db.Setup(d =>
                    d.StringSetAsync(
                        It.IsAny<RedisKey>(),
                        It.IsAny<RedisValue>(),
                        It.IsAny<TimeSpan?>(),
                        It.IsAny<When>(),
                        It.IsAny<CommandFlags>()
                    )
                )
                .ReturnsAsync(true);
            db.Setup(d =>
                    d.StringSetAsync(
                        It.IsAny<RedisKey>(),
                        It.IsAny<RedisValue>(),
                        It.IsAny<TimeSpan?>(),
                        It.IsAny<bool>(),
                        It.IsAny<When>(),
                        It.IsAny<CommandFlags>()
                    )
                )
                .ReturnsAsync(true);
            db.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
                .ReturnsAsync(true);
            // 舊版 views:{id} 字串 key；其餘字串快取走 AddDistributedMemoryCache，不經過這裡
            db.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
                .ReturnsAsync(
                    (RedisKey k, CommandFlags _) =>
                        RedisStrings.TryGetValue(k.ToString(), out var v) ? v : RedisValue.Null
                );
            // 瀏覽數 hash（只有一把 key，直接用 field 當字典 key）
            db.Setup(d =>
                    d.HashExistsAsync(
                        It.IsAny<RedisKey>(),
                        It.IsAny<RedisValue>(),
                        It.IsAny<CommandFlags>()
                    )
                )
                .ReturnsAsync((RedisKey _, RedisValue f, CommandFlags _) => Views.ContainsKey((int)f));
            db.Setup(d =>
                    d.HashGetAsync(
                        It.IsAny<RedisKey>(),
                        It.IsAny<RedisValue[]>(),
                        It.IsAny<CommandFlags>()
                    )
                )
                .ReturnsAsync(
                    (RedisKey _, RedisValue[] fs, CommandFlags _) =>
                        fs.Select(f =>
                                Views.TryGetValue((int)f, out var v) ? (RedisValue)v : RedisValue.Null
                            )
                            .ToArray()
                );
            db.Setup(d => d.HashGetAllAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
                .ReturnsAsync(() => Views.Select(x => new HashEntry(x.Key, x.Value)).ToArray());
            db.Setup(d =>
                    d.HashSetAsync(
                        It.IsAny<RedisKey>(),
                        It.IsAny<RedisValue>(),
                        It.IsAny<RedisValue>(),
                        When.NotExists,
                        It.IsAny<CommandFlags>()
                    )
                )
                .ReturnsAsync(
                    (RedisKey _, RedisValue f, RedisValue v, When _, CommandFlags _) =>
                        Views.TryAdd((int)f, (long)v)
                );
            db.Setup(d =>
                    d.HashIncrementAsync(
                        It.IsAny<RedisKey>(),
                        It.IsAny<RedisValue>(),
                        It.IsAny<long>(),
                        It.IsAny<CommandFlags>()
                    )
                )
                .ReturnsAsync(
                    (RedisKey _, RedisValue f, long by, CommandFlags _) =>
                        Views[(int)f] = Views.GetValueOrDefault((int)f) + by
                );
            db.Setup(d =>
                    d.HashDeleteAsync(
                        It.IsAny<RedisKey>(),
                        It.IsAny<RedisValue>(),
                        It.IsAny<CommandFlags>()
                    )
                )
                .ReturnsAsync((RedisKey _, RedisValue f, CommandFlags _) => Views.Remove((int)f));
            db.Setup(d => d.KeyExistsAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
                .ReturnsAsync(false);
            db.Setup(d =>
                    d.KeyExpireAsync(
                        It.IsAny<RedisKey>(),
                        It.IsAny<TimeSpan?>(),
                        It.IsAny<CommandFlags>()
                    )
                )
                .ReturnsAsync(true);
            var mux = new Mock<IConnectionMultiplexer>();
            mux.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(db.Object);
            services.RemoveAll<IConnectionMultiplexer>();
            services.AddSingleton(mux.Object);

            // ----- RabbitMQ -----
            Channel
                .Setup(c =>
                    c.BasicPublishAsync(
                        It.IsAny<string>(),
                        It.IsAny<string>(),
                        It.IsAny<bool>(),
                        It.IsAny<BasicProperties>(),
                        It.IsAny<ReadOnlyMemory<byte>>(),
                        It.IsAny<CancellationToken>()
                    )
                )
                .Returns(ValueTask.CompletedTask);
            RabbitConnection
                .Setup(c =>
                    c.CreateChannelAsync(
                        It.IsAny<CreateChannelOptions>(),
                        It.IsAny<CancellationToken>()
                    )
                )
                .ReturnsAsync(Channel.Object);
            services.RemoveAll<IConnection>();
            services.AddSingleton(RabbitConnection.Object);
            foreach (
                var hosted in services
                    .Where(d =>
                        d.ServiceType == typeof(IHostedService)
                        && (
                            d.ImplementationType == typeof(JudgeConsumer)
                            || d.ImplementationType == typeof(JudgeTestConsumer)
                            // Sqlite 連線不能多執行緒共用，摘要 worker 由測試自己啟動
                            || d.ImplementationType == typeof(PostSummaryWorker)
                            || d.ImplementationType == typeof(PostViewSyncWorker)
                        )
                    )
                    .ToList()
            )
                services.Remove(hosted);

            // ----- Docker -----
            services.RemoveAll<IDockerClient>();
            services.AddSingleton(DockerClient.Object);

            // ----- Ollama：固定回一段摘要 -----
            services
                .AddHttpClient<OllamaHelper>()
                .ConfigurePrimaryHttpMessageHandler(() => new FakeOllamaHandler(Ollama));
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        using var scope = host.Services.CreateScope();
        var ctx = scope.ServiceProvider.GetRequiredService<BlogContext>();
        ctx.Database.EnsureCreated();
        return host;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        _connection.Dispose();
        try
        {
            Directory.Delete(_tempDir, true);
        }
        catch (IOException) { }
    }

    /// <summary>SQL Server 的 GETDATE() 在 Sqlite 不存在，換成 CURRENT_TIMESTAMP。</summary>
    private sealed class SqliteModelCustomizer(ModelCustomizerDependencies deps)
        : ModelCustomizer(deps)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            foreach (var entity in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var prop in entity.GetProperties())
                {
                    if (
                        string.Equals(
                            prop.GetDefaultValueSql(),
                            "GETDATE()",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                        prop.SetDefaultValueSql("CURRENT_TIMESTAMP");
                }
            }
        }
    }

    private sealed class FakeOllamaHandler(FakeOllama ollama) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var json = JsonDocument.Parse(body);
            return await ollama.RespondAsync(
                json.RootElement.GetProperty("prompt").GetString()!,
                cancellationToken
            );
        }
    }
}

/// <summary>可由測試改寫行為的假 Ollama；只記錄摘要的 prompt，異動紀錄的呼叫固定成功。</summary>
public class FakeOllama
{
    public List<string> SummaryPrompts { get; } = [];
    public Func<string, CancellationToken, Task<HttpResponseMessage>> OnSummary { get; set; } =
        (_, _) => Task.FromResult(Reply("摘要"));

    public static HttpResponseMessage Reply(string text, string doneReason = "stop") =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { response = text, done_reason = doneReason }),
        };

    internal Task<HttpResponseMessage> RespondAsync(string prompt, CancellationToken ct)
    {
        if (!prompt.Contains("重點摘要"))
            return Task.FromResult(Reply("異動紀錄"));
        SummaryPrompts.Add(prompt);
        return OnSummary(prompt, ct);
    }
}
