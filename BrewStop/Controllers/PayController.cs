using System.Security.Claims;
using System.Security.Cryptography;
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
    IQrTokenService qr,
    IQueueService queue,
    ICustomerNotifier notifier,
    IAuditService audit,
    ILogger<PayController> log) : Controller
{
    private string? UserId => User.FindFirstValue(ClaimTypes.NameIdentifier);

    private Task<Order?> FindOwnOrderAsync(int id, CancellationToken ct) =>
        db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id && o.UserId == UserId, ct);

    private static bool CanPayOnline(Order o) =>
        o.PaymentStatus == PaymentStatus.Unpaid
        && o.Status != OrderStatus.Cancelled
        && o.Status != OrderStatus.Claimed;

    /// <summary>GCash opens the local simulator; Maya creates a gateway checkout session.</summary>
    [HttpGet]
    public async Task<IActionResult> Start(int id)
    {
        var ct = HttpContext.RequestAborted;

        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == id && o.UserId == UserId, ct);
        if (order is null) return NotFound();

        if (order.PaymentMethod == PaymentMethod.Cash || !CanPayOnline(order))
            return RedirectToAction("Details", "Order", new { id });

        if (order.PaymentMethod == PaymentMethod.GCash)
            return RedirectToAction(nameof(GCash), new { id });

        try
        {
            var reference = $"BS{order.Id}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            var successUrl = Url.Action("Return", "Pay", new { id }, Request.Scheme)!;
            var cancelUrl = Url.Action("Cancel", "Pay", new { id }, Request.Scheme)!;
            var failureUrl = Url.Action("Failed", "Pay", new { id }, Request.Scheme)!;

            var session = await maya.CreateCheckoutAsync(order, reference, successUrl, failureUrl, cancelUrl, ct);

            order.PaymentReference = session.CheckoutId;   // holds the checkout id until payment is confirmed
            audit.Add(UserId, "PaymentCheckoutStarted",
                $"OrderId={order.Id}; Provider=Maya; Checkout={session.CheckoutId}");
            await db.SaveChangesAsync(ct);

            return Redirect(session.RedirectUrl);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "{Method} checkout failed for order {OrderId}", order.PaymentMethod, id);
            TempData["Error"] = "Online payment is unavailable right now. You can pay at the counter instead.";
            return RedirectToAction("Details", "Order", new { id });
        }
    }

    /// <summary>Local GCash-style payment page (simulation only, no money moves).</summary>
    [HttpGet]
    public async Task<IActionResult> GCash(int id)
    {
        var order = await FindOwnOrderAsync(id, HttpContext.RequestAborted);
        if (order is null) return NotFound();

        if (order.PaymentMethod != PaymentMethod.GCash || !CanPayOnline(order))
            return RedirectToAction("Details", "Order", new { id });

        return View(order);
    }

    /// <summary>"Pay Now" on the simulator. The mobile number and MPIN are never sent to the server.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> GCashPay(int id)
    {
        // Not tied to RequestAborted: once started, the payment should finish.
        var ct = CancellationToken.None;

        var order = await FindOwnOrderAsync(id, ct);
        if (order is null) return NotFound();

        if (order.PaymentMethod != PaymentMethod.GCash || !CanPayOnline(order))
            return RedirectToAction("Details", "Order", new { id });

        var reference = $"GCASH-{RandomNumberGenerator.GetHexString(8)}";

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // Atomic claim: a double-click or a concurrent counter payment updates zero rows.
            var rows = await db.Orders
                .Where(o => o.Id == id && o.UserId == UserId
                            && o.PaymentStatus == PaymentStatus.Unpaid
                            && o.Status != OrderStatus.Cancelled
                            && o.Status != OrderStatus.Claimed)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.PaymentStatus, PaymentStatus.Paid)
                    .SetProperty(o => o.PaymentMethod, PaymentMethod.GCash)
                    .SetProperty(o => o.PaymentReference, reference)
                    .SetProperty(o => o.PaidAtUtc, DateTime.UtcNow), ct);

            if (rows == 0)
            {
                await tx.RollbackAsync(ct);
                return RedirectToAction("Details", "Order", new { id });
            }

            // Checkout already issues the single-use QR token; only create one if it is missing.
            if (!await db.OrderQrTokens.AnyAsync(t => t.OrderId == id, ct))
                await qr.IssueAsync(order, ct);

            audit.Add(UserId, "PaymentConfirmed",
                $"OrderId={id}; Method=GCash (Simulated); Reference={reference}; Total={order.Total:0.00}");
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        try
        {
            await queue.BroadcastAsync(ct);
            await notifier.PaymentReceivedAsync(id, order.UserId, order.Total, ct);
        }
        catch (Exception ex)
        {
            // The payment is already committed, so a notification failure must not look like a failed payment.
            log.LogWarning(ex, "Payment notification failed for order {OrderId}", id);
        }

        TempData["Success"] = "Payment received. Thank you!";
        return RedirectToAction("Confirmation", "Order", new { id });
    }

    /// <summary>Maya redirects here after success. We verify with its API (never trust the URL alone).</summary>
    [HttpGet]
    public async Task<IActionResult> Return(int id)
    {
        var ct = HttpContext.RequestAborted;

        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == id && o.UserId == UserId, ct);
        if (order is null) return NotFound();

        if (order.PaymentStatus == PaymentStatus.Paid)
            return RedirectToAction("Confirmation", "Order", new { id });

        // Maya checkout ids are GUIDs.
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
            var amountOk = payment.Amount is null || payment.Amount.Value == Math.Round(order.Total, 2);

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

    /// <summary>Maya failure redirect.</summary>
    [HttpGet]
    public IActionResult Failed(int id)
    {
        TempData["Error"] = "Payment failed. Your order is still placed. You can try again or pay at the counter.";
        return RedirectToAction("Details", "Order", new { id });
    }

    /// <summary>Cancel from the GCash simulator or Maya. Leaves the order placed and unpaid.</summary>
    [HttpGet]
    public async Task<IActionResult> Cancel(int id)
    {
        var order = await FindOwnOrderAsync(id, HttpContext.RequestAborted);
        if (order is null) return NotFound();

        TempData["Error"] = order.PaymentMethod == PaymentMethod.GCash
            ? "GCash payment cancelled. Your order is still placed. You can pay with GCash again or at the counter."
            : "Payment cancelled. Your order is still placed. You can pay now or at the counter.";
        return RedirectToAction("Details", "Order", new { id });
    }
}