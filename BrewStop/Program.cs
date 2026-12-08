using BrewStop.Data;
using BrewStop.Hubs;
using BrewStop.Models;
using BrewStop.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "ConnectionStrings:DefaultConnection is not configured (use user-secrets / env var ConnectionStrings__DefaultConnection).");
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
         || c.Request.Path.StartsWithSegments("/Account/ExternalLogin", StringComparison.OrdinalIgnoreCase));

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

builder.Services.AddSignalR();

builder.Services.AddControllersWithViews(options =>          // SRS-NFR-06
    options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()));

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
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