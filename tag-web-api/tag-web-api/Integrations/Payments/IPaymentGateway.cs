// <copyright file="IPaymentGateway.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Integrations.Payments
{
    /// <summary>What the payment provider says about a payment. Money is whole cents.</summary>
    public sealed record GatewayIntent(string Id, string Status, long AmountCents, string Currency, string? ClientSecret, string? UserId, int ProcessorFeeCents)
    {
        public bool Succeeded => string.Equals(this.Status, "succeeded", StringComparison.Ordinal);
    }

    public sealed record GatewayRefund(string Id, string Status, long AmountCents);

    /// <summary>The payment provider (Stripe). Behind an interface so the rules around it can be tested without the network.</summary>
    public interface IPaymentGateway
    {
        bool IsConfigured { get; }

        Task<GatewayIntent> CreateIntentAsync(long amountCents, string currency, IReadOnlyDictionary<string, string> metadata, string idempotencyKey, CancellationToken cancellationToken);

        Task<GatewayIntent?> GetIntentAsync(string intentId, CancellationToken cancellationToken);

        Task<GatewayRefund> RefundAsync(string intentId, long amountCents, string idempotencyKey, CancellationToken cancellationToken);
    }
}
