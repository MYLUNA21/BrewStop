namespace BrewStop.Services;

public static class GoogleAuthSettings
{
    private static bool LooksReal(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var v = value.Trim();
        return !v.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase)
            && !v.Contains("PLACEHOLDER", StringComparison.OrdinalIgnoreCase)
            && !v.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsConfigured(IConfiguration config) =>
        LooksReal(config["Authentication:Google:ClientId"]) &&
        LooksReal(config["Authentication:Google:ClientSecret"]);

    public static bool IsDevMockEnabled(IConfiguration config, IHostEnvironment env) =>
        env.IsDevelopment() &&
        !IsConfigured(config) &&
        config.GetValue<bool>("Authentication:Google:EnableDevMock");
}