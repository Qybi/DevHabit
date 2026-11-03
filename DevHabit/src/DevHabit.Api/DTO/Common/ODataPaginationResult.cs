using DevHabit.Api.DTO.Common;

namespace DevHabit.Api.DTOs.Common;

/// <summary>
/// Offset-based pagination envelope for Scrima/OData queries ($skip/$top),
/// counterpart of <see cref="PaginationResult{T}"/> (page/pageSize) used with Dynamic LINQ.
/// </summary>
public sealed record ODataPaginationResult<T> : ICollectionResponse<T>, ILinksResponse
{
    public List<T> Items { get; init; }
    public long Skip { get; init; }
    public long Top { get; init; }
    public long TotalCount { get; init; }
    public List<LinkDto> Links { get; set; }

    public bool HasPreviousPage => Skip > 0;
    public bool HasNextPage => Skip + Top < TotalCount;
}
