// <copyright file="StripePaymentGateway.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Integrations.Payments
{
    using System.Globalization;
    using System.Net.Http.Headers;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;

    /// <summary>
    /// Talks to Stripe's REST API directly (three calls), so the server holds the secret and no extra package is needed.
    /// Settings: <c>Stripe:SecretKey</c> and <c>Stripe:WebhookSecret</c> (user secrets or environment; never committed).
    /// </summary>
    public sealed class StripePaymentGateway : IPaymentGateway
    {
        private readonly HttpClient http;
        private readonly string? secretKey;

        public StripePaymentGateway(HttpClient http, IConfiguration configuration)
        {
            this.http = http;
            this.secretKey = configuration["Stripe:SecretKey"];
            this.http.BaseAddress = new Uri("https://api.stripe.com/v1/");
            this.http.Timeout = TimeSpan.FromSeconds(20);
        }

        public bool IsConfigured => !string.IsNullOrWhiteSpace(this.secretKey);

        public async Task<GatewayIntent> CreateIntentAsync(long amountCents, string currency, IReadOnlyDictionary<string, string> metadata, string idempotencyKey, CancellationToken cancellationToken)
        {
            var form = new List<KeyValuePair<string, string>>
            {
                new("amount", amountCents.ToString(CultureInfo.InvariantCulture)),
                new("currency", currency),
                new("automatic_payment_methods[enabled]", "true"),
                new("automatic_payment_methods[allow_redirects]", "never"),
            };
            form.AddRange(metadata.Select(m => new KeyValuePair<string, string>($"metadata[{m.Key}]", m.Value)));
            using var request = this.Build(HttpMethod.Post, "payment_intents", idempotencyKey);
            request.Content = new FormUrlEncodedContent(form);
            using var doc = await this.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return ReadIntent(doc.RootElement);
        }

        public async Task<GatewayIntent?> GetIntentAsync(string intentId, CancellationToken cancellationToken)
        {
            using var request = this.Build(HttpMethod.Get, $"payment_intents/{Uri.EscapeDataString(intentId)}?expand[]=latest_charge.balance_transaction", null);
            using var response = await this.http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            return ReadIntent(doc.RootElement);
        }

        public async Task<GatewayRefund> RefundAsync(string intentId, long amountCents, string idempotencyKey, CancellationToken cancellationToken)
        {
            using var request = this.Build(HttpMethod.Post, "refunds", idempotencyKey);
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("payment_intent", intentId),
                new KeyValuePair<string, string>("amount", amountCents.ToString(CultureInfo.InvariantCulture)),
            });
            using var doc = await this.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement;
            return new GatewayRefund(root.GetProperty("id").GetString() ?? string.Empty, root.GetProperty("status").GetString() ?? string.Empty, root.GetProperty("amount").GetInt64());
        }

        private static GatewayIntent ReadIntent(JsonElement root)
        {
            var fee = 0;
            if (root.TryGetProperty("latest_charge", out var charge) && charge.ValueKind == JsonValueKind.Object
                && charge.TryGetProperty("balance_transaction", out var balance) && balance.ValueKind == JsonValueKind.Object
                && balance.TryGetProperty("fee", out var feeValue) && feeValue.TryGetInt32(out var parsed))
            {
                fee = parsed;
            }

            string? userId = null;
            if (root.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("userId", out var u))
            {
                userId = u.GetString();
            }

            return new GatewayIntent(
                root.GetProperty("id").GetString() ?? string.Empty,
                root.GetProperty("status").GetString() ?? string.Empty,
                root.GetProperty("amount").GetInt64(),
                root.GetProperty("currency").GetString() ?? string.Empty,
                root.TryGetProperty("client_secret", out var secret) ? secret.GetString() : null,
                userId,
                fee);
        }

        private HttpRequestMessage Build(HttpMethod method, string path, string? idempotencyKey)
        {
            if (!this.IsConfigured)
            {
                throw new InvalidOperationException("Stripe is not configured on the server.");
            }

            var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", this.secretKey);
            if (idempotencyKey != null)
            {
                request.Headers.Add("Idempotency-Key", idempotencyKey);
            }

            return request;
        }

        private async Task<JsonDocument> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var response = await this.http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Checks the <c>Stripe-Signature</c> header of a webhook: an HMAC-SHA256 of "timestamp.payload", with a time limit against replays.</summary>
    public static class StripeWebhookVerifier
    {
        public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

        public static bool Verify(string payload, string? header, string? secret, DateTime nowUtc)
        {
            if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(header))
            {
                return false;
            }

            long? timestamp = null;
            var signatures = new List<string>();
            foreach (var part in header.Split(','))
            {
                var pair = part.Split('=', 2);
                if (pair.Length != 2)
                {
                    continue;
                }

                if (pair[0].Trim() == "t" && long.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var t))
                {
                    timestamp = t;
                }
                else if (pair[0].Trim() == "v1")
                {
                    signatures.Add(pair[1].Trim());
                }
            }

            if (timestamp == null || signatures.Count == 0)
            {
                return false;
            }

            var sent = DateTimeOffset.FromUnixTimeSeconds(timestamp.Value).UtcDateTime;
            if ((nowUtc - sent).Duration() > Tolerance)
            {
                return false;
            }

            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
            var expected = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{timestamp}.{payload}"))).ToLowerInvariant();
            return signatures.Any(s => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(s.ToLowerInvariant()), Encoding.ASCII.GetBytes(expected)));
        }
    }
}
