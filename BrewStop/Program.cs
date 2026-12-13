using BrewStop.Data;
using BrewStop.Hubs;
using BrewStop.Models;
using BrewStop.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "ConnectionStrings:DefaultConnection is not configured (use user-secrets / env var ConnectionStrings__DefaultConnection).");
}

// Zero-config local MySQL (Development only): when the configured password is empty, probe common
// local root passwords so testers on MySQL Workbench/Installer don't have to edit appsettings.json.
// A non-empty password (e.g. from secrets.json) is used as-is and never probed.
if (builder.Environment.IsDevelopment())
{
    connectionString = await ResolveDevMySqlConnectionStringAsync(connectionString);
    builder.Configuration["ConnectionStrings:DefaultConnection"] = connectionString;
}

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseMySql(connectionString, new MySqlServerVersion(new Version(8, 0, 36))));

builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
{
    options.SignIn.RequireConfirmedAccount = false;
    options.SignIn.RequireConfirmedEmail = true;
    options.User.RequireUniqueEmail = true;

    options.Lockout.AllowedForNewUsers = true;            // SRS-FR-02
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);

    options.Password.RequiredLength = 8;
    options.Password.RequireDigit = true;
    options.Password.RequireLowercase = true;
    options.Password.RequireUppercase = true;
    options.Password.RequireNonAlphanumeric = false;
})
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddDefaultTokenProviders();

builder.Services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero);

var googleClientId = builder.Configuration["Authentication:Google:ClientId"];
var googleClientSecret = builder.Configuration["Authentication:Google:ClientSecret"];

if (!string.IsNullOrWhiteSpace(googleClientId) && !string.IsNullOrWhiteSpace(googleClientSecret))
{
    builder.Services.AddAuthentication()
        .AddGoogle(GoogleDefaults.AuthenticationScheme, o =>
        {
            o.ClientId = googleClientId;
            o.ClientSecret = googleClientSecret;
            o.SignInScheme = IdentityConstants.ExternalScheme;
            o.CallbackPath = "/signin-google";
            o.SaveTokens = false;
            o.Scope.Add("email");
            o.Scope.Add("profile");
            o.AdditionalAuthorizationParameters["prompt"] = "select_account";
            o.ClaimActions.MapJsonKey("urn:google:verified_email", "verified_email", ClaimValueTypes.Boolean);
            // Correlation cookie must survive the cross-site return from Google
            o.CorrelationCookie.SameSite = SameSiteMode.None;
            o.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;

            o.Events.OnRemoteFailure = ctx =>
            {
                ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("GoogleAuth")
                    .LogWarning(ctx.Failure, "Google remote auth failure at {Path}", ctx.Request.Path);

                ctx.HandleResponse();
                ctx.Response.Redirect(ctx.HttpContext.User.Identity?.IsAuthenticated == true
                    ? "/"
                    : "/Account/Login?error=google");
                return Task.CompletedTask;
            };
        });
}

// Identity.External must be Lax so it is sent on Google's cross-site redirect back
builder.Services.ConfigureExternalCookie(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.ExpireTimeSpan = TimeSpan.FromMinutes(10);
});

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("CustomerOnly", policy => policy.RequireRole(AppRoles.Student, AppRoles.Faculty));

