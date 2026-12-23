using Prybar.Core.Abstractions;
using Prybar.Core.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Prybar.Projects;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPrybarProjects(
        this IServiceCollection services,
        string rootDirectory = StoredNames.ProjectsFolder)
    {
        services.AddSingleton<IProjectStore>(sp => new ProjectStore(rootDirectory, sp.GetService<ILogger<ProjectStore>>()));
        services.AddSingleton<IRoundStore>(new RoundStore(rootDirectory));
        services.AddSingleton<IKnowledgeStore>(new KnowledgeStore(rootDirectory));
        return services;
    }
}
