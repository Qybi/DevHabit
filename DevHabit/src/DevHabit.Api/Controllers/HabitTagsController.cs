using DevHabit.Api.Database;
using DevHabit.Api.DTOs.HabitTags;
using DevHabit.Api.Entities;
using DevHabit.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace DevHabit.Api.Controllers;

[EnableRateLimiting("default")]
[ApiController]
[Route("habits/{habitId}/tags")]
[Authorize(Roles = $"{Roles.Member}")]
public sealed class HabitTagsController(
    ApplicationDbContext dbContext,
    UserContext userContext) : ControllerBase
{
    public static readonly string Name = nameof(HabitTagsController).Replace("Controller", string.Empty);

    [HttpPut]
    public async Task<ActionResult> UpsertHabitTags(
        string habitId,
        UpsertHabitTagsDto upsertHabitTagsDto,
        CancellationToken cancellationToken)
    {
        string? userId = await userContext.GetUserIdAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Unauthorized();
        }

        Habit? habit = await dbContext.Habits
            .Include(h => h.HabitTags)
            .FirstOrDefaultAsync(h => h.Id == habitId && h.UserId == userId, cancellationToken);

        if (habit is null)
        {
            return NotFound();
        }

        // dedupe once: duplicates would break the count check below
        string[] requestedTagIds = upsertHabitTagsDto.TagIds.Distinct().ToArray();

        var currentTagIds = habit.HabitTags.Select(ht => ht.TagId).ToHashSet();
        if (currentTagIds.SetEquals(requestedTagIds))
        {
            return NoContent();
        }

        // only the user's own tags can be attached to the habit
        int existingTagCount = await dbContext
            .Tags
            .CountAsync(t => t.UserId == userId && requestedTagIds.Contains(t.Id), cancellationToken);

        if (existingTagCount != requestedTagIds.Length)
        {
            return Problem(
                detail: "One or more tag IDs is invalid",
                statusCode: StatusCodes.Status400BadRequest);
        }

        habit.HabitTags.RemoveAll(ht => !requestedTagIds.Contains(ht.TagId));

        string[] tagIdsToAdd = requestedTagIds.Except(currentTagIds).ToArray();
        habit.HabitTags.AddRange(tagIdsToAdd.Select(tagId => new HabitTag
        {
            HabitId = habitId,
            TagId = tagId,
            CreatedAtUtc = DateTime.UtcNow
        }));

        await dbContext.SaveChangesAsync(cancellationToken);

        return NoContent();
    }

    [HttpDelete("{tagId}")]
    public async Task<ActionResult> DeleteHabitTag(string habitId, string tagId, CancellationToken cancellationToken)
    {
        string? userId = await userContext.GetUserIdAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Unauthorized();
        }

        // HabitTag has no Habit navigation: go through the user's habit
        HabitTag? habitTag = await dbContext.Habits
            .Where(h => h.Id == habitId && h.UserId == userId)
            .SelectMany(h => h.HabitTags)
            .SingleOrDefaultAsync(ht => ht.TagId == tagId, cancellationToken);

        if (habitTag is null)
        {
            return NotFound();
        }

        dbContext.HabitTags.Remove(habitTag);

        await dbContext.SaveChangesAsync(cancellationToken);

        return NoContent();
    }
}