builder.Services.ConfigureApplicationCookie(options =>       // SRS-NFR-05
{
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    // Lax (not Strict): the auth cookie must be sent on top-level cross-site GET redirects,
    // e.g. Maya/PayMongo Checkout -> /Pay/Return/{id}. Lax still blocks it on cross-site POST/subresource requests;
    // CSRF on state-changing POSTs remains covered by AutoValidateAntiforgeryToken.
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.SlidingExpiration = true;
    options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
    options.LoginPath = "/Account/Login";
    options.AccessDeniedPath = "/Account/AccessDenied";

    options.Events.OnRedirectToLogin = ctx =>
    {
        if (ctx.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return ctx.Response.WriteAsJsonAsync(new { success = false, message = "Authentication required." });
        }
        ctx.Response.Redirect(ctx.RedirectUri);
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = ctx =>
    {
        if (ctx.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return ctx.Response.WriteAsJsonAsync(new { success = false, message = "Access denied." });
        }
        ctx.Response.Redirect(ctx.RedirectUri);
        return Task.CompletedTask;
    };
});

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = async (ctx, ct) =>
    {
        if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var ra))
            ctx.HttpContext.Response.Headers.RetryAfter = ((int)ra.TotalSeconds).ToString();

        ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("RateLimit")
            .LogWarning("Rate limit hit {Path} from {Ip}", ctx.HttpContext.Request.Path, ctx.HttpContext.Connection.RemoteIpAddress);

        if (ctx.HttpContext.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
            await ctx.HttpContext.Response.WriteAsJsonAsync(
                new { success = false, message = "Too many requests. Try again later." }, ct);
    };

    static bool IsOrder(HttpContext c) => HttpMethods.IsPost(c.Request.Method)
        && c.Request.Path.StartsWithSegments("/Order/Checkout", StringComparison.OrdinalIgnoreCase);

    static bool IsAuth(HttpContext c) => HttpMethods.IsPost(c.Request.Method)
        && (c.Request.Path.StartsWithSegments("/Account/Login", StringComparison.OrdinalIgnoreCase)
         || c.Request.Path.StartsWithSegments("/Account/Register", StringComparison.OrdinalIgnoreCase)
         || c.Request.Path.StartsWithSegments("/Account/VerifyEmail", StringComparison.OrdinalIgnoreCase)
         || c.Request.Path.StartsWithSegments("/Account/ResendVerificationCode", StringComparison.OrdinalIgnoreCase)
         || c.Request.Path.StartsWithSegments("/Account/ForgotPassword", StringComparison.OrdinalIgnoreCase)
         || c.Request.Path.StartsWithSegments("/Account/ResetPassword", StringComparison.OrdinalIgnoreCase)
         || c.Request.Path.StartsWithSegments("/Account/ExternalLogin", StringComparison.OrdinalIgnoreCase)
         || c.Request.Path.StartsWithSegments("/Account/DevMockGoogleLogin", StringComparison.OrdinalIgnoreCase));

    static bool IsScan(HttpContext c) => HttpMethods.IsPost(c.Request.Method)
        && c.Request.Path.StartsWithSegments("/api/barista/scan", StringComparison.OrdinalIgnoreCase);

    static FixedWindowRateLimiterOptions Win(int n) => new()
    { PermitLimit = n, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 };

    o.GlobalLimiter = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<HttpContext, string>(c =>
            IsOrder(c) ? RateLimitPartition.GetFixedWindowLimiter("ord-ip:" + c.Connection.RemoteIpAddress, _ => Win(5))
          : IsAuth(c) ? RateLimitPartition.GetFixedWindowLimiter("auth-ip:" + c.Connection.RemoteIpAddress, _ => Win(10))
          : IsScan(c) ? RateLimitPartition.GetFixedWindowLimiter("scan-ip:" + c.Connection.RemoteIpAddress, _ => Win(30))
          : RateLimitPartition.GetNoLimiter("none")),
        PartitionedRateLimiter.Create<HttpContext, string>(c =>
            IsOrder(c) && c.User.Identity?.IsAuthenticated == true
                ? RateLimitPartition.GetFixedWindowLimiter("ord-user:" + c.User.FindFirstValue(ClaimTypes.NameIdentifier), _ => Win(5))
          : IsScan(c) && c.User.Identity?.IsAuthenticated == true
                ? RateLimitPartition.GetFixedWindowLimiter("scan-user:" + c.User.FindFirstValue(ClaimTypes.NameIdentifier), _ => Win(30))
                : RateLimitPartition.GetNoLimiter("none")));
});

