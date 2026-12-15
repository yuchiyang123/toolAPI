using System.Text.Json;
using System.Text.RegularExpressions;
using AutoMapper;
using AutoMapper.QueryableExtensions;
using blog.Common.Enum;
using blog.Common.Helper;
using blog.Common.Helper.Key;
using blog.Dtos.Judge;
using blog.Dtos.Page;
using blog.Entities;
using blog.Entities.Judge;
using blog.Options;
using blog.Repository;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace blog.Services
{
    public partial class JudgeService(
        IMapper mapper,
        IDistributedCache cache,
        JudgeRepository repository,
        JudgeHelper helper,
        BlogContext context,
        IOptions<JudgeOptions> options,
        IDockerClient _docker,
        ILogger<JudgeService> logger
    )
    {
        /// <summary>
        /// 執行測試並且回報結果
        /// </summary>
        /// <param name="languageEnum">使用哪種程式語言</param>
        /// <see cref="RunAsync(JudgeDto, CancellationToken)"/> 的便利多載，
        /// 省略手動建立 <see cref="JudgeDto"/>。
        /// <param name="code">程式碼</param>
        /// <param name="ct"></param>
        /// <returns></returns>
        private async Task<JudgeResult> RunAsync(
            JudgeLanguageEnum languageEnum,
            string code,
            CancellationToken ct = default
        )
        {
            return await RunAsync(new JudgeDto { Code = code, Language = languageEnum }, ct);
        }

        /// <summary>
        /// 執行測試並且回報結果
        /// </summary>
        /// <param name="dto"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        public async Task<JudgeResult> RunAsync(JudgeDto dto, CancellationToken ct = default)
        {
            var (image, fileName, buildCmd) = JudgeConfig.Config[dto.Language];
            var judgeOptions = options.Value;
            var timeoutSeconds = judgeOptions.TimeoutSeconds;

            var jobId = Guid.NewGuid().ToString();
            var tempDir = Path.Combine(judgeOptions.SandBoxPath, jobId);
            Directory.CreateDirectory(tempDir);
            if (!OperatingSystem.IsWindows())
            {
                // 沙盒容器用非 root（1000:1000）跑；C# 題目在容器內還要往這個目錄
                // 寫檔（複製 template.csproj、把 main.cs 改名成 Program.cs），
                // 但 CreateDirectory 預設權限只有擁有者（這裡是 api 這個 root 行程）
                // 可寫，容器內的 1000:1000 使用者寫不進去。這是單一 job 專用、
                // 執行完就整個刪掉的暫存目錄，放寬成任何人都能讀寫可以接受。
                File.SetUnixFileMode(
                    tempDir,
                    UnixFileMode.UserRead
                        | UnixFileMode.UserWrite
                        | UnixFileMode.UserExecute
                        | UnixFileMode.GroupRead
                        | UnixFileMode.GroupWrite
                        | UnixFileMode.GroupExecute
                        | UnixFileMode.OtherRead
                        | UnixFileMode.OtherWrite
                        | UnixFileMode.OtherExecute
                );
            }
            await File.WriteAllTextAsync(Path.Combine(tempDir, fileName), dto.Code, ct);

            string? containerId = null;
            try
            {
                await EnsureImageAsync(image, ct);

                var pidsLimit = dto.Language switch
                {
                    JudgeLanguageEnum.csharp => 200L,
                    _ => 50L,
                };

                var container = await _docker.Containers.CreateContainerAsync(
                    new CreateContainerParameters
                    {
                        Image = image,
                        User = "1000:1000",
                        Cmd = ["sh", "-c", buildCmd(timeoutSeconds)],
                        HostConfig = new HostConfig
                        {
                            Binds = [$"{tempDir}:/code"],
                            NetworkMode = "none",
                            Memory = judgeOptions.MemoryLimitBytes,
                            PidsLimit = pidsLimit,
                            AutoRemove = false,
                        },
                    },
                    ct
                );
                containerId = container.ID;

                await _docker.Containers.StartContainerAsync(containerId, null, ct);

                // 比容器內的 timeout 多留幾秒緩衝，讓 timeout 指令有機會先結束程式
                var waitTimeout = TimeSpan.FromSeconds(timeoutSeconds + 5);

                ContainerWaitResponse? waitResult = null;
                bool timedOut = false;
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(waitTimeout);
                    waitResult = await _docker.Containers.WaitContainerAsync(
                        containerId,
                        cts.Token
                    );
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    timedOut = true;
                }

                var logs = await _docker.Containers.GetContainerLogsAsync(
                    containerId,
                    false,
                    new ContainerLogsParameters { ShowStdout = true, ShowStderr = true },
                    ct
                );
                var (stdout, stderr) = await logs.ReadOutputToEndAsync(ct);

                if (timedOut || waitResult?.StatusCode == (int)JudgeStatusCodeEnum.Timeout)
                {
                    return new JudgeResult
                    {
                        Stdout = string.Empty,
                        Stderr = JudgeErrorMsg.Time_Limit_Exceeded.ToString(),
                    };
                }

                return new JudgeResult { Stdout = stdout, Stderr = stderr };
            }
            finally
            {
                // 先移除容器（解除 bind mount），再刪暫存目錄
                if (containerId is not null)
                {
                    try
                    {
                        await _docker.Containers.RemoveContainerAsync(
                            containerId,
                            new ContainerRemoveParameters { Force = true },
                            CancellationToken.None
                        );
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(
                            ex,
                            "Failed to remove judge container {ContainerId}",
                            containerId
                        );
                    }
                }

                try
                {
                    Directory.Delete(tempDir, true);
                }
                catch (IOException ex)
                {
                    logger.LogWarning(ex, "Failed to delete judge temp dir {TempDir}", tempDir);
                }
                catch (UnauthorizedAccessException ex)
                {
                    logger.LogWarning(ex, "Failed to delete judge temp dir {TempDir}", tempDir);
                }
            }
        }

        /// <summary>
        /// 沙盒 daemon 已有 image 就直接用。以前每次判題都連 Docker Hub 拉一次，
        /// 除了慢，外網一不通（VM 的 IPv6 路由是壞的）整個 Python 判題就會失敗。
        /// </summary>
        private async Task EnsureImageAsync(string image, CancellationToken ct)
        {
            try
            {
                await _docker.Images.InspectImageAsync(image, ct);
                return;
            }
            catch (DockerImageNotFoundException ex)
            {
                // 本機自建的 image 在 registry 上不存在，只能重新匯入（見 judge-sandbox/csharp/README.md）
                if (JudgeConfig.LocalImages.Contains(image))
                    throw new InvalidOperationException($"沙盒缺少 image {image}，需重新匯入", ex);
            }

            var (fromImage, tag) = image.Split(':') is [var f, var t] ? (f, t) : (image, "latest");
            await _docker.Images.CreateImageAsync(
                new ImagesCreateParameters { FromImage = fromImage, Tag = tag },
                null,
                new Progress<JSONMessage>(),
                ct
            );
        }

        /// <summary>
        /// 有測資沒跑出結果（編譯失敗、執行中斷、逾時）就不算通過；
        /// 以前只看「有沒有失敗的結果」，一筆結果都沒有時會被誤判成 AC。
        /// </summary>
        private static SubmissionStatus DetermineStatus(
            JudgeResult result,
            List<JudgeResultReponse> cases,
            int expectedCount
        )
        {
            if (result.Stderr == JudgeErrorMsg.Time_Limit_Exceeded.ToString())
                return SubmissionStatus.TLE;
            if (cases.Count == 0 || cases.Count < expectedCount)
                return SubmissionStatus.RE;
            return cases.All(x => x.IsPassed) ? SubmissionStatus.AC : SubmissionStatus.WA;
        }

        /// <summary>
        /// C# 的編譯錯誤由 dotnet 印在 stdout，stderr 只有一句 build failed，
        /// 執行失敗時把真正的錯誤（行號 + 訊息）挑出來給使用者看。
        /// </summary>
        private static string? BuildErrorMessage(JudgeResult result, SubmissionStatus status)
        {
            if (status != SubmissionStatus.RE)
                return result.Stderr;

            var compileErrors = CompileError()
                .Matches(result.Stdout ?? string.Empty)
                .Select(m => $"({m.Groups[1].Value}): {m.Groups[2].Value.Trim()}")
                .Distinct()
                .ToList();
            if (compileErrors.Count > 0)
                return string.Join("\n", compileErrors);
            return string.IsNullOrWhiteSpace(result.Stderr)
                ? "程式提前結束，沒有產生完整結果（可能是記憶體超過限制）"
                : result.Stderr;
        }

        [GeneratedRegex(
            @"\((\d+,\d+)\): (error CS\d+: [^\r\n]*?)(?: \[[^\]\r\n]*\])?\r?$",
            RegexOptions.Multiline
        )]
        private static partial Regex CompileError();

        /// <summary>
        /// 查詢並列出所有問題列表
        /// </summary>
        /// <param name="query"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        public async Task<PageResponseDto<ProblemsList>> GetProblemListAsync(
            ProblemsListQuery query,
            CancellationToken ct = default
        )
        {
            var filterSHA = PageHelper.ComputeFilterHash(query);
            return await repository
                .GetProblemList()
                .ProjectTo<ProblemsList>(mapper.ConfigurationProvider)
                .ToPageResponseDtoWithCache(
                    query.PageIndex,
                    query.PageSize,
                    PageEnums.ProblemsList,
                    filterSHA,
                    cache,
                    ct: ct
                );
        }

        /// <summary>
        /// 查詢對應ID的問題詳細資料
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        /// <exception cref="KeyNotFoundException"></exception>
        public async Task<ProblemDetail> GetProblemDetailAsync(int id)
        {
            var needCombleData = await repository
                .GetComieDataAsQueryable()
                .Where(x => x.ProblemId == id)
                .ProjectTo<ParameterTypeDto>(mapper.ConfigurationProvider)
                .ToListAsync();
            var combinStartCodes = helper.CombineStartCode(needCombleData);
            var dto =
                await repository
                    .GetProblemDetail()
                    .Where(x => x.Id == id)
                    .ProjectTo<ProblemDetail>(mapper.ConfigurationProvider)
                    .FirstOrDefaultAsync(x => x.Id == id)
                ?? throw new KeyNotFoundException();

            var jsonValueInput = GetJsonValueByCases(dto.TestCases);
            dto.StartCodes = combinStartCodes;
            dto.TestCases = jsonValueInput;
            return dto;
        }

        /// <summary>
        /// 將所有的測試案例輸入轉成string
        /// </summary>
        /// <param name="cases"></param>
        /// <returns></returns>
        private static List<TestCases>? GetJsonValueByCases(List<TestCases>? cases)
        {
            if (cases == null)
                return null;
            foreach (var item in cases)
            {
                var jsonObjcets = Newtonsoft.Json.JsonConvert.DeserializeObject<
                    Dictionary<string, object>
                >(item.Input);
                if (jsonObjcets == null)
                    continue;
                string inputStr = BuildTestCaseInputArgs(jsonObjcets);
                item.Input = inputStr;
            }
            return cases;
        }

        /// <summary>
        /// 把對應的輸入值轉成string
        /// </summary>
        /// <param name="jsonObjectDic"></param>
        /// <returns></returns>
        private static string BuildTestCaseInputArgs(Dictionary<string, object> jsonObjectDic)
        {
            bool isNeedComma = false;
            var inputStr = string.Empty;
            foreach (var json in jsonObjectDic)
            {
                if (json.Value == null)
                    continue;

                string valueStr;
                if (json.Value is Newtonsoft.Json.Linq.JToken token)
                {
                    valueStr = token.ToString(Newtonsoft.Json.Formatting.None);
                }
                else
                {
                    valueStr = json.Value.ToString()!;
                }

                inputStr += isNeedComma ? "," + valueStr : valueStr;
                isNeedComma = true;
            }
            return inputStr;
        }

        /// <summary>
        /// 發送測試並且取回該問題的結果和儲存結果
        /// </summary>
        /// <param name="dto"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        public async Task<SubmissionResponse> GetJudgeResultById(
            JudgeRequestDto dto,
            CancellationToken ct = default
        )
        {
            var resultDto = await GetTestResultAsync(dto, ct: ct);
            var results = resultDto.Stdout?.Split(JudgeHelper.SplitSpecialSymbols);
            var entity = await repository
                .GetProblemsFeature(dto.Language)
                .Where(x => x.Id == dto.Id)
                .FirstAsync(ct);
            var expectedResult = entity.Functions.ToDictionary(x => x.Id, x => x.Expected);
            var testResultCase = ConvertTestResult(results ?? [], expectedResult);
            var status = DetermineStatus(resultDto, testResultCase, expectedResult.Count);

            var submission = CombinationSubmission(
                dto,
                status,
                testResultCase,
                expectedResult.Count
            );
            context.Submissions.Add(submission);
            await context.SaveChangesAsync(ct);

            return await CombinTestResult(dto, submission.Id, resultDto, ct);
        }

        /// <summary>
        /// 使用測試案例並且測回傳測試結果
        /// </summary>
        /// <param name="dto"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        public async Task<SubmissionResponse> GetJudgeTestResultById(
            JudgeTestRequestDto dto,
            CancellationToken ct = default
        )
        {
            var testInput = mapper.Map<List<TestCode>>(dto.TestCases);
            Dictionary<int, string> testOutPut = dto.TestCases.ToDictionary(
                x => x.Id,
                x => x.Output
            );

            var resultDto = await GetTestResultAsync(
                new JudgeRequestDto
                {
                    Code = dto.Code,
                    ConnectId = dto.ConnectId,
                    Language = dto.Language,
                    Id = dto.Id,
                },
                testInput,
                ct
            );
            var results = resultDto.Stdout?.Split(JudgeHelper.SplitSpecialSymbols);
            var testResultCase = ConvertTestResult(results ?? [], testOutPut);
            var status = DetermineStatus(resultDto, testResultCase, testOutPut.Count);
            return CombinTestResult(dto, status, resultDto, testResultCase);
        }

        /// <summary>
        /// 取得對應的問題測試結果並且組裝成共用的Response後回傳
        /// </summary>
        /// <param name="dto">測試resquest</param>
        /// <param name="submissionId">這次提交的 Id</param>
        /// <param name="resultDto">結果dto</param>
        /// <param name="ct"></param>
        /// <returns></returns>
        private async Task<SubmissionResponse> CombinTestResult(
            JudgeRequestDto dto,
            int submissionId,
            JudgeResult resultDto,
            CancellationToken ct = default
        )
        {
            var testResultDto = await GetTestResultDto(dto.Id, submissionId, dto.Language, ct);
            testResultDto.ErrorMessage = BuildErrorMessage(resultDto, testResultDto.Status);
            testResultDto.Results = GetJsonValueByResultCases(testResultDto.Results);
            return testResultDto;
        }

        /// <summary>
        /// 取得對應的問題測試結果並且組裝成共用的Response後回傳
        /// </summary>
        /// <param name="requestDto"></param>
        /// <param name="status"></param>
        /// <param name="resultDto"></param>
        /// <param name="resultReponses"></param>
        /// <returns></returns>
        private static SubmissionResponse CombinTestResult(
            JudgeTestRequestDto requestDto,
            SubmissionStatus status,
            JudgeResult resultDto,
            List<JudgeResultReponse>? resultReponses
        )
        {
            var passCount = resultReponses?.Where(x => x.IsPassed).Count() ?? 0;
            var totalCount = requestDto.TestCases.Count;
            List<SubmissionResultDto> results = [];
            var resultCaseDic = requestDto.TestCases.ToDictionary(x => x.Id);
            if (resultReponses == null)
                throw new InvalidOperationException();
            foreach (var item in resultReponses)
            {
                if (!resultCaseDic.TryGetValue(item.Id, out var originalTest))
                    continue;
                results.Add(
                    new SubmissionResultDto
                    {
                        Id = item.Id,
                        FunctionId = 0,
                        Input = originalTest.Input,
                        Expected = originalTest.Output,
                        ActualOutput = item.Output,
                        IsPassed = item.IsPassed,
                    }
                );
            }
            var testResultDto = new SubmissionResponse
            {
                Id = requestDto.Id,
                Language = requestDto.Language,
                ErrorMessage = BuildErrorMessage(resultDto, status),
                Status = status,
                PassedCount = passCount,
                TotalCount = totalCount,
                Results = results,
            };
            testResultDto.Results = GetJsonValueByResultCases(testResultDto.Results);
            return testResultDto;
        }

        /// <summary>
        /// 整合輸入的資料並且放進使用者Code裡面，並且回傳對應的測試結果
        /// </summary>
        /// <param name="dto">測試requestDto</param>
        /// <param name="testCodes">測試案例</param>
        /// <param name="ct"></param>
        /// <returns></returns>
        /// <exception cref="KeyNotFoundException">找不到對應ID和語言的程式問題</exception>
        private async Task<JudgeResult> GetTestResultAsync(
            JudgeRequestDto dto,
            List<TestCode>? testCodes = null,
            CancellationToken ct = default
        )
        {
            var entity =
                await repository
                    .GetProblemsFeature(dto.Language)
                    .Where(x => x.Id == dto.Id)
                    .FirstOrDefaultAsync(ct)
                ?? throw new KeyNotFoundException();

            var functionName = entity.ProblemSignatures.First().FunctionName;
            var testList =
                testCodes
                ?? [.. entity.Functions.Select(x => new TestCode { Id = x.Id, Input = x.Input })];

            foreach (var code in testList)
            {
                var jsonObjcets = Newtonsoft.Json.JsonConvert.DeserializeObject<
                    Dictionary<string, object>
                >(code.Input);
                if (jsonObjcets == null)
                    continue;
                var testStr = string.Empty;
                bool isNeedComma = false;
                foreach (var json in jsonObjcets)
                {
                    string valueStr;
                    var token = json.Value as JToken ?? JToken.FromObject(json.Value);

                    valueStr = token.Type switch
                    {
                        JTokenType.String => $"\"{token.Value<string>()}\"",
                        JTokenType.Array => token.ToString(Newtonsoft.Json.Formatting.None),
                        JTokenType.Object => token.ToString(Newtonsoft.Json.Formatting.None),
                        _ => token.ToString(), // int, bool, float 直接輸出
                    };

                    testStr += isNeedComma ? "," + valueStr : valueStr;
                    isNeedComma = true;
                }
                code.Input = functionName + "(" + testStr + ")";
            }
            var testCode = testList.ToDictionary(x => x.Id, x => x.Input);

            var splicingCode = helper.SplicingTestAndCode(dto.Language, dto.Code, testCode);
            var resultDto = await RunAsync(dto.Language, splicingCode, ct);
            return resultDto;
        }

        /// <summary>
        /// 處理測試結果並且通過切割字串取出對應的測試結果
        /// </summary>
        /// <param name="results"></param>
        /// <param name="expectedResult"></param>
        /// <returns></returns>
        private static List<JudgeResultReponse> ConvertTestResult(
            string[] results,
            Dictionary<int, string> expectedResult
        )
        {
            List<JudgeResultReponse> testResultCase = [];
            string pattern = @"===(.+?)_(.+?)===(.*)";
            foreach (var result in results)
            {
                var match = Regex.Match(result, pattern);
                if (match.Success)
                {
                    int id = int.Parse(match.Groups[2].Value);
                    string testResultSymbol = match.Groups[1].Value;
                    string testResult = JsonSerializer.Serialize(match.Groups[3].Value);
                    testResultCase.Add(
                        new JudgeResultReponse
                        {
                            Id = id,
                            Output = JsonSerializer.Deserialize<string>(testResult) ?? string.Empty,
                            IsPassed = ComparisonResult(
                                expectedResult,
                                id,
                                testResult,
                                testResultSymbol
                            ),
                        }
                    );
                }
            }
            return testResultCase;
        }

        /// <summary>
        ///  把對應的輸入值轉成string
        /// </summary>
        /// <param name="cases"></param>
        /// <returns></returns>
        private static List<SubmissionResultDto>? GetJsonValueByResultCases(
            List<SubmissionResultDto>? cases
        )
        {
            if (cases == null)
                return null;
            foreach (var item in cases)
            {
                if (item.Input == null)
                    continue;
                var jsonObjcets = Newtonsoft.Json.JsonConvert.DeserializeObject<
                    Dictionary<string, object>
                >(item.Input);
                if (jsonObjcets == null)
                    continue;
                string inputStr = BuildTestCaseInputArgs(jsonObjcets);

                item.Input = inputStr;
            }

            return cases;
        }

        /// <summary>
        /// 取得對應ID和程式語言的題目Dto
        /// </summary>
        /// <param name="id"></param>
        /// <param name="submissionId"></param>
        /// <param name="judgeLanguage"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        private async Task<SubmissionResponse> GetTestResultDto(
            int id,
            int submissionId,
            JudgeLanguageEnum judgeLanguage,
            CancellationToken ct
        )
        {
            var testResponseEntity = await repository
                .GetTestResultAsQueryable(submissionId, judgeLanguage)
                .FirstOrDefaultAsync(x => x.Id == id, ct);
            return mapper.Map<SubmissionResponse>(testResponseEntity);
        }

        /// <summary>
        /// 判斷結果是否符合答案
        /// </summary>
        /// <param name="expectedResult"></param>
        /// <param name="id"></param>
        /// <param name="testValue"></param>
        /// <param name="testSymbol"></param>
        /// <returns></returns>
        private static bool ComparisonResult(
            Dictionary<int, string> expectedResult,
            int id,
            string testValue,
            string testSymbol
        )
        {
            if (
                !expectedResult.TryGetValue(id, out var expected)
                || testSymbol == TestResultSymbolEnum.ERROR.ToString()
            )
                return false;
            var jsonStrForExpected = JsonSerializer.Serialize(expected);
            if (jsonStrForExpected.Replace(" ", "") != testValue.Replace(" ", ""))
                return false;
            return true;
        }

        /// <summary>
        /// 轉化成對應的Dto
        /// </summary>
        /// <param name="dto"></param>
        /// <param name="status"></param>
        /// <param name="result"></param>
        /// <param name="userId"></param>
        /// <returns></returns>
        private static Submission CombinationSubmission(
            JudgeRequestDto dto,
            SubmissionStatus status,
            List<JudgeResultReponse> result,
            int totalCount,
            int userId = 2
        )
        {
            return new Submission
            {
                ProblemId = dto.Id,
                Language = dto.Language,
                Code = dto.Code,
                Status = status,
                PassedCount = result.Count(x => x.IsPassed),
                TotalCount = totalCount,
                UserId = userId, // 先寫hard code 之後放上 Auth
                SubmissionResults =
                [
                    .. result.Select(x => new SubmissionResult
                    {
                        FunctionId = x.Id,
                        ActualOutput = x.Output,
                        IsPassed = x.IsPassed,
                    }),
                ],
            };
        }
    }
}
