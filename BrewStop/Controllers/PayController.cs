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
    IXenditService xendit,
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

    /// <summary>Creates a Xendit (GCash) or Maya checkout and redirects the customer to it.</summary>
    [HttpGet]
    public async Task<IActionResult> Start(int id)
    {
        var ct = HttpContext.RequestAborted;

        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == id && o.UserId == UserId, ct);
        if (order is null) return NotFound();

        if (order.PaymentMethod == PaymentMethod.Cash || !CanPayOnline(order))
            return RedirectToAction("Details", "Order", new { id });

        if (order.PaymentMethod == PaymentMethod.GCash)
            return await StartGCashAsync(order, ct);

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

    private async Task<IActionResult> StartGCashAsync(Order order, CancellationToken ct)
    {
        var id = order.Id;

        // An earlier charge may have been paid without the customer returning. Check before charging again.
        if (IsXenditCharge(order.PaymentReference))
        {
            try
            {
                if (await ConfirmIfSucceededAsync(order, ct) == XenditResult.Paid)
                    return PaidRedirect(id);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Could not check the earlier Xendit charge for order {OrderId}", id);
            }
        }

        if (order.Total < 1m)
        {
            TempData["Error"] = "GCash needs a total of at least \u20B11.00. You can pay at the counter instead.";
            return RedirectToAction("Details", "Order", new { id });
        }

        try
        {
            var reference = $"BS{id}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            var successUrl = Url.Action(nameof(XenditReturn), "Pay", new { id }, Request.Scheme)!;
            var failureUrl = Url.Action(nameof(Failed), "Pay", new { id }, Request.Scheme)!;

            var session = await xendit.CreateGCashChargeAsync(order, reference, successUrl, failureUrl, ct);

            order.PaymentReference = session.ChargeId;   // needed to verify the payment server-side
            audit.Add(UserId, "PaymentCheckoutStarted",
                $"OrderId={id}; Provider=Xendit; Checkout={session.ChargeId}");
            await db.SaveChangesAsync(ct);

            return Redirect(session.RedirectUrl);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Xendit checkout failed for order {OrderId}", id);
            TempData["Error"] = "Online payment is unavailable right now. You can pay at the counter instead.";
            return RedirectToAction("Details", "Order", new { id });
        }
    }

    /// <summary>Xendit success redirect. The URL is never trusted: the charge is verified with Xendit.</summary>
    [HttpGet]
    public async Task<IActionResult> XenditReturn(int id)
    {
        var order = await FindOwnOrderAsync(id, HttpContext.RequestAborted);
        if (order is null) return NotFound();

        return await ResolveXenditAsync(order);
    }

    private enum XenditResult { Paid, Pending, NotPaid }

    private static bool IsXenditCharge(string? reference) =>
        reference?.StartsWith("ewc_", StringComparison.Ordinal) == true;

    private IActionResult PaidRedirect(int id)
    {
        TempData["Success"] = "Payment received. Thank you!";
        return RedirectToAction("Confirmation", "Order", new { id });
    }

    private async Task<IActionResult> ResolveXenditAsync(Order order)
    {
        var id = order.Id;

        if (order.PaymentStatus == PaymentStatus.Paid)
            return RedirectToAction("Confirmation", "Order", new { id });

        if (order.PaymentMethod != PaymentMethod.GCash || !IsXenditCharge(order.PaymentReference))
        {
            TempData["Error"] = "No online payment was started for this order.";
            return RedirectToAction("Details", "Order", new { id });
        }

        try
        {
            // Not tied to RequestAborted: once verified, recording the payment should finish.
            var result = await ConfirmIfSucceededAsync(order, CancellationToken.None);
            if (result == XenditResult.Paid) return PaidRedirect(id);

            TempData["Error"] = result == XenditResult.Pending
                ? "Your GCash payment is still processing. Choose Pay with GCash again in a moment to re-check."
                : "GCash payment was not completed. You can try again or pay at the counter.";
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Xendit verification failed for order {OrderId}", id);
            TempData["Error"] = "Could not verify your payment right now. Please try again or pay at the counter.";
        }

        return RedirectToAction("Details", "Order", new { id });
    }

    /// <summary>Asks Xendit about the stored charge and, if it succeeded for this order, records the payment once.</summary>
    private async Task<XenditResult> ConfirmIfSucceededAsync(Order order, CancellationToken ct)
    {
        var id = order.Id;
        var chargeId = order.PaymentReference!;
        var charge = await xendit.GetChargeStatusAsync(chargeId, ct);

        if (charge.Status == "PENDING") return XenditResult.Pending;

        if (charge.Status != "SUCCEEDED"
            || charge.ReferenceId?.StartsWith($"BS{id}-", StringComparison.Ordinal) != true
            || charge.Amount != Math.Round(order.Total, 2)
            || charge.Currency != "PHP")
        {
            log.LogWarning("Xendit charge {ChargeId} not accepted for order {OrderId}: status {Status}",
                chargeId, id, charge.Status);
            return XenditResult.NotPaid;
        }

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // Atomic claim: repeated redirects or a concurrent counter payment update zero rows.
            var rows = await db.Orders
                .Where(o => o.Id == id && o.UserId == UserId
                            && o.PaymentStatus == PaymentStatus.Unpaid
                            && o.Status != OrderStatus.Cancelled
                            && o.Status != OrderStatus.Claimed)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.PaymentStatus, PaymentStatus.Paid)
                    .SetProperty(o => o.PaidAtUtc, DateTime.UtcNow), ct);

            if (rows == 0)
            {
                await tx.RollbackAsync(ct);

                var current = await FindOwnOrderAsync(id, ct);
                if (current?.PaymentStatus == PaymentStatus.Paid) return XenditResult.Paid;

                // Money was taken for an order that can no longer be paid (e.g. cancelled): leave a trail.
                await audit.LogAsync(UserId, "PaymentNeedsReview", $"OrderId={id}; Checkout={chargeId}");
                return XenditResult.NotPaid;
            }

            // Checkout already issues the single-use QR token; only create one if it is missing.
            if (!await db.OrderQrTokens.AnyAsync(t => t.OrderId == id, ct))
                await qr.IssueAsync(order, ct);

            audit.Add(UserId, "PaymentConfirmed",
                $"OrderId={id}; Method=GCash (Xendit); Checkout={chargeId}; Total={order.Total:0.00}");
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

        return XenditResult.Paid;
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

    /// <summary>Failure redirect for Maya and Xendit. A Xendit charge is still verified first.</summary>
    [HttpGet]
    public async Task<IActionResult> Failed(int id)
    {
        var order = await FindOwnOrderAsync(id, HttpContext.RequestAborted);
        if (order is null) return NotFound();

        if (order.PaymentMethod == PaymentMethod.GCash && IsXenditCharge(order.PaymentReference))
            return await ResolveXenditAsync(order);

        TempData["Error"] = "Payment failed. Your order is still placed. You can try again or pay at the counter.";
        return RedirectToAction("Details", "Order", new { id });
    }

    /// <summary>Cancel redirect. Leaves the order placed and unpaid unless Xendit reports it was paid.</summary>
    [HttpGet]
    public async Task<IActionResult> Cancel(int id)
    {
        var order = await FindOwnOrderAsync(id, HttpContext.RequestAborted);
        if (order is null) return NotFound();

        if (order.PaymentMethod == PaymentMethod.GCash && IsXenditCharge(order.PaymentReference))
            return await ResolveXenditAsync(order);

        TempData["Error"] = order.PaymentMethod == PaymentMethod.GCash
            ? "GCash payment cancelled. Your order is still placed. You can pay with GCash again or at the counter."
            : "Payment cancelled. Your order is still placed. You can pay now or at the counter.";
        return RedirectToAction("Details", "Order", new { id });
    }
}