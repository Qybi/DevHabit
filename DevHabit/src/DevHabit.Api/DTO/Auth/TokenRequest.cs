namespace DevHabit.Api.DTO.Auth;

public sealed record TokenRequest(string UserId, string Email, IEnumerable<string> Roles);
