using System.Security.Claims;
using System.Security.Cryptography;
using BrewStop.Data;
using BrewStop.Models;
using BrewStop.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace BrewStop.Controllers;

[Authorize(Policy = "CustomerOnly")]
public class RewardsController(ApplicationDbContext db, IAuditService audit, IMemoryCache cache) : Controller
{
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var uid = UserId;

        return View(new RewardsViewModel
        {
            Points = await db.Users.AsNoTracking().Where(u => u.Id == uid)
                .Select(u => u.LoyaltyPoints).FirstOrDefaultAsync(ct),
            History = await db.LoyaltyTransactions.AsNoTracking()
                .Where(l => l.UserId == uid)
                .OrderByDescending(l => l.CreatedAtUtc)
                .Take(20)
                .ToListAsync(ct),
            Vouchers = await db.Promotions.AsNoTracking()
                .Where(p => p.OwnerUserId == uid)
                .OrderByDescending(p => p.Id)
                .Take(20)
                .ToListAsync(ct)
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Redeem(string? key, CancellationToken ct)
    {
        // Cost and value come from the server-side tier list, never from the form.
        var tier = LoyaltyTiers.All.FirstOrDefault(t => t.Key == key);
        if (tier is null)
        {
            TempData["RewardError"] = "That reward does not exist.";
            return RedirectToAction(nameof(Index));
        }

        var uid = UserId;
        var cost = tier.Cost;

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        //==3==//
        // Atomic check-and-deduct: parallel requests cannot spend the same points twice.
        var rows = await db.Users
            .Where(u => u.Id == uid && u.LoyaltyPoints >= cost)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.LoyaltyPoints, u => u.LoyaltyPoints - cost), ct);

        if (rows == 0)
        {
            await tx.RollbackAsync(ct);
            TempData["RewardError"] = "You do not have enough points for that reward yet.";
            return RedirectToAction(nameof(Index));
        }

        var voucher = new Promotion
        {
            Code = "RW-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)),
            Title = tier.Title,
            DiscountType = tier.Type,
            DiscountValue = tier.Value,
            ExpiryDate = DateTime.UtcNow.AddDays(LoyaltyTiers.VoucherValidDays),
            MaxUses = 1,
            IsActive = true,
            OwnerUserId = uid
        };
        db.Promotions.Add(voucher);
        db.LoyaltyTransactions.Add(new LoyaltyTransaction
        {
            UserId = uid,
            PointsDelta = -cost,
            Reason = $"Redeemed: {tier.Title}",
            CreatedAtUtc = DateTime.UtcNow
        });
        audit.Add(uid, "RewardRedeemed", $"Tier={tier.Key}; Points={cost}; Code={voucher.Code}");

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        // The promo preview reads from a cache; drop it so the new voucher is usable immediately.
        cache.Remove(CacheKeys.ActivePromos);

        TempData["RewardSuccess"] = $"Voucher {voucher.Code} is ready to use.";
        return RedirectToAction(nameof(Index));
    }
}