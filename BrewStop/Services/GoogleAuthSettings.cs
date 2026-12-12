namespace BrewStop.Services;

/// <summary>Single source of truth for whether Google sign-in (or its Development mock) is available.</summary>
public static class GoogleAuthSettings
{
    private static bool LooksReal(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var v = value.Trim();
        return !v.StartsWith("YOUR", StringComparison.OrdinalIgnoreCase)
            && !v.Contains("PLACEHOLDER", StringComparison.OrdinalIgnoreCase)
            && !v.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase)
            && !v.Contains("...");
    }

    public static bool IsConfigured(IConfiguration config)
    {
        var id = config["Authentication:Google:ClientId"]?.Trim();

        // Every Google web client ID has this suffix; anything else ends in "invalid_client".
        return LooksReal(id)
            && id!.EndsWith(".apps.googleusercontent.com", StringComparison.OrdinalIgnoreCase)
            && !id.StartsWith("xxxx", StringComparison.OrdinalIgnoreCase)
            && LooksReal(config["Authentication:Google:ClientSecret"]);
    }

    public static bool IsDevMockEnabled(IConfiguration config, IHostEnvironment env) =>
        env.IsDevelopment() &&
        !IsConfigured(config) &&
        config.GetValue<bool>("Authentication:Google:EnableDevMock");
}