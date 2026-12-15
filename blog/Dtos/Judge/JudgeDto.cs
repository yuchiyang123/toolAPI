using System.Text.Json.Serialization;
using blog.Common.Enum;
using blog.Dtos.MQ;
using blog.Dtos.Page;

namespace blog.Dtos.Judge
{
    public class JudgeDto
    {
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public required JudgeLanguageEnum Language { get; set; }
        public required string Code { get; set; }
    }

    public class JudgeResult
    {
        public string? Stdout { get; set; }
        public string? Stderr { get; set; }
    }

    public class JudgeRequestDto : JudgeDto, IMQ
    {
        public int Id { get; set; }
        public required string ConnectId { get; set; }
    }

    public abstract class BaseProblem
    {
        public int Id { get; set; }
        public required string Name { get; set; }
        public required ProblemDifficultyEnums Difficulty { get; set; }
        public int PassCount { get; set; }
        public int TotalCount { get; set; }
        public double PassRate => TotalCount == 0 ? 0 : (double)PassCount / TotalCount;
        public List<string>? Tags { get; set; }
    }

    public class ProblemsListQuery : PageQueryDto { }

    public class ProblemsList : BaseProblem { }

    public class ProblemDetail : BaseProblem
    {
        public required string Description { get; set; }
        public DateTime UpdateDate { get; set; }
        public DateTime CreateDate { get; set; }
        public List<SubmissionDto> Submissions { get; set; } = [];
        public List<TestCases>? TestCases { get; set; }
        public List<TestCases>? OriginalTestCases { get; set; }
        public required List<LanguageInfo> LanguageInfo { get; set; }
        public required List<CombineStartCode> StartCodes { get; set; }
    }

    public class LanguageInfo
    {
        public JudgeLanguageEnum Languages { get; set; }
        public required string FunctionName { get; set; }
    }

    public class SubmissionDto
    {
        public int Id { get; set; }
        public required string Code { get; set; }
        public SubmissionStatus Status { get; set; }
        public DateTime? SubmittedAt { get; set; }
        public UserDto User { get; set; } = null!;
        public List<Result> Results { get; set; } = [];
    }

    public class Result
    {
        public int Id { get; set; }
        public required string Output { get; set; }
        public bool IsPassed { get; set; }
    }

    public class JudgeResultReponse : Result { }

    public class TestCases
    {
        public int Id { get; set; }
        public required string Input { get; set; }
        public required string Output { get; set; }
    }

    public class TestCode
    {
        public int Id { get; set; }
        public required string Input { get; set; }
    }

    public class ParameterTypeDto
    {
        public required string FunctionName { get; set; }
        public required JudgeLanguageEnum Language { get; set; }
        public List<ParameterTypesValue>? ParameterTypes { get; set; }
        public List<ReturnTypeValue>? ReturnTypes { get; set; }
    }

    public class ParameterTypesValue
    {
        public required string ParameterName { get; set; }
        public required string ParameterType { get; set; }
    }

    public class ReturnTypeValue
    {
        public required string ReturnName { get; set; }
        public required string ReturnType { get; set; }
    }

    public class CombineStartCode
    {
        public required JudgeLanguageEnum Language { get; set; }
        public required string StartCode { get; set; }
    }

    public class SubmissionResponse
    {
        public int Id { get; set; }
        public required JudgeLanguageEnum Language { get; set; }
        public required SubmissionStatus Status { get; set; }
        public int PassedCount { get; set; }
        public int TotalCount { get; set; }
        public string? ErrorMessage { get; set; }
        public List<SubmissionResultDto>? Results { get; set; }

        /// <summary>判題流程本身失敗（沙盒連不上、題目不存在等），不是使用者程式的錯。</summary>
        public static SubmissionResponse SystemError(
            JudgeRequestDto request,
            Exception exception
        ) =>
            new()
            {
                Id = request.Id,
                Language = request.Language,
                Status = SubmissionStatus.RE,
                ErrorMessage =
                    exception is KeyNotFoundException
                        ? "找不到這個題目，或題目不支援所選的語言"
                        : "判題系統暫時無法執行，請稍後再試（不是你的程式碼問題）",
                Results = [],
            };
    }

    public class SubmissionResultDto
    {
        public int Id { get; set; }
        public int FunctionId { get; set; }
        public string? Input { get; set; }
        public string? Expected { get; set; }
        public string? ActualOutput { get; set; }
        public bool IsPassed { get; set; }
    }

    public class TestCasesWithKey : TestCases { }

    public class JudgeTestRequestDto : JudgeRequestDto
    {
        public required List<TestCasesWithKey> TestCases { get; set; }
    }
}
