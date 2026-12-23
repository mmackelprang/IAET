using Microsoft.Extensions.DependencyInjection;

namespace Prybar.ProtocolAnalysis;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPrybarProtocolAnalysis(this IServiceCollection services)
    {
        services.AddSingleton<IStreamAnalyzer, WebSocketAnalyzer>();
        services.AddSingleton<IStreamAnalyzer, SipAnalyzer>();
        services.AddSingleton<IStreamAnalyzer, WebRtcSessionReconstructor>();
        return services;
    }
}