builder.Services.AddSingleton<IEmailService, LoggingEmailService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IImageResolver, ImageResolver>();
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.Cookie.Name = ".BrewStop.Cart";
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.IdleTimeout = TimeSpan.FromHours(2);
});

builder.Services.Configure<ShopOptions>(builder.Configuration.GetSection("Shop"));
builder.Services.Configure<QrOptions>(builder.Configuration.GetSection("Qr"));
builder.Services.AddScoped<IQrTokenService, QrTokenService>();
builder.Services.AddScoped<ICartService, CartService>();
builder.Services.AddScoped<IPickupSlotService, PickupSlotService>();
builder.Services.AddScoped<IInventoryService, InventoryService>();
builder.Services.AddScoped<IAuditService, AuditService>();
builder.Services.AddScoped<ILoyaltyService, LoyaltyService>();
builder.Services.AddScoped<IPromotionService, PromotionService>();
builder.Services.AddScoped<ICustomerNotifier, CustomerNotifier>();
builder.Services.AddScoped<IQueueService, QueueService>();
builder.Services.AddMemoryCache();
builder.Services.Configure<CaptchaOptions>(builder.Configuration.GetSection("Captcha"));
builder.Services.AddScoped<ICaptchaService, CaptchaService>();
builder.Services.Configure<MayaOptions>(builder.Configuration.GetSection("Maya"));
builder.Services.AddHttpClient<IMayaService, MayaCheckoutService>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(20);
});
builder.Services.Configure<PayMongoOptions>(builder.Configuration.GetSection("PayMongo"));
builder.Services.AddHttpClient<IPayMongoService, PayMongoCheckoutService>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(20);
});
builder.Services.Configure<XenditOptions>(builder.Configuration.GetSection("Xendit"));
builder.Services.AddHttpClient<IXenditService, XenditCheckoutService>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(20);
});

builder.Services.AddSignalR();

builder.Services.AddControllersWithViews(options =>          // SRS-NFR-06
    options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()));

// Behind a TLS-terminating proxy, restore the original scheme and client IP (OAuth callback URL, rate limits).
// Loopback proxies are trusted by default; list any other proxy IP in ForwardedHeaders:KnownProxies.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    foreach (var ip in builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
        if (IPAddress.TryParse(ip, out var address))
            o.KnownProxies.Add(address);
});

var app = builder.Build();

app.UseForwardedHeaders();   // must run before HSTS, HTTPS redirection, authentication and rate limiting

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}
else if (string.IsNullOrWhiteSpace(googleClientId) || string.IsNullOrWhiteSpace(googleClientSecret))
{
    app.Logger.LogWarning(
        "Google OAuth ClientId/ClientSecret not configured: 'Continue with Google' uses the DEVELOPMENT mock " +
        "(/Account/DevMockGoogleLogin). This mock is disabled outside Development.");
}

app.UseHttpsRedirection();
app.UseStaticFiles();

app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Content-Security-Policy"] =
        "default-src 'self'; img-src 'self' data: https://images.unsplash.com; connect-src 'self' ws: wss:; " +
        "script-src 'self' 'unsafe-inline' https://cdn.tailwindcss.com https://cdnjs.cloudflare.com; " +
        "style-src 'self' 'unsafe-inline' https://cdnjs.cloudflare.com https://fonts.googleapis.com; " +
        "font-src 'self' https://cdnjs.cloudflare.com https://fonts.gstatic.com; frame-ancestors 'none'";
    await next();
});

app.UseRouting();
app.UseSession();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

