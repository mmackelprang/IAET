using Prybar.Core.Abstractions;
using Prybar.Native.DotNet;
using Prybar.Native.Ghidra;
using Prybar.Native.Zword;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Native;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPrybarNative(this IServiceCollection services)
    {
        services.AddSingleton<IToolProvider>(_ => new ZwordToolProvider());
        services.AddSingleton<IToolProvider, GhidraToolProvider>();
        services.AddSingleton<IToolProvider>(_ => new IlspyToolProvider());
        return services;
    }
}
