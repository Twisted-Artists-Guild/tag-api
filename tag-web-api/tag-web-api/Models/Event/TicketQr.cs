// <copyright file="TicketQr.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models
{
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.RegularExpressions;
    using Microsoft.Extensions.Options;

    /// <summary>
    /// Settings for signing ticket QR codes. Keep the keys out of source control: use user secrets locally and environment
    /// variables in production (TicketQr__ActiveKeyId, TicketQr__Keys__k1). A key is any base64 text of at least 32 bytes.
    /// To rotate, add a new key id, make it the active one, and leave the old key listed until old tickets are no longer needed.
    /// </summary>
    public class TicketQrOptions
    {
        public const string SectionName = "TicketQr";

        public string? ActiveKeyId { get; set; }

        public Dictionary<string, string> Keys { get; set; } = new();
    }

    public sealed record TicketQrCheck(bool Valid, string? Reason, int EventId, string? TicketIdentifier, string? TicketCode);

    /// <summary>
    /// What is printed in a ticket's QR code: the ticket identifier, the event id and a signature, so a ticket can be checked
    /// against the database and a forged or altered code is turned away before any lookup.
    /// Format: TAGT1.{eventId}.{ticketIdentifier}.{keyId}.{signature}
    /// </summary>
    public class TicketQrSigner
    {
        public const string Version = "TAGT1";

        private readonly TicketQrOptions _options;

        public TicketQrSigner(IOptions<TicketQrOptions> options)
        {
            _options = options?.Value ?? new TicketQrOptions();
        }

        /// <summary>False when no usable signing key is set; tickets are still issued but no QR code can be made.</summary>
        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(_options.ActiveKeyId) && KeyBytes(_options.ActiveKeyId) != null;

        public string? Sign(int eventId, string ticketIdentifier)
        {
            if (!IsConfigured || string.IsNullOrWhiteSpace(ticketIdentifier) || ticketIdentifier.Contains('.', StringComparison.Ordinal))
            {
                return null;
            }

            var kid = _options.ActiveKeyId!;
            var body = $"{Version}.{eventId}.{ticketIdentifier}.{kid}";
            return $"{body}.{Signature(KeyBytes(kid)!, body)}";
        }

        public TicketQrCheck Verify(string? payload)
        {
            var parts = (payload ?? string.Empty).Trim().Split('.');
            if (parts.Length != 5 || parts[0] != Version)
            {
                return Fail("This is not a Guild ticket code.");
            }

            if (!int.TryParse(parts[1], out var eventId) || eventId <= 0)
            {
                return Fail("This is not a Guild ticket code.");
            }

            var key = KeyBytes(parts[3]);
            if (key == null)
            {
                return Fail("This ticket was signed with an unknown key.");
            }

            var expected = Signature(key, string.Join('.', parts.Take(4)));
            var matches = CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(parts[4]));
            if (!matches)
            {
                return Fail("This ticket code has been altered.");
            }

            var identifier = parts[2];
            var token = TicketIdentity.TokenOf(identifier);
            return token == null
                ? Fail("This is not a Guild ticket code.")
                : new TicketQrCheck(true, null, eventId, identifier, token);
        }

        private static TicketQrCheck Fail(string reason) => new(false, reason, 0, null, null);

        private static string Signature(byte[] key, string body) =>
            Base64Url(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(body)));

        private static string Base64Url(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private byte[]? KeyBytes(string? kid)
        {
            if (string.IsNullOrWhiteSpace(kid) || !_options.Keys.TryGetValue(kid, out var text) || string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            try
            {
                var bytes = Convert.FromBase64String(text.Trim());
                return bytes.Length >= 32 ? bytes : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The printed ticket identifier: the event date, the time, a readable event code and a random token, for example
    /// 20260811_1700_studios_wednesday_class_3f9a0c1d5e7b42a6b8c0d1e2f3a4b5c6 (the last part is the ticket's secret token).
    /// </summary>
    public static class TicketIdentity
    {
        private const int MaxEventCodeLength = 40;

        public static string Build(DateTime wallClockStart, string eventPath, string token)
        {
            var code = Regex.Replace((eventPath ?? string.Empty).ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');
            if (code.Length > MaxEventCodeLength)
            {
                code = code[..MaxEventCodeLength].Trim('_');
            }

            if (code.Length == 0)
            {
                code = "event";
            }

            return $"{wallClockStart:yyyyMMdd}_{wallClockStart:HHmm}_{code}_{token}";
        }

        /// <summary>The token (the part after the last underscore), or null when the identifier is malformed.</summary>
        public static string? TokenOf(string? identifier)
        {
            var text = identifier ?? string.Empty;
            var cut = text.LastIndexOf('_');
            if (cut < 0 || text.Length - cut - 1 < 16)
            {
                return null;
            }

            var token = text[(cut + 1)..];
            return Regex.IsMatch(token, "^[a-f0-9]+$") && Regex.IsMatch(text, "^[0-9]{8}_[0-9]{4}_[a-z0-9_]+_[a-f0-9]+$") ? token : null;
        }
    }
}
