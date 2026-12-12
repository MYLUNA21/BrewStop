using System.Security.Claims;
using BrewStop.Data;
using BrewStop.Models;
using BrewStop.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BrewStop.Controllers;

[Authorize(Policy = "CustomerOnly")]
public class OrderController(
    ApplicationDbContext db,
    IQrTokenService qr,
    IAuditService audit,
    ICartService cart,
    IInventoryService inventory,
    IQueueService queue,
    ICustomerNotifier notifier) : Controller
{
    private const int PastPageSize = 10;
    private string? UserId => User.FindFirstValue(ClaimTypes.NameIdentifier);

    private async Task<int?> AheadOfAsync(int orderId)
    {
        var map = await queue.GetAheadAsync(new[] { orderId }, HttpContext.RequestAborted);
        return map.TryGetValue(orderId, out var n) ? n : null;
    }

    [HttpGet]
    public async Task<IActionResult> Index(int page = 1)
    {
        var active = await db.Orders.AsNoTracking()
            .Where(o => o.UserId == UserId
                && (o.Status == OrderStatus.Placed || o.Status == OrderStatus.Preparing || o.Status == OrderStatus.Ready))
            .Include(o => o.Items).ThenInclude(i => i.AddOns)
            .Include(o => o.Items).ThenInclude(i => i.MenuItem)
            .OrderByDescending(o => o.CreatedAtUtc)
            .AsSplitQuery()
            .ToListAsync();

        var pastBase = db.Orders.AsNoTracking()
            .Where(o => o.UserId == UserId
                && o.Status != OrderStatus.Placed && o.Status != OrderStatus.Preparing && o.Status != OrderStatus.Ready);

        var pastTotal = await pastBase.CountAsync();
        var totalPages = Math.Max(1, (int)Math.Ceiling(pastTotal / (double)PastPageSize));
        page = Math.Clamp(page, 1, totalPages);

        var past = await pastBase
            .Include(o => o.Items).ThenInclude(i => i.AddOns)
            .Include(o => o.Items).ThenInclude(i => i.MenuItem)
            .OrderByDescending(o => o.CreatedAtUtc)
            .Skip((page - 1) * PastPageSize)
            .Take(PastPageSize)
            .AsSplitQuery()
            .ToListAsync();

        ViewBag.ActiveOrders = active;
        ViewBag.PastPage = page;
        ViewBag.PastTotalPages = totalPages;
        ViewBag.PastTotalCount = pastTotal;
        ViewData["QueueAhead"] = await queue.GetAheadAsync(active.Select(o => o.Id), HttpContext.RequestAborted);
        return View(past);
    }


    [HttpGet]
    public async Task<IActionResult> Details(int id)
    {
        //==ownership check==//
        var order = await db.Orders.AsNoTracking()
            .Include(o => o.Items).ThenInclude(i => i.AddOns)
            .FirstOrDefaultAsync(o => o.Id == id && o.UserId == UserId);

        if (order is null) return NotFound();

        ViewBag.QrToken = order.Status == OrderStatus.Ready
            ? await qr.GetTokenAsync(order.Id, HttpContext.RequestAborted) ?? await IssueAndGetAsync(order)
            : null;

        if (order.Status == OrderStatus.Claimed)
            ViewBag.Reviews = await db.ProductReviews.AsNoTracking()
                .Where(r => r.UserId == UserId && r.OrderId == order.Id)
                .ToDictionaryAsync(r => r.MenuItemId);

        ViewData["QueueAhead"] = await AheadOfAsync(order.Id);
        return View(order);
    }

    private async Task<string?> IssueAndGetAsync(Order order)
    {
        await qr.IssueAsync(order, HttpContext.RequestAborted);
        return await qr.GetTokenAsync(order.Id, HttpContext.RequestAborted);
    }

    [HttpGet]
    public async Task<IActionResult> Confirmation(int id)
    {
        var order = await db.Orders.AsNoTracking()
            .Include(o => o.Items).ThenInclude(i => i.AddOns)
            .Include(o => o.Items).ThenInclude(i => i.MenuItem)
            .FirstOrDefaultAsync(o => o.Id == id && o.UserId == UserId);

        if (order is null) return NotFound();

        ViewBag.QrToken = await QrFor(order);
        ViewData["QueueAhead"] = await AheadOfAsync(order.Id);
        return View(order);
    }

    private Task<string?> QrFor(Order o) =>
        o.Status is OrderStatus.Placed or OrderStatus.Preparing or OrderStatus.Ready
            ? qr.GetTokenAsync(o.Id)
            : Task.FromResult<string?>(null);

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(int id)
    {
        var order = await db.Orders.Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == id && o.UserId == UserId);

        if (order is null) return NotFound();

        if (order.Status != OrderStatus.Placed)
        {
            TempData["Error"] = "This order can no longer be cancelled.";
            return RedirectToAction(nameof(Details), new { id });
        }

        await using var tx = await db.Database.BeginTransactionAsync();

        var rows = await db.Orders
            .Where(o => o.Id == id && o.UserId == UserId && o.Status == OrderStatus.Placed)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OrderStatus.Cancelled));
        if (rows == 0)
        {
            await tx.RollbackAsync();
            TempData["Error"] = "This order can no longer be cancelled.";
            return RedirectToAction(nameof(Details), new { id });
        }

        foreach (var g in order.Items.GroupBy(i => i.MenuItemId))
        {
            var qty = g.Sum(i => i.Quantity);
            await db.InventoryItems.Where(i => i.MenuItemId == g.Key)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Quantity, i => i.Quantity + qty));
        }

        db.AuditLogs.Add(new AuditLog
        {
            UserId = UserId,
            Action = "OrderCancelled",
            Details = $"OrderId={order.Id}",
            CreatedAtUtc = DateTime.UtcNow
        });

        await qr.RevokeAsync(order.Id);
        audit.Add(UserId, "OrderStatusChanged", $"OrderId={order.Id}; Placed->Cancelled");

        await db.SaveChangesAsync();
        await tx.CommitAsync();

        await notifier.OrderStatusAsync(id, UserId!, OrderStatus.Cancelled);

        TempData["Success"] = "Your order was cancelled.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> RecentUpdates()
    {
        var rows = await db.Orders.AsNoTracking()
            .Where(o => o.UserId == UserId)
            .OrderByDescending(o => o.CreatedAtUtc)
            .Take(5)
            .Select(o => new { id = o.Id, status = o.Status.ToString(), total = o.Total, createdAtUtc = o.CreatedAtUtc })
            .ToListAsync(HttpContext.RequestAborted);
        return Json(rows);
    }

    [HttpGet]
    public async Task<IActionResult> Receipt(int id)
    {
        var order = await db.Orders.AsNoTracking()
            .Include(o => o.User)
            .Include(o => o.Items).ThenInclude(i => i.AddOns)
            .FirstOrDefaultAsync(o => o.Id == id && o.UserId == UserId);

        if (order is null) return NotFound();
        return View(order);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reorder(int id)
    {
        var ct = HttpContext.RequestAborted;

        var order = await db.Orders.AsNoTracking()
            .Include(o => o.Items).ThenInclude(i => i.AddOns)
            .FirstOrDefaultAsync(o => o.Id == id && o.UserId == UserId, ct);

        if (order is null) return NotFound();

        var itemIds = order.Items.Select(i => i.MenuItemId).Distinct().ToList();
        var menu = await db.MenuItems.AsNoTracking()
            .Include(m => m.Category)
            .Where(m => itemIds.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, ct);
        var stock = await inventory.GetStockAsync(itemIds, ct);
        var sizes = await db.ItemSizes.AsNoTracking().Where(s => s.IsActive).ToListAsync(ct);
        var addOns = await db.AddOns.AsNoTracking().Where(a => a.IsActive).ToDictionaryAsync(a => a.Id, ct);

        var inCart = (await cart.GetAsync()).Lines
            .GroupBy(l => l.MenuItemId)
            .ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));

        var added = 0;
        var skipped = new List<string>();
        var adjusted = new List<string>();

        foreach (var i in order.Items)
        {
            if (!menu.TryGetValue(i.MenuItemId, out var item))
            {
                skipped.Add($"{i.ItemName} (no longer on the menu)");
                continue;
            }

            var available = stock.GetValueOrDefault(item.Id);
            if (available <= 0)
            {
                skipped.Add($"{i.ItemName} (sold out)");
                continue;
            }

            var left = available - inCart.GetValueOrDefault(item.Id);
            if (left <= 0)
            {
                skipped.Add($"{i.ItemName} (all remaining stock is already in your cart)");
                continue;
            }

            var group = item.Category.Group;

            ItemSize? size = null;
            if (string.Equals(group, "Drinks", StringComparison.OrdinalIgnoreCase))
            {
                size = sizes.FirstOrDefault(s => s.Name == i.SizeName);
                if (size is null)
                {
                    skipped.Add($"{i.ItemName} (size unavailable)");
                    continue;
                }
            }

            var keep = new List<AddOn>();
            var dropped = new List<string>();
            foreach (var a in i.AddOns)
            {
                if (addOns.TryGetValue(a.AddOnId, out var live)
                    && string.Equals(live.Group, group, StringComparison.OrdinalIgnoreCase))
                    keep.Add(live);
                else
                    dropped.Add(a.Name);
            }

            var qty = Math.Min(i.Quantity, Math.Min(left, CartService.MaxQuantity));

            var (ok, error) = await cart.AddAsync(item.Id, size?.Id, keep.Select(a => a.Id), qty);
            if (!ok)
            {
                skipped.Add($"{i.ItemName} ({error?.TrimEnd('.')})");
                continue;
            }

            inCart[item.Id] = inCart.GetValueOrDefault(item.Id) + qty;
            added++;

            if (qty < i.Quantity)
                adjusted.Add($"{i.ItemName} quantity reduced to {qty}");
            if (dropped.Count > 0)
                adjusted.Add($"{i.ItemName} without {string.Join(", ", dropped)}");

            var livePrice = item.Price + (size?.PriceDelta ?? 0m) + keep.Sum(a => a.Price);
            if (livePrice != i.UnitPrice)
                adjusted.Add($"{i.ItemName} now \u20B1{livePrice:N2} (was \u20B1{i.UnitPrice:N2})");
        }

        await audit.LogAsync(UserId, "OrderReordered",
            $"OrderId={id}; Added={added}; Skipped={skipped.Count}; Adjusted={adjusted.Count}");

        var notes = new List<string>();
        if (skipped.Count > 0) notes.Add("Skipped: " + string.Join("; ", skipped) + ".");
        if (adjusted.Count > 0) notes.Add("Adjusted: " + string.Join("; ", adjusted) + ".");
        if (notes.Count > 0)
        {
            var warning = string.Join(" ", notes);
            TempData["Warning"] = warning.Length > 700 ? warning[..697] + "..." : warning;
        }

        if (added > 0)
            TempData["Success"] = $"{added} item(s) from order #{id} added to your cart.";

        return RedirectToAction("Index", "Cart");
    }
}