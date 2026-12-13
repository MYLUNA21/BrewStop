using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BrewStop.Models;
using Microsoft.Extensions.Options;

namespace BrewStop.Services;

public class XenditOptions
{
    public string BaseUrl { get; set; } = "https://api.xendit.co";
    public string SecretKey { get; set; } = string.Empty;   // xnd_development_... (create + retrieve eWallet charge)
}

public record XenditSession(string ChargeId, string RedirectUrl);

/// <param name="Status">Xendit charge status, e.g. SUCCEEDED, PENDING or FAILED.</param>
/// <param name="Amount">Charged amount in pesos (not centavos).</param>
public record XenditCharge(string? Status, string? ReferenceId, decimal? Amount, string? Currency);

public interface IXenditService
{
    Task<XenditSession> CreateGCashChargeAsync(Order order, string referenceId, string successUrl, string failureUrl, CancellationToken ct);
    Task<XenditCharge> GetChargeStatusAsync(string chargeId, CancellationToken ct);
}

/// <summary>
/// Minimal client for the Xendit eWallet Charges API (GCash, test mode with a development key).
/// HTTP Basic auth with the SECRET key as username and an empty password.
/// Xendit lists /ewallets/charges as a legacy API; new features ship in Payments API v3.
/// </summary>
public class XenditCheckoutService(HttpClient http, IOptions<XenditOptions> options) : IXenditService
{
    private readonly XenditOptions _o = options.Value;

    private AuthenticationHeaderValue Basic()
    {
        if (string.IsNullOrWhiteSpace(_o.SecretKey))
            throw new InvalidOperationException("Xendit:SecretKey is not configured.");

        return new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_o.SecretKey.Trim()}:")));
    }

    private Uri Url(string path) => new($"{_o.BaseUrl.TrimEnd('/')}/{path.TrimStart('/')}");

    public async Task<XenditSession> CreateGCashChargeAsync(
        Order order, string referenceId, string successUrl, string failureUrl, CancellationToken ct)
    {
        var body = new
        {
            reference_id = referenceId,
            currency = "PHP",
            amount = order.Total,
            checkout_method = "ONE_TIME_PAYMENT",
            channel_code = "PH_GCASH",
            channel_properties = new
            {
                success_redirect_url = successUrl,
                failure_redirect_url = failureUrl
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, Url("ewallets/charges"))
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

        using var doc = await SendAsync(req, "create charge", ct);
        var root = doc.RootElement;

        var id = Str(root, "id");
        string? url = null;
        if (root.TryGetProperty("actions", out var actions))
            url = Str(actions, "desktop_web_checkout_url") ?? Str(actions, "mobile_web_checkout_url");

        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("Xendit response is missing the charge id or checkout URL.");

        return new XenditSession(id, url);
    }

    public async Task<XenditCharge> GetChargeStatusAsync(string chargeId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get,
            Url($"ewallets/charges/{Uri.EscapeDataString(chargeId)}"));

        using var doc = await SendAsync(req, "get charge", ct);
        var root = doc.RootElement;

        decimal? amount = root.TryGetProperty("charge_amount", out var a) && a.ValueKind == JsonValueKind.Number
            ? a.GetDecimal()
            : null;

        return new XenditCharge(Str(root, "status"), Str(root, "reference_id"), amount, Str(root, "currency"));
    }

    private async Task<JsonDocument> SendAsync(HttpRequestMessage req, string action, CancellationToken ct)
    {
        req.Headers.Authorization = Basic();
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var res = await http.SendAsync(req, ct);
        var json = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"Xendit {action} failed ({(int)res.StatusCode}): {json}");

        return JsonDocument.Parse(json);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}