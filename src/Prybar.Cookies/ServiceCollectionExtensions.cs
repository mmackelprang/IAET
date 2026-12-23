using Prybar.Core.Abstractions;
using Prybar.Core.Utilities;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cookies;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPrybarCookies(
        this IServiceCollection services,
        string rootDirectory = StoredNames.ProjectsFolder)
    {
        services.AddSingleton<ICookieStore>(new FileCookieStore(rootDirectory));
        return services;
    }
}
