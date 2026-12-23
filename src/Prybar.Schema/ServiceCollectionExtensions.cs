using Prybar.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Schema;

/// <summary>
/// Extension methods for registering Prybar.Schema services with dependency injection.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the <see cref="JsonSchemaInferrer"/> as the <see cref="ISchemaInferrer"/> implementation.
    /// </summary>
    public static IServiceCollection AddPrybarSchema(this IServiceCollection services)
    {
        services.AddSingleton<ISchemaInferrer, JsonSchemaInferrer>();
        return services;
    }
}
