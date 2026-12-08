using System.Security.Claims;
using BrewStop.Data;
using BrewStop.Models;
using BrewStop.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BrewStop.Controllers;

[Authorize(Policy = "CustomerOnly")]
public class PayController(
    ApplicationDbContext db,
    IMayaService maya,
    IPayMongoService payMongo,
    IAuditService audit,
    IConfiguration config,
    ILogger<PayController> log) : Controller
{
    private string? UserId => User.FindFirstValue(ClaimTypes.NameIdentifier);

    private enum Provider { None, Maya, PayMongo }

    /// <summary>
    /// Which gateway issued the stored checkout id. PayMongo ids look like "cs_xxxx"; Maya ids are GUIDs.
    /// Detecting by shape keeps older GCash orders (which were sent to Maya) verifiable.
    /// </summary>
    private static Provider ProviderOf(string? checkoutId)
    {
        if (string.IsNullOrWhiteSpace(checkoutId)) return Provider.None;
        if (checkoutId.StartsWith("cs_", StringComparison.Ordinal)) return Provider.PayMongo;
        return Guid.TryParse(checkoutId, out _) ? Provider.Maya : Provider.None;
    }

    /// <summary>Creates a gateway checkout session for the order and redirects the customer to it.</summary>
    [HttpGet]
    public async Task<IActionResult> Start(int id)
    {
        var ct = HttpContext.RequestAborted;

        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == id && o.UserId == UserId, ct);
        if (order is null) return NotFound();

        if (order.PaymentMethod == PaymentMethod.Cash
            || order.PaymentStatus != PaymentStatus.Unpaid
            || order.Status == OrderStatus.Cancelled)
        {
            return RedirectToAction("Details", "Order", new { id });
        }

        // GCash uses PayMongo only when PayMongo:SecretKey is configured; otherwise it falls back to the Maya sandbox checkout.
        var usePayMongo = order.PaymentMethod == PaymentMethod.GCash
            && !string.IsNullOrWhiteSpace(config["PayMongo:SecretKey"]);

        if (usePayMongo && order.Total < PayMongoCheckoutService.MinAmount)
        {
            TempData["Error"] = "GCash online payment needs a total of at least \u20B120.00. You can pay at the counter instead.";
            return RedirectToAction("Details", "Order", new { id });
        }

        try
        {
            var reference = $"BS{order.Id}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            var successUrl = Url.Action("Return", "Pay", new { id }, Request.Scheme)!;
            var cancelUrl = Url.Action("Cancel", "Pay", new { id }, Request.Scheme)!;

            string checkoutId;
            string redirectUrl;
            string provider;

            if (usePayMongo)
            {
                var session = await payMongo.CreateCheckoutAsync(order, reference, successUrl, cancelUrl, ct);
                (checkoutId, redirectUrl, provider) = (session.CheckoutId, session.RedirectUrl, "PayMongo");
            }
            else
            {
                var failureUrl = Url.Action("Failed", "Pay", new { id }, Request.Scheme)!;
                var session = await maya.CreateCheckoutAsync(order, reference, successUrl, failureUrl, cancelUrl, ct);
                (checkoutId, redirectUrl, provider) = (session.CheckoutId, session.RedirectUrl, "Maya");
            }

            order.PaymentReference = checkoutId;   // holds the checkout id until payment is confirmed
            audit.Add(UserId, "PaymentCheckoutStarted",
                $"OrderId={order.Id}; Provider={provider}; Checkout={checkoutId}");
            await db.SaveChangesAsync(ct);

            return Redirect(redirectUrl);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "{Method} checkout failed for order {OrderId}", order.PaymentMethod, id);
            TempData["Error"] = "Online payment is unavailable right now. You can pay at the counter instead.";
            return RedirectToAction("Details", "Order", new { id });
        }
    }

    /// <summary>The gateway redirects here after success. We verify with its API (never trust the URL alone).</summary>
    [HttpGet]
    public async Task<IActionResult> Return(int id)
    {
        var ct = HttpContext.RequestAborted;

        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == id && o.UserId == UserId, ct);
        if (order is null) return NotFound();

        if (order.PaymentStatus == PaymentStatus.Paid)
            return RedirectToAction("Confirmation", "Order", new { id });

        var checkoutId = order.PaymentReference;
        var provider = ProviderOf(checkoutId);
        if (provider == Provider.None)
        {
            TempData["Error"] = "No online payment was started for this order.";
            return RedirectToAction("Details", "Order", new { id });
        }

        try
        {
            bool paid;
            string? requestReference;
            decimal? amount;

            if (provider == Provider.PayMongo)
            {
                var payment = await payMongo.GetPaymentAsync(checkoutId!, ct);
                (paid, requestReference, amount) = (payment.Paid, payment.RequestReference, payment.Amount);
            }
            else
            {
                var payment = await maya.GetPaymentAsync(checkoutId!, ct);
                (paid, requestReference, amount) = (payment.Paid, payment.RequestReference, payment.Amount);
            }

            var refOk = requestReference is not null
                && requestReference.StartsWith($"BS{order.Id}-", StringComparison.Ordinal);
            var amountOk = amount is null || amount.Value == Math.Round(order.Total, 2);

            if (paid && refOk && amountOk)
            {
                order.PaymentStatus = PaymentStatus.Paid;
                order.PaidAtUtc = DateTime.UtcNow;

                var methodLabel = provider == Provider.PayMongo ? "GCash (PayMongo Checkout)" : "Maya Checkout";
                audit.Add(UserId, "PaymentConfirmed",
                    $"OrderId={order.Id}; Method={methodLabel}; Total={order.Total:0.00}");
                await db.SaveChangesAsync(ct);

                TempData["Success"] = "Payment received. Thank you!";
                return RedirectToAction("Confirmation", "Order", new { id });
            }

            TempData["Error"] = "We couldn't confirm your payment yet. You can try again or pay at the counter.";
        }
        catch (Exception ex)
        {
            log.LogError(ex, "{Provider} verification failed for order {OrderId}", provider, id);
            TempData["Error"] = "Could not verify your payment right now. Please try again or pay at the counter.";
        }

        return RedirectToAction("Details", "Order", new { id });
    }

    /// <summary>Maya failure redirect (PayMongo has no failure URL; failed GCash attempts return via Cancel).</summary>
    [HttpGet]
    public IActionResult Failed(int id)
    {
        TempData["Error"] = "Payment failed. Your order is still placed. You can try again or pay at the counter.";
        return RedirectToAction("Details", "Order", new { id });
    }

    [HttpGet]
    public async Task<IActionResult> Cancel(int id)
    {
        var method = await db.Orders.AsNoTracking()
            .Where(o => o.Id == id && o.UserId == UserId)
            .Select(o => (PaymentMethod?)o.PaymentMethod)
            .FirstOrDefaultAsync(HttpContext.RequestAborted);
        if (method is null) return NotFound();

        TempData["Error"] = method == PaymentMethod.GCash
            ? "GCash payment cancelled. Your order is still placed. You can pay with GCash again or at the counter."
            : "Payment cancelled. Your order is still placed. You can pay now or at the counter.";
        return RedirectToAction("Details", "Order", new { id });
    }
}