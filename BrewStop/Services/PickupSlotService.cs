using System.Globalization;
using Microsoft.Extensions.Options;

namespace BrewStop.Services;

public class ShopOptions
{
    /// <summary>
    /// Absolute latest pickup slot (shop-local, HH:mm). Shop:CloseTime may be earlier (e.g. "19:00")
    /// but is capped to this value, so no slot is ever generated or accepted after it.
    /// </summary>
    public const string HardCloseTime = "20:00";

    public string OpenTime { get; set; } = "08:00";
    /// <summary>Last pickup slot (inclusive), shop-local HH:mm. Use "19:00" or "20:00".</summary>
    public string CloseTime { get; set; } = "17:00";
    public int SlotMinutes { get; set; } = 10;
    public int LeadMinutes { get; set; } = 10;
    public string TimeZone { get; set; } = "Asia/Manila";
    public int BusySlotThreshold { get; set; } = 5;
    public int SlotHardCap { get; set; } = 8;
}

/// <param name="Utc">Slot start in UTC (what gets stored).</param>
public record PickupSlot(DateTime Utc, string Label, int ActiveCount = 0, bool IsBusy = false, bool IsFull = false)
{
    public string Value => Utc.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture);
}

public interface IPickupSlotService
{
    IReadOnlyList<PickupSlot> GetAvailableSlots();
    IReadOnlyList<PickupSlot> GetAvailableSlots(IReadOnlyDictionary<DateTime, int> activeCounts);
    bool IsValid(DateTime utc);
    DateTime ToLocal(DateTime utc);
}

public class PickupSlotService(IOptions<ShopOptions> options) : IPickupSlotService
{
    private readonly ShopOptions _o = options.Value;
    private readonly TimeZoneInfo _tz = ResolveZone(options.Value.TimeZone);

    private static TimeZoneInfo ResolveZone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.CreateCustomTimeZone("PHT", TimeSpan.FromHours(8), "PHT", "PHT"); }
    }

    public DateTime ToLocal(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), _tz);

    public IReadOnlyList<PickupSlot> GetAvailableSlots() =>
        GetAvailableSlots(new Dictionary<DateTime, int>());

    public IReadOnlyList<PickupSlot> GetAvailableSlots(IReadOnlyDictionary<DateTime, int> activeCounts)
    {
        var step = Math.Max(1, _o.SlotMinutes);
        var nowLocal = ToLocal(DateTime.UtcNow);
        var today = nowLocal.Date;

        var (openTime, closeTime) = Hours();
        var open = today + openTime;
        var close = today + closeTime;

        var earliest = nowLocal.AddMinutes(_o.LeadMinutes);
        var start = earliest > open ? earliest : open;

        var minutes = (int)Math.Ceiling((start - today).TotalMinutes / step) * step;
        var t = today.AddMinutes(minutes);

        var slots = new List<PickupSlot>();
        while (t <= close)      // the closing time itself is the last allowed pickup slot
        {
            var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(t, DateTimeKind.Unspecified), _tz);
            activeCounts.TryGetValue(utc, out var count);

            var isBusy = count >= _o.BusySlotThreshold;
            var isFull = count >= _o.SlotHardCap;

            slots.Add(new PickupSlot(
                utc,
                t.ToString("h:mm tt", CultureInfo.InvariantCulture),
                count,
                isBusy,
                isFull));

            t = t.AddMinutes(step);
        }
        return slots;
    }

    /// <summary>Operating window (shop-local time of day). CloseTime is capped at ShopOptions.HardCloseTime.</summary>
    private (TimeSpan Open, TimeSpan Close) Hours()
    {
        var open = TimeOnly.Parse(_o.OpenTime, CultureInfo.InvariantCulture).ToTimeSpan();
        var close = TimeOnly.Parse(_o.CloseTime, CultureInfo.InvariantCulture).ToTimeSpan();
        var hard = TimeOnly.Parse(ShopOptions.HardCloseTime, CultureInfo.InvariantCulture).ToTimeSpan();
        return (open, close > hard ? hard : close);
    }

    /// <summary>Server-side check: inside operating hours AND one of the currently offered slots.</summary>
    public bool IsValid(DateTime utc)
    {
        var (open, close) = Hours();
        var time = ToLocal(utc).TimeOfDay;
        if (time < open || time > close) return false;

        return GetAvailableSlots().Any(s => s.Utc == utc);
    }
}