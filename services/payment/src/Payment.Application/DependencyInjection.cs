using BuildingBlocks.Application;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Common;
using Payment.Application.Payments.Commands;

namespace Payment.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddPaymentApplication(this IServiceCollection services)
    {
        services.AddSingleton<FreshScope>();
        services.AddSingleton<CancelledOrderSettlement>();
        services.AddSingleton<RefundOptions>();
        services.AddScoped<RefundExecution>();
        services.AddScoped<PaymentDtoFactory>();
        return services.AddCqrs(typeof(DependencyInjection).Assembly);
    }
}
