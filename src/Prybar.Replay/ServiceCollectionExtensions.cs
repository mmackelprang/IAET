using Prybar.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;

namespace Prybar.Replay;

/// <summary>
/// Extension methods for registering Prybar replay services with the DI container.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="HttpReplayEngine"/> as the <see cref="IReplayEngine"/> implementation,
    /// wired up with the standard resilience handler (retries for safe methods only) and the supplied <paramref name="configure"/> options.
    /// </summary>
    /// <param name="services">The service collection to register into.</param>
    /// <param name="configure">Optional delegate to override <see cref="ReplayOptions"/> defaults.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
    public static IServiceCollection AddPrybarReplay(
        this IServiceCollection services,
        Action<ReplayOptions>? configure = null)
    {
        var options = new ReplayOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);

        services.AddSingleton<ReplayRateLimiter>();

        services.AddHttpClient<IReplayEngine, HttpReplayEngine>(CreateEngine)
                .AddStandardResilienceHandler()
                .Configure((resilience, sp) =>
                {
                    // Sending a POST twice can repeat its effect, so retry only safe methods
                    resilience.Retry.DisableForUnsafeHttpMethods();

                    // A retry is one more request to the target: it needs a permit like any other
                    var limiter     = sp.GetRequiredService<ReplayRateLimiter>();
                    var shouldRetry = resilience.Retry.ShouldHandle;
                    resilience.Retry.ShouldHandle = async args =>
                        await shouldRetry(args).ConfigureAwait(false)
                        && args.AttemptNumber < resilience.Retry.MaxRetryAttempts
                        && limiter.TryAcquire();
                });

        return services;
    }

    private static HttpReplayEngine CreateEngine(HttpClient httpClient, IServiceProvider sp)
        => new(
            httpClient,
            sp.GetRequiredService<ReplayOptions>(),
            sp.GetService<IReplayAuthProvider>(),
            sp.GetService<ILogger<HttpReplayEngine>>(),
            sp.GetRequiredService<ReplayRateLimiter>());
}
