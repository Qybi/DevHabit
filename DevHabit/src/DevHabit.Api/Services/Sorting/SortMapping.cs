namespace DevHabit.Api.Services.Sorting;

// Reverse flag inverts the order of the sort for particular cases like:
// sort by Age (DTO prop) DESC it means that we have to sort by DoB (DB Entity prop) ASC, so we need to reverse the order of the sort for that property.
public sealed record SortMapping(string SortField, string PropertyName, bool Reverse = false);
