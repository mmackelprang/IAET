using Prybar.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Capture;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPrybarCapture(this IServiceCollection services)
    {
        services.AddSingleton<ICaptureSessionFactory, PlaywrightCaptureSessionFactory>();
        // Protocol listeners are constructed per-session in CaptureCommand
        // because their StreamCaptureOptions come from CLI arguments, not DI
        return services;
    }
}
