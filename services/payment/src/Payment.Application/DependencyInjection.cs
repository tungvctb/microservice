using BuildingBlocks.Application;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Common;

namespace Payment.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddPaymentApplication(this IServiceCollection services)
    {
        services.AddSingleton<FreshScope>();
        services.AddSingleton<CancelledOrderSettlement>();
        return services.AddCqrs(typeof(DependencyInjection).Assembly);
    }
}
