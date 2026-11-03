using System.Dynamic;
using System.Net.Mime;
using DevHabit.Api.Database;
using DevHabit.Api.DTO.Common;
using DevHabit.Api.DTOs.Common;
using DevHabit.Api.DTOs.Habits;
using DevHabit.Api.DTOs.Tags;
using DevHabit.Api.Entities;
using DevHabit.Api.Services;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
using Scrima.Core.Query;
using Scrima.EntityFrameworkCore;
using Scrima.OData.AspNetCore;

namespace DevHabit.Api.Controllers;

[ApiController]
[Route("tags")]
[Authorize]
[Produces(
    MediaTypeNames.Application.Json,
    CustomMediaTypeNames.Application.JsonV1,
    CustomMediaTypeNames.Application.HateoasJson,
    CustomMediaTypeNames.Application.HateoasJsonV1)]
public sealed class TagsController(ApplicationDbContext dbContext, LinkService linkService) : ControllerBase
{
    // OData options carried over to the collection's page links ($skip/$top are recomputed)
    private static readonly string[] PassThroughQueryOptions = ["$filter", "$orderby", "$search", "$select"];

    /// <summary>
    /// OData-style querying via Scrima.
    /// e.g. GET /tags?$filter=contains(name,'dev')&amp;$orderby=createdAtUtc desc&amp;$top=5&amp;$skip=5&amp;$search=net
    /// Filtering: client-built $filter expression (OData operators/functions) translated to a LINQ Where on the TagDto projection;
    ///     $search matches name/description (case-insensitive ILIKE).
    /// Sorting: $orderby on TagDto properties (nested with '/', asc/desc lowercase), validated by Scrima while binding,
    /// so no sort mapping is needed; defaults to name when $orderby is missing.
    /// Pagination: $skip/$top (default top 10, max 100, see AddODataQuery); the count is always computed.
    /// Data shaping: $select=id,name (OData-style name). Add behaviour to Scrima with $select, handled by the same DataShapingService used by the HabitsController.
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<ODataPaginationResult<ExpandoObject>>> GetTags(
        [FromQuery] ODataQuery<TagDto> query,
        [FromQuery(Name = "$select")] string? select,
        DataShapingService dataShapingService,
        [FromHeader] AcceptHeaderDto acceptHeader,
        CancellationToken cancellationToken)
    {
        // Scrima parses any long: negative values would reach Postgres as OFFSET/LIMIT
        if (query.Skip < 0 || query.Top < 1)
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                detail: "The provided pagination isn't valid: $skip must be >= 0 and $top must be >= 1");
        }

        // Scrima ignores unknown query options, so an invalid $select must be rejected here
        if (!dataShapingService.Validate<TagDto>(select))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                detail: $"The provided $select fields aren't valid: '{select}'");
        }

        IQueryable<TagDto> tagsQuery = dbContext
            .Tags
            .Select(TagQueries.ProjectToDto());

        if (query.OrderBy is null)
        {
            tagsQuery = tagsQuery.OrderBy(t => t.Name);
        }

        QueryResult<TagDto> result = await tagsQuery.ToQueryResultAsync(
            query,
            // $search: Scrima binds the search text as the second lambda argument
            (t, search) => EF.Functions.ILike(t.Name, "%" + search + "%") ||
                           t.Description != null && EF.Functions.ILike(t.Description, "%" + search + "%"),
            cancellationToken);

        var tags = result.Results.ToList();
        bool includeLinks = acceptHeader.IncludeLinks;

        var paginationResult = new ODataPaginationResult<ExpandoObject>
        {
            // links built from the full DTO: $select may have removed the id from the shaped item
            Items = dataShapingService.ShapeCollectionData(
                tags,
                select,
                includeLinks ? t => CreateLinksForTag(t.Id, select) : null),
            Skip = query.Skip ?? 0,
            // effective values after DefaultTop/MaxTop; no limit configured => everything is returned
            Top = query.Top ?? tags.Count,
            TotalCount = result.Count ?? tags.Count
        };

        if (includeLinks)
        {
            paginationResult.Links = CreateLinksForTags(
                paginationResult.Skip,
                paginationResult.Top,
                paginationResult.HasNextPage,
                paginationResult.HasPreviousPage);
        }

        return Ok(paginationResult);
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<ExpandoObject>> GetTag(string id, [FromQuery(Name = "$select")] string? select, DataShapingService dataShapingService, [FromHeader] AcceptHeaderDto acceptHeader)
    {
        if (!dataShapingService.Validate<TagDto>(select))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                detail: $"The provided $select fields aren't valid: '{select}'");
        }

        TagDto? tag = await dbContext
            .Tags
            .Where(h => h.Id == id)
            .Select(TagQueries.ProjectToDto())
            .FirstOrDefaultAsync();

        if (tag is null)
        {
            return NotFound();
        }

        ExpandoObject shapedTag = dataShapingService.ShapeData(tag, select);

        if (acceptHeader.IncludeLinks)
        {
            shapedTag.TryAdd("links", CreateLinksForTag(id, select));
        }

        return Ok(shapedTag);
    }

    [HttpPost]
    public async Task<ActionResult<TagDto>> CreateTag(
        CreateTagDto createTagDto,
        IValidator<CreateTagDto> validator,
        ProblemDetailsFactory problemDetailsFactory)
    {
        ValidationResult validationResult = await validator.ValidateAsync(createTagDto);

        if (!validationResult.IsValid)
        {
            ProblemDetails problem = problemDetailsFactory.CreateProblemDetails(
                HttpContext,
                StatusCodes.Status400BadRequest);
            problem.Extensions.Add("errors", validationResult.ToDictionary());

            return BadRequest(problem);
        }

        Tag tag = createTagDto.ToEntity();

        if (await dbContext.Tags.AnyAsync(t => t.Name == tag.Name))
        {
            return Problem(
                detail: $"The tag '{tag.Name}' already exists",
                statusCode: StatusCodes.Status409Conflict);
        }

        dbContext.Tags.Add(tag);

        await dbContext.SaveChangesAsync();

        TagDto tagDto = tag.ToDto();

        return CreatedAtAction(nameof(GetTag), new { id = tagDto.Id }, tagDto);
    }

    [HttpPut("{id}")]
    public async Task<ActionResult> UpdateTag(string id, UpdateTagDto updateTagDto)
    {
        Tag? tag = await dbContext.Tags.FirstOrDefaultAsync(h => h.Id == id);

        if (tag is null)
        {
            return NotFound();
        }

        tag.UpdateFromDto(updateTagDto);

        await dbContext.SaveChangesAsync();

        return NoContent();
    }

    [HttpDelete("{id}")]
    public async Task<ActionResult> DeleteTag(string id)
    {
        Tag? tag = await dbContext.Tags.FirstOrDefaultAsync(h => h.Id == id);

        if (tag is null)
        {
            return NotFound();
        }

        dbContext.Tags.Remove(tag);

        await dbContext.SaveChangesAsync();

        return NoContent();
    }

    private List<LinkDto> CreateLinksForTags(long skip, long top, bool hasNextPage, bool hasPreviousPage)
    {
        List<LinkDto> links =
        [
            CreatePageLink("self", skip, top),
            linkService.Create(nameof(CreateTag), "create", HttpMethods.Post)
        ];

        if (hasNextPage)
        {
            links.Add(CreatePageLink("next-page", skip + top, top));
        }

        if (hasPreviousPage)
        {
            links.Add(CreatePageLink("previous-page", Math.Max(0, skip - top), top));
        }

        return links;
    }

    // OData options aren't bound to a DTO and '$' names can't be anonymous object members:
    // copy the client's options from the query string and override only $skip/$top
    private LinkDto CreatePageLink(string rel, long skip, long top)
    {
        var values = new RouteValueDictionary
        {
            ["$skip"] = skip,
            ["$top"] = top
        };

        foreach (string option in PassThroughQueryOptions)
        {
            if (Request.Query.TryGetValue(option, out StringValues value))
            {
                values[option] = value.ToString();
            }
        }

        return linkService.Create(nameof(GetTags), rel, HttpMethods.Get, values);
    }

    private List<LinkDto> CreateLinksForTag(string id, string? select)
    {
        List<LinkDto> links =
        [
            linkService.Create(nameof(GetTag), "self", HttpMethods.Get, new RouteValueDictionary
            {
                ["id"] = id,
                ["$select"] = select
            }),
            linkService.Create(nameof(UpdateTag), "update", HttpMethods.Put, new { id }),
            linkService.Create(nameof(DeleteTag), "delete", HttpMethods.Delete, new { id })
        ];

        return links;
    }
}
