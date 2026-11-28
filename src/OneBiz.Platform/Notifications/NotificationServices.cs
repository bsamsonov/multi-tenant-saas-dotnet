using Microsoft.Extensions.Options;

namespace OneBiz.Platform.Notifications;

internal static class NotificationServices
{
    public static IServiceCollection AddOrderNotifications(this IServiceCollection services)
    {
        services.AddSingleton<IValidateOptions<NotificationOptions>, NotificationOptionsValidator>();
        services.AddOptions<NotificationOptions>()
            .BindConfiguration(NotificationOptions.Section)
            .ValidateOnStart();
        services.AddSingleton<IOwnerMailer, MailKitOwnerMailer>();
        services.AddScoped<IOrderPlacedNotificationService, OrderPlacedNotificationService>();
        return services;
    }
}
