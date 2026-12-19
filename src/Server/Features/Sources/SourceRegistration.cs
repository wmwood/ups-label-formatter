using Server.Contracts;

namespace Server.Features.Sources;

public static class SourceRegistration
{
    public static IServiceCollection AddSourceDecoding(this IServiceCollection services) =>
        services.AddSingleton<ISourceReader, SourceReader>();
}