// Google users with the placeholder GOOGLE-xxxx CampusId must finish onboarding first
app.Use(async (ctx, next) =>
{
    var principal = ctx.User;
    if (principal.Identity?.IsAuthenticated == true &&
        (principal.IsInRole(AppRoles.Student) || principal.IsInRole(AppRoles.Faculty)))
    {
        var path = ctx.Request.Path;
        var exempt = path.StartsWithSegments("/Account/CompleteCampusId", StringComparison.OrdinalIgnoreCase)
                  || path.StartsWithSegments("/Account/Logout", StringComparison.OrdinalIgnoreCase)
                  || path.StartsWithSegments("/signin-google", StringComparison.OrdinalIgnoreCase)
                  || path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase);

        if (!exempt)
        {
            var uid = principal.FindFirstValue(ClaimTypes.NameIdentifier);
            var campusId = await ctx.RequestServices.GetRequiredService<UserManager<ApplicationUser>>()
                .Users.AsNoTracking()
                .Where(u => u.Id == uid)
                .Select(u => u.CampusId)
                .FirstOrDefaultAsync(ctx.RequestAborted);

            if (string.IsNullOrWhiteSpace(campusId) ||
                campusId.StartsWith("GOOGLE-", StringComparison.OrdinalIgnoreCase))
            {
                if (path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsJsonAsync(
                        new { success = false, message = "Complete your profile first." }, ctx.RequestAborted);
                    return;
                }

                var back = HttpMethods.IsGet(ctx.Request.Method) && path != "/"
                    ? "?returnUrl=" + Uri.EscapeDataString(ctx.Request.Path + ctx.Request.QueryString)
                    : string.Empty;
                ctx.Response.Redirect("/Account/CompleteCampusId" + back);
                return;
            }
        }
    }

    await next();
});

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.MapHub<OrderHub>("/hubs/orders");

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    await db.Database.MigrateAsync();
}

await DbInitializer.SeedAsync(app.Services);
app.Run();

// ===================== Development-only MySQL password auto-fallback =====================
static async Task<string> ResolveDevMySqlConnectionStringAsync(string configured)
{
    MySqlConnectionStringBuilder csb;
    try
    {
        csb = new MySqlConnectionStringBuilder(configured);
    }
    catch (ArgumentException)
    {
        return configured;   // Unparseable: let EF Core report the real error
    }

    // secrets.json / env var supplied a password: trust it, never probe
    if (!string.IsNullOrEmpty(csb.Password))
        return configured;

    // Probe the server only (no Database), so a fresh install without "menudb" still matches;
    // MigrateAsync creates the database afterwards.
    var probe = new MySqlConnectionStringBuilder(csb.ConnectionString)
    {
        Database = string.Empty,
        ConnectionTimeout = 3,
        Pooling = false,
        AllowPublicKeyRetrieval = true   // MySQL 8 caching_sha2_password on localhost without SSL
    };

    // "" first = the configured connection string exactly as written (XAMPP default)
    string[] candidates = ["", "root", "1234", "12345", "admin", "password"];

    foreach (var candidate in candidates)
    {
        probe.Password = candidate;
        try
        {
            await using var conn = new MySqlConnection(probe.ConnectionString);
            await conn.OpenAsync();

            if (candidate.Length == 0)
                return configured;

            csb.Password = candidate;
            csb.AllowPublicKeyRetrieval = true;
            Console.WriteLine(
                $"[BrewStop:Dev] MySQL rejected the empty password; connected as '{csb.UserID}' using the common local " +
                $"password '{candidate}'. Set ConnectionStrings:DefaultConnection in User Secrets to override.");
            return csb.ConnectionString;
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.AccessDenied)
        {
            // Wrong password: try the next candidate
        }
        catch (MySqlException ex)
        {
            // Server unreachable / other error: probing more passwords won't help
            Console.WriteLine(
                $"[BrewStop:Dev] MySQL password probe stopped ({ex.ErrorCode}): {ex.Message}. " +
                "Is MySQL running on the configured Server/Port?");
            return configured;
        }
    }

    Console.WriteLine(
        "[BrewStop:Dev] No common local MySQL password worked (tried: empty, root, 1234, 12345, admin, password). " +
        "Run: dotnet user-secrets set \"ConnectionStrings:DefaultConnection\" " +
        "\"Server=localhost;Port=3306;Database=menudb;User=root;Password=YOUR_PASSWORD;\"");
    return configured;
}