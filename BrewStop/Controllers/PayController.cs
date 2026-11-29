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
    IAuditService audit,
    ILogger<PayController> log) : Controller
{
    private string? UserId => User.FindFirstValue(ClaimTypes.NameIdentifier);

    /// <summary>Creates a Maya Checkout session for the order and redirects the customer to it.</summary>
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

        try
        {
            var reference = $"BS{order.Id}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            var successUrl = Url.Action("Return", "Pay", new { id }, Request.Scheme)!;
            var failureUrl = Url.Action("Failed", "Pay", new { id }, Request.Scheme)!;
            var cancelUrl = Url.Action("Cancel", "Pay", new { id }, Request.Scheme)!;

            var session = await maya.CreateCheckoutAsync(order, reference, successUrl, failureUrl, cancelUrl, ct);

            order.PaymentReference = session.CheckoutId;   // holds the checkout id until payment is confirmed
            audit.Add(UserId, "PaymentCheckoutStarted", $"OrderId={order.Id}; Checkout={session.CheckoutId}");
            await db.SaveChangesAsync(ct);

            return Redirect(session.RedirectUrl);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Maya checkout failed for order {OrderId}", id);
            TempData["Error"] = "Online payment is unavailable right now. You can pay at the counter instead.";
            return RedirectToAction("Details", "Order", new { id });
        }
    }

    /// <summary>Maya redirects here after success. We verify with the API (never trust the URL alone).</summary>
    [HttpGet]
    public async Task<IActionResult> Return(int id)
    {
        var ct = HttpContext.RequestAborted;

        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == id && o.UserId == UserId, ct);
        if (order is null) return NotFound();

        if (order.PaymentStatus == PaymentStatus.Paid)
            return RedirectToAction("Confirmation", "Order", new { id });

        var checkoutId = order.PaymentReference;
        if (!Guid.TryParse(checkoutId, out _))
        {
            TempData["Error"] = "No online payment was started for this order.";
            return RedirectToAction("Details", "Order", new { id });
        }

        try
        {
            var payment = await maya.GetPaymentAsync(checkoutId!, ct);

            var refOk = payment.RequestReference is not null
                && payment.RequestReference.StartsWith($"BS{order.Id}-", StringComparison.Ordinal);
            var amountOk = payment.Amount is null || payment.Amount.Value == order.Total;

            if (payment.Paid && refOk && amountOk)
            {
                order.PaymentStatus = PaymentStatus.Paid;
                order.PaidAtUtc = DateTime.UtcNow;

                audit.Add(UserId, "PaymentConfirmed",
                    $"OrderId={order.Id}; Method=Maya Checkout; Total={order.Total:0.00}");
                await db.SaveChangesAsync(ct);

                TempData["Success"] = "Payment received. Thank you!";
                return RedirectToAction("Confirmation", "Order", new { id });
            }

            TempData["Error"] = "We couldn't confirm your payment yet. You can try again or pay at the counter.";
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Maya verification failed for order {OrderId}", id);
            TempData["Error"] = "Could not verify your payment right now. Please try again or pay at the counter.";
        }

        return RedirectToAction("Details", "Order", new { id });
    }

    [HttpGet]
    public IActionResult Failed(int id)
    {
        TempData["Error"] = "Payment failed. Your order is still placed. You can try again or pay at the counter.";
        return RedirectToAction("Details", "Order", new { id });
    }

    [HttpGet]
    public IActionResult Cancel(int id)
    {
        TempData["Error"] = "Payment cancelled. Your order is still placed. You can pay now or at the counter.";
        return RedirectToAction("Details", "Order", new { id });
    }
}
