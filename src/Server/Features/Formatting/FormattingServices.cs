using Microsoft.Extensions.DependencyInjection.Extensions;
using Server.Contracts;

namespace Server.Features.Formatting;

public static class FormattingServices
{
    public static IServiceCollection AddLabelFormatting(this IServiceCollection services)
    {
        services.TryAddSingleton<ILabelFormatter, LabelFormatter>();
        return services;
    }
}
