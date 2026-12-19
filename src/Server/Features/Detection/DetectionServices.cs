using Server.Contracts;

namespace Server.Features.Detection;

public static class DetectionServices
{
    public static IServiceCollection AddLabelDetection(this IServiceCollection services) =>
        services.AddSingleton<ILabelDetector, LabelDetector>();
}
