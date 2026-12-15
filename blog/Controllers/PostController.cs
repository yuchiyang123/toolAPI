using System.Security.Claims;
using blog.Dtos;
using blog.Dtos.Page;
using blog.Services;
using blog.Services.Redis;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace blog.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class PostController(
        PostService service,
        BlogCacheService cacheService,
        PostSummaryService summaryService
    ) : ControllerBase
    {
        [HttpGet()]
        public async Task<PageResponseDto<PostDto>> GetPostAsync([FromQuery] PostRequestDto dto)
        {
            return await service.GetPostAsync(dto);
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<PostDetailDto>> GetPostDetailAsync(int id)
        {
            var dto = await cacheService.GetPostDetailAsync(id);
            return dto is null ? NotFound() : Ok(dto);
        }

        [HttpPost()]
        [Authorize]
        public async Task<ActionResult> CreatePostAsync([FromBody] CreatePostDto dto)
        {
            await service.CreatePostAsync(dto);
            await cacheService.InvalidatePostListAsync();
            return Ok();
        }

        [HttpPut()]
        [Authorize]
        public async Task<ActionResult> UpdatePostAsync([FromBody] UpdatePostDto dto)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!await service.ValidUpdatePostUser(dto.Id, userId))
                return Forbid();
            await service.UpdatePostAsync(dto);
            await cacheService.InvalidatePostAsync(dto.Id);
            await summaryService.OnPostUpdatedAsync(dto.Id);
            await cacheService.InvalidatePostListAsync();
            return Ok();
        }

        [HttpDelete("{id}")]
        [Authorize]
        public async Task<ActionResult> DeletePostAsync(int id)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!await service.ValidUpdatePostUser(id, userId))
                return Forbid();

            await service.DeletePostAsync(id);
            await cacheService.InvalidatePostAsync(id);
            await cacheService.RemoveViewAsync(id);
            await summaryService.OnPostDeletedAsync(id);
            await cacheService.InvalidatePostListAsync();
            return Ok();
        }

        [HttpPatch("view/{id}")]
        public async Task<ActionResult> UpdatePostsViewAsync(int id)
        {
            await cacheService.IncrementViewAsync(id);
            return Ok();
        }

        /// <summary>
        /// 200 = 摘要內容；202 = 背景產生中，稍後再查；204 = 沒有摘要（generate=false 或文章沒有文字）；
        /// 503 = 剛產生失敗，冷卻後可再試；404 = 文章不存在。
        /// </summary>
        [HttpGet("{id}/summary")]
        public async Task<ActionResult<string>> GetAiSummaryAsync(
            int id,
            [FromQuery] bool generate = true,
            CancellationToken ct = default
        )
        {
            var result = await summaryService.GetAsync(id, generate, ct);
            return result.Status switch
            {
                PostSummaryStatus.Ready => Ok(result.Summary),
                PostSummaryStatus.Pending => StatusCode(StatusCodes.Status202Accepted),
                PostSummaryStatus.None => NoContent(),
                PostSummaryStatus.Failed => StatusCode(StatusCodes.Status503ServiceUnavailable),
                _ => NotFound(),
            };
        }

        /// <summary>刪除摘要（DB + Redis）並在背景重新產生，限文章作者。</summary>
        [HttpDelete("{id}/summary")]
        [Authorize]
        public async Task<ActionResult> ResetAiSummaryAsync(int id, CancellationToken ct)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!await service.ValidUpdatePostUser(id, userId))
                return Forbid();
            await summaryService.ResetAsync(id, ct);
            return StatusCode(StatusCodes.Status202Accepted);
        }

        [HttpGet("tags")]
        public async Task<ActionResult<List<string>>> GetTags()
        {
            return Ok(await service.GetTags());
        }
    }
}
