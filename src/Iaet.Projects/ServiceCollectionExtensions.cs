using Iaet.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Iaet.Projects;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddIaetProjects(
        this IServiceCollection services,
        string rootDirectory = ".iaet-projects")
    {
        services.AddSingleton<IProjectStore>(sp => new ProjectStore(rootDirectory, sp.GetService<ILogger<ProjectStore>>()));
        services.AddSingleton<IRoundStore>(new RoundStore(rootDirectory));
        services.AddSingleton<IKnowledgeStore>(new KnowledgeStore(rootDirectory));
        return services;
    }
}
