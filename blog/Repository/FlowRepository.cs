using blog.Dtos.Flow;
using blog.Entities;
using blog.Entities.Flows;
using Microsoft.EntityFrameworkCore;

namespace blog.Repository
{
    public class FlowRepository(BlogContext context)
    {
        public IQueryable<Flow> GetFlowNoIncludeAsQueryable()
        {
            return context.Flows.AsQueryable();
        }

        public IQueryable<Flow> GetFlowListAsQueryable(
            string? keyword,
            FlowListSort sort = FlowListSort.Updated
        )
        {
            var query = context
                .Flows.Include(x => x.FlowVersion)
                .Include(x => x.CreateUsers)
                .Include(x => x.UpdateUsers)
                .AsQueryable();
            keyword = keyword?.Trim();
            if (!string.IsNullOrEmpty(keyword))
            {
                query = query.Where(x =>
                    x.Name.Contains(keyword)
                    || (x.Description != null && x.Description.Contains(keyword))
                );
            }
            // 一定要有唯一的次要排序，否則同值的列在分頁之間會重複或漏掉
            return sort switch
            {
                FlowListSort.Created => query
                    .OrderByDescending(x => x.CreateDate)
                    .ThenByDescending(x => x.Id),
                FlowListSort.Name => query.OrderBy(x => x.Name).ThenBy(x => x.Id),
                _ => query.OrderByDescending(x => x.UpdateDate).ThenByDescending(x => x.Id),
            };
        }

        public IQueryable<FlowVersion> GetFlowDetailAsQueryable()
        {
            return context
                .FlowVersions.Include(x => x.FlowNodes)
                    .ThenInclude(x => x.FlowRules)
                .Include(x => x.FlowEdges)
                .Include(x => x.UpdateUsers)
                .Include(x => x.CreateUsers)
                .AsQueryable();
        }
    }
}
