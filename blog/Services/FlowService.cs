using System.Text.Json;
using AutoMapper;
using AutoMapper.QueryableExtensions;
using blog.Common.Enum;
using blog.Common.Helper;
using blog.Dtos;
using blog.Dtos.Flow;
using blog.Dtos.Page;
using blog.Entities;
using blog.Entities.Flows;
using blog.Repository;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;

namespace blog.Services
{
    public class FlowService(
        IMapper mapper,
        IDistributedCache cache,
        BlogContext context,
        FlowRepository repository,
        JwtInfoHelper jwtInfoHelper
    )
    {
        public async Task<PageResponseDto<FlowList>> GetFlowListAsync(
            FlowListQueryDto queryDto,
            CancellationToken ct = default
        )
        {
            var filterSHA = PageHelper.ComputeFilterHash(queryDto);

            return await repository
                .GetFlowListAsQueryable(queryDto.FlowName, queryDto.Sort)
                .ProjectTo<FlowList>(mapper.ConfigurationProvider)
                .ToPageResponseDtoWithCache(
                    queryDto.PageIndex,
                    queryDto.PageSize,
                    PageEnums.FlowList,
                    filterSHA,
                    cache,
                    ct: ct
                );
        }

        public async Task<FlowDetailResponseDto> GetFlowDetailAsync(int id)
        {
            var flowData =
                await repository
                    .GetFlowDetailAsQueryable()
                    .Where(x => x.Id == id)
                    .FirstOrDefaultAsync()
                ?? throw new KeyNotFoundException();
            return mapper.Map<FlowDetailResponseDto>(flowData);
        }

        public async Task AddFlowAsync(CreateFlowDto createFlow, CancellationToken ct = default)
        {
            var userId = await jwtInfoHelper.GetUserIdForJwt();
            var entity = mapper.Map<Flow>(createFlow);
            entity.UpdateUser = userId;
            entity.CreateUser = userId;
            entity.UpdateDate = entity.CreateDate = DateTime.UtcNow;
            context.Flows.Add(entity);
            await context.SaveChangesAsync(ct);
        }

        public async Task UpdateFlowAsync(int id, CreateFlowDto dto, CancellationToken ct = default)
        {
            var entity =
                await context.Flows.FirstOrDefaultAsync(x => x.Id == id, ct)
                ?? throw new KeyNotFoundException("找不到對應的流程主檔");
            entity.Name = dto.FlowName.Trim();
            entity.Description = dto.Description?.Trim();
            entity.UpdateDate = DateTime.UtcNow;
            entity.UpdateUser = await jwtInfoHelper.GetUserIdForJwt();
            await context.SaveChangesAsync(ct);
        }

        /// <summary>
        /// 把指定版本設為啟用，同一個流程的其他版本一律停用。
        /// </summary>
        /// <returns>該流程所有版本的 Id，供呼叫端清快取</returns>
        public async Task<List<int>> ActivateFlowVersionAsync(
            int versionId,
            CancellationToken ct = default
        )
        {
            var flow =
                await context
                    .Flows.Include(x => x.FlowVersion)
                    .FirstOrDefaultAsync(x => x.FlowVersion.Any(v => v.Id == versionId), ct)
                ?? throw new KeyNotFoundException("找不到對應的流程版本");

            foreach (var version in flow.FlowVersion)
                version.IsActive = version.Id == versionId;
            flow.UpdateDate = DateTime.UtcNow;
            flow.UpdateUser = await jwtInfoHelper.GetUserIdForJwt();
            await context.SaveChangesAsync(ct);

            return [.. flow.FlowVersion.Select(x => x.Id)];
        }

        public async Task AddFlowDetailAsync(
            FlowDetailsRequestDto responseDto,
            CancellationToken ct = default
        )
        {
            var currentTime = DateTime.UtcNow;
            var entity =
                await context
                    .Flows.Include(x => x.FlowVersion)
                    .FirstOrDefaultAsync(x => x.Id == responseDto.FlowId, ct)
                ?? throw new KeyNotFoundException("找不到對應的流程主檔");
            // 節點 ID 是主鍵。前端編輯既有版本時會把原本的 ID 原樣送回，
            // 直接沿用會和舊版本的節點撞主鍵，所以每次存檔都換成新的 ID，連線再照對應表改寫。
            if (responseDto.Nodes.GroupBy(x => x.Id).Any(g => g.Count() > 1))
                throw new ArgumentException("節點 ID 重複");
            var nodeIds = responseDto.Nodes.ToDictionary(x => x.Id, _ => Guid.NewGuid());
            if (
                responseDto.Edges.Any(x =>
                    !nodeIds.ContainsKey(x.SourceNodeId) || !nodeIds.ContainsKey(x.TargetNodeId)
                )
            )
                throw new ArgumentException("連線指向不存在的節點");

            var userId = await jwtInfoHelper.GetUserIdForJwt();
            using var transaction = await context.Database.BeginTransactionAsync(ct);
            try
            {
                await context
                    .FlowVersions.Where(x => x.FlowId == responseDto.FlowId && x.IsActive)
                    .ExecuteUpdateAsync(y => y.SetProperty(x => x.IsActive, false), ct);

                var flowVersion = new FlowVersion
                {
                    FlowId = responseDto.FlowId,
                    Version = responseDto.FlowVersion,
                    IsActive = true,
                    UpdateDate = currentTime,
                    CreateDate = currentTime,
                    UpdateUser = userId,
                    CreateUser = userId,
                    FlowNodes =
                    [
                        .. responseDto.Nodes.Select(x => new FlowNode
                        {
                            Id = nodeIds[x.Id],
                            StageName = x.StageName,
                            Type = x.Type,
                            PositionX = ToStoredPosition(x.PositionX),
                            PositionY = ToStoredPosition(x.PositionY),
                            UpdateDate = currentTime,
                            CreateDate = currentTime,
                            UpdateUser = userId,
                            CreateUser = userId,
                            FlowRules =
                            [
                                .. x.Rules.Select(rule => new FlowRule
                                {
                                    ConditionJson = JsonSerializer.Serialize(rule.Condition),
                                    ActionJson = JsonSerializer.Serialize(rule.Action),
                                    Sort = rule.Sort,
                                }),
                            ],
                        }),
                    ],
                };
                context.FlowVersions.Add(flowVersion);
                entity.UpdateDate = currentTime;
                entity.UpdateUser = userId;
                await context.SaveChangesAsync(ct);

                var flowEdges = responseDto.Edges.Select(x => new FlowEdge
                {
                    FlowVersionId = flowVersion.Id,
                    SourceNodeId = nodeIds[x.SourceNodeId],
                    TargetNodeId = nodeIds[x.TargetNodeId],
                    DataJson = JsonSerializer.Serialize(x.Condition),
                    UpdateDate = currentTime,
                    CreateDate = currentTime,
                    UpdateUser = userId,
                    CreateUser = userId,
                });

                context.FlowEdges.AddRange(flowEdges);
                await context.SaveChangesAsync(ct);

                await transaction.CommitAsync(ct);
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        }

        // 畫布縮放後拖曳出來的座標會帶小數，資料表存整數。
        private static int ToStoredPosition(double value) =>
            (int)Math.Round(Math.Clamp(value, -1_000_000d, 1_000_000d));

        public async Task DeleteFlow(int id, CancellationToken ct = default)
        {
            await context.Flows.Where(x => x.Id == id).ExecuteDeleteAsync(ct);
        }

        public async Task DeleteFlowVerions(int versionId, CancellationToken ct = default)
        {
            await context.FlowVersions.Where(x => x.Id == versionId).ExecuteDeleteAsync(ct);
        }

        public async Task<List<DropDownListDto>> GetMainFlowDropDownInfoAsync()
        {
            var entity = await context.Flows.ToListAsync();
            return mapper.Map<List<DropDownListDto>>(entity);
        }
    }
}
