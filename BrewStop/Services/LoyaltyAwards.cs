using BrewStop.Data;
using BrewStop.Models;
using Microsoft.EntityFrameworkCore;

namespace BrewStop.Services;

public static class LoyaltyAwards
{
    /// <summary>
    /// Awards pickup points once per order. Call inside the same transaction that moved
    /// the order to Claimed, after the conditional status update succeeded.
    /// The unique index on (OrderId, Reason) is the database-level backstop.
    /// </summary>
    public static async Task<int> AwardPickupPointsAsync(
        this ApplicationDbContext db, int orderId, CancellationToken ct = default)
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

        db.LoyaltyTransactions.Add(new LoyaltyTransaction
        {
            UserId = order.UserId,
            OrderId = orderId,
            PointsDelta = points,
            Reason = LoyaltyReasons.OrderPickup,
            CreatedAtUtc = DateTime.UtcNow
        });
        db.AuditLogs.Add(new AuditLog
        {
            UserId = order.UserId,
            Action = "LoyaltyPointsAwarded",
            Details = $"OrderId={orderId}; Points={points}",
            CreatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);

        await db.Users.Where(u => u.Id == order.UserId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.LoyaltyPoints, u => u.LoyaltyPoints + points), ct);

        return points;
    }
}