using OneBiz.Contracts;
using Wolverine.Attributes;

namespace OneBiz.Platform.Commerce;

/// <summary>Wolverine handlers for commerce domain events published by tenant Medusa stores.</summary>
[WolverineHandler]
public static class CommerceEventHandlers
{
    public static Task Handle(CommerceOrderPlaced message, ICommerceProjection projection, CancellationToken cancellationToken) =>
        projection.HandleAsync(message, cancellationToken);

    public static Task Handle(CommerceCustomerCreated message, ICommerceProjection projection, CancellationToken cancellationToken) =>
        projection.HandleAsync(message, cancellationToken);

    public static Task Handle(CommercePaymentCaptured message, ICommerceProjection projection, CancellationToken cancellationToken) =>
        projection.HandleAsync(message, cancellationToken);
}
