using Microsoft.Extensions.DependencyInjection;
using Prybar.Core.Utilities;

namespace Prybar.Agents;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPrybarAgents(
        this IServiceCollection services,
        string rootDirectory = StoredNames.ProjectsFolder)
    {
        services.AddSingleton<InvestigationLog>(sp => new InvestigationLog(rootDirectory));
        services.AddSingleton<HumanInteractionBroker>();
        return services;
    }
}
