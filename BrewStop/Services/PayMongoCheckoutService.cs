using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BrewStop.Models;
using Microsoft.Extensions.Options;

namespace BrewStop.Services;

public class PayMongoOptions
{
    public string BaseUrl { get; set; } = "https://api.paymongo.com";
    public string SecretKey { get; set; } = string.Empty;   // sk_test_... (create + retrieve checkout session)
}

public record PayMongoSession(string CheckoutId, string RedirectUrl);

/// <param name="Paid">True when the payment intent succeeded or a payment with status "paid" exists.</param>
/// <param name="RequestReference">The reference_number we sent when creating the session.</param>
/// <param name="Amount">Paid amount in pesos (PayMongo reports centavos).</param>
public record PayMongoPayment(bool Paid, string? RequestReference, decimal? Amount);

public interface IPayMongoService
{
    Task<PayMongoSession> CreateCheckoutAsync(Order order, string reference, string successUrl, string cancelUrl, CancellationToken ct);
    Task<PayMongoPayment> GetPaymentAsync(string checkoutId, CancellationToken ct);
}

/// <summary>
/// Minimal client for PayMongo Checkout Sessions (test mode with an sk_test_ key).
/// Both create and retrieve use HTTP Basic auth with the SECRET key as username and an empty password.
/// </summary>
public class PayMongoCheckoutService(HttpClient http, IOptions<PayMongoOptions> options) : IPayMongoService
{
    /// <summary>PayMongo rejects checkout amounts below PHP 20.00.</summary>
    public const decimal MinAmount = 20m;

    private readonly PayMongoOptions _o = options.Value;

    private static AuthenticationHeaderValue Basic(string key) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(key.Trim() + ":")));

    private Uri Url(string path) => new($"{_o.BaseUrl.TrimEnd('/')}/{path.TrimStart('/')}");

    public async Task<PayMongoSession> CreateCheckoutAsync(
        Order order, string reference, string successUrl, string cancelUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_o.SecretKey))
            throw new InvalidOperationException("PayMongo:SecretKey is not configured.");

        var centavos = (int)Math.Round(order.Total * 100m, MidpointRounding.AwayFromZero);
        var name = $"BrewStop Order #{order.Id}";

        var body = new
        {
            data = new
            {
                attributes = new
                {
                    send_email_receipt = false,
                    show_description = true,
                    show_line_items = true,
                    description = name,
                    reference_number = reference,
                    line_items = new[]
                    {
                        new { currency = "PHP", amount = centavos, name, quantity = 1 }
                    },
                    payment_method_types = new[] { "gcash" },
                    success_url = successUrl,
                    cancel_url = cancelUrl
                }
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, Url("v1/checkout_sessions"))
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = Basic(_o.SecretKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var res = await http.SendAsync(req, ct);
        var json = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"PayMongo create checkout failed ({(int)res.StatusCode}): {json}");

        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");
        var id = data.GetProperty("id").GetString()!;
        var url = data.GetProperty("attributes").GetProperty("checkout_url").GetString()!;
        return new PayMongoSession(id, url);
    }

    public async Task<PayMongoPayment> GetPaymentAsync(string checkoutId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_o.SecretKey))
            throw new InvalidOperationException("PayMongo:SecretKey is not configured.");

        using var req = new HttpRequestMessage(HttpMethod.Get,
            Url($"v1/checkout_sessions/{Uri.EscapeDataString(checkoutId)}"));
        req.Headers.Authorization = Basic(_o.SecretKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var res = await http.SendAsync(req, ct);
        var json = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"PayMongo get checkout session failed ({(int)res.StatusCode}): {json}");

        using var doc = JsonDocument.Parse(json);
        var attrs = doc.RootElement.GetProperty("data").GetProperty("attributes");
        var reference = Str(attrs, "reference_number");

        // 1) Any payment with status "paid" in the payments array.
        if (attrs.TryGetProperty("payments", out var payments) && payments.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in payments.EnumerateArray())
            {
                var pa = Attrs(p);
                if (string.Equals(Str(pa, "status"), "paid", StringComparison.OrdinalIgnoreCase))
                    return new PayMongoPayment(true, reference, Pesos(pa, "amount"));
            }
        }

        // 2) Payment intent succeeded.
        if (attrs.TryGetProperty("payment_intent", out var pi) && pi.ValueKind == JsonValueKind.Object)
        {
            var pia = Attrs(pi);
            if (string.Equals(Str(pia, "status"), "succeeded", StringComparison.OrdinalIgnoreCase))
                return new PayMongoPayment(true, reference, Pesos(pia, "amount"));
        }

        return new PayMongoPayment(false, reference, null);
    }

    private static JsonElement Attrs(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("attributes", out var a) ? a : default;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    /// <summary>PayMongo amounts are integer centavos; convert to pesos.</summary>
    private static decimal? Pesos(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;

        return v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDecimal() / 100m,
            JsonValueKind.String when decimal.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) => d / 100m,
            _ => null
        };
    }
}