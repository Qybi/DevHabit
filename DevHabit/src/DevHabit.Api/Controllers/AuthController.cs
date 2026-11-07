using DevHabit.Api.Database;
using DevHabit.Api.DTO.Auth;
using DevHabit.Api.DTO.Users;
using DevHabit.Api.Entities;
using DevHabit.Api.Services;
using DevHabit.Api.Settings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace DevHabit.Api.Controllers;

[ApiController]
[Route("auth")]
[AllowAnonymous]
public sealed class AuthController(
    UserManager<IdentityUser> userManager,
    ApplicationDbContext applicationDbContext,
    ApplicationIdentityDbContext identityDbContext,
    TokenProvider tokenProvider,
    IOptions<JwtAuthOptions> jwtOptions) : ControllerBase
{
    private readonly JwtAuthOptions _jwtAuthOptions = jwtOptions.Value;

    [HttpPost("register")]
    public async Task<ActionResult<AccessTokensDto>> Register([FromBody] RegisterUserDto request)
    {
        // we "sync" the 2 database contexts on the same connection and transaction. This works because both contexts points to the same physical DB.
        // in case of a distributed transaction, we would need to use other mechanisms like a SAGA
        using IDbContextTransaction transaction = await identityDbContext.Database.BeginTransactionAsync();
        applicationDbContext.Database.SetDbConnection(identityDbContext.Database.GetDbConnection());
        await applicationDbContext.Database.UseTransactionAsync(transaction.GetDbTransaction());

        IdentityUser identityUser = new() { UserName = request.Email, Email = request.Email };
        IdentityResult createUserResult = await userManager.CreateAsync(identityUser, request.Password);

        if (!createUserResult.Succeeded)
        {
            var extensions = new Dictionary<string, object?>
            {
                { "errors", createUserResult.Errors.ToDictionary(e => e.Code, e => e.Description) }
            };

            return Problem(
                detail: "Unable to register user",
                statusCode: StatusCodes.Status400BadRequest,
                extensions: extensions
            );
        }

        IdentityResult addToRoleResult = await userManager.AddToRoleAsync(identityUser, Roles.Member);

        if (!addToRoleResult.Succeeded)
        {
            var extensions = new Dictionary<string, object?>
            {
                { "errors", addToRoleResult.Errors.ToDictionary(e => e.Code, e => e.Description) }
            };

            return Problem(
                detail: "Unable to register user",
                statusCode: StatusCodes.Status400BadRequest,
                extensions: extensions
            );
        }

        User user = request.ToEntity();
        user.IdentityId = identityUser.Id;

        applicationDbContext.Users.Add(user);

        await applicationDbContext.SaveChangesAsync();

        AccessTokensDto accessTokens = tokenProvider.Create(new TokenRequest(identityUser.Id, identityUser.Email, [Roles.Member]));
        RefreshToken refreshToken = new()
        {
            Id = Guid.CreateVersion7(),
            UserId = identityUser.Id,
            Token = accessTokens.RefreshToken,
            ExpiresAtUtc = DateTime.UtcNow.AddDays(_jwtAuthOptions.RefreshTokenExpirationDays)
        };

        identityDbContext.RefreshTokens.Add(refreshToken);

        await identityDbContext.SaveChangesAsync();

        await transaction.CommitAsync();

        return Ok(accessTokens);
    }

    [HttpPost("login")]
    public async Task<ActionResult<AccessTokensDto>> Login([FromBody] LoginUserDto request)
    {
        IdentityUser? identityUser = await userManager.FindByEmailAsync(request.Email);

        if (identityUser is null)
        {
            return Problem(
                detail: "Invalid email or password",
                statusCode: StatusCodes.Status401Unauthorized
            );
        }

        IList<string> roles = await userManager.GetRolesAsync(identityUser);

        bool isPasswordValid = await userManager.CheckPasswordAsync(identityUser, request.Password);

        if (!isPasswordValid)
        {
            return Problem(
                detail: "Invalid email or password",
                statusCode: StatusCodes.Status401Unauthorized

            );
        }

        AccessTokensDto accessTokens = tokenProvider.Create(new TokenRequest(identityUser.Id, identityUser.Email!, roles));
        RefreshToken refreshToken = new()
        {
            Id = Guid.CreateVersion7(),
            UserId = identityUser.Id,
            Token = accessTokens.RefreshToken,
            ExpiresAtUtc = DateTime.UtcNow.AddDays(_jwtAuthOptions.RefreshTokenExpirationDays)
        };

        identityDbContext.RefreshTokens.Add(refreshToken);
        
        // TODO: add some kind of max refresh token at a time, due to the login not having a purge of old refresh tokens
        // or find some logic to support multi authentication of the same users in multiple clients without disruptions, maybe some (userId, clientId) composite key to distinct the refresh tokens
 
        await identityDbContext.SaveChangesAsync();

        return Ok(accessTokens);
    }

    [HttpPost("refresh")]
    public async Task<ActionResult<AccessTokensDto>> Refresh([FromBody] RefreshTokenDto refreshTokenDto)
    {
        RefreshToken? refreshToken = await identityDbContext.RefreshTokens
            .Include(rt => rt.User)
            .FirstOrDefaultAsync(rt => rt.Token == refreshTokenDto.RefreshToken);

        if (refreshToken is null || refreshToken.ExpiresAtUtc < DateTime.UtcNow)
        {
            return Problem(
                detail: "Invalid or expired refresh token",
                statusCode: StatusCodes.Status401Unauthorized
            );
        }

        IList<string> roles = await userManager.GetRolesAsync(refreshToken.User);

        AccessTokensDto accessTokens = tokenProvider.Create(new TokenRequest(refreshToken.User.Id, refreshToken.User.Email!, roles));
        
        refreshToken.Token = accessTokens.RefreshToken;
        refreshToken.ExpiresAtUtc = DateTime.UtcNow.AddDays(_jwtAuthOptions.RefreshTokenExpirationDays);
        
        await identityDbContext.SaveChangesAsync();

        return Ok(accessTokens);
    }
}
