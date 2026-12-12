using BrewStop.Data;
using BrewStop.Models;
using Microsoft.EntityFrameworkCore;

namespace BrewStop.Services;

public interface ILoyaltyService
{
    /// <summary>
    /// Awards pickup points (1 per PHP 10 of Order.Total) for an order that is now Claimed.
    /// Idempotent: returns 0 if the order is not Claimed, earns nothing, or was already awarded.
    /// Joins the caller's transaction when one is open; otherwise opens its own.
    /// </summary>
    Task<int> AwardForClaimedOrderAsync(int orderId, CancellationToken ct = default);
}

public class LoyaltyService(ApplicationDbContext db, ILogger<LoyaltyService> log) : ILoyaltyService
{
    public async Task<int> AwardForClaimedOrderAsync(int orderId, CancellationToken ct = default)
    {
        var order = await db.Orders.AsNoTracking()
            .Where(o => o.Id == orderId)
            .Select(o => new { o.UserId, o.Total, o.Status })
            .FirstOrDefaultAsync(ct);
        if (order is null || order.Status != OrderStatus.Claimed) return 0;

        var points = (int)Math.Floor(order.Total / LoyaltyTiers.PesosPerPoint);
        if (points <= 0) return 0;

        if (await db.LoyaltyTransactions.AnyAsync(
                l => l.OrderId == orderId && l.Reason == LoyaltyReasons.OrderPickup, ct))
            return 0;

        var ownTx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        var earn = new LoyaltyTransaction
        {
            UserId = order.UserId,
            OrderId = orderId,
            PointsDelta = points,
            Reason = LoyaltyReasons.OrderPickup,
            CreatedAtUtc = DateTime.UtcNow
        };
        var audit = new AuditLog
        {
            UserId = order.UserId,
            Action = "LoyaltyPointsAwarded",
            Details = $"OrderId={orderId}; Points={points}",
            CreatedAtUtc = DateTime.UtcNow
        };
        db.LoyaltyTransactions.Add(earn);
        db.AuditLogs.Add(audit);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            // Unique index (OrderId, Reason) fired: a parallel request already awarded this order.
            log.LogWarning(ex, "Loyalty award for order {OrderId} skipped (already awarded)", orderId);
            db.Entry(earn).State = EntityState.Detached;
            db.Entry(audit).State = EntityState.Detached;
            if (ownTx is not null) await ownTx.RollbackAsync(ct);
            return 0;
        }

        await db.Users.Where(u => u.Id == order.UserId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.LoyaltyPoints, u => u.LoyaltyPoints + points), ct);

        if (ownTx is not null) await ownTx.CommitAsync(ct);
        return points;
    }
}