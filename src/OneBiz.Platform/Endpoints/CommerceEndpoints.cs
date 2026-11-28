using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using OneBiz.Platform.Auth;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Endpoints;

/// <summary>Tenant-scoped read endpoints over projected Medusa orders and customers.</summary>
internal static class CommerceEndpoints
{
    private const int PageSize = 50;

    public static IEndpointRouteBuilder MapCommerceEndpoints(this IEndpointRouteBuilder routes)
    {
        // Customer emails are personal data; restrict read models to tenant administrators.
        var commerce = routes.MapGroup("/commerce").RequireAuthorization(RealmRoles.TenantAdmin);
        commerce.MapGet("/orders", GetOrdersAsync).WithName("GetCommerceOrders");
        commerce.MapGet("/customers", GetCustomersAsync).WithName("GetCommerceCustomers");
        return routes;
    }

    private static async Task<Ok<CommerceOrdersResponse>> GetOrdersAsync(
        PlatformDbContext db, CancellationToken cancellationToken)
    {
        var orders = await db.CommerceOrders
            .AsNoTracking()
            .OrderByDescending(o => o.PlacedAt)
            .ThenByDescending(o => o.OrderId)
            .Take(PageSize)
            .Select(o => new CommerceOrderItem(
                o.OrderId,
                o.DisplayId,
                o.Email,
                o.CurrencyCode,
                o.Total,
                o.PaymentStatus,
                o.CapturedAmount,
                o.PlacedAt,
                o.CapturedAt))
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new CommerceOrdersResponse(orders));
    }

    private static async Task<Ok<CommerceCustomersResponse>> GetCustomersAsync(
        PlatformDbContext db, CancellationToken cancellationToken)
    {
        var customers = await db.CommerceCustomers
            .AsNoTracking()
            .OrderByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.CustomerId)
            .Take(PageSize)
            .Select(c => new CommerceCustomerItem(
                c.CustomerId,
                c.Email,
                c.HasAccount,
                c.CreatedAt))
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new CommerceCustomersResponse(customers));
    }
}

internal sealed record CommerceOrdersResponse(IReadOnlyList<CommerceOrderItem> Orders);

internal sealed record CommerceOrderItem(
    string OrderId,
    int DisplayId,
    string? Email,
    string CurrencyCode,
    decimal Total,
    CommercePaymentStatus PaymentStatus,
    decimal? CapturedAmount,
    DateTimeOffset PlacedAt,
    DateTimeOffset? CapturedAt);

internal sealed record CommerceCustomersResponse(IReadOnlyList<CommerceCustomerItem> Customers);

internal sealed record CommerceCustomerItem(
    string CustomerId,
    string? Email,
    bool HasAccount,
    DateTimeOffset CreatedAt);
