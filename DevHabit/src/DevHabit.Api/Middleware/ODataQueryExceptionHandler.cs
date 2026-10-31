using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Scrima.Core.Exceptions;

namespace DevHabit.Api.Middleware;

/// <summary>
/// Turns Scrima query errors into 400 instead of 500.
/// Malformed syntax is already a 400 (ODataParseException becomes a ModelState error),
/// but an unknown property in $filter/$orderby throws an ArgumentException from Scrima.Core
/// while binding, and an invalid query applied to the IQueryable throws QueryOptionsValidationException.
/// </summary>
public sealed class ODataQueryExceptionHandler(IProblemDetailsService problemDetailsService) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        bool isScrimaQueryError = exception is QueryOptionsValidationException ||
                                  exception is ArgumentException &&
                                  exception.Source?.StartsWith("Scrima", StringComparison.Ordinal) == true;

        if (!isScrimaQueryError)
        {
            return false;
        }

        httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;

        return await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = new ProblemDetails
            {
                Detail = "The provided query options aren't valid",
                Status = StatusCodes.Status400BadRequest
            }
        });
    }
}
