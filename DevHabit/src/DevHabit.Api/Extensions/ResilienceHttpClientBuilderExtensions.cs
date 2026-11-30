using Microsoft.Extensions.Http.Resilience;

namespace DevHabit.Api.Extensions;

public static class ResilienceHttpClientBuilderExtensions
{
    // class created manually because if we chain the framework one in the dependency injection class, it will throw that the feature is still in experimental in .NET 10 10.0.14
    public static IHttpClientBuilder InternalRemoveAllResilienceHandlers(this IHttpClientBuilder builder)
    {
        builder.ConfigureAdditionalHttpMessageHandlers(static (handlers, _) =>
        {
            for (int i = handlers.Count - 1; i >= 0; i--)
            {
                if (handlers[i] is ResilienceHandler)
                {
                    handlers.RemoveAt(i);
                }
            }
        });

        return builder;
    }
}
