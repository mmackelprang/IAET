using Prybar.Core.Abstractions;
using Prybar.Core.Utilities;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Secrets;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPrybarSecrets(
        this IServiceCollection services,
        string rootDirectory = StoredNames.ProjectsFolder)
    {
        services.AddSingleton<ISecretsStore>(new DotEnvSecretsStore(rootDirectory));
        services.AddSingleton<ISecretsRedactor, SecretsRedactor>();
        return services;
    }
}
