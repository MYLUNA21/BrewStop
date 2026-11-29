using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BrewStop.Models;
using Microsoft.Extensions.Options;

namespace BrewStop.Services;

public class MayaOptions
{
    public string BaseUrl { get; set; } = "https://pg-sandbox.paymaya.com";
    public string PublicKey { get; set; } = string.Empty;   // pk-...  (create checkout)
    public string SecretKey { get; set; } = string.Empty;   // sk-...  (retrieve payment)
}

public record MayaSession(string CheckoutId, string RedirectUrl);

public record MayaPayment(bool Paid, string? RequestReference, decimal? Amount);

public interface IMayaService
{
    Task<MayaSession> CreateCheckoutAsync(Order order, string reference, string successUrl, string failureUrl, string cancelUrl, CancellationToken ct);
    Task<MayaPayment> GetPaymentAsync(string checkoutId, CancellationToken ct);
}

/// <summary>
/// Minimal client for Maya Checkout (sandbox by default).
/// Create Checkout uses the PUBLIC key; retrieving a payment uses the SECRET key.
/// Both use HTTP Basic auth with the key as username and an empty password.
/// </summary>
public class MayaCheckoutService(HttpClient http, IOptions<MayaOptions> options) : IMayaService
{
    private readonly MayaOptions _o = options.Value;

    private static AuthenticationHeaderValue Basic(string key) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(key.Trim() + ":")));

    private Uri Url(string path) => new($"{_o.BaseUrl.TrimEnd('/')}/{path.TrimStart('/')}");

    public async Task<MayaSession> CreateCheckoutAsync(
        Order order, string reference, string successUrl, string failureUrl, string cancelUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_o.PublicKey))
            throw new InvalidOperationException("Maya:PublicKey is not configured.");

        var body = new
        {
            totalAmount = new { value = order.Total, currency = "PHP" },
            items = new[]
            {
                new
                {
                    name = $"BrewStop Order #{order.Id}",
                    quantity = 1,
                    totalAmount = new { value = order.Total }
                }
            },
            requestReferenceNumber = reference,
            redirectUrl = new { success = successUrl, failure = failureUrl, cancel = cancelUrl }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, Url("checkout/v1/checkouts"))
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = Basic(_o.PublicKey);

        using var res = await http.SendAsync(req, ct);
        var json = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"Maya create checkout failed ({(int)res.StatusCode}): {json}");

        using var doc = JsonDocument.Parse(json);
        var id = doc.RootElement.GetProperty("checkoutId").GetString()!;
        var url = doc.RootElement.GetProperty("redirectUrl").GetString()!;
        return new MayaSession(id, url);
    }

    public async Task<MayaPayment> GetPaymentAsync(string checkoutId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_o.SecretKey))
            throw new InvalidOperationException("Maya:SecretKey is not configured.");

        using var req = new HttpRequestMessage(HttpMethod.Get,
            Url($"payments/v1/payments/{Uri.EscapeDataString(checkoutId)}"));
        req.Headers.Authorization = Basic(_o.SecretKey);

        using var res = await http.SendAsync(req, ct);
        var json = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"Maya get payment failed ({(int)res.StatusCode}): {json}");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // Response may be a single object or an array of payment objects.
        var items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToList() : [root];

        foreach (var p in items)
        {
            var status = Str(p, "status");
            var isPaid = p.TryGetProperty("isPaid", out var ip) && ip.ValueKind == JsonValueKind.True;

            if (status == "PAYMENT_SUCCESS" || isPaid)
                return new MayaPayment(true, Str(p, "requestReferenceNumber"), ReadAmount(p));
        }

        var first = items.FirstOrDefault();
        return new MayaPayment(false,
            first.ValueKind == JsonValueKind.Object ? Str(first, "requestReferenceNumber") : null,
            null);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static decimal? ReadAmount(JsonElement p)
    {
        if (p.TryGetProperty("amount", out var a)) return ToDecimal(a);
        if (p.TryGetProperty("totalAmount", out var t) && t.ValueKind == JsonValueKind.Object)
        {
            if (t.TryGetProperty("value", out var v)) return ToDecimal(v);
            if (t.TryGetProperty("amount", out var v2)) return ToDecimal(v2);
        }
        return null;
    }

    private static decimal? ToDecimal(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.GetDecimal(),
        JsonValueKind.String when decimal.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) => d,
        _ => null
    };
}
