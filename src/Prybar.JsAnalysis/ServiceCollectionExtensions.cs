using Microsoft.Extensions.DependencyInjection;

namespace Prybar.JsAnalysis;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPrybarJsAnalysis(this IServiceCollection services)
    {
        return services;
    }
}
