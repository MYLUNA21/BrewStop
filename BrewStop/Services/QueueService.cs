using BrewStop.Data;
using BrewStop.Hubs;
using BrewStop.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BrewStop.Services;

public record QueueAheadDto(int OrderId, int Ahead);

public interface IQueueService
{
    int BusyThreshold { get; }
    int HardCap { get; }
    Task<Dictionary<int, int>> GetAheadAsync(IEnumerable<int> orderIds, CancellationToken ct = default);
    Task<List<QueueAheadDto>> GetForUserAsync(string userId, CancellationToken ct = default);
    Task<Dictionary<DateTime, int>> GetSlotLoadAsync(CancellationToken ct = default);
    Task<int> CountForSlotAsync(DateTime slotUtc, CancellationToken ct = default);
    Task BroadcastAsync(CancellationToken ct = default);
}

public class QueueService(
    ApplicationDbContext db,
    IHubContext<OrderHub> hub,
    IPickupSlotService slots,
    IOptions<ShopOptions> options,
    ILogger<QueueService> log) : IQueueService
{
    private readonly ShopOptions _o = options.Value;

    public int BusyThreshold => Math.Max(1, _o.BusySlotThreshold);
    public int HardCap => Math.Max(BusyThreshold, _o.SlotHardCap);

    private sealed record ActiveRow(int Id, string UserId, DateTime CreatedAtUtc);

    private async Task<List<ActiveRow>> ActiveAsync(CancellationToken ct)
    {
        var rows = await db.Orders.AsNoTracking()
            .Where(o => o.Status == OrderStatus.Placed || o.Status == OrderStatus.Preparing)
            .OrderBy(o => o.CreatedAtUtc)
            .Select(o => new { o.Id, o.UserId, o.CreatedAtUtc })
            .ToListAsync(ct);
        return rows.Select(r => new ActiveRow(r.Id, r.UserId, r.CreatedAtUtc)).ToList();
    }

    private static int Ahead(List<ActiveRow> active, ActiveRow row) =>
        active.Count(a => a.CreatedAtUtc < row.CreatedAtUtc);

    public async Task<Dictionary<int, int>> GetAheadAsync(IEnumerable<int> orderIds, CancellationToken ct = default)
    {
        var wanted = orderIds.ToHashSet();
        if (wanted.Count == 0) return new();
        var active = await ActiveAsync(ct);
        return active.Where(a => wanted.Contains(a.Id)).ToDictionary(a => a.Id, a => Ahead(active, a));
    }

    public async Task<List<QueueAheadDto>> GetForUserAsync(string userId, CancellationToken ct = default)
    {
        try
        {
            var active = await ActiveAsync(ct);
            return active.Where(a => a.UserId == userId)
                .Select(a => new QueueAheadDto(a.Id, Ahead(active, a)))
                .ToList();
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Queue-ahead lookup failed for user {UserId}", userId);
            return new();
        }
    }

    public async Task<Dictionary<DateTime, int>> GetSlotLoadAsync(CancellationToken ct = default)
    {
        var nowUtc = DateTime.UtcNow;
        var localNow = slots.ToLocal(nowUtc);
        var dayStartUtc = nowUtc - (localNow - localNow.Date);
        var dayEndUtc = dayStartUtc.AddDays(1);

        var rows = await db.Orders.AsNoTracking()
            .Where(o => (o.Status == OrderStatus.Placed || o.Status == OrderStatus.Preparing)
                        && o.PickupAtUtc >= dayStartUtc && o.PickupAtUtc < dayEndUtc)
            .GroupBy(o => o.PickupAtUtc)
            .Select(g => new { Slot = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        return rows.ToDictionary(r => DateTime.SpecifyKind(r.Slot, DateTimeKind.Utc), r => r.Count);
    }

    public Task<int> CountForSlotAsync(DateTime slotUtc, CancellationToken ct = default) =>
        db.Orders.AsNoTracking().CountAsync(o =>
            (o.Status == OrderStatus.Placed || o.Status == OrderStatus.Preparing) && o.PickupAtUtc == slotUtc, ct);

    public async Task BroadcastAsync(CancellationToken ct = default)
    {
        try
        {
            await hub.Clients.Group("staff").SendAsync("QueueChanged", ct);

            var active = await ActiveAsync(ct);
            foreach (var g in active.GroupBy(a => a.UserId))
            {
                var payload = g.Select(a => new QueueAheadDto(a.Id, Ahead(active, a))).ToList();
                await hub.Clients.Group($"user:{g.Key}").SendAsync("QueueAheadChanged", payload, ct);
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Queue-ahead broadcast failed");
        }
    }
}