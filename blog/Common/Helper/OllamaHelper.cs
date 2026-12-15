using System.Text.Json;
using blog.Dtos.AI;

namespace blog.Common.Helper
{
    public class OllamaHelper
    {
        /// <summary>request 內同步呼叫（文章異動紀錄）的上限，避免 LLM 沒回應時卡住存檔</summary>
        private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

        private const int SummaryContextTokens = 8192;
        private const int SummaryMaxOutputTokens = 1024;

        private readonly string ollamaUrl;
        private readonly string model;
        private readonly TimeSpan summaryTimeout;
        private readonly int summaryMaxInputChars;
        private readonly HttpClient httpClient;
        private readonly ILogger<OllamaHelper> logger;

        public OllamaHelper(
            IConfiguration configuration,
            HttpClient httpClient,
            ILogger<OllamaHelper> logger
        )
        {
            ollamaUrl = configuration["Ollama:Url"]!;
            model = configuration["Ollama:Model"] is { Length: > 0 } m ? m : "gemma4:e4b";
            summaryTimeout = TimeSpan.FromSeconds(
                ReadPositiveInt(configuration["Ollama:SummaryTimeoutSeconds"], 900)
            );
            summaryMaxInputChars = ReadPositiveInt(
                configuration["Ollama:SummaryMaxInputChars"],
                6000
            );
            this.httpClient = httpClient;
            this.logger = logger;
            // 各呼叫自己帶逾時（摘要要好幾分鐘、異動紀錄只等 30 秒），不用 HttpClient 的統一上限
            this.httpClient.Timeout = Timeout.InfiniteTimeSpan;
        }

        /// <summary>
        /// 產生文章摘要。CPU 推論很慢，只能在背景呼叫。失敗、逾時或輸出被截斷都回傳 null。
        /// </summary>
        public async Task<string?> GenerateSummaryAsync(
            string plainText,
            CancellationToken ct = default
        )
        {
            if (plainText.Length > summaryMaxInputChars)
            {
                logger.LogInformation(
                    "文章 {Length} 字超過摘要輸入上限，只取前 {Max} 字",
                    plainText.Length,
                    summaryMaxInputChars
                );
                plainText = plainText[..summaryMaxInputChars];
            }

            var summary = await GetOllamaResponse(
                new AiDtoRequest
                {
                    Prompt =
                        $"用繁體中文寫出以下文章的重點摘要，300 字以內，只輸出摘要：\n{plainText}",
                    Think = false,
                    Options = new OllamaOptions
                    {
                        NumCtx = SummaryContextTokens,
                        NumPredict = SummaryMaxOutputTokens,
                    },
                },
                ct,
                summaryTimeout
            );
            return summary?.Trim();
        }

        /// <summary>
        /// 呼叫 Ollama 取得回應；任何失敗（逾時、連線失敗、空回應）都回傳 null 而不丟例外。
        /// 只有呼叫端自己取消時才會丟 OperationCanceledException。
        /// </summary>
        public async Task<string?> GetOllamaResponse(
            AiDtoRequest aiDtoRequest,
            CancellationToken ct = default,
            TimeSpan? timeout = null
        )
        {
            var payload = new AIDto
            {
                Model = aiDtoRequest.Modeal ?? model,
                Prompt = aiDtoRequest.Prompt,
                Stream = false,
                Think = aiDtoRequest.Think,
                Options = aiDtoRequest.Options,
            };

            var limit = timeout ?? DefaultTimeout;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(limit);

            try
            {
                using var response = await httpClient.PostAsJsonAsync(
                    ollamaUrl,
                    payload,
                    cts.Token
                );
                if (!response.IsSuccessStatusCode)
                {
                    // 模型沒下載時 Ollama 回 404 並在 body 說明，記下來才分得出是哪種問題
                    logger.LogWarning(
                        "Ollama returned {StatusCode} from {Url}, model={Model}: {Body}",
                        response.StatusCode,
                        ollamaUrl,
                        payload.Model,
                        await response.Content.ReadAsStringAsync(cts.Token)
                    );
                    return null;
                }
                var result = await response.Content.ReadFromJsonAsync<OllamaResponse>(cts.Token);
                if (string.IsNullOrWhiteSpace(result?.Response))
                {
                    logger.LogWarning("Ollama returned empty response from {Url}", ollamaUrl);
                    return null;
                }
                if (result.DoneReason == "length")
                {
                    logger.LogWarning("Ollama output was truncated, model={Model}", payload.Model);
                    return null;
                }
                return result.Response;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(
                    "Ollama timed out after {Seconds}s: {Url}, model={Model}",
                    limit.TotalSeconds,
                    ollamaUrl,
                    payload.Model
                );
                return null;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException)
            {
                logger.LogWarning(ex, "Ollama request failed: {Url}", ollamaUrl);
                return null;
            }
        }

        private static int ReadPositiveInt(string? value, int fallback) =>
            int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;
    }
}
