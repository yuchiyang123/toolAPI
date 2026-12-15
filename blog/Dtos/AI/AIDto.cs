using System.Text.Json.Serialization;

namespace blog.Dtos.AI
{
    public class AIDto
    {
        public required string Model { get; set; }
        public required string Prompt { get; set; }
        public bool Stream { get; set; } = false;

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Think { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public OllamaOptions? Options { get; set; }
    }

    public class OllamaOptions
    {
        [JsonPropertyName("num_ctx")]
        public int NumCtx { get; set; }

        [JsonPropertyName("num_predict")]
        public int NumPredict { get; set; }
    }

    public class OllamaResponse
    {
        [JsonPropertyName("response")]
        public string? Response { get; set; }

        [JsonPropertyName("done_reason")]
        public string? DoneReason { get; set; }
    }

    public class AiDtoRequest
    {
        public string? Modeal { get; set; }
        public required string Prompt { get; set; }
        public bool? Think { get; set; }
        public OllamaOptions? Options { get; set; }
    }
}
