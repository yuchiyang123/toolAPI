using System.ComponentModel.DataAnnotations.Schema;

namespace blog.Entities.Blog
{
    /// <summary>文章的 AI 摘要，一篇文章最多一筆；文章刪除時跟著 cascade 刪除。</summary>
    [Table("PostsSummary")]
    public class PostsSummary
    {
        public int Id { get; set; }
        public int FK_PostsId { get; set; }
        public required string Summary { get; set; }

        /// <summary>產生摘要當下的文章內文 SHA-256；與目前內文不符代表摘要已過期。</summary>
        public required string ContentHash { get; set; }
        public DateTime CreateDate { get; set; }
        public DateTime UpdateDate { get; set; }
        public Posts Posts { get; set; } = null!;
    }
}
